using System.Globalization;

namespace DLPsimple.Client;

public static class PrintAudit
{
    public const string Channel = "Microsoft-Windows-PrintService/Operational";
    public const string Provider = "Microsoft-Windows-PrintService";
    public const string Source = "windows-print";

    public static ClientEvent? Project(Guid device, long recordId, DateTime utc, string account, string? eventSid,
        string? nativePrinter, string? job, string? pages, ClientPolicy policy)
    {
        if (recordId <= 0 || utc.Kind != DateTimeKind.Utc || account.Length == 0 || eventSid != account ||
            !policy.Allows("print") || nativePrinter is not { Length: > 0 and <= 160 } ||
            policy.Printers?.FirstOrDefault(name => string.Equals(name, nativePrinter, StringComparison.OrdinalIgnoreCase)) is not { } printer ||
            !uint.TryParse(job, NumberStyles.None, CultureInfo.InvariantCulture, out var jobId) || jobId == 0)
            return null;

        var context = new Dictionary<string, string>
        {
            ["eventId"] = "307",
            ["recordId"] = recordId.ToString(CultureInfo.InvariantCulture),
            ["printJobId"] = jobId.ToString(CultureInfo.InvariantCulture),
            ["printer"] = printer
        };
        if (uint.TryParse(pages, NumberStyles.None, CultureInfo.InvariantCulture, out var pageCount) && pageCount > 0)
            context["pages"] = pageCount.ToString(CultureInfo.InvariantCulture);

        return new ClientEvent(WindowsEvents.ReplayId(device, Channel, Provider, 307, recordId, utc),
            utc, "print", Source, account, null, "print-job-completed", "reported", context);
    }
}
