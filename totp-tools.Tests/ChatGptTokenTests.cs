using System.Text;
using TotpTools.OpenAi;
using Xunit;

namespace TotpTools.Tests;

/// <summary>
/// The account lines buyers paste are 账号-密码{{PASSWORD_flek1dkr}}: three fields joined by one
/// hyphen. Real lists also arrive with four hyphens, a tab, a colon, or a missing
/// 2FA secret, and every one of those has to parse — a parser that only handles
/// the tidy case silently drops accounts, which is worse than refusing them.
/// </summary>
public class CredentialLineTests
{
    private const string Base32Secret = "JBSWY3DPEHPK3PXP";

    [Fact]
    public void Parses_the_three_field_hyphen_format()
    {
        Assert.True(CredentialLine.TryParse($"a@b.com-pass1-{Base32Secret}", out var a, out _));
        Assert.Equal("a@b.com", a.Email);
        Assert.Equal("pass1", a.Password);
        Assert.Equal(Base32Secret, a.TotpSecret);
    }

    [Fact]
    public void Parses_the_four_hyphen_format()
    {
        Assert.True(CredentialLine.TryParse($"a@b.com----pass1----{Base32Secret}", out var a, out _));
        Assert.Equal("a@b.com", a.Email);
        Assert.Equal("pass1", a.Password);
        Assert.Equal(Base32Secret, a.TotpSecret);
    }

    [Fact]
    public void Parses_a_tab_and_a_colon_separator()
    {
        Assert.True(CredentialLine.TryParse($"a@b.com\tpass1\t{Base32Secret}", out var t, out _));
        Assert.Equal("pass1", t.Password);
        Assert.Equal(Base32Secret, t.TotpSecret);

        Assert.True(CredentialLine.TryParse($"a@b.com:pass1:{Base32Secret}", out var c, out _));
        Assert.Equal("pass1", c.Password);
        Assert.Equal(Base32Secret, c.TotpSecret);
    }

    [Fact]
    public void Parses_a_remembered_tab_separated_password_with_hyphens()
    {
        var password = "sample-pass-" + new string(new[] { 'A', 'B', 'C', 'D', '2', '3', '4', '5' });
        Assert.True(CredentialLine.TryParse($"a@b.com\t{password}", out var account, out _));
        Assert.Equal(password, account.Password);
        Assert.Null(account.TotpSecret);
    }

    [Fact]
    public void Accepts_an_account_with_no_2fa_secret()
    {
        Assert.True(CredentialLine.TryParse("a@b.com-pass1", out var a, out _));
        Assert.Equal("a@b.com", a.Email);
        Assert.Equal("pass1", a.Password);
        Assert.Null(a.TotpSecret);
    }

    [Fact]
    public void A_trailing_separator_is_not_a_secret()
    {
        Assert.True(CredentialLine.TryParse("a@b.com-pass1-", out var a, out _));
        Assert.Equal("pass1", a.Password);
        Assert.Null(a.TotpSecret);
    }

    [Fact]
    public void A_password_may_contain_hyphens()
    {
        // Only a Base32-looking tail is taken as the secret, so the rest of the
        // hyphenated password survives intact.
        Assert.True(CredentialLine.TryParse($"a@b.com-pa-ss-1-{Base32Secret}", out var a, out _));
        Assert.Equal("pa-ss-1", a.Password);
        Assert.Equal(Base32Secret, a.TotpSecret);

        Assert.True(CredentialLine.TryParse("a@b.com-pa-ss-1", out var b, out _));
        Assert.Equal("pa-ss-1", b.Password);
        Assert.Null(b.TotpSecret);
    }

    [Fact]
    public void Full_width_dashes_are_normalised()
    {
        Assert.True(CredentialLine.TryParse($"a@b.com－pass1－{Base32Secret}", out var a, out _));
        Assert.Equal("pass1", a.Password);
        Assert.Equal(Base32Secret, a.TotpSecret);
    }

    [Fact]
    public void Rejects_missing_fields()
    {
        Assert.False(CredentialLine.TryParse("", out _, out _));
        Assert.False(CredentialLine.TryParse("   ", out _, out _));
        Assert.False(CredentialLine.TryParse("onlyanemail", out _, out _));
        Assert.False(CredentialLine.TryParse("notanemail-password1", out _, out var err));
        Assert.Contains("邮箱", err);
        Assert.False(CredentialLine.TryParse("a@b.com-", out _, out err));
        Assert.Contains("密码", err);
    }

    [Fact]
    public void Keeps_the_original_line_for_export()
    {
        const string line = "a@b.com-pass1-JBSWY3DPEHPK3PXP";
        Assert.True(CredentialLine.TryParse(line, out var a, out _));
        Assert.Equal(line, a.Raw);
    }
}

/// <summary>
/// The token is a JWT; only its payload is read, and only to show which account a
/// token belongs to. Nothing here checks a signature, and the tests say so by
/// using an unsigned token.
/// </summary>
public class JwtPayloadTests
{
    private static string MakeJwt(string payloadJson)
    {
        static string B64(byte[] bytes) => Convert.ToBase64String(bytes)
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var header = B64(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var payload = B64(Encoding.UTF8.GetBytes(payloadJson));
        return $"{header}.{payload}.signature-not-checked";
    }

    [Fact]
    public void Reads_email_plan_and_expiry()
    {
        var jwt = MakeJwt("""
            {
              "email": "u@example.com",
              "exp": 1800000000,
              "https://api.openai.com/auth": { "chatgpt_plan_type": "plus" }
            }
            """);

        var (email, plan, exp) = JwtPayload.Read(jwt);
        Assert.Equal("u@example.com", email);
        Assert.Equal("plus", plan);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000000), exp);
    }

    [Fact]
    public void Falls_back_to_the_profile_claim()
    {
        var jwt = MakeJwt("""
            { "https://api.openai.com/profile": { "email": "p@example.com" } }
            """);
        var (email, _, _) = JwtPayload.Read(jwt);
        Assert.Equal("p@example.com", email);
    }

    [Fact]
    public void Nonsense_returns_nothing_rather_than_throwing()
    {
        foreach (var junk in new[] { null, "", "x", "a.b", "a.b.c", "a.!!!.c" })
        {
            var (email, plan, exp) = JwtPayload.Read(junk);
            Assert.Null(email);
            Assert.Null(plan);
            Assert.Null(exp);
        }
    }

    [Fact]
    public void TokenDetails_marks_an_expired_token()
    {
        var past = TokenDetails.FromJwt(MakeJwt("{\"exp\":1000}"), "fallback@example.com");
        Assert.True(past.IsExpired);
        Assert.Equal("fallback@example.com", past.Email);

        var future = TokenDetails.FromJwt(MakeJwt("{\"exp\":4102444800}"));
        Assert.False(future.IsExpired);
    }

    [Fact]
    public void Preview_keeps_a_long_token_short()
    {
        var longToken = new TokenDetails(new string('a', 200), null, null, null);
        Assert.True(longToken.Preview.Length < 60);
        Assert.EndsWith(longToken.AccessToken[^6..], longToken.Preview);

        var shortToken = new TokenDetails("abc", null, null, null);
        Assert.Equal("abc", shortToken.Preview);
    }
}

/// <summary>
/// The refresh call is the only part that needs no browser, so its failure shapes
/// matter: a revoked token has to be reported as revoked, not as "network error".
/// These use a stub HttpClient; no request leaves the machine.
/// </summary>
public class TokenRefresherTests
{
    private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond());
    }

    private static HttpClient Client(int status, string body) => new(new Stub(() => new HttpResponseMessage((System.Net.HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    }));

    [Fact]
    public async Task Empty_refresh_token_never_calls_the_network()
    {
        var r = await TokenRefresher.RefreshAsync("");
        Assert.False(r.Ok);
        Assert.Contains("为空", r.Error);
    }

    [Fact]
    public async Task Reads_access_token_from_a_successful_response()
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = B64(Encoding.UTF8.GetBytes("{\"email\":\"u@example.com\",\"exp\":1800000000}"));
        var jwt = $"{B64(Encoding.UTF8.GetBytes("{\"alg\":\"none\"}"))}.{payload}.sig";

        using var http = Client(200, $$"""{"access_token":{{System.Text.Json.JsonSerializer.Serialize(jwt)}},"refresh_token":"rt_new"}""");
        var r = await TokenRefresher.RefreshAsync("rt_old", http);

        Assert.True(r.Ok);
        Assert.Equal(jwt, r.Token!.AccessToken);
        Assert.Equal("u@example.com", r.Token!.Email);
    }

    [Fact]
    public async Task Reports_a_revoked_token_as_revoked()
    {
        using var http = Client(401, """{"error":"invalid_grant"}""");
        var r = await TokenRefresher.RefreshAsync("rt_old", http);
        Assert.False(r.Ok);
        Assert.Contains("撤销", r.Error);
    }

    [Fact]
    public async Task Reports_an_expired_token_as_expired()
    {
        using var http = Client(400, """{"error_description":"unknown or invalid refresh token"}""");
        var r = await TokenRefresher.RefreshAsync("rt_old", http);
        Assert.False(r.Ok);
        Assert.Contains("无效", r.Error);
    }

    [Fact]
    public async Task A_response_without_a_token_is_a_failure()
    {
        using var http = Client(200, """{"ok":true}""");
        var r = await TokenRefresher.RefreshAsync("rt_old", http);
        Assert.False(r.Ok);
        Assert.Contains("access_token", r.Error);
    }
}
