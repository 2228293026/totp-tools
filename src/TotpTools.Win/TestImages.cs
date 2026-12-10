using System.Drawing;
using System.Drawing.Imaging;
using ZXing;
using ZXing.QrCode;

namespace TotpTools.Win;

/// <summary>
/// Draws the QR images the self test decodes. GDI+ again, so no image files are
/// checked in and no native dependency is introduced.
/// </summary>
internal static class TestImages
{
    public static byte[] QrPng(string text, int pixels = 320)
    {
        var writer = new QRCodeWriter();
        var matrix = writer.encode(text, BarcodeFormat.QR_CODE, pixels, pixels,
            new Dictionary<EncodeHintType, object>
            {
                [EncodeHintType.MARGIN] = 2,
                [EncodeHintType.ERROR_CORRECTION] = ZXing.QrCode.Internal.ErrorCorrectionLevel.M,
            });

        using var bmp = new Bitmap(matrix.Width, matrix.Height);
        for (var y = 0; y < matrix.Height; y++)
            for (var x = 0; x < matrix.Width; x++)
                bmp.SetPixel(x, y, matrix[x, y] ? Color.Black : Color.White);

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    public static byte[] BlankPng(int size = 200)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.White);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
