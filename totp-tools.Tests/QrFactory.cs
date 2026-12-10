using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace TotpTools.Tests;

/// <summary>
/// Builds the QR images the decoder tests need, using GDI+ so the test project
/// carries no native dependency either. Using ZXing to encode means a decode
/// failure points at our decoding logic, not at a hand-drawn image.
/// </summary>
internal static class QrFactory
{
    public static byte[] Png(string text, int pixels = 320, int margin = 2)
        => Render(text, pixels, margin, Color.Black, Color.White, rotateDegrees: 0, jpeg: false);

    public static byte[] Jpeg(string text, int pixels = 320)
        => Render(text, pixels, 2, Color.Black, Color.White, rotateDegrees: 0, jpeg: true);

    public static byte[] Rotated(string text, int degrees, int pixels = 400)
        => Render(text, pixels, 2, Color.Black, Color.White, rotateDegrees: degrees, jpeg: false);

    /// <summary>Inverted colours — some scanners ship codes this way.</summary>
    public static byte[] Inverted(string text, int pixels = 320)
        => Render(text, pixels, 2, Color.White, Color.Black, rotateDegrees: 0, jpeg: false);

    /// <summary>A small code on a large canvas, to exercise the crop path.</summary>
    public static byte[] SmallOnLargeCanvas(string text, int canvas = 900, int codePixels = 150)
        => Render(text, codePixels, 2, Color.Black, Color.White, rotateDegrees: 0, jpeg: false, canvasSize: canvas);

    /// <summary>A plain white image with no code in it.</summary>
    public static byte[] Blank(int size = 200)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.White);
        return Encode(bmp, jpeg: false);
    }

    private static byte[] Render(
        string text, int pixels, int margin, Color foreground, Color background,
        int rotateDegrees, bool jpeg, int canvasSize = 0)
    {
        var writer = new QRCodeWriter();
        var matrix = writer.encode(text, BarcodeFormat.QR_CODE, pixels, pixels,
            new Dictionary<EncodeHintType, object>
            {
                [EncodeHintType.MARGIN] = margin,
                [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M,
            });

        using var qr = ToBitmap(matrix, foreground, background);
        Bitmap current = qr;

        if (canvasSize > 0)
        {
            var big = new Bitmap(canvasSize, canvasSize);
            using (var g = Graphics.FromImage(big))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                var offset = (canvasSize - qr.Width) / 2;
                g.DrawImage(qr, offset, offset, qr.Width, qr.Height);
            }
            current = big;
        }

        if (rotateDegrees != 0)
        {
            var diagonal = (int)Math.Ceiling(Math.Sqrt(current.Width * current.Width + current.Height * current.Height));
            var rotated = new Bitmap(diagonal, diagonal);
            using (var g = Graphics.FromImage(rotated))
            {
                g.Clear(Color.White);
                g.TranslateTransform(diagonal / 2f, diagonal / 2f);
                g.RotateTransform(rotateDegrees);
                g.TranslateTransform(-current.Width / 2f, -current.Height / 2f);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.DrawImage(current, 0, 0, current.Width, current.Height);
            }
            if (!ReferenceEquals(current, qr)) current.Dispose();
            current = rotated;
        }

        try
        {
            return Encode(current, jpeg);
        }
        finally
        {
            if (!ReferenceEquals(current, qr)) current.Dispose();
        }
    }

    private static Bitmap ToBitmap(BitMatrix matrix, Color fg, Color bg)
    {
        var bmp = new Bitmap(matrix.Width, matrix.Height);
        for (var y = 0; y < matrix.Height; y++)
            for (var x = 0; x < matrix.Width; x++)
                bmp.SetPixel(x, y, matrix[x, y] ? fg : bg);
        return bmp;
    }

    private static byte[] Encode(Bitmap bitmap, bool jpeg)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, jpeg ? ImageFormat.Jpeg : ImageFormat.Png);
        return ms.ToArray();
    }
}
