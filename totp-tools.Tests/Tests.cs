using System.Text;
using TotpTools;
using TotpTools.Totp;
using Xunit;

namespace TotpTools.Tests;

/// <summary>
/// RFC 6238 Appendix B publishes test vectors. Note the seed is not the same
/// for each hash: it is the ASCII string "12345678901234567890" repeated and
/// truncated to the hash's block length — 20 bytes for SHA1, 32 for SHA256,
/// 64 for SHA512. Using the SHA1 seed everywhere is a common mistake and
/// produces values that look plausible but match nothing.
/// </summary>
public class TotpGeneratorTests
{
    private static byte[] Seed(int length)
    {
        const string block = "12345678901234567890";
        var sb = new StringBuilder();
        while (sb.Length < length) sb.Append(block);
        return Encoding.ASCII.GetBytes(sb.ToString(0, length));
    }

    private static readonly byte[] Sha1Seed = Seed(20);
    private static readonly byte[] Sha256Seed = Seed(32);
    private static readonly byte[] Sha512Seed = Seed(64);

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void MatchesRfc6238Sha1Vectors(long unixSeconds, string expected)
        => Assert.Equal(expected, TotpGenerator.Generate(Sha1Seed, unixSeconds, digits: 8, algorithm: "SHA1"));

    [Theory]
    [InlineData(59L, "46119246")]
    [InlineData(1111111109L, "68084774")]
    [InlineData(1111111111L, "67062674")]
    [InlineData(1234567890L, "91819424")]
    [InlineData(2000000000L, "90698825")]
    [InlineData(20000000000L, "77737706")]
    public void MatchesRfc6238Sha256Vectors(long unixSeconds, string expected)
        => Assert.Equal(expected, TotpGenerator.Generate(Sha256Seed, unixSeconds, digits: 8, algorithm: "SHA256"));

    [Theory]
    [InlineData(59L, "90693936")]
    [InlineData(1111111109L, "25091201")]
    [InlineData(1111111111L, "99943326")]
    [InlineData(1234567890L, "93441116")]
    [InlineData(2000000000L, "38618901")]
    [InlineData(20000000000L, "47863826")]
    public void MatchesRfc6238Sha512Vectors(long unixSeconds, string expected)
        => Assert.Equal(expected, TotpGenerator.Generate(Sha512Seed, unixSeconds, digits: 8, algorithm: "SHA512"));

    [Fact]
    public void SixDigitCodeIsTheTailOfTheEightDigitCode()
    {
        foreach (var t in new long[] { 59, 1111111109, 1234567890, 2000000000 })
        {
            var eight = TotpGenerator.Generate(Sha1Seed, t, digits: 8);
            var six = TotpGenerator.Generate(Sha1Seed, t, digits: 6);
            Assert.Equal(eight[^6..], six);
        }
    }

    [Fact]
    public void SameWindowGivesSameCodeAndNextWindowDiffers()
    {
        // 1699999980 is a real 30-second boundary; 1700000000 is not.
        const long boundary = 1_699_999_980;
        Assert.Equal(0, boundary % 30);

        var atStart = TotpGenerator.Generate(Sha1Seed, boundary);
        var atEnd = TotpGenerator.Generate(Sha1Seed, boundary + 29);
        var nextWindow = TotpGenerator.Generate(Sha1Seed, boundary + 30);

        Assert.Equal(atStart, atEnd);
        Assert.NotEqual(atStart, nextWindow);
    }

    [Fact]
    public void CountdownReachesZeroAtWindowEdge()
    {
        const long boundary = 1_699_999_980;
        Assert.Equal(30, TotpGenerator.SecondsRemaining(boundary));
        Assert.Equal(1, TotpGenerator.SecondsRemaining(boundary + 29));
        Assert.Equal(30, TotpGenerator.SecondsRemaining(boundary + 30));
    }

    [Fact]
    public void RejectsUnsupportedDigitCountAndAlgorithm()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TotpGenerator.Generate(Sha1Seed, 0, digits: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => TotpGenerator.Generate(Sha1Seed, 0, algorithm: "MD5"));
    }
}

public class Base32Tests
{
    [Fact]
    public void DecodesTheRfcSecret()
    {
        Assert.True(Base32.TryDecode("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", out var bytes));
        Assert.Equal("12345678901234567890", Encoding.ASCII.GetString(bytes));
    }

    [Theory]
    [InlineData("gezdgnbvgy3tqojqgezdgnbvgy3tqojq")]        // lowercase
    [InlineData("GEZD GNBV GY3T QOJQ GEZD GNBV GY3T QOJQ")] // spaces
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ====")]        // padding
    public void ToleratesCommonFormatting(string secret)
    {
        Assert.True(Base32.TryDecode(secret, out var bytes));
        Assert.Equal("12345678901234567890", Encoding.ASCII.GetString(bytes));
    }

    [Theory]
    [InlineData("me@example.com")]   // '@' and '.' are outside the alphabet
    [InlineData("not-a-secret!")]    // '!' is outside the alphabet
    [InlineData("1000000000000001")] // '0' and '1' are outside the alphabet
    [InlineData("")]
    [InlineData(null)]
    public void RejectsThingsThatAreNotSecrets(string? input)
        => Assert.False(Base32.TryDecode(input, out _));

    [Fact]
    public void RoundTripsThroughEncode()
    {
        var original = new byte[] { 0x00, 0x01, 0x02, 0x7F, 0x80, 0xFF, 0x42 };
        var encoded = Base32.Encode(original);
        Assert.True(Base32.TryDecode(encoded, out var back));
        Assert.Equal(original, back);
    }
}

public class OtpAccountParserTests
{
    [Fact]
    public void ParsesOtpauthUriWithIssuerPrefix()
    {
        var account = OtpAccountParser.ParseUri(
            "otpauth://totp/Example:me@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=8&period=60&algorithm=SHA256");

        Assert.NotNull(account);
        Assert.Equal("Example", account.Issuer);
        Assert.Equal("me@example.com", account.Account);
        Assert.Equal(8, account.Digits);
        Assert.Equal(60, account.Period);
        Assert.Equal("SHA256", account.Algorithm);
    }

    [Fact]
    public void ParsesOtpauthUriWithIssuerParameter()
    {
        var account = OtpAccountParser.ParseUri(
            "otpauth://totp/me@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=GitHub");

        Assert.NotNull(account);
        Assert.Equal("GitHub", account.Issuer);
        Assert.Equal("me@example.com", account.Account);
    }

    [Fact]
    public void RejectsOtpauthUriWithoutUsableSecret()
    {
        // '!' is not in the base32 alphabet, so this cannot be a secret.
        Assert.Null(OtpAccountParser.ParseUri("otpauth://totp/Example:me@example.com?secret=not!valid"));
        // hotp is counter-based, not time-based.
        Assert.Null(OtpAccountParser.ParseUri("otpauth://hotp/Example:me@example.com?secret=GEZDGNBVGY3TQOJQ"));
    }

    [Fact]
    public void FindsSecretInPipeLineRegardlessOfColumnOrder()
    {
        const string secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

        var a = OtpAccountParser.ParsePipeLine($"100001234567890|pw123|{secret}|me@example.com|mailpw");
        var b = OtpAccountParser.ParsePipeLine($"me@example.com|mailpw|{secret}|pw123|100001234567890");

        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(secret, a.Secret);
        Assert.Equal(secret, b.Secret);
        Assert.Equal("me@example.com", a.Account);
        Assert.Equal("me@example.com", b.Account);
    }

    [Fact]
    public void UsesLabelledColumnWhenPresent()
    {
        var account = OtpAccountParser.ParsePipeLine("me@example.com|2FA|GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        Assert.NotNull(account);
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", account.Secret);
    }

    [Fact]
    public void SkipsLinesWithNoSecret()
    {
        var accounts = OtpAccountParser.Parse("""
            me@example.com|only-a-password
            otpauth://totp/Example:ok@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ

            """);

        Assert.Single(accounts);
        Assert.Equal("ok@example.com", accounts[0].Account);
    }

    [Fact]
    public void AcceptsBareSecretLine()
    {
        var accounts = OtpAccountParser.Parse("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        Assert.Single(accounts);
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", accounts[0].Secret);
    }
}

public class CookieConverterTests
{
    private const string Netscape = """
        # Netscape HTTP Cookie File
        .example.com	TRUE	/	TRUE	1800000000	sessionid	abc123
        example.com	FALSE	/	FALSE	0	theme	dark
        """;

    [Fact]
    public void NetscapeToJsonKeepsEveryField()
    {
        var json = CookieConverter.Convert(Netscape, "netscape", "json");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var rows = doc.RootElement;

        Assert.Equal(2, rows.GetArrayLength());

        var first = rows[0];
        Assert.Equal(".example.com", first.GetProperty("domain").GetString());
        Assert.Equal("sessionid", first.GetProperty("name").GetString());
        Assert.Equal("abc123", first.GetProperty("value").GetString());
        Assert.True(first.GetProperty("secure").GetBoolean());
        Assert.False(first.GetProperty("hostOnly").GetBoolean());
        Assert.Equal(1800000000, first.GetProperty("expirationDate").GetInt64());

        var second = rows[1];
        Assert.False(second.GetProperty("secure").GetBoolean());
        Assert.True(second.GetProperty("session").GetBoolean());
    }

    [Fact]
    public void RoundTripsJsonBackToNetscape()
    {
        var json = CookieConverter.Convert(Netscape, "netscape", "json");
        var back = CookieConverter.Convert(json, "json", "netscape");

        Assert.Contains(".example.com\tTRUE\t/\tTRUE\t1800000000\tsessionid\tabc123", back);
        Assert.Contains("example.com\tFALSE\t/\tFALSE\t0\ttheme\tdark", back);
    }

    [Fact]
    public void PreservesHttpOnlyThroughCurlPrefix()
    {
        const string input = "#HttpOnly_.example.com\tTRUE\t/\tTRUE\t1800000000\ttoken\txyz";
        var json = CookieConverter.Convert(input, "netscape", "json");
        Assert.Contains("\"httpOnly\": true", json);

        var back = CookieConverter.Convert(json, "json", "netscape");
        Assert.Contains("#HttpOnly_.example.com", back);
    }

    [Fact]
    public void ProducesCookieHeader()
    {
        var header = CookieConverter.Convert(Netscape, "netscape", "header");
        Assert.Equal("Cookie: sessionid=abc123; theme=dark", header);
    }

    [Fact]
    public void AutoDetectsBothDirections()
    {
        var toJson = CookieConverter.Convert(Netscape, "auto", "json");
        Assert.StartsWith("[", toJson.TrimStart());

        var toNetscape = CookieConverter.Convert(toJson, "auto", "netscape");
        Assert.Contains("sessionid", toNetscape);
    }

    [Fact]
    public void RejectsInputWithNothingToConvert()
    {
        Assert.Throws<CookieFormatException>(() => CookieConverter.Convert("   ", "netscape", "json"));
        Assert.Throws<CookieFormatException>(() => CookieConverter.Convert("# only comments", "netscape", "json"));
        Assert.Throws<CookieFormatException>(() => CookieConverter.Convert("not json", "json", "netscape"));
        Assert.Throws<CookieFormatException>(() => CookieConverter.Convert(Netscape, "netscape", "netscape"));
    }
}
