using System.Globalization;

namespace DLPsimple.Client;

internal sealed class ConferenceMonitor(Action<string, DateTime, Dictionary<string, string>> publish)
{
    private string? active;
    private DateTime startedAt;
    private string status = "disabled";

    public string Status => status;

    public void Observe(ClientPolicy? policy, string? foregroundApplication)
    {
        if (policy?.Allows("conference") != true || policy.ConferenceApplications is not { Length: > 0 } allowed)
        {
            if (active is not null)
                End(DateTime.UtcNow);
            status = policy?.Allows("conference") == true ? "conference-applications-empty" : "disabled";
            return;
        }
        var observed = foregroundApplication is not null &&
            allowed.Contains(foregroundApplication, StringComparer.OrdinalIgnoreCase) &&
            policy.AllowsApplication(foregroundApplication)
                ? foregroundApplication.ToLowerInvariant() : null;
        if (string.Equals(observed, active, StringComparison.OrdinalIgnoreCase))
        {
            status = "ready";
            return;
        }
        if (active is not null)
            End(DateTime.UtcNow);
        if (observed is not null)
        {
            active = observed;
            startedAt = DateTime.UtcNow;
            publish("conference-started", startedAt, new Dictionary<string, string> { ["application"] = active });
        }
        status = "ready";
    }

    public void Reset()
    {
        active = null;
        status = "disabled";
    }

    private void End(DateTime at)
    {
        if (active is null)
            return;
        var duration = Math.Max(1L, (long)(at - startedAt).TotalMilliseconds);
        publish("conference-ended", at, new Dictionary<string, string>
        {
            ["application"] = active,
            ["durationMs"] = duration.ToString(CultureInfo.InvariantCulture)
        });
        active = null;
    }
}
