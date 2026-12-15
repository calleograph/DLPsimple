using DLPsimple.Client;

internal static class ConnectionHealthSmoke
{
    public static async Task VerifyAsync()
    {
        var count = 0;
        void Require(bool condition, string check)
        {
            if (!condition) throw new InvalidOperationException(check);
            count++;
        }

        foreach (var bad in new[] { "", "http://example.org", "https://a/b", "https://a/?", "https://a#x",
            "https://a/%2e", "https://user:pass@example.org", "https://a:0", "https://a:65536",
            "https://a/../", "https://a\\host", "https://a//", "https://a b" })
        {
            var outcome = await ConnectionHealth.CheckAsync(bad, default);
            Require(outcome.Outcome == HealthOutcome.InvalidAddress && outcome.Origin == null, "Invalid address accepted");
        }
        foreach (var good in new[] { "https://example.org", "https://console.test:8443/", "https://127.0.0.1", "https://[::1]" })
            Require(ConnectionHealth.TryOrigin(good, out _), "Valid address rejected");
        var dummy = new HealthResult(DateTimeOffset.Now, "https://internal.example/<script>", HealthOutcome.Empty, 13, 200, null, null);
        Require(!HealthReport.Html(dummy, false).Contains("internal.example"), "Address not hidden");
        Require(HealthReport.Html(dummy, true).Contains("&lt;script&gt;"), "Unescaped address");
        Require(HealthReport.Html(dummy, false).Contains("Content-Security-Policy") &&
                !HealthReport.Html(dummy, false).Contains("<script"), "Report is not self-contained");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Require((await ConnectionHealth.CheckAsync("https://127.0.0.1", cancelled.Token)).Outcome == HealthOutcome.Cancelled,
                "Cancel");
        }
        Console.WriteLine($"DLPsimple Client: connection health address, report, and cancellation checks passed ({count}).");
    }
}
