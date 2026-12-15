using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TotpTools.Totp;

namespace TotpTools.OpenAi;

/// <summary>
/// Direct password/TOTP OAuth login based on the HTTP flow used by
/// magpie-gptfree. It keeps browser automation as a separate option because
/// some accounts require an email challenge that this flow cannot answer.
/// </summary>
public sealed class ChatGptHttpLogin
{
    private const string AuthBase = "https://auth.openai.com";
    private const string PlatformClientId = "app_2SKx67EdpoN0G6j64rFvigXD";
    private const string PlatformAudience = "https://api.openai.com/v1";
    private const string PlatformRedirectUri = "https://platform.openai.com/auth/callback";
    private const string Auth0Client = "eyJuYW1lIjoiYXV0aDAtc3BhLWpzIiwidmVyc2lvbiI6IjEuMjEuMCJ9";
    private const string CodexModelsUrl = "https://chatgpt.com/backend-api/codex/models?client_version=0.164.0";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36";
    private const string SecChUa = "\"Chromium\";v=\"145\", \"Google Chrome\";v=\"145\", \"Not/A)Brand\";v=\"99\"";

    private readonly Action<string> _log;

    public ChatGptHttpLogin(Action<string>? log = null)
    {
        _log = log ?? (_ => { });
    }

    public sealed record LoginResult(bool Ok, TokenDetails? Token, string Error);

    public async Task<LoginResult> SignInAsync(CredentialLine account, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account.Email) || string.IsNullOrWhiteSpace(account.Password))
            return new LoginResult(false, null, "HTTP 登录需要邮箱和密码");

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true,
            CookieContainer = cookies,
        };
        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(45),
        };

        try
        {
            var deviceId = Guid.NewGuid().ToString();
            var verifier = CreateVerifier();
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            cookies.SetCookies(new Uri(AuthBase), $"oai-did={deviceId}");

            var authorizeUrl = BuildAuthorizeUrl(account.Email, deviceId, challenge);
            _log("正在初始化 HTTP 登录…");
            using (var authorize = await http.GetAsync(authorizeUrl, ct).ConfigureAwait(false))
            {
                if (!authorize.IsSuccessStatusCode)
                    return Failure($"授权初始化失败（HTTP {(int)authorize.StatusCode}）");
            }

            var loginHeaders = await BuildLoginHeadersAsync(http, cookies, deviceId, "password_verify", ct).ConfigureAwait(false);
            _log("提交密码…");
            using var loginResponse = await PostJsonAsync(
                http, $"{AuthBase}/api/accounts/password/verify",
                new { password = account.Password }, loginHeaders, ct).ConfigureAwait(false);
            var loginText = await loginResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!loginResponse.IsSuccessStatusCode)
                return Failure($"密码验证失败（HTTP {(int)loginResponse.StatusCode}）");

            using var loginDoc = JsonDocument.Parse(loginText);
            var authCode = GetCodeFromContinueUrl(loginDoc.RootElement);
            if (authCode.Length == 0 && IsMfaChallenge(loginDoc.RootElement))
            {
                if (string.IsNullOrWhiteSpace(account.TotpSecret))
                    return Failure("账号要求 TOTP 验证，但输入中没有 2FA 密钥");
                if (!Base32.TryDecode(account.TotpSecret, out var key))
                    return Failure("2FA 密钥不是有效的 Base32");

                var factorId = GetFactorId(loginDoc.RootElement);
                if (factorId.Length == 0) return Failure("MFA 响应中没有 factor_id");
                var code = TotpGenerator.Generate(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                var mfaHeaders = await BuildLoginHeadersAsync(http, cookies, deviceId, "verify_mfa", ct).ConfigureAwait(false);
                mfaHeaders["Referer"] = $"{AuthBase}/mfa-challenge/{factorId}";
                _log("提交 TOTP 验证码…");
                using var mfaResponse = await PostJsonAsync(
                    http, $"{AuthBase}/api/accounts/mfa/verify",
                    new { id = factorId, type = "totp", code }, mfaHeaders, ct).ConfigureAwait(false);
                var mfaText = await mfaResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!mfaResponse.IsSuccessStatusCode)
                    return Failure($"TOTP 验证失败（HTTP {(int)mfaResponse.StatusCode}）");
                using var mfaDoc = JsonDocument.Parse(mfaText);
                authCode = GetCodeFromContinueUrl(mfaDoc.RootElement);
            }

            if (authCode.Length == 0) return Failure("登录响应中没有授权 code");

            _log("换取 access token…");
            var tokenHeaders = new Dictionary<string, string>
            {
                ["Accept"] = "application/json",
                ["User-Agent"] = UserAgent,
                ["auth0-client"] = Auth0Client,
                ["Origin"] = "https://platform.openai.com",
                ["Referer"] = "https://platform.openai.com/",
            };
            using var tokenResponse = await PostJsonAsync(
                http, $"{AuthBase}/api/accounts/oauth/token",
                new
                {
                    client_id = PlatformClientId,
                    code_verifier = verifier,
                    grant_type = "authorization_code",
                    code = authCode,
                    redirect_uri = PlatformRedirectUri,
                }, tokenHeaders, ct).ConfigureAwait(false);
            var tokenText = await tokenResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!tokenResponse.IsSuccessStatusCode)
                return Failure($"Token 换取失败（HTTP {(int)tokenResponse.StatusCode}）");

            using var tokenDoc = JsonDocument.Parse(tokenText);
            if (!TryGetString(tokenDoc.RootElement, "access_token", out var accessToken))
                return Failure("Token 响应中没有 access_token");

            _log("验证 access token…");
            var verified = await VerifyAccessTokenAsync(http, accessToken, ct).ConfigureAwait(false);
            if (!verified)
                return Failure("Token 未通过 Codex models 接口验证");

            _log("HTTP 登录成功，已取得 access token");
            return new LoginResult(true, TokenDetails.FromJwt(accessToken, account.Email), "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Failure("已取消");
        }
        catch (HttpRequestException ex)
        {
            return Failure("HTTP 登录网络错误：" + ex.Message);
        }
        catch (JsonException)
        {
            return Failure("HTTP 登录返回了无法解析的数据");
        }
        catch (Exception ex)
        {
            return Failure(ex.GetType().Name + "：" + ex.Message);
        }
    }

    private LoginResult Failure(string error) => new(false, null, error);

    private static string BuildAuthorizeUrl(string email, string deviceId, string challenge)
    {
        var query = new Dictionary<string, string>
        {
            ["issuer"] = AuthBase,
            ["client_id"] = PlatformClientId,
            ["audience"] = PlatformAudience,
            ["redirect_uri"] = PlatformRedirectUri,
            ["device_id"] = deviceId,
            ["screen_hint"] = "login_or_signup",
            ["max_age"] = "0",
            ["login_hint"] = email,
            ["scope"] = "openid profile email offline_access",
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["state"] = RandomToken(32),
            ["nonce"] = RandomToken(32),
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["auth0Client"] = Auth0Client,
        };
        return $"{AuthBase}/api/accounts/authorize?{string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))}";
    }

    private static async Task<Dictionary<string, string>> BuildLoginHeadersAsync(
        HttpClient http, CookieContainer cookies, string deviceId, string flow, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>
        {
            ["Accept"] = "application/json",
            ["Accept-Language"] = "zh-CN,zh;q=0.9",
            ["Origin"] = AuthBase,
            ["User-Agent"] = UserAgent,
            ["sec-ch-ua"] = SecChUa,
            ["sec-ch-ua-mobile"] = "?0",
            ["sec-ch-ua-platform"] = "\"Windows\"",
            ["oai-device-id"] = deviceId,
            ["Referer"] = $"{AuthBase}/email-verification",
        };

        try
        {
            var sentinel = await TryBuildSentinelAsync(http, deviceId, flow, ct).ConfigureAwait(false);
            if (sentinel is not null)
            {
                headers["openai-sentinel-token"] = sentinel.Value.Token;
                if (sentinel.Value.Cookie.Length > 0)
                    cookies.SetCookies(new Uri("https://auth.openai.com"), $"oai-sc={sentinel.Value.Cookie}");
            }
        }
        catch
        {
            // The reference implementation treats sentinel as best effort.
        }

        return headers;
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(
        HttpClient http, string url, object body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        foreach (var pair in headers) request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static async Task<bool> VerifyAccessTokenAsync(HttpClient http, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CodexModelsUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", "TotpTools/1.0");
        request.Headers.TryAddWithoutValidation("originator", "magpie_gptfree");
        request.Headers.TryAddWithoutValidation("version", "0.164.0");
        var claims = ReadJwtClaims(token);
        var accountId = claims.ValueKind == JsonValueKind.Object
            && claims.TryGetProperty("https://api.openai.com/auth", out var auth)
            && auth.ValueKind == JsonValueKind.Object
            && auth.TryGetProperty("chatgpt_account_id", out var id)
            && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
        if (!string.IsNullOrWhiteSpace(accountId))
            request.Headers.TryAddWithoutValidation("chatgpt-account-id", accountId);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return false;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.TryGetProperty("models", out var models)
            && models.ValueKind == JsonValueKind.Array
            && models.GetArrayLength() > 0;
    }

    private static string GetCodeFromContinueUrl(JsonElement root)
    {
        if (!root.TryGetProperty("continue_url", out var value) || value.ValueKind != JsonValueKind.String)
            return "";
        var raw = value.GetString() ?? "";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return "";
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var item in query)
        {
            var parts = item.Split('=', 2);
            if (parts.Length == 2 && parts[0] == "code") return Uri.UnescapeDataString(parts[1].Replace('+', ' '));
        }
        return "";
    }

    private static bool IsMfaChallenge(JsonElement root)
        => root.TryGetProperty("page", out var page)
            && page.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && type.GetString() == "mfa_challenge";

    private static string GetFactorId(JsonElement root)
    {
        if (!root.TryGetProperty("page", out var page)
            || !page.TryGetProperty("payload", out var payload)) return "";
        if (payload.TryGetProperty("factor_id", out var direct) && direct.ValueKind == JsonValueKind.String)
            return direct.GetString() ?? "";
        if (payload.TryGetProperty("factors", out var factors) && factors.ValueKind == JsonValueKind.Array)
        {
            foreach (var factor in factors.EnumerateArray())
                if (factor.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    return id.GetString() ?? "";
        }
        return "";
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = "";
        return root.TryGetProperty(name, out var item)
            && item.ValueKind == JsonValueKind.String
            && (value = item.GetString() ?? "").Length > 0;
    }

    private static string CreateVerifier() => RandomToken(64);

    private static string RandomToken(int bytes)
        => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static async Task<(string Token, string Cookie)?> TryBuildSentinelAsync(
        HttpClient http, string deviceId, string flow, CancellationToken ct)
    {
        var sid = Guid.NewGuid().ToString();
        var config = new object[]
        {
            "1920x1080", DateTime.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss ", System.Globalization.CultureInfo.InvariantCulture) + "GMT+0000 (Coordinated Universal Time)",
            4294705152L, 0.5, UserAgent, "https://sentinel.openai.com/sentinel/20260124ceb/sdk.js",
            null!, null!, "en-US", 10, "plugins-undefined", "location", "Object", 1000, sid, "", 8, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        var requirements = "gAAAAAC" + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://sentinel.openai.com/backend-api/sentinel/req")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { p = requirements, id = deviceId, flow }), Encoding.UTF8, "text/plain"),
        };
        request.Headers.TryAddWithoutValidation("Referer", "https://sentinel.openai.com/backend-api/sentinel/frame.html");
        request.Headers.TryAddWithoutValidation("Origin", "https://sentinel.openai.com");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!TryGetString(doc.RootElement, "token", out var challenge)) return null;
        var pow = doc.RootElement.TryGetProperty("proofofwork", out var powValue) ? powValue : default;
        var payload = requirements;
        if (pow.ValueKind == JsonValueKind.Object
            && pow.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True
            && TryGetString(pow, "seed", out var seed)
            && TryGetString(pow, "difficulty", out var difficulty))
        {
            payload = FindProof(seed, difficulty, config);
        }
        var sentinel = JsonSerializer.Serialize(new { p = payload, t = "", c = challenge, id = deviceId, flow });
        return (sentinel, "0" + challenge);
    }

    private static string FindProof(string seed, string difficulty, object[] config)
    {
        var start = Stopwatch.GetTimestamp();
        for (var attempt = 0; attempt < 500_000; attempt++)
        {
            config[3] = attempt;
            config[9] = Math.Max(1, (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency);
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config)));
            var hash = Fnv1a(seed + payload);
            if (string.CompareOrdinal(hash[..Math.Min(hash.Length, difficulty.Length)], difficulty) <= 0)
                return payload;
        }
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config)));
    }

    private static string Fnv1a(string text)
    {
        uint hash = 2166136261;
        foreach (var c in text)
        {
            hash ^= c;
            hash *= 16777619;
        }
        hash ^= hash >> 16;
        hash *= 2246822507;
        hash ^= hash >> 13;
        hash *= 3266489909;
        hash ^= hash >> 16;
        return hash.ToString("x8");
    }

    private static JsonElement ReadJwtClaims(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return default;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = (payload.Length % 4) switch { 2 => payload + "==", 3 => payload + "=", _ => payload };
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.Clone();
        }
        catch (FormatException) { return default; }
        catch (JsonException) { return default; }
    }
}
