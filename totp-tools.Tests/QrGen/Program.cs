// Writes real QR images to disk so the HTTP endpoint can be exercised with
// an actual multipart upload, the same way the browser will send one.
using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

var outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);

var cases = new (string Name, string Text, int Rotate, bool Invert, int Canvas, int Pixels)[]
{
    ("plain.png",  "otpauth://totp/Example:me@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", 0, false, 0, 320),
    ("rot90.png",  "otpauth://totp/GitHub:dev@example.com?secret=JBSWY3DPEHPK3PXP", 90, false, 0, 400),
    ("inv.png",    "otpauth://totp/Example:me@example.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", 0, true, 0, 320),
    ("small.png",  "otpauth://totp/Small:tiny@example.com?secret=JBSWY3DPEHPK3PXP", 0, false, 900, 160),
    ("nototp.png", "https://example.com/not-a-2fa-code", 0, false, 0, 320),
};

foreach (var c in cases)
{
    var writer = new QRCodeWriter();
    var matrix = writer.encode(c.Text, BarcodeFormat.QR_CODE, c.Pixels, c.Pixels,
        new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.MARGIN] = 2,
            [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M,
        });

    var fg = c.Invert ? SKColors.White : SKColors.Black;
    var bg = c.Invert ? SKColors.Black : SKColors.White;

    var bmp = new SKBitmap(matrix.Width, matrix.Height);
    for (var y = 0; y < matrix.Height; y++)
        for (var x = 0; x < matrix.Width; x++)
            bmp.SetPixel(x, y, matrix[x, y] ? fg : bg);

    SKBitmap final = bmp;
    if (c.Canvas > 0)
    {
        var big = new SKBitmap(c.Canvas, c.Canvas);
        using (var canvas = new SKCanvas(big))
        {
            canvas.Clear(SKColors.White);
            var off = (c.Canvas - bmp.Width) / 2;
            canvas.DrawBitmap(bmp, off, off, new SKSamplingOptions(SKFilterMode.Nearest));
        }
        bmp.Dispose();
        final = big;
    }

    if (c.Rotate != 0)
    {
        var diag = (int)Math.Ceiling(Math.Sqrt(final.Width * final.Width + final.Height * final.Height));
        var rotated = new SKBitmap(diag, diag);
        using (var canvas = new SKCanvas(rotated))
        {
            canvas.Clear(SKColors.White);
            canvas.Translate(diag / 2f, diag / 2f);
            canvas.RotateDegrees(c.Rotate);
            canvas.Translate(-final.Width / 2f, -final.Height / 2f);
            canvas.DrawBitmap(final, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        }
        final.Dispose();
        final = rotated;
    }

    using (final)
    using (var image = SKImage.FromBitmap(final))
    using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
    using (var fs = File.Create(Path.Combine(outDir, c.Name)))
    {
        data.SaveTo(fs);
    }
    Console.WriteLine($"wrote {c.Name}");
}
