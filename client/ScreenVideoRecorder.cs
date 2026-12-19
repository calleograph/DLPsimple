using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class ScreenVideoRecorder
{
    internal sealed record Result(List<MediaFrame> Frames, int Width, int Height, int DurationMs, string? Application);

    public static Result? Record(int durationMs, int frameIntervalMs, int quality, int maxSide, int maxBytes,
        string target, CancellationToken token)
    {
        durationMs = Math.Clamp(durationMs, 1000, 60_000);
        frameIntervalMs = Math.Clamp(frameIntervalMs, 200, 5000);
        maxBytes = Math.Clamp(maxBytes, 65_536, MediaContainer.MaxBytes);
        var started = Stopwatch.GetTimestamp();
        var window = target == "window" ? GetForegroundWindow() : IntPtr.Zero;
        var application = ForegroundApplication();
        var frames = new List<MediaFrame>();
        var width = 0;
        var height = 0;
        var total = 0;
        var lastTimestamp = 0;
        for (var timestamp = 0; timestamp < durationMs && frames.Count < 300; timestamp += frameIntervalMs)
        {
            if (token.IsCancellationRequested)
                return null;
            var due = (long)(timestamp * (Stopwatch.Frequency / 1000.0));
            while (Stopwatch.GetTimestamp() - started < due && !token.IsCancellationRequested)
            {
                var remaining = due - (Stopwatch.GetTimestamp() - started);
                if (remaining <= 0)
                    break;
                Thread.Sleep((int)Math.Min(50, Math.Max(1, remaining * 1000 / Stopwatch.Frequency)));
            }
            if (token.IsCancellationRequested)
                return null;
            var bounds = target == "window" && window != IntPtr.Zero && WindowBounds(window) is { } windowBounds
                ? windowBounds : VirtualScreen();
            var jpeg = ScreenRecorder.TryCaptureRegion(bounds, quality, maxSide, out var frameWidth, out var frameHeight);
            if (jpeg is null or { Length: 0 })
            {
                if (frames.Count == 0)
                    return null;
                break;
            }
            if (total + jpeg.Length > maxBytes)
            {
                if (frames.Count == 0)
                    return null;
                break;
            }
            frames.Add(new MediaFrame(timestamp, jpeg));
            total += jpeg.Length;
            width = frameWidth;
            height = frameHeight;
            lastTimestamp = timestamp;
        }
        if (frames.Count == 0 || width <= 0 || height <= 0)
            return null;
        var actualDuration = Math.Min(durationMs, Math.Max(1, lastTimestamp + frameIntervalMs));
        return new Result(frames, width, height, actualDuration, CleanApplication(application));
    }

    private static Rectangle VirtualScreen() => Screen.AllScreens.Aggregate(Rectangle.Empty,
        (total, screen) => Rectangle.Union(total, screen.Bounds));

    internal static string? ForegroundApplication()
    {
        try
        {
            var pid = WindowProcessId(GetForegroundWindow());
            if (pid <= 4)
                return null;
            using var process = Process.GetProcessById(pid);
            return CleanApplication(process.ProcessName + ".exe");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static string? CleanApplication(string? value)
    {
        value = value?.ToLowerInvariant();
        if (value is not { Length: > 0 and <= 100 } || !value.EndsWith(".exe", StringComparison.Ordinal) ||
            !value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ' '))
            return null;
        return value;
    }

    private static Rectangle? WindowBounds(IntPtr window)
    {
        if (window == IntPtr.Zero || !GetWindowRect(window, out var rect))
            return null;
        var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (bounds.Width < 64 || bounds.Height < 64)
            return null;
        var screen = VirtualScreen();
        var visible = Rectangle.Intersect(bounds, screen);
        return visible.Width >= 64 && visible.Height >= 64 ? visible : null;
    }

    private static int WindowProcessId(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return 0;
        GetWindowThreadProcessId(window, out var pid);
        return checked((int)pid);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
