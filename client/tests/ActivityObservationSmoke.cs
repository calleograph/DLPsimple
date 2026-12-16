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
        // Short bursts below ten minutes are not published as measured intervals.
        observer.Observe(new ActivityObservation.Sample(Start, Stopwatch.Frequency, "active", Editor, true));
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(2), Stopwatch.Frequency * 2, "active", Editor, true));
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(4), Stopwatch.Frequency * 4, "idle", Editor, true));
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(6), Stopwatch.Frequency * 6, "idle", Editor, true));
        observer.Reset(flush: true);
        Require(records.All(item => item.Action is not ("session-observed" or "foreground-observed")),
            "Intervals shorter than ten minutes must not flood the timeline.");
        Require(records.Any(item => item.Category == "session" && item.Action == "idle" && item.Context.Count == 0),
            "Activity transitions remain observable without publishing short measured intervals.");

        records.Clear();
        observer.Reset(flush: false);
        for (var second = 0; second <= 900; second += 2)
            observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(second), Stopwatch.Frequency * second, "active", Editor, true));
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(902), Stopwatch.Frequency * 902, "idle", Editor, true));
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(904), Stopwatch.Frequency * 904, "idle", Editor, true));
        observer.Reset(flush: true);
        AssertObservation("session-observed", "active", 900_000, 900);
        AssertObservation("foreground-observed", "active", 900_000, 900);
        Require(records.Where(item => item.Action == "foreground-observed")
            .All(item => item.Context["application"] == Editor.Application && item.Context["windowTitle"] == Editor.Title),
            "The sampler preserves approved metadata without publishing the HWND.");
        Require(records.All(item => !item.Context.ContainsKey("seconds") && item.Context.Count <= 4),
            "Transitions never carry extrapolated time or raw input metadata.");

        records.Clear();
        observer.Reset(flush: false);
        for (var second = 0; second <= 1300; second += 2)
            observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(second), Stopwatch.Frequency * second, "active", Editor, true));
        observer.Reset(flush: true);
        AssertObservation("session-observed", "active", 1_200_000, 1200);
        Require(records.Count(item => item.Action == "session-observed") == 1,
            "A continuous interval is capped at twenty minutes and the remainder below ten minutes is discarded.");

        records.Clear();
        observer.Reset(flush: false);
        for (var second = 0; second <= 700; second += 2)
            observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(second), Stopwatch.Frequency * second, "active", Editor, true));
        // A gap of more than five seconds breaks the measurement.
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(720), Stopwatch.Frequency * 720, "active", Editor, true));
        for (var second = 722; second <= 1400; second += 2)
            observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(second), Stopwatch.Frequency * second, "active", Editor, true));
        observer.Observe(new ActivityObservation.Sample(Start.AddSeconds(1402), Stopwatch.Frequency * 1402, "idle", Editor, true));
        observer.Reset(flush: true);
        Require(records.Count(item => item.Action == "session-observed") == 2,
            "Long samples on either side of an unobserved gap form separate durations.");
        AssertObservation("session-observed", "active", 700_000, 700);
        AssertObservation("session-observed", "active", 680_000, 1400);

        Console.WriteLine("Activity observations: 10–20 minute intervals, UTC endpoints, gaps and transitions verified.");

        void AssertObservation(string action, string state, int milliseconds, int end) =>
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
