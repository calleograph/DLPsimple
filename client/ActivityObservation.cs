using System.Diagnostics;
using System.Globalization;

namespace DLPsimple.Client;

internal sealed class ActivityObservation(Action<string, string, DateTime, Dictionary<string, string>> publish)
{
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxClockDrift = TimeSpan.FromMilliseconds(250);
    private static readonly long MaxSegmentTicks = (long)(TimeSpan.TicksPerMinute * 20);
    private static readonly long MinSegmentTicks = (long)(TimeSpan.TicksPerMinute * 10);
    private Sample? previous;
    private Segment? session;
    private Segment? focus;

    public bool Observe(Sample sample)
    {
        var old = previous;
        previous = sample;
        if (old is null)
            return false;

        var elapsed = Stopwatch.GetElapsedTime(old.Clock, sample.Clock);
        var wallTime = sample.At - old.At;
        if (elapsed <= TimeSpan.Zero || elapsed > MaxSampleGap || wallTime <= TimeSpan.Zero ||
            (wallTime - elapsed).Duration() > MaxClockDrift)
        {
            Flush(ref session);
            Flush(ref focus);
            return true;
        }

        // A clock adjustment must never move a credited interval before an observed UTC endpoint.
        var ticks = Math.Min(elapsed.Ticks, wallTime.Ticks);
        var sameActivity = old.Activity == sample.Activity;
        if (sameActivity && sample.Activity is not null)
            Add(ref session, sample.At, ticks, new Observation("session", sample.Activity));
        else
            Flush(ref session);

        var sameWindow = old.Foreground == sample.Foreground;
        if (sameWindow && sample.Foreground is { } foreground)
            Add(ref focus, sample.At, ticks,
                new Observation("application", sameActivity ? sample.Activity ?? "unknown" : "unknown", foreground));
        else
            Flush(ref focus);

        if (!sameActivity && sample.Activity is { } activity)
            publish("session", activity, sample.At, []);
        if (!sameWindow)
        {
            if (old.Foreground is { } departed && sample.ForegroundAvailable)
                publish("application", "foreground-left", sample.At, Context(departed));
            if (sample.Foreground is { } arrived && old.ForegroundAvailable)
                publish("application", "foreground-entered", sample.At, Context(arrived));
        }
        return false;
    }

    public void Reset(bool flush)
    {
        previous = null;
        if (flush)
        {
            Flush(ref session);
            Flush(ref focus);
        }
        else
        {
            session = null;
            focus = null;
        }
    }

    private void Add(ref Segment? segment, DateTime at, long ticks, Observation observation)
    {
        if (segment is not null && (segment.Observation != observation || segment.Ticks + ticks > MaxSegmentTicks))
            Flush(ref segment);
        segment = new Segment(at, (segment?.Ticks ?? 0) + ticks, observation);
        if (segment.Ticks == MaxSegmentTicks)
            Flush(ref segment);
    }

    private void Flush(ref Segment? segment)
    {
        var measured = segment;
        segment = null;
        if (measured is null || measured.Ticks < MinSegmentTicks)
            return;
        var observation = measured.Observation;
        var context = observation.Foreground is { } foreground ? Context(foreground) : [];
        context["activityState"] = observation.Activity;
        context["durationMs"] = (measured.Ticks / TimeSpan.TicksPerMillisecond).ToString(CultureInfo.InvariantCulture);
        publish(observation.Category, observation.Foreground is null ? "session-observed" : "foreground-observed",
            measured.At, context);
    }

    private static Dictionary<string, string> Context(Window foreground)
    {
        var context = new Dictionary<string, string> { ["application"] = foreground.Application };
        if (foreground.Title is not null)
            context["windowTitle"] = foreground.Title;
        return context;
    }

    internal sealed record Window(string Application, string? Title, nint Handle, uint ProcessId);
    internal sealed record Sample(DateTime At, long Clock, string? Activity, Window? Foreground, bool ForegroundAvailable);
    private sealed record Observation(string Category, string Activity, Window? Foreground = null);
    private sealed record Segment(DateTime At, long Ticks, Observation Observation);
}
