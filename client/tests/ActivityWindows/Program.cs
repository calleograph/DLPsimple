using System.Diagnostics;
using System.Text.Json;
using DLPsimple.Client;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var requireInteractive = args is ["--require-interactive"];
        if (!requireInteractive && args.Length != 0)
            return 2;

        using var process = Process.GetCurrentProcess();
        if (process.SessionId == 0 || !Environment.UserInteractive)
            return Report("non-interactive-session", "non-interactive-session", process.SessionId, [], requireInteractive);

        ApplicationConfiguration.Initialize();
        const string caption = "DLPsimple Synthetic Activity Fixture";
        const string account = "S-1-5-21-1-2-3-1000";
        var application = WindowsEvents.ApplicationName(process.ProcessName + ".exe") ??
            throw new InvalidOperationException("The fixture executable does not have an approved application name.");
        var policy = new ClientPolicy(1, true, ["session", "application"], [application], null, null,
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
        var samples = 0;
        timer.Tick += (_, _) =>
        {
            monitor.Observe(policy);
            if (++samples < 6)
                return;
            timer.Stop();
            window.Close();
        };
        window.Shown += (_, _) =>
        {
            window.Activate();
            timer.Start();
        };
        Application.Run(window);
        var session = monitor.SessionStatus;
        var focus = monitor.FocusStatus;
        monitor.Boundary(flush: true);

        foreach (var item in events)
        {
            if (item.OccurredAt.Kind != DateTimeKind.Utc ||
                !int.TryParse(item.Context.GetValueOrDefault("durationMs"), out var duration) || duration is < 1 or > 60000 ||
                item.Action == "foreground-observed" && (item.Context["application"] != application ||
                    item.Context["windowTitle"] != caption || item.Context.Count != 4))
                throw new InvalidOperationException("The native sampling output did not match the authorized fixture.");
        }
        return Report(session, focus, process.SessionId, events, requireInteractive);
    }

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
