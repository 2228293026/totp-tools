using TotpTools;
using TotpTools.Tests;
using TotpTools.Totp;
using Xunit;

namespace TotpTools.Tests;

public class QrDecoderTests
{
    private const string OtpauthUri =
        "otpauth://totp/Example:me@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=Example";

    private static QrResult Decode(byte[] png)
    {
        using var ms = new MemoryStream(png);
        return QrDecoder.Decode(ms);
    }

    [Fact]
    public void DecodesAPlainPng()
    {
        var result = Decode(QrFactory.Png(OtpauthUri));
        Assert.True(result.Ok, result.Error);
        Assert.Equal(OtpauthUri, result.Text);
    }

    [Fact]
    public void DecodesAJpeg()
    {
        var result = Decode(QrFactory.Jpeg(OtpauthUri));
        Assert.True(result.Ok, result.Error);
        Assert.Equal(OtpauthUri, result.Text);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void DecodesARotatedCode(int degrees)
    {
        var result = Decode(QrFactory.Rotated(OtpauthUri, degrees));
        Assert.True(result.Ok, result.Error);
        Assert.Equal(OtpauthUri, result.Text);
    }

    [Fact]
    public void DecodesAnInvertedCode()
    {
        var result = Decode(QrFactory.Inverted(OtpauthUri));
        Assert.True(result.Ok, result.Error);
        Assert.Equal(OtpauthUri, result.Text);
    }

    [Fact]
    public void DecodesASmallCodeOnALargeCanvas()
    {
        // This is the screenshot case: mostly whitespace around a small code.
        var result = Decode(QrFactory.SmallOnLargeCanvas(OtpauthUri, canvas: 900, codePixels: 160));
        Assert.True(result.Ok, result.Error);
        Assert.Equal(OtpauthUri, result.Text);
    }

    [Fact]
    public void ReportsAnImageWithoutACode()
    {
        var result = Decode(QrFactory.Blank());
        Assert.False(result.Ok);
        Assert.Contains("没有找到二维码", result.Error);
    }

    [Fact]
    public void ReportsANonImage()
    {
        var result = Decode("this is not an image"u8.ToArray());
        Assert.False(result.Ok);
        Assert.Contains("无法识别为图片", result.Error);
    }

    [Fact]
    public void ReportsAnEmptyUpload()
    {
        var result = Decode([]);
        Assert.False(result.Ok);
        Assert.Contains("文件为空", result.Error);
    }

    [Fact]
    public void DecodedUriParsesIntoAWORKINGAccount()
    {
        // The whole point of scanning: the URI has to become a usable account.
        var decoded = Decode(QrFactory.Png(OtpauthUri));
        Assert.True(decoded.Ok, decoded.Error);

        var account = OtpAccountParser.ParseUri(decoded.Text!);
        Assert.NotNull(account);
        Assert.Equal("Example", account.Issuer);
        Assert.Equal("me@example.com", account.Account);
        Assert.True(Base32.TryDecode(account.Secret, out var key));

        // The secret is the RFC one, so the code is checkable against the spec.
        Assert.Equal("94287082", TotpGenerator.Generate(key, 59, digits: 8));
    }
}
