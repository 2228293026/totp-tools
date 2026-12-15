using System.Text;
using System.Text.Json;

namespace TotpTools.OpenAi;

/// <summary>
/// One account from the list: 账-密-2FA. The separator is a hyphen; it turns
/// up as one hyphen, four, or a full-width dash depending on where the list was
/// copied from, and an account may have no 2FA secret at all.
///
/// The fields are taken by position rather than by counting hyphens, so a
/// password that contains a hyphen still works: the email is the first field and
/// the 2FA secret is the last one.
/// </summary>
public sealed class CredentialLine
{
    public required string Email { get; init; }
    public required string Password { get; init; }
    public string? TotpSecret { get; init; }
    public required string Raw { get; init; }

    /// <summary>What is safe to show in a list: the email, never the password.</summary>
    public string Display => Email;

    public static bool TryParse(string line, out CredentialLine account, out string error)
    {
        account = null!;
        error = "";

        var text = (line ?? "").Trim();
        if (text.Length == 0) { error = "空行"; return false; }

        // Full-width and en dashes come from chat apps and spreadsheets.
        text = text.Replace('－', '-').Replace('–', '-').Replace('—', '-');

        string email, password, secret;
        var tab = text.IndexOf('\t');
        if (tab >= 0)
        {
            // A tab explicitly separates email and password. This also lets
            // locally remembered passwords contain any number of hyphens.
            var fields = text.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length < 2) { error = "缺少密码或分隔符，格式应为：账-密-2FA"; return false; }

            email = fields[0];
            if (fields.Length == 2)
            {
                password = fields[1];
                secret = "";
            }
            else
            {
                secret = fields[^1];
                if (!LooksLikeBase32(secret))
                {
                    password = string.Join('-', fields[1..]);
                    secret = "";
                }
                else
                {
                    password = string.Join('-', fields[1..^1]);
                }
            }
        }
        else
        {
            var fields = text.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length < 2)
            {
                // Some exports use a colon instead.
                fields = text.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (fields.Length < 2) { error = "缺少密码或分隔符，格式应为：账-密-2FA"; return false; }
            }

            if (fields.Length == 2)
            {
                // No 2FA secret on this account.
                email = fields[0];
                password = fields[1];
                secret = "";
            }
            else
            {
                email = fields[0];
                secret = fields[^1];

                // A 2FA secret is Base32: A-Z and 2-7, nothing else. When the last
                // field cannot be a secret, the account simply has none and every
                // remaining field belongs to the password.
                if (!LooksLikeBase32(secret))
                {
                    password = string.Join('-', fields[1..]);
                    secret = "";
                }
                else
                {
                    password = string.Join('-', fields[1..^1]);
                }
            }
        }

        if (email.Length == 0 || !email.Contains('@'))
        {
            error = "账号不是邮箱";
            return false;
        }

        if (password.Length == 0)
        {
            error = "缺少密码，格式应为：账-密-2FA";
            return false;
        }

        account = new CredentialLine
        {
            Email = email,
            Password = password,
            TotpSecret = secret.Length == 0 ? null : secret,
            Raw = text,
        };
        return true;
    }

    /// <summary>
    /// True when the text can only be a Base32 secret. Length is part of it: a
    /// four-character tail of a password is not a secret, and treating one as a
    /// secret would silently eat part of the password.
    /// </summary>
    internal static bool LooksLikeBase32(string value)
    {
        if (value.Length < 8 || value.Length > 64) return false;
        foreach (var c in value)
        {
            if (c is >= 'A' and <= 'Z') continue;
            if (c is >= '2' and <= '7') continue;
            if (c is >= 'a' and <= 'z') continue;
            return false;
        }
        return true;
    }
}

/// <summary>
/// What a ChatGPT access token actually is. The token is a JWT signed by OpenAI;
/// its payload carries the account email, plan and expiry. Reading the payload is
/// not verification — only OpenAI can check the signature — but it is enough to
/// show which account a token belongs to and when it dies.
/// </summary>
public sealed record TokenDetails(
    string AccessToken,
    string? Email,
    string? PlanType,
    DateTimeOffset? ExpiresAt)
{
    public string ExpiryText => ExpiresAt is null
        ? "未知"
        : ExpiresAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public bool IsExpired => ExpiresAt is not null && ExpiresAt.Value <= DateTimeOffset.UtcNow;

    /// <summary>Kept short so a grid cell stays readable; the full value is copied on demand.</summary>
    public string Preview => AccessToken.Length <= 48
        ? AccessToken
        : AccessToken[..40] + "…" + AccessToken[^6..];

    public static TokenDetails FromJwt(string accessToken, string? fallbackEmail = null)
    {
        var (email, plan, exp) = JwtPayload.Read(accessToken);
        return new TokenDetails(accessToken, email ?? fallbackEmail, plan, exp);
    }
}

/// <summary>Reads the payload of a JWT without validating it.</summary>
public static class JwtPayload
{
    public static (string? Email, string? Plan, DateTimeOffset? ExpiresAt) Read(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return (null, null, null);

        var parts = jwt.Split('.');
        if (parts.Length != 3) return (null, null, null);

        byte[] bytes;
        try { bytes = Base64UrlDecode(parts[1]); }
        catch { return (null, null, null); }

        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;

            string? email = null;
            if (root.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String)
                email = e.GetString();
            else if (root.TryGetProperty("https://api.openai.com/profile", out var p)
                     && p.TryGetProperty("email", out var pe) && pe.ValueKind == JsonValueKind.String)
                email = pe.GetString();

            string? plan = null;
            if (root.TryGetProperty("https://api.openai.com/auth", out var auth)
                && auth.TryGetProperty("chatgpt_plan_type", out var pl)
                && pl.ValueKind == JsonValueKind.String)
            {
                plan = pl.GetString();
            }

            DateTimeOffset? exp = null;
            if (root.TryGetProperty("exp", out var ex) && ex.TryGetInt64(out var seconds))
                exp = DateTimeOffset.FromUnixTimeSeconds(seconds);

            return (email, plan, exp);
        }
        catch
        {
            return (null, null, null);
        }
    }

    public static byte[] Base64UrlDecode(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = (s.Length % 4) switch { 2 => s + "==", 3 => s + "=", _ => s };
        return Convert.FromBase64String(s);
    }
}

/// <summary>
/// Trades a refresh token for a fresh access token. This part needs no browser:
/// it is a plain documented HTTP call, and it is what keeps a saved account alive
/// without signing in again.
///
/// The endpoint and client id are OpenAI's public first-party values, the same
/// ones the Codex CLI uses.
/// </summary>
public static class TokenRefresher
{
    public const string TokenEndpoint = "https://auth.openai.com/oauth/token";
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    public sealed record RefreshResult(bool Ok, TokenDetails? Token, string Error);

    public static async Task<RefreshResult> RefreshAsync(
        string refreshToken,
        HttpClient? http = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return new RefreshResult(false, null, "refresh_token 为空");

        var own = http is null;
        var client = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                grant_type = "refresh_token",
                client_id = ClientId,
                refresh_token = refreshToken.Trim(),
            });

            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync(TokenEndpoint, content, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return new RefreshResult(false, null, ExplainFailure((int)resp.StatusCode, text));

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("access_token", out var at)
                || at.ValueKind != JsonValueKind.String
                || at.GetString() is not { Length: > 0 } accessToken)
            {
                return new RefreshResult(false, null, "响应里没有 access_token");
            }

            return new RefreshResult(true, TokenDetails.FromJwt(accessToken), "");
        }
        catch (Exception ex)
        {
            return new RefreshResult(false, null, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (own) client.Dispose();
        }
    }

    private static string ExplainFailure(int status, string body)
    {
        string? code = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            foreach (var key in new[] { "error_description", "error" })
            {
                if (!doc.RootElement.TryGetProperty(key, out var v)) continue;
                code = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
                if (!string.IsNullOrWhiteSpace(code)) break;
            }
        }
        catch { /* not JSON */ }

        return status switch
        {
            400 => "refresh_token 无效或已过期" + (code is null ? "" : $"（{code}）"),
            401 => "refresh_token 已被撤销" + (code is null ? "" : $"（{code}）"),
            429 => "请求过于频繁，稍后再试",
            _ => $"HTTP {status}" + (code is null ? "" : $"：{code}"),
        };
    }
}
