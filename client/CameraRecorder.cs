using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.Versioning;
using OpenCvSharp;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class CameraRecorder
{
    internal sealed record Result(List<MediaFrame> Frames, int Width, int Height, int DurationMs);

    public static Result? Record(int durationMs, int frameIntervalMs, int quality, int maxSide, int maxBytes,
        CancellationToken token)
    {
        durationMs = Math.Clamp(durationMs, 1000, 60_000);
        frameIntervalMs = Math.Clamp(frameIntervalMs, 200, 5000);
        quality = Math.Clamp(quality, 40, 85);
        maxSide = Math.Clamp(maxSide, 240, 2560);
        maxBytes = Math.Clamp(maxBytes, 65_536, MediaContainer.MaxBytes);
        if (Environment.GetEnvironmentVariable("DLPSIMPLE_CAMERA_TEST_PATTERN") == "1")
            return Synthetic(durationMs, frameIntervalMs, quality, maxSide, maxBytes, token);
        VideoCapture? capture = null;
        try
        {
            capture = new VideoCapture();
            if (!capture.Open(0, VideoCaptureAPIs.DSHOW) && !capture.Open(0) || !capture.IsOpened())
                return null;
            capture.Set(VideoCaptureProperties.FrameWidth, 1280);
            capture.Set(VideoCaptureProperties.FrameHeight, 720);
            var started = Stopwatch.GetTimestamp();
            var frames = new List<MediaFrame>();
            var total = 0;
            var width = 0;
            var height = 0;
            var lastTimestamp = 0;
            using var mat = new Mat();
            for (var timestamp = 0; timestamp < durationMs && frames.Count < 300; timestamp += frameIntervalMs)
            {
                WaitUntil(started, timestamp, token);
                if (token.IsCancellationRequested)
                    return null;
                if (!capture.Read(mat) || mat.Empty())
                    break;
                var longest = Math.Max(mat.Width, mat.Height);
                using var resized = longest > maxSide
                    ? mat.Resize(new OpenCvSharp.Size(
                        Math.Max(1, (int)Math.Round(mat.Width * (double)maxSide / longest)),
                        Math.Max(1, (int)Math.Round(mat.Height * (double)maxSide / longest))), 0, 0, InterpolationFlags.Area)
                    : null;
                var source = resized ?? mat;
                Cv2.ImEncode(".jpg", source, out var jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, quality));
                if (jpeg is null || jpeg.Length == 0)
                    break;
                if (total + jpeg.Length > maxBytes)
                    break;
                frames.Add(new MediaFrame(timestamp, jpeg));
                total += jpeg.Length;
                width = source.Width;
                height = source.Height;
                lastTimestamp = timestamp;
            }
            if (frames.Count == 0 || width <= 0 || height <= 0)
                return null;
            return new Result(frames, width, height, Math.Min(durationMs, Math.Max(1, lastTimestamp + frameIntervalMs)));
        }
        catch (Exception exception) when (exception is OpenCVException or DllNotFoundException or
            BadImageFormatException or TypeInitializationException or NotSupportedException or IOException)
        {
            return null;
        }
        finally
        {
            try { capture?.Release(); capture?.Dispose(); }
            catch (Exception exception) when (exception is OpenCVException or ObjectDisposedException) { }
        }
    }

    private static Result? Synthetic(int durationMs, int frameIntervalMs, int quality, int maxSide, int maxBytes,
        CancellationToken token)
    {
        var width = Math.Min(maxSide, 640);
        var height = Math.Max(240, (int)Math.Round(width * 9 / 16.0));
        if (longest(width, height) > maxSide)
        {
            height = Math.Max(120, (int)Math.Round(height * (double)maxSide / width));
            width = maxSide;
        }
        var frames = new List<MediaFrame>();
        var total = 0;
        var lastTimestamp = 0;
        using var bitmap = new Bitmap(width, height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var started = Stopwatch.GetTimestamp();
        for (var timestamp = 0; timestamp < durationMs && frames.Count < 300; timestamp += frameIntervalMs)
        {
            WaitUntil(started, timestamp, token);
            if (token.IsCancellationRequested)
                return null;
            using (var background = new LinearGradientBrush(new Rectangle(0, 0, width, height),
                       Color.FromArgb(24, 52, 82), Color.FromArgb(148, 62, 38), 25f))
                graphics.FillRectangle(background, 0, 0, width, height);
            var phase = frames.Count % 12 / 11.0;
            using var marker = new SolidBrush(Color.FromArgb(235, 250, 250, 250));
            graphics.FillEllipse(marker, (int)(phase * (width - 54)) + 8, height / 2 - 24, 46, 46);
            using var font = new Font("Segoe UI", Math.Max(12, height / 22f), FontStyle.Bold);
            using var ink = new SolidBrush(Color.White);
            graphics.DrawString("DLPsimple · тестовый источник камеры", font, ink, 14, 14);
            graphics.DrawString($"{DateTime.UtcNow:HH:mm:ss.fff} · кадр {frames.Count + 1}", font, ink, 14, height - 38);
            if (ScreenRecorder.EncodeJpeg(bitmap, quality, maxSide, out var jpegWidth, out var jpegHeight) is not { Length: > 0 } jpeg)
                return null;
            if (total + jpeg.Length > maxBytes)
                break;
            frames.Add(new MediaFrame(timestamp, jpeg));
            total += jpeg.Length;
            width = jpegWidth;
            height = jpegHeight;
            lastTimestamp = timestamp;
        }
        return frames.Count == 0 ? null :
            new Result(frames, width, height, Math.Min(durationMs, Math.Max(1, lastTimestamp + frameIntervalMs)));
    }

    private static int longest(int width, int height) => Math.Max(width, height);

    private static void WaitUntil(long started, int timestampMs, CancellationToken token)
    {
        var due = (long)(timestampMs * (Stopwatch.Frequency / 1000.0));
        while (Stopwatch.GetTimestamp() - started < due && !token.IsCancellationRequested)
            Thread.Sleep(20);
    }
}
