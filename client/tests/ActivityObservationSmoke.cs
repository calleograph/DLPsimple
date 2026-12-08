using System.Diagnostics;

namespace DLPsimple.Client;

internal static class ActivityObservationSmoke
{
    private static readonly DateTime Start = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
    private static readonly ActivityObservation.Window Editor = new("editor.exe", "Approved window", 11, 42);

    internal static void Verify()
    {
        var records = new List<Observation>();
        var observer = new ActivityObservation((category, action, at, fields) => records.Add(new(category, action, at, fields)));
        At(0, "active");
        At(2, "active");
        At(4, "active");
        At(6, "idle");
        At(8, "idle");
        observer.Reset(flush: true); // Lock or disconnect after the last sample.
        AssertTime("session-observed", "active", 4000, 4);
        AssertTime("session-observed", "idle", 2000, 8);
        AssertTime("foreground-observed", "active", 4000, 4);
        AssertTime("foreground-observed", "unknown", 2000, 6);
        AssertTime("foreground-observed", "idle", 2000, 8);
        Require(records.Where(item => item.Action == "foreground-observed")
            .All(item => item.Context["application"] == Editor.Application && item.Context["windowTitle"] == Editor.Title),
            "The sampler preserves approved metadata without publishing the HWND.");
        Require(records.All(item => !item.Context.ContainsKey("seconds") && item.Context.Count <= 4),
            "Transitions never carry extrapolated time or raw input metadata.");

        records.Clear();
        At(0, "active");
        At(2, "active");
        Require(At(12, "active"), "A blocked message pump or suspend must split a run.");
        At(14, "active");
        Require(At(16, "active", wall: 8), "A wall clock jump must split a run.");
        At(18, "active", wall: 10);
        observer.Reset(flush: true);
        Require(records.Count(item => item.Action == "session-observed") == 3,
            "Samples on either side of an unobserved gap must form separate durations.");
        AssertTime("session-observed", "active", 2000, 2);
        AssertTime("session-observed", "active", 2000, 14);
        AssertTime("session-observed", "active", 2000, 10);

        records.Clear();
        var otherWindow = Editor with { Handle = 12 };
        At(0, null);
        At(2, null);
        Observe(4, null, otherWindow);
        Observe(6, null, otherWindow);
        Observe(8, null, null, available: false);
        Observe(10, null, otherWindow);
        Observe(12, null, otherWindow);
        observer.Reset(flush: true);
        Require(records.Count(item => item.Action == "foreground-observed") == 3 &&
            records.All(item => item.Category != "session"), "Focus-only policy remains measurable without inferring input.");
        AssertTime("foreground-observed", "unknown", 2000, 2);
        AssertTime("foreground-observed", "unknown", 2000, 6);
        AssertTime("foreground-observed", "unknown", 2000, 12);

        records.Clear();
        for (var second = 0; second <= 68; second += 2)
            At(second, "active");
        observer.Reset(flush: false); // Old, expired policy can no longer deliver its uncommitted interval.
        Require(records.Count(item => item.Action == "session-observed") == 1, "Discard uncommitted measurements after expiry.");
        AssertTime("session-observed", "active", 60_000, 60);
        At(100, "active");
        At(102, "active");
        observer.Reset(flush: true);
        AssertTime("session-observed", "active", 2000, 102);

        Console.WriteLine("Activity observations: UTC endpoints, focus/active/idle separation, gaps, boundaries and 60 s cap verified.");

        bool At(int second, string? activity, int? wall = null) => Observe(second, activity, Editor, wall: wall);

        bool Observe(int second, string? activity, ActivityObservation.Window? window, bool available = true, int? wall = null) =>
            observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(wall ?? second),
                Stopwatch.Frequency * second, activity, window, available));

        void AssertTime(string action, string state, int milliseconds, int end) =>
            Require(records.Count(item => item.Action == action && item.Context["activityState"] == state &&
                item.Context["durationMs"] == milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                item.At == Start.AddSeconds(end)) == 1, $"Expected {action} {state} {milliseconds} at {end}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Observation(string Category, string Action, DateTime At, Dictionary<string, string> Context);
}
