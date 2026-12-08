using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DLPsimple.Client;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var driveNotepad = args is ["--drive-notepad"];
        var extended = driveNotepad || args is ["--extended"];
        if (extended && (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"))
            throw new InvalidOperationException("The extended fixture activates a second window on a disposable hosted runner.");
        var requireInteractive = extended || args is ["--require-interactive"];
        if (!requireInteractive && args.Length != 0)
            return 2;

        using var process = Process.GetCurrentProcess();
        if (process.SessionId == 0 || !Environment.UserInteractive)
            return Report("non-interactive-session", "non-interactive-session", process.SessionId, [], requireInteractive);

        ApplicationConfiguration.Initialize();
        if (extended)
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        const string caption = "DLPsimple Synthetic Activity Fixture";
        const string account = "S-1-5-21-1-2-3-1000";
        var application = WindowsEvents.ApplicationName(process.ProcessName + ".exe") ??
            throw new InvalidOperationException("The fixture executable does not have an approved application name.");
        var policy = new ClientPolicy(1, true, ["session", "application"],
            extended ? [application, "notepad.exe"] : [application], null, null,
            [$"{application}|{caption}"]);
        var events = new List<ClientEvent>();
        using var monitor = new SessionMonitor((category, action, at, fields) =>
        {
            if (action is "session-observed" or "foreground-observed")
                events.Add(new ClientEvent(Guid.NewGuid(), at, category, "windows-session", account,
                    process.SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture), action, "observed", fields));
        });
        using var window = new Form
        {
            Text = caption,
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(420, 105),
            TopMost = true,
        };
        window.Controls.Add(new Label { Text = "Synthetic Windows activity verification", AutoSize = true, Location = new Point(15, 20) });
        using var timer = new System.Windows.Forms.Timer { Interval = 2000 };
        var elapsed = new Stopwatch();
        var samples = 0;
        var gapSeen = false;
        Process? editor = null;
        timer.Tick += async (_, _) =>
        {
            monitor.Observe(policy);
            gapSeen |= monitor.PendingGap is not null;
            samples++;
            if (extended)
            {
                if (samples == 16)
                {
                    editor = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
                        { UseShellExecute = false });
                    if (editor is null || !editor.WaitForInputIdle(4000))
                        throw new InvalidOperationException("The isolated Notepad window did not appear.");
                    for (var attempt = 0; attempt < 8 && editor.MainWindowHandle == IntPtr.Zero; ++attempt)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(125));
                        editor.Refresh();
                    }
                    if (editor.MainWindowHandle == IntPtr.Zero)
                        throw new InvalidOperationException("Notepad did not expose a foreground window.");
                    window.TopMost = false;
                    _ = SetForegroundWindow(editor.MainWindowHandle);
                }
                if (samples is > 16 and < 20 && editor is not null &&
                    GetForegroundWindow() != editor.MainWindowHandle)
                    _ = SetForegroundWindow(editor.MainWindowHandle);
                if (samples == 33)
                {
                    window.TopMost = true;
                    window.Activate();
                    timer.Stop();
                    await Task.Delay(TimeSpan.FromSeconds(7));
                    timer.Start();
                }
            }
            if (samples < (extended ? 61 : 6))
                return;
            timer.Stop();
            window.Close();
        };
        window.Shown += (_, _) =>
        {
            window.Activate();
            elapsed.Start();
            timer.Start();
        };
        try { Application.Run(window); }
        finally
        {
            if (editor is not null)
            {
                try { if (!editor.HasExited) _ = editor.CloseMainWindow(); }
                finally { editor.Dispose(); }
            }
        }
        elapsed.Stop();
        var session = monitor.SessionStatus;
        var focus = monitor.FocusStatus;
        monitor.Boundary(flush: true);

        foreach (var item in events)
        {
            if (item.OccurredAt.Kind != DateTimeKind.Utc ||
                !int.TryParse(item.Context.GetValueOrDefault("durationMs"), out var duration) || duration is < 1 or > 60000 ||
                item.Action == "foreground-observed" && (item.Context["application"] == application
                    ? item.Context.GetValueOrDefault("windowTitle") != caption || item.Context.Count != 4
                    : !extended || item.Context["application"] != "notepad.exe" || item.Context.Count != 3))
                throw new InvalidOperationException("The native sampling output did not match the authorized fixture.");
        }
        if (extended && !driveNotepad)
        {
            var snapshots = events.Where(item => item.Action == "foreground-observed").ToArray();
            int Duration(IEnumerable<ClientEvent> entries) => entries.Sum(item => int.Parse(item.Context["durationMs"],
                System.Globalization.CultureInfo.InvariantCulture));
            var foreground = snapshots.GroupBy(item => item.Context["application"])
                .ToDictionary(items => items.Key, items => Duration(items));
            if (!gapSeen || foreground.GetValueOrDefault(application) < 30_000 ||
                foreground.GetValueOrDefault("notepad.exe") < 20_000 ||
                Duration(events.Where(item => item.Action == "session-observed")) < 90_000)
                throw new InvalidOperationException("The native extended run had incomplete focus, session, or sampling-gap observations. " +
                    JsonSerializer.Serialize(new { gapSeen, foreground, session, focus }));
            Console.WriteLine("DLP_NATIVE_ACTIVITY_EXTENDED " + JsonSerializer.Serialize(new
            {
                gapSeen, foreground, elapsedSeconds = Math.Round(elapsed.Elapsed.TotalSeconds, 1), session, focus
            }, JsonSerializerOptions.Web));
        }
        return Report(session, focus, process.SessionId, events, requireInteractive);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private static int Report(string session, string focus, int sessionId, List<ClientEvent> events, bool requireInteractive)
    {
        var confirmed = events.Any(item => item.Action == "session-observed") &&
            events.Any(item => item.Action == "foreground-observed");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            status = confirmed ? "observed" : "not-confirmed",
            sessionStatus = session,
            focusStatus = focus,
            sessionId,
            accountScope = "synthetic fixture SID",
            events
        }, JsonSerializerOptions.Web));
        return !confirmed && requireInteractive ? 1 : 0;
    }
}
