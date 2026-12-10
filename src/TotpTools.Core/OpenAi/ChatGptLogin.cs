using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TotpTools.Totp;

namespace TotpTools.OpenAi;

/// <summary>
/// Signs in to ChatGPT in a real browser and returns the access token.
///
/// Why a browser instead of HTTP calls: the login page is a JavaScript app with
/// bot checks and a challenge that only a browser can satisfy, and OpenAI decides
/// per account whether to ask for a mailed code or a TOTP code. Rather than
/// pretending that can be scripted blindly, this drives a visible Edge window:
/// it fills what it can, and when OpenAI asks for a code the window is left in
/// front of the user to finish. The token is read from the app's own session
/// endpoint once sign-in actually completed.
///
/// Uses the installed Edge or Chrome. The browser profile can be reused or
/// created in the system temporary directory for each sign-in.
/// </summary>
public sealed class ChatGptLogin
{
    private readonly int _port;
    private readonly string _profileDir;
    private readonly Action<string> _log;
    private readonly bool _useTemporaryProfile;

    public ChatGptLogin(string profileDir, Action<string>? log = null, int port = 9333,
        bool useTemporaryProfile = false)
    {
        _profileDir = profileDir;
        _log = log ?? (_ => { });
        _port = port;
        _useTemporaryProfile = useTemporaryProfile;
    }

    public sealed record LoginResult(bool Ok, TokenDetails? Token, string Error)
    {
        public string? UnremovedProfileDirectory { get; init; }
        // Completes after a browser left open on timeout exits, returning any uncleared profile.
        public Task<string?>? RetainedBrowserExit { get; init; }
    }

    /// <summary>Where Edge and Chrome normally live; first one that exists wins.</summary>
    private static string? FindBrowser()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Google\Chrome\Application\chrome.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Runs the whole sign-in. <paramref name="deadline"/> bounds how long the user
    /// has to type a code; the browser stays open until sign-in finishes so the
    /// code can be entered by hand.
    /// </summary>
    public async Task<LoginResult> SignInAsync(
        CredentialLine account,
        TimeSpan deadline,
        CancellationToken ct = default)
    {
        var browser = FindBrowser();
        if (browser is null) return new LoginResult(false, null, "找不到 Edge 或 Chrome");

        string? temporaryProfile = null;
        string? unremovedProfile = null;
        Process? process = null;
        Task<string?>? retainedBrowserExit = null;
        var timedOut = false;
        LoginResult result;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!_useTemporaryProfile && IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners().Any(endpoint => endpoint.Port == _port))
            {
                return new LoginResult(false, null, "浏览器端口已被占用，请关闭上一次登录的浏览器后重试");
            }

            if (_useTemporaryProfile)
                temporaryProfile = Directory.CreateTempSubdirectory("TotpTools-ChatGpt-").FullName;

            var profileDir = temporaryProfile ?? Directory.CreateDirectory(_profileDir).FullName;
            _log("启动浏览器…");
            process = StartBrowser(browser, profileDir, temporaryProfile is null ? _port : 0);

            var port = temporaryProfile is null
                ? _port
                : await WaitForBrowserPortAsync(process, temporaryProfile, ct).ConfigureAwait(false);

            using var client = new CdpClient();
            await client.ConnectAsync(port, ct).ConfigureAwait(false);
            _log("浏览器已连接");
            result = await SignInInBrowserAsync(client, account, deadline, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException
            || (ex is OperationCanceledException { InnerException: TimeoutException } && !ct.IsCancellationRequested))
        {
            timedOut = true;
            var reason = ex is TimeoutException ? ex.Message : "连接浏览器超时";
            result = new LoginResult(false, null, "等待超时：" + reason);
        }
        catch (OperationCanceledException)
        {
            result = new LoginResult(false, null, "已取消");
        }
        catch (Exception ex)
        {
            result = new LoginResult(false, null, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (timedOut && process is not null)
            {
                retainedBrowserExit = CleanUpAfterBrowserExitAsync(process, temporaryProfile);
            }
            else
            {
                using (process)
                {
                    if (process is not null)
                    {
                        try
                        {
                            if (!process.HasExited) process.Kill(entireProcessTree: true);
                            if (temporaryProfile is not null)
                            {
                                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                                await process.WaitForExitAsync(shutdown.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception
                            or OperationCanceledException or AggregateException)
                        {
                            // The browser may already have closed. Try removing its profile either way.
                        }
                    }
                }

                if (temporaryProfile is not null
                    && !await TryRemoveTemporaryProfileAsync(temporaryProfile).ConfigureAwait(false))
                {
                    unremovedProfile = temporaryProfile;
                }
            }
        }

        return result with
        {
            UnremovedProfileDirectory = unremovedProfile,
            RetainedBrowserExit = retainedBrowserExit,
        };
    }

    private static async Task<string?> CleanUpAfterBrowserExitAsync(Process process, string? temporaryProfile)
    {
        using (process)
        {
            try
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return temporaryProfile;
            }
        }

        if (temporaryProfile is not null
            && !await TryRemoveTemporaryProfileAsync(temporaryProfile).ConfigureAwait(false))
        {
            return temporaryProfile;
        }

        return null;
    }

    private async Task<LoginResult> SignInInBrowserAsync(
        CdpClient client, CredentialLine account, TimeSpan deadline, CancellationToken ct)
    {
        // Open the sign-in page and wait for the form the app renders.
        await client.NavigateAsync("https://chatgpt.com/auth/login", ct).ConfigureAwait(false);
        if (!await client.WaitForAsync("input[name=username]", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false))
            throw new TimeoutException("登录页没有出现邮箱输入框");

        _log("填写邮箱…");
        await client.TypeAsync("input[name=username]", account.Email, ct).ConfigureAwait(false);
        await client.ClickAsync("button[type=submit]", ct).ConfigureAwait(false);

        // OpenAI may go straight to a password field or offer it behind a link.
        var next = await client.WaitForAsync(
            "input[type=\"password\"], input[name=\"code\"]",
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (!next) throw new TimeoutException("邮箱提交后没有进入下一步");

        if (!await client.ExistsAsync("input[type=\"password\"]", ct).ConfigureAwait(false))
        {
            _log("切换到密码登录…");
            await client.ClickTextAsync("使用密码", ct).ConfigureAwait(false);
            await client.WaitForAsync("input[type=\"password\"]", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }

        if (await client.ExistsAsync("input[type=\"password\"]", ct).ConfigureAwait(false))
        {
            _log("填写密码…");
            await client.TypeAsync("input[name=\"current-password\"], input[type=\"password\"]",
                account.Password, ct).ConfigureAwait(false);
            await client.ClickAsync("button[type=submit]", ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        }

        // TOTP is filled automatically when the page asks for an authenticator
        // code; a mailed code cannot be automated and is left to the user.
        if (account.TotpSecret is { Length: > 0 } secret
            && await client.PageMentionsAsync("验证器|authenticator|双重验证|two-factor", ct).ConfigureAwait(false)
            && Base32.TryDecode(secret, out var key))
        {
            var code = TotpGenerator.Generate(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            _log($"填写 2FA 验证码 {code}…");
            await client.TypeAsync("input[autocomplete=\"one-time-code\"], input[name=\"code\"]", code, ct)
                        .ConfigureAwait(false);
            await client.ClickAsync("button[type=submit]", ct).ConfigureAwait(false);
        }

        _log("等待登录完成（如需验证码，请在浏览器里输入）…");
        return await WaitForSessionAsync(client, account, deadline, ct).ConfigureAwait(false);
    }

    private static async Task<int> WaitForBrowserPortAsync(Process process, string profileDir, CancellationToken ct)
    {
        // With port 0, Chromium writes the assigned port to its own profile.
        var portFile = Path.Combine(profileDir, "DevToolsActivePort");
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited) throw new InvalidOperationException("浏览器在连接前已关闭");

            try
            {
                var lines = await File.ReadAllLinesAsync(portFile, ct).ConfigureAwait(false);
                if (lines.Length > 0 && int.TryParse(lines[0], out var port) && port is > 0 and <= 65535)
                    return port;
            }
            catch (IOException)
            {
                // Chromium has not finished writing the port file yet.
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("临时浏览器调试端口没有响应");
    }

    private static async Task<bool> TryRemoveTemporaryProfileAsync(string profileDir)
    {
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Delete(profileDir, recursive: true);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A Chromium child process can still be releasing file handles.
                if (timeout.Elapsed >= TimeSpan.FromSeconds(3)) return false;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private static Process StartBrowser(string browser, string profileDir, int port)
    {
        var args = new List<string>
        {
            $"--remote-debugging-port={port}",
            $"--user-data-dir={profileDir}",
            "--no-first-run",
            "--no-default-browser-check",
            "--window-size=1180,860",
            "about:blank",
        };

        var info = new ProcessStartInfo(browser)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);

        var process = Process.Start(info) ?? throw new InvalidOperationException("浏览器启动失败");
        // The redirected pipes are never read; dropping them would block the child
        // once a buffer fills, so keep them drained.
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    /// <summary>
    /// Polls the app's session endpoint until it returns a real access token, the
    /// way a person watching the window would: as soon as sign-in completes, the
    /// endpoint stops returning HTML and starts returning JSON.
    /// </summary>
    private async Task<LoginResult> WaitForSessionAsync(
        CdpClient client, CredentialLine account, TimeSpan deadline, CancellationToken ct)
    {
        var end = DateTime.UtcNow + deadline;
        while (DateTime.UtcNow < end)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

            var raw = await client.EvaluateAsync(
                "fetch('/api/auth/session',{credentials:'include'}).then(r=>r.text())", ct).ConfigureAwait(false);

            if (raw is null || !raw.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("accessToken", out var at)
                    || at.ValueKind != JsonValueKind.String
                    || at.GetString() is not { Length: > 0 } token)
                {
                    continue;
                }

                _log("登录成功，已取得 access token");
                return new LoginResult(true, TokenDetails.FromJwt(token, account.Email), "");
            }
            catch (JsonException)
            {
                // Still the HTML of a login page; keep waiting.
            }
        }

        throw new TimeoutException("浏览器里的登录没有完成");
    }
}

/// <summary>
/// A very small Chrome DevTools Protocol client: just enough to navigate, evaluate
/// expressions and click. Talking to Edge this way needs no extra dependency and
/// no driver download.
/// </summary>
internal sealed class CdpClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private ClientWebSocket? _ws;
    private int _id;
    private int _port;

    public async Task ConnectAsync(int port, CancellationToken ct)
    {
        _port = port;
        var page = await WaitForPageAsync(port, ct).ConfigureAwait(false);

        _ws = new ClientWebSocket();
        _ws.Options.Proxy = null; // loopback only
        await _ws.ConnectAsync(new Uri(page), ct).ConfigureAwait(false);
        await SendAsync("Page.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Runtime.enable", null, ct).ConfigureAwait(false);
    }

    private async Task<string> WaitForPageAsync(int port, CancellationToken ct)
    {
        Exception? last = null;
        for (var i = 0; i < 120; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var json = await _http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                foreach (var target in doc.RootElement.EnumerateArray())
                {
                    if (target.TryGetProperty("type", out var t) && t.GetString() == "page"
                        && target.TryGetProperty("webSocketDebuggerUrl", out var ws)
                        && ws.GetString() is { Length: > 0 } url)
                    {
                        return url;
                    }
                }
                last = new InvalidOperationException("没有可用的页面");
            }
            catch (HttpRequestException ex) { last = ex; }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("浏览器调试端口没有响应", last);
    }

    private async Task<JsonElement?> SendAsync(string method, object? parameters, CancellationToken ct)
    {
        if (_ws is null) throw new InvalidOperationException("尚未连接");

        var id = ++_id;
        // Built by hand rather than with an anonymous object: "params" is a
        // keyword-adjacent name that cannot be spelled as an object property
        // initializer, and the protocol requires that exact key.
        var payload = parameters is null
            ? $$"""{"id":{{id}},"method":{{JsonSerializer.Serialize(method)}}}"""
            : $$"""{"id":{{id}},"method":{{JsonSerializer.Serialize(method)}},"params":{{JsonSerializer.Serialize(parameters)}}}""";
        await _ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, ct)
                 .ConfigureAwait(false);

        // Responses can interleave with events, so read until the matching id.
        var buffer = new byte[1 << 20];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            using var doc = JsonDocument.Parse(message.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var rid) || rid.GetInt32() != id) continue;

            if (root.TryGetProperty("error", out var err)) throw new InvalidOperationException(err.GetRawText());
            return root.TryGetProperty("result", out var res) ? res.Clone() : null;
        }
    }

    public async Task<string?> EvaluateAsync(string expression, CancellationToken ct)
        => await EvalAsync(expression, ct).ConfigureAwait(false);

    private async Task<string?> EvalAsync(string expression, CancellationToken ct)
    {
        var res = await SendAsync("Runtime.evaluate", new
        {
            expression,
            awaitPromise = true,
            returnByValue = true,
        }, ct).ConfigureAwait(false);

        if (res is null) return null;
        if (!res.Value.TryGetProperty("result", out var r)) return null;
        if (!r.TryGetProperty("value", out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null => null,
            JsonValueKind.Undefined => null,
            _ => v.GetRawText(),
        };
    }

    public Task NavigateAsync(string url, CancellationToken ct)
        => SendAsync("Page.navigate", new { url }, ct);

    public async Task<bool> ExistsAsync(string selector, CancellationToken ct)
        => await EvalAsync($"!!document.querySelector({JsonSerializer.Serialize(selector)})", ct) == "true";

    public async Task<bool> WaitForAsync(string selector, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            ct.ThrowIfCancellationRequested();
            if (await ExistsAsync(selector, ct).ConfigureAwait(false)) return true;
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        return false;
    }

    public async Task<bool> PageMentionsAsync(string pattern, CancellationToken ct)
    {
        var text = await EvalAsync(
            "document.body?document.body.textContent.slice(0,4000):''", ct).ConfigureAwait(false);
        return text is not null && System.Text.RegularExpressions.Regex.IsMatch(text, pattern);
    }

    /// <summary>Moves the real pointer onto the element, which is what React listens to.</summary>
    public async Task ClickAsync(string selector, CancellationToken ct)
    {
        var code = $$"""
            (() => {
              const el = document.querySelector({{JsonSerializer.Serialize(selector)}});
              if (!el) return 'missing';
              el.scrollIntoView({ block: 'center' });
              el.click();
              return 'ok';
            })()
            """;
        var r = await EvalAsync(code, ct).ConfigureAwait(false);
        if (r != "ok") throw new InvalidOperationException($"找不到可点击的控件：{selector}");
    }

    public async Task ClickTextAsync(string text, CancellationToken ct)
    {
        var code = $$"""
            (() => {
              const hit = [...document.querySelectorAll('a,button,[role=button]')]
                .find(e => (e.textContent || '').includes({{JsonSerializer.Serialize(text)}}));
              if (!hit) return 'missing';
              hit.click();
              return 'ok';
            })()
            """;
        await EvalAsync(code, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Types by setting the value through the native setter and firing the events
    /// React listens to. Key-by-key typing through CDP is slow and drops
    /// characters on some builds; this cannot.
    /// </summary>
    public async Task TypeAsync(string selector, string value, CancellationToken ct)
    {
        var code = $$"""
            (() => {
              const el = document.querySelector({{JsonSerializer.Serialize(selector)}});
              if (!el) return 'missing';
              el.focus();
              const proto = el instanceof HTMLTextAreaElement
                ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
              Object.getOwnPropertyDescriptor(proto, 'value').set.call(el, {{JsonSerializer.Serialize(value)}});
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return el.value === {{JsonSerializer.Serialize(value)}} ? 'ok' : 'mismatch';
            })()
            """;
        var r = await EvalAsync(code, ct).ConfigureAwait(false);
        if (r == "missing") throw new InvalidOperationException($"找不到输入框：{selector}");
        if (r == "mismatch") throw new InvalidOperationException($"输入没有被接受：{selector}");
    }

    public void Dispose()
    {
        try { _ws?.Dispose(); } catch { }
        _http.Dispose();
    }
}
