using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class ScreenRecorder
{
    public static ScreenCapture? TryCapture(Guid id, DateTime occurredAt, string account,
        int quality = 55, int maxLongSide = 1280)
    {
        var bounds = Screen.AllScreens.Aggregate(Rectangle.Empty,
            (total, screen) => Rectangle.Union(total, screen.Bounds));
        return TryCaptureRegion(bounds, quality, maxLongSide, out _, out _) is { } jpeg
            ? new ScreenCapture(id, occurredAt, account, jpeg)
            : null;
    }

    public static byte[]? TryCaptureRegion(Rectangle bounds, int quality, int maxLongSide, out int width, out int height)
    {
        quality = Math.Clamp(quality, 40, 85);
        maxLongSide = Math.Clamp(maxLongSide, 800, 2560);
        width = height = 0;
        if (bounds.Width is <= 0 or > 8192 || bounds.Height is <= 0 or > 8192 ||
            (ulong)bounds.Width * (ulong)bounds.Height > 16_000_000)
            return null;

        try
        {
            using var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(source))
            {
                graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, source.Size);
            }
            return EncodeJpeg(source, quality, maxLongSide, out width, out height);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static byte[]? EncodeJpeg(Bitmap source, int quality, int maxLongSide, out int width, out int height)
    {
        quality = Math.Clamp(quality, 40, 85);
        maxLongSide = Math.Clamp(maxLongSide, 800, 2560);
        var scale = Math.Min(1.0, (double)maxLongSide / Math.Max(source.Width, source.Height));
        using var image = scale >= 1.0 ? new Bitmap(source) :
            new Bitmap(source, (int)Math.Round(source.Width * scale), (int)Math.Round(source.Height * scale));
        if (scale < 1.0)
        {
            using var resize = Graphics.FromImage(image);
            resize.InterpolationMode = InterpolationMode.HighQualityBicubic;
            resize.DrawImage(source, new Rectangle(0, 0, image.Width, image.Height));
        }
        width = image.Width;
        height = image.Height;
        var codec = ImageCodecInfo.GetImageEncoders().Single(item => item.MimeType == "image/jpeg");
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        using var buffer = new MemoryStream();
        image.Save(buffer, codec, parameters);
        return buffer.ToArray();
    }
}
