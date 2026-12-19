using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace DLPsimple.Client;

internal sealed class SessionMonitor : NativeWindow, IDisposable
{
    private const int WtsSessionInfoEx = 25;
    private const int WtsActive = 0;
    private readonly int sessionId;
    private readonly bool registered;
    private readonly ActivityObservation observation;
    private readonly Action<string, string, DateTime, Dictionary<string, string>> publish;
    private int? policyVersion;
    private long? lastGap;
    private string sessionStatus = "waiting-for-sample";
    private string focusStatus = "waiting-for-sample";

    public SessionMonitor(Action<string, string, DateTime, Dictionary<string, string>> publish)
    {
        this.publish = publish;
        observation = new ActivityObservation(publish);
        using var process = Process.GetCurrentProcess();
        sessionId = process.SessionId;
        CreateHandle(new CreateParams());
        registered = WTSRegisterSessionNotification(Handle, 0);
    }

    public string SessionStatus => CurrentStatus(sessionStatus);
    public string FocusStatus => CurrentStatus(focusStatus);
    public string InputStatus => Availability();
    public string Session => sessionId.ToString(CultureInfo.InvariantCulture);
    public IntPtr ForegroundWindow => GetForegroundWindow();
    public long? PendingGap => lastGap;

    public void AcknowledgeGap(long? reported)
    {
        if (lastGap == reported)
            lastGap = null;
    }

    public void Observe(ClientPolicy? policy)
    {
        if (policyVersion != policy?.Version)
            Boundary(flush: false);
        policyVersion = policy?.Version;
        var monitorSession = policy?.Allows("session") == true;
        var monitorFocus = policy?.Allows("application") == true;
        if (!monitorSession && !monitorFocus)
        {
            sessionStatus = focusStatus = "disabled";
            return;
        }

        var state = Availability();
        if (state != "ready")
        {
            Break(state);
            return;
        }

        string? activity = null;
        if (monitorSession)
        {
            var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (GetLastInputInfo(ref input))
            {
                var age = unchecked((uint)Environment.TickCount - input.Tick);
                // The input timestamp can be nonmonotonic; an ambiguous wrap is not evidence of idle time.
                if (age <= int.MaxValue)
                    activity = age >= 300_000 ? "idle" : "active";
            }
        }
        var (foreground, available) = monitorFocus ? ForegroundApplication(policy!) : (null, false);
        sessionStatus = !monitorSession ? "disabled" : activity is null ? "input-state-unavailable" : "ready";
        focusStatus = !monitorFocus ? "disabled" : !available ? "foreground-unavailable"
            : foreground is null ? "outside-application-policy" : "ready";
        if (observation.Observe(new ActivityObservation.Sample(DateTime.UtcNow, Stopwatch.GetTimestamp(), activity,
                foreground, available)))
            lastGap = Stopwatch.GetTimestamp();
    }

    public void Boundary(bool flush)
    {
        observation.Reset(flush);
        policyVersion = null;
        lastGap = null;
        sessionStatus = focusStatus = "waiting-for-sample";
    }

    private string CurrentStatus(string status) => status == "ready" && lastGap is not null ? "sampling-gap" : status;

    private void Break(string status)
    {
        observation.Reset(flush: true);
        sessionStatus = focusStatus = status;
    }

    private string Availability()
    {
        if (sessionId == 0)
            return "non-interactive-session";
        if (!registered)
            return "notifications-unavailable";
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsSessionInfoEx, out var buffer, out var bytes))
            return "session-state-unavailable";
        try
        {
            if (bytes < Marshal.SizeOf<WtsSessionInfo>() || buffer == IntPtr.Zero)
                return "session-state-unavailable";
            var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer);
            if (info.Level != 1 || info.State.Id != sessionId)
                return "session-state-unavailable";
            if (info.State.Connection != WtsActive)
                return "session-disconnected";
            return info.State.LockFlag switch
            {
                1 => HasInputDesktop() ? "ready" : "input-desktop-unavailable",
                0 => "session-locked",
                _ => "session-state-unavailable"
            };
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }

    private static bool HasInputDesktop()
    {
        const uint readObjects = 1;
        var input = OpenInputDesktop(0, false, readObjects);
        if (input == IntPtr.Zero)
            return false;
        try
        {
            var current = GetThreadDesktop(GetCurrentThreadId());
            return current != IntPtr.Zero && DesktopName(input) is { } name &&
                string.Equals(name, DesktopName(current), StringComparison.OrdinalIgnoreCase);
        }
        finally { _ = CloseDesktop(input); }
    }

    private static string? DesktopName(IntPtr desktop)
    {
        const int nameIndex = 2;
        var name = new StringBuilder(128);
        return GetUserObjectInformation(desktop, nameIndex, name, name.Capacity * sizeof(char), out _)
            ? name.ToString() : null;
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
                Break(reason switch
                {
                    2 or 4 => "session-disconnected",
                    6 => "session-logged-off",
                    7 => "session-locked",
                    _ => "waiting-for-sample"
                });
                publish("session", action, DateTime.UtcNow, []);
            }
        }
        base.WndProc(ref message);
    }

    internal static string? ForegroundApplicationName(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return null;
        _ = GetWindowThreadProcessId(window, out var processId);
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

    private static (ActivityObservation.Window? Window, bool Available) ForegroundApplication(ClientPolicy policy)
    {
        var foregroundWindow = GetForegroundWindow();
        if (foregroundWindow == IntPtr.Zero)
            return default;

        _ = GetWindowThreadProcessId(foregroundWindow, out var processId);
        if (processId == 0)
            return default;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            var app = WindowsEvents.ApplicationName(process.ProcessName + ".exe");
            if (app is null || !policy.AllowsApplication(app))
                return (null, true);
            string? title = null;
            if (policy.HasWindowTitles(app))
            {
                var buffer = new StringBuilder(162);
                var count = GetWindowText(foregroundWindow, buffer, buffer.Capacity);
                if (count is > 0 and <= 160)
                    title = policy.ApprovedWindowTitle(app, buffer.ToString());
            }
            return GetForegroundWindow() == foregroundWindow
                ? (new ActivityObservation.Window(app, title, foregroundWindow, processId), true)
                : default;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return default;
        }
    }

    public void Dispose()
    {
        if (registered)
            _ = WTSUnRegisterSessionNotification(Handle);
        DestroyHandle();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public uint Level;
        public WtsSessionState State;
    }

    // The WTSINFOEX union uses 8-byte alignment because its native level contains LARGE_INTEGER fields.
    [StructLayout(LayoutKind.Explicit)]
    private struct WtsSessionState
    {
        [FieldOffset(0)] public int Id;
        [FieldOffset(4)] public int Connection;
        [FieldOffset(8)] public int LockFlag;
        [FieldOffset(16)] private long alignment;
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
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint thread);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int needed);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int information,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr window);
}
