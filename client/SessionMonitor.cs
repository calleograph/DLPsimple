using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DLPsimple.Client;

internal sealed class SessionMonitor : NativeWindow, IDisposable
{
    private readonly Action<string, string, string, Dictionary<string, string>> publish;
    private readonly int sessionId;
    private readonly bool registered;
    private string? foreground;
    private long focusSince;
    private bool? idle;
    private bool unavailable;

    public SessionMonitor(Action<string, string, string, Dictionary<string, string>> publish)
    {
        this.publish = publish;
        using var process = Process.GetCurrentProcess();
        sessionId = process.SessionId;
        CreateHandle(new CreateParams());
        registered = WTSRegisterSessionNotification(Handle, 0);
    }

    public string Status => registered ? "ready" : "notifications-unavailable";
    public string Session => sessionId.ToString(CultureInfo.InvariantCulture);

    public void Observe(ClientPolicy? policy)
    {
        if (unavailable || policy is null)
            return;

        if (policy.Allows("session"))
        {
            var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (GetLastInputInfo(ref input))
            {
                var currentIdle = unchecked((uint)Environment.TickCount - input.Tick) >= 300_000;
                if (idle != currentIdle)
                    publish("session", "windows-session", currentIdle ? "idle" : "active", []);
                idle = currentIdle;
            }
        }
        else
        {
            idle = null;
        }

        if (!policy.Allows("application"))
        {
            foreground = null;
            return;
        }

        if (!policy.AllowsApplication(foreground))
            foreground = null;

        var current = ForegroundApplication();
        if (!policy.AllowsApplication(current))
            current = null;
        if (foreground == current)
            return;

        FocusEnd();
        foreground = current;
        focusSince = Stopwatch.GetTimestamp();
        if (current is not null)
            publish("application", "windows-session", "foreground-entered", new() { ["application"] = current });
    }

    private void FocusEnd()
    {
        if (foreground is not null)
        {
            var seconds = (long)Stopwatch.GetElapsedTime(focusSince).TotalSeconds;
            publish("application", "windows-session", "foreground-left", new()
            {
                ["application"] = foreground,
                ["seconds"] = seconds.ToString(CultureInfo.InvariantCulture)
            });
            foreground = null;
        }
    }

    protected override void WndProc(ref Message message)
    {
        const int WmWtsSessionChange = 0x02B1;
        if (message.Msg == WmWtsSessionChange && message.LParam.ToInt64() == sessionId)
        {
            var reason = message.WParam.ToInt32();
            var action = reason switch
            {
                1 => "console-connected",
                2 => "console-disconnected",
                3 => "remote-connected",
                4 => "remote-disconnected",
                5 => "logon",
                6 => "logoff",
                7 => "locked",
                8 => "unlocked",
                _ => null
            };
            if (action is not null)
            {
                unavailable = reason is 2 or 4 or 6 or 7;
                if (unavailable)
                {
                    FocusEnd();
                    idle = null;
                }
                publish("session", "windows-session", action, []);
            }
        }
        base.WndProc(ref message);
    }

    private static string? ForegroundApplication()
    {
        var foregroundWindow = GetForegroundWindow();
        if (foregroundWindow == IntPtr.Zero)
            return null;

        _ = GetWindowThreadProcessId(foregroundWindow, out var processId);
        if (processId == 0)
            return null;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return WindowsEvents.ApplicationName(process.ProcessName + ".exe");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (registered)
            _ = WTSUnRegisterSessionNotification(Handle);
        DestroyHandle();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Tick;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo input);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr window);
}
