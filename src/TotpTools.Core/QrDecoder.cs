using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ZXing;
using ZXing.Common;

namespace TotpTools;

/// <summary>
/// Outcome of a decode attempt. Kept outside the Windows-only class so callers
/// on any platform can hold it without tripping the platform analyzer.
/// </summary>
public sealed record QrResult(bool Ok, string? Text, string? Error, int Width, int Height);

/// <summary>
/// Reads QR codes without any native NuGet dependency.
///
/// ZXing's decoding core is pure managed; the only native piece in the usual
/// setup is SkiaSharp, which exists to turn an image into pixels. On Windows,
/// GDI+ (System.Drawing.Common, backed by the OS's gdiplus.dll) does the same
/// job and ships with Windows, so nothing has to be extracted to %TEMP% and the
/// published exe really is a single file with no side effects.
///
/// The project is published for Windows only, and GDI+ is part of Windows, so
/// this class is marked accordingly; that is what keeps the platform analyzer
/// from flagging each GDI+ call.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class QrDecoder
{
    private const long MaxBytes = 8 * 1024 * 1024;

    public static QrResult Decode(Stream stream)
    {
        // Read synchronously. Calling DecodeAsync(...).GetAwaiter().GetResult()
        // here deadlocks in WinForms: creating any control installs a
        // WindowsFormsSynchronizationContext on the thread, so the continuation
        // of CopyToAsync is posted to a message loop that cannot run while the
        // caller is blocked waiting for the result.
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return DecodeBytes(buffer.ToArray());
    }

    /// <summary>
    /// Async on purpose: Kestrel's request body rejects synchronous reads
    /// ("Synchronous operations are disallowed"), so a raw-body upload has to
    /// be drained with ReadAsync.
    /// </summary>
    public static async Task<QrResult> DecodeAsync(Stream stream, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, 81920, ct).ConfigureAwait(false);
        return DecodeBytes(buffer.ToArray());
    }

    private static QrResult DecodeBytes(byte[] data)
    {
        if (data.Length == 0) return new QrResult(false, null, "文件为空。", 0, 0);
        if (data.Length > MaxBytes) return new QrResult(false, null, "图片超过 8 MB，请先压缩。", 0, 0);

        Bitmap? bitmap;
        try
        {
            // Copy into a fresh bitmap so the source stream can be released and
            // GDI+ does not keep the file locked.
            using var raw = new Bitmap(new MemoryStream(data));
            bitmap = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.DrawImage(raw, 0, 0, raw.Width, raw.Height);
            }
        }
        catch (Exception)
        {
            return new QrResult(false, null, "无法识别为图片（支持 PNG / JPEG / GIF / BMP / WebP）。", 0, 0);
        }

        using var owned = bitmap;
        var width = bitmap.Width;
        var height = bitmap.Height;

        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                TryInverted = true,
                PossibleFormats = [BarcodeFormat.QR_CODE],
            },
        };

        // Whole image first — the common case.
        var text = reader.Decode(ToLuminance(bitmap))?.Text;
        if (text is not null) return new QrResult(true, text, null, width, height);

        // Then the centre 60% at double size: a code photographed against a busy
        // background often decodes only after this.
        using (var cropped = CropAndScale(bitmap, 0.6f, 2))
        {
            text = reader.Decode(ToLuminance(cropped))?.Text;
            if (text is not null) return new QrResult(true, text, null, width, height);
        }

        // Last resort: grey, contrast-stretched, doubled. Low-contrast screenshots
        // of a code shown small on a phone screen land here.
        using (var boosted = Boost(bitmap))
        {
            text = reader.Decode(ToLuminance(boosted))?.Text;
            if (text is not null) return new QrResult(true, text, null, width, height);
        }

        return new QrResult(false, null, "图片里没有找到二维码。请确认是完整的二维码截图或照片。", width, height);
    }

    /// <summary>
    /// Copies the bitmap into a packed byte array and wraps it in ZXing's
    /// pure-managed luminance source. Locking the bits is much faster than
    /// calling GetPixel per pixel.
    /// </summary>
    private static RGBLuminanceSource ToLuminance(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            // Stride can exceed width*4 (padding), so copy row by row into a
            // tightly packed buffer the luminance source can index directly.
            var packed = new byte[bitmap.Width * bitmap.Height * 4];
            for (var y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, packed, y * bitmap.Width * 4, bitmap.Width * 4);
            }
            return new RGBLuminanceSource(packed, bitmap.Width, bitmap.Height, RGBLuminanceSource.BitmapFormat.BGRA32);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static Bitmap CropAndScale(Bitmap source, float fraction, int scale)
    {
        var w = Math.Max(1, (int)(source.Width * fraction));
        var h = Math.Max(1, (int)(source.Height * fraction));
        var x = (source.Width - w) / 2;
        var y = (source.Height - h) / 2;

        var target = new Bitmap(w * scale, h * scale, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(target);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.Clear(Color.White);
        g.DrawImage(source, new Rectangle(0, 0, w * scale, h * scale), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
        return target;
    }

    /// <summary>
    /// Grey-scale with the contrast stretched to the full 0–255 range, doubled if
    /// the image is small. Cheap, dependency-free, and enough for the low-contrast
    /// screenshots that fail the plain pass.
    /// </summary>
    private static Bitmap Boost(Bitmap source)
    {
        var scale = source.Width < 600 ? 2 : 1;
        var target = new Bitmap(source.Width * scale, source.Height * scale, PixelFormat.Format32bppArgb);

        var rect = new Rectangle(0, 0, source.Width, source.Height);
        var data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var luma = new byte[source.Width * source.Height];
        var min = 255;
        var max = 0;
        try
        {
            var row = new int[source.Width];
            for (var y = 0; y < source.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, source.Width);
                for (var x = 0; x < source.Width; x++)
                {
                    var c = row[x];
                    var b = c & 0xFF;
                    var g2 = (c >> 8) & 0xFF;
                    var r = (c >> 16) & 0xFF;
                    var v = (byte)((r * 299 + g2 * 587 + b * 114) / 1000);
                    luma[y * source.Width + x] = v;
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
            }
        }
        finally
        {
            source.UnlockBits(data);
        }

        var span = max - min;
        if (span < 8) span = 8;   // flat image: avoid a divide by zero

        using (var g = Graphics.FromImage(target))
        {
            for (var y = 0; y < target.Height; y++)
            {
                for (var x = 0; x < target.Width; x++)
                {
                    var v = luma[(y / scale) * source.Width + (x / scale)];
                    var stretched = (byte)Math.Clamp((v - min) * 255 / span, 0, 255);
                    target.SetPixel(x, y, Color.FromArgb(stretched, stretched, stretched));
                }
            }
        }

        return target;
    }
}
