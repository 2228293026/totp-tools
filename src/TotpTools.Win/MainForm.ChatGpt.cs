using System.Security.Cryptography;
using System.Text.Json;
using TotpTools.OpenAi;

namespace TotpTools.Win;

/// <summary>
/// The ChatGPT-token tab: turn "账-密-2FA" lines into access tokens.
///
/// Two things a token can come from, and both are here because they fail in
/// different ways:
///   • signing in — the only way a freshly bought account has a token at all, and
///     the only part that needs a browser because OpenAI's login is a JS app with
///     bot checks;
///   • refreshing — a plain HTTP call with a refresh_token, used once an account
///     is known, and it needs no browser at all.
/// </summary>
public sealed partial class MainForm
{
    /// <summary>One row of the token grid, kept so copying and exporting use the real full value.</summary>
    private sealed record GptRow(string Email, string Plan, string Expiry, string AccessToken, string RefreshToken);

    private readonly List<GptRow> _gptRows = [];
    private Task<string?>? _retainedLoginBrowser;

    /// <summary>
    /// Signs in every pasted account, one at a time, and reports what worked.
    /// Sign-in is sequential on purpose: each account opens a browser window and
    /// needs a human to answer a mailed code, so running them at once would just
    /// put several windows on top of each other.
    /// </summary>
    private async Task RunChatGptAsync(bool useTemporaryBrowser, bool useHttpLogin, CancellationToken ct)
    {
        if (_retainedLoginBrowser is { IsCompleted: false })
        {
            SetStatus("上次登录的浏览器仍开着，请关闭后重试");
            return;
        }
        _retainedLoginBrowser = null;

        var lines = _gptIn.Lines
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

        if (lines.Count == 0)
        {
            SetStatus("先粘贴账号，格式：账-密-2FA");
            return;
        }

        string? rememberError = null;
        if (_rememberGptCredentials.Checked)
        {
            try
            {
                SaveRememberedGptCredentials(lines);
            }
            catch (Exception ex)
            {
                rememberError = $"本机账号资料保存失败：{ex.Message}";
            }
        }

        _gptGrid.Rows.Clear();
        _gptRows.Clear();
        _gptOut.Clear();

        IProgress<string> progress = new Progress<string>(SetStatus);
        var profileDir = Path.Combine(AppContext.BaseDirectory, "browser-profile");
        var login = new ChatGptLogin(profileDir, progress.Report, useTemporaryProfile: useTemporaryBrowser);
        var httpLogin = new ChatGptHttpLogin(progress.Report);
        string? unremovedProfile = null;
        string? timeoutError = null;
        var ok = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            if (!CredentialLine.TryParse(lines[i], out var account, out var error))
            {
                AddGptRow(new GptRow("(无法解析)", "—", "—", "", ""));
                SetStatus($"第 {i + 1} 行：{error}");
                continue;
            }

            SetStatus($"({i + 1}/{lines.Count}) 正在登录 {account.Email}…");
            ChatGptLogin.LoginResult result;
            if (useHttpLogin)
            {
                var direct = await httpLogin.SignInAsync(account, ct);
                result = new ChatGptLogin.LoginResult(direct.Ok, direct.Token, direct.Error);
            }
            else
            {
                result = await login.SignInAsync(account, TimeSpan.FromMinutes(5), ct);
            }
            if (ct.IsCancellationRequested) return;
            unremovedProfile = result.UnremovedProfileDirectory ?? unremovedProfile;

            if (!result.Ok || result.Token is null)
            {
                AddGptRow(new GptRow(account.Email, "失败", result.Error, "", ""));
                if (result.RetainedBrowserExit is not null)
                {
                    _retainedLoginBrowser = result.RetainedBrowserExit;
                    timeoutError = result.Error;
                    break;
                }

                continue;
            }

            ok++;
            var tokenRow = new GptRow(
                result.Token.Email ?? account.Email,
                result.Token.PlanType ?? "—",
                result.Token.ExpiryText,
                result.Token.AccessToken,
                "");
            AddGptRow(tokenRow);
            if (_rememberGptCredentials.Checked)
            {
                try
                {
                    SaveRememberedGptToken(account.Email, tokenRow);
                }
                catch (Exception ex)
                {
                    rememberError ??= $"本机 Token 保存失败：{ex.Message}";
                }
            }
        }

        // Fill the plain-text box with one token per line, the shape the gateway
        // import field expects.
        _gptOut.Lines = _gptRows.Where(r => r.AccessToken.Length > 0).Select(r => r.AccessToken).ToArray();

        var status = ok == lines.Count
            ? $"{ok} 个账号全部取到 Token"
            : $"{ok}/{lines.Count} 个账号取到 Token，其余见表格里的原因";
        if (timeoutError is not null)
            status = $"{ok}/{lines.Count} 个账号取到 Token；{timeoutError}。重试前请手动关闭浏览器。";
        if (rememberError is not null)
            status += $"；{rememberError}";

        SetStatus(unremovedProfile is null ? status : $"{status}；临时目录未能清理：{unremovedProfile}");

        if (_retainedLoginBrowser is { } browserExit)
            _ = ReportRetainedProfileCleanupAsync(browserExit);

        async Task ReportRetainedProfileCleanupAsync(Task<string?> browserExit)
        {
            var leftover = await browserExit;
            if (leftover is not null && !IsDisposed && ReferenceEquals(_retainedLoginBrowser, browserExit))
                SetStatus($"临时目录未能清理：{leftover}");
        }
    }

    /// <summary>
    /// The second half of the workflow: an existing refresh_token becomes a fresh
    /// access token over HTTP. Paste "刷新令牌" lines (one per line, optionally
    /// "邮箱-刷新令牌") and this fills the grid without touching a browser.
    /// </summary>
    private async Task RunRefreshAsync()
    {
        var lines = _gptIn.Lines
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

        if (lines.Count == 0)
        {
            SetStatus("先粘贴 refresh_token，一行一个");
            return;
        }

        List<RememberedGptAccount> rememberedAccounts = [];
        string? rememberError = null;
        if (_rememberGptCredentials.Checked)
        {
            try
            {
                rememberedAccounts = ReadRememberedGptAccounts();
            }
            catch (Exception ex)
            {
                rememberError = $"本机账号资料读取失败：{ex.Message}";
            }
        }

        _gptGrid.Rows.Clear();
        _gptRows.Clear();
        _gptOut.Clear();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var ok = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var email = "";
            var refresh = line;
            var parsedAccount = CredentialLine.TryParse(line, out var account, out _);

            if (parsedAccount && (line.Contains('\t') || account.TotpSecret is not null))
            {
                email = account.Email;
                refresh = rememberedAccounts
                    .FirstOrDefault(saved => string.Equals(saved.Email, email, StringComparison.OrdinalIgnoreCase))
                    ?.RefreshToken ?? "";
                if (refresh.Length == 0)
                {
                    AddGptRow(new GptRow(email, "失败", "没有保存的 refresh_token", "", ""));
                    continue;
                }
            }
            else
            {
                // "邮箱-refresh" is accepted so a token keeps its owner visible.
                var dash = line.IndexOf('-');
                if (dash > 0 && line[..dash].Contains('@'))
                {
                    email = line[..dash];
                    refresh = line[(dash + 1)..];
                }
                else if (parsedAccount)
                {
                    email = account.Email;
                    refresh = rememberedAccounts
                        .FirstOrDefault(saved => string.Equals(saved.Email, email, StringComparison.OrdinalIgnoreCase))
                        ?.RefreshToken ?? "";
                    if (refresh.Length == 0)
                    {
                        AddGptRow(new GptRow(email, "失败", "没有保存的 refresh_token", "", ""));
                        continue;
                    }
                }
            }

            SetStatus($"({i + 1}/{lines.Count}) 正在续期…");
            var result = await TokenRefresher.RefreshAsync(refresh, http);

            if (!result.Ok || result.Token is null)
            {
                AddGptRow(new GptRow(email.Length > 0 ? email : $"(第 {i + 1} 行)", "失败", result.Error, "", ""));
                continue;
            }

            ok++;
            var tokenRow = new GptRow(
                result.Token.Email ?? email,
                result.Token.PlanType ?? "—",
                result.Token.ExpiryText,
                result.Token.AccessToken,
                refresh);
            AddGptRow(tokenRow);
            if (_rememberGptCredentials.Checked && !string.IsNullOrWhiteSpace(tokenRow.Email))
            {
                try
                {
                    SaveRememberedGptToken(email.Length > 0 ? email : tokenRow.Email, tokenRow);
                }
                catch (Exception ex)
                {
                    rememberError ??= $"本机 Token 保存失败：{ex.Message}";
                }
            }
        }

        _gptOut.Lines = _gptRows.Where(r => r.AccessToken.Length > 0).Select(r => r.AccessToken).ToArray();
        var status = ok == lines.Count
            ? $"{ok} 个 refresh_token 续期成功"
            : $"{ok}/{lines.Count} 续期成功，失败原因见表格";
        if (rememberError is not null)
            status += $"；{rememberError}";
        SetStatus(status);
    }

    private void AddGptRow(GptRow row)
    {
        _gptRows.Add(row);
        var index = _gptGrid.Rows.Add(row.Email, row.Plan, row.Expiry, row.AccessToken.Length > 0 ? Preview(row.AccessToken) : "—");
        var cell = _gptGrid.Rows[index];
        cell.DefaultCellStyle.ForeColor = row.AccessToken.Length > 0
            ? Color.FromArgb(0x1A, 0x7F, 0x37)
            : Color.Firebrick;
    }

    private sealed record RememberedGptAccount
    {
        public RememberedGptAccount() { }

        public string? Email { get; init; }
        public string? Password { get; init; }
        public string? TotpSecret { get; init; }
        public string? Plan { get; init; }
        public string? Expiry { get; init; }
        public string? AccessToken { get; init; }
        public string? RefreshToken { get; init; }
    }

    private static string RememberedGptCredentialsPath
        => Path.Combine(AppContext.BaseDirectory, "account-data", "credentials.dpapi");

    private void LoadRememberedGptCredentials()
    {
        var path = RememberedGptCredentialsPath;
        if (!File.Exists(path)) return;

        try
        {
            var accounts = ReadRememberedGptAccounts();
            var lines = accounts
                .Where(account => !string.IsNullOrWhiteSpace(account.Email)
                    && account.Email.Contains('@')
                    && !string.IsNullOrEmpty(account.Password))
                .Select(account => string.IsNullOrWhiteSpace(account.TotpSecret)
                    ? $"{account.Email}\t{account.Password}"
                    : $"{account.Email}\t{account.Password}\t{account.TotpSecret}")
                .ToArray();

            var tokenRows = accounts
                .Where(account => !string.IsNullOrWhiteSpace(account.Email)
                    && (!string.IsNullOrWhiteSpace(account.AccessToken)
                        || !string.IsNullOrWhiteSpace(account.RefreshToken)))
                .Select(account => new GptRow(
                    account.Email!,
                    account.Plan ?? "—",
                    account.Expiry ?? "—",
                    account.AccessToken ?? "",
                    account.RefreshToken ?? ""))
                .ToArray();

            if (lines.Length == 0 && tokenRows.Length == 0) return;
            if (lines.Length > 0)
                _gptIn.Lines = lines;
            foreach (var row in tokenRows)
                AddGptRow(row);
            _gptOut.Lines = tokenRows
                .Where(row => row.AccessToken.Length > 0)
                .Select(row => row.AccessToken)
                .ToArray();
            SetStatus($"已载入 {lines.Length} 个账号资料和 {tokenRows.Length} 个 Token 记录");
        }
        catch (Exception ex)
        {
            SetStatus($"本机账号资料读取失败：{ex.Message}");
        }
    }

    private static void SaveRememberedGptCredentials(IEnumerable<string> lines)
    {
        var updates = lines
            .Select(line => CredentialLine.TryParse(line, out var account, out _) ? account : null)
            .Where(account => account is not null)
            .Select(account => new RememberedGptAccount
            {
                Email = account!.Email,
                Password = account.Password,
                TotpSecret = account.TotpSecret,
            })
            .ToArray();

        if (updates.Length == 0) return;

        var accounts = ReadRememberedGptAccounts();
        foreach (var update in updates)
        {
            var index = accounts.FindIndex(account => string.Equals(
                account.Email, update.Email, StringComparison.OrdinalIgnoreCase));
            var previous = index >= 0 ? accounts[index] : null;
            var merged = new RememberedGptAccount
            {
                Email = update.Email,
                Password = update.Password,
                TotpSecret = update.TotpSecret ?? previous?.TotpSecret,
                Plan = previous?.Plan,
                Expiry = previous?.Expiry,
                AccessToken = previous?.AccessToken,
                RefreshToken = previous?.RefreshToken,
            };

            if (index >= 0)
                accounts[index] = merged;
            else
                accounts.Add(merged);
        }

        WriteRememberedGptAccounts(accounts);
    }

    private static void SaveRememberedGptToken(string email, GptRow row)
    {
        if (string.IsNullOrWhiteSpace(email)) return;

        var accounts = ReadRememberedGptAccounts();
        var index = accounts.FindIndex(account => string.Equals(
            account.Email, email, StringComparison.OrdinalIgnoreCase));
        var previous = index >= 0 ? accounts[index] : null;
        var merged = new RememberedGptAccount
        {
            Email = previous?.Email ?? email,
            Password = previous?.Password,
            TotpSecret = previous?.TotpSecret,
            Plan = row.Plan,
            Expiry = row.Expiry,
            AccessToken = row.AccessToken,
            RefreshToken = string.IsNullOrWhiteSpace(row.RefreshToken)
                ? previous?.RefreshToken
                : row.RefreshToken,
        };

        if (index >= 0)
            accounts[index] = merged;
        else
            accounts.Add(merged);

        WriteRememberedGptAccounts(accounts);
    }

    private static List<RememberedGptAccount> ReadRememberedGptAccounts()
    {
        var path = RememberedGptCredentialsPath;
        if (!File.Exists(path)) return [];

        var encrypted = File.ReadAllBytes(path);
        var plain = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<RememberedGptAccount[]>(plain)?.ToList() ?? [];
    }

    private static void WriteRememberedGptAccounts(List<RememberedGptAccount> accounts)
    {
        var path = RememberedGptCredentialsPath;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        var plain = JsonSerializer.SerializeToUtf8Bytes(accounts);
        var encrypted = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, encrypted);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static void DeleteRememberedGptCredentials()
    {
        var path = RememberedGptCredentialsPath;
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// The empty-input guard as the tab runs it, exposed so a self test can prove
    /// that pressing the button with nothing pasted never opens a browser.
    /// </summary>
    private void RunChatGptBlank()
    {
        _gptIn.Clear();
        RunChatGptAsync(useTemporaryBrowser: false, useHttpLogin: false, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Feeds one line through the parse step the tab uses and records the outcome
    /// in the status bar. No browser and no network: this is the part that decides
    /// whether an account was understood at all.
    /// </summary>
    private void RunChatGptParse(string line)
    {
        if (CredentialLine.TryParse(line, out var account, out var error))
            SetStatus($"可以解析：{account.Email}（2FA {(account.TotpSecret is null ? "无" : "有")}）");
        else
            SetStatus("无法解析：" + error);
    }

    private static string Preview(string token)
        => token.Length <= 44 ? token : token[..36] + "…" + token[^6..];

    private void CopySelectedGptToken()
    {
        if (_gptGrid.CurrentRow is not { Index: >= 0 } row || row.Index >= _gptRows.Count)
        {
            SetStatus("先在表格里选一行");
            return;
        }

        var token = _gptRows[row.Index].AccessToken;
        if (token.Length == 0)
        {
            SetStatus("这一行没有 Token");
            return;
        }

        Clipboard.SetText(token);
        SetStatus("已复制完整 Token 到剪贴板");
    }

    /// <summary>
    /// Writes "账号----access_token" lines, which is the format the account shops
    /// hand out, so the file can be pasted straight back in.
    /// </summary>
    private void ExportGptTokens()
    {
        var rows = _gptRows.Where(r => r.AccessToken.Length > 0).ToList();
        if (rows.Count == 0)
        {
            SetStatus("没有可导出的 Token");
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Filter = "文本文件|*.txt|所有文件|*.*",
            FileName = $"chatgpt-tokens-{DateTime.Now:yyyyMMdd-HHmm}.txt",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        File.WriteAllLines(dialog.FileName, rows.Select(r => $"{r.Email}----{r.AccessToken}"));
        SetStatus($"已导出 {rows.Count} 个 Token");
    }
}
