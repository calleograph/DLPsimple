using System.Text.RegularExpressions;

internal static partial class Devices
{
    private const string ExchangeTrackingSource = "exchange-tracking";

    private static bool ValidateExchangeTracking(string source, string action, string result,
        Dictionary<string, string> fields, string? approvedScope)
    {
        var expected = fields.GetValueOrDefault("eventId") switch
        {
            "RECEIVE" => ("mail-received", "received"),
            "SEND" => ("mail-transferred", "transferred"),
            "DELIVER" => ("mail-delivered", "delivered"),
            "DEFER" => ("mail-delivery-deferred", "deferred"),
            "FAIL" => ("mail-delivery-failed", "failed"),
            _ => ("", "")
        };
        if (source != ExchangeTrackingSource || (action, result) != expected ||
            !Guid.TryParseExact(fields.GetValueOrDefault("objectId"), "D", out var correlation) || correlation == Guid.Empty ||
            approvedScope is null || fields.GetValueOrDefault("exchangeScope") != approvedScope)
            return false;

        var eventId = fields["eventId"];
        fields.Clear();
        fields.Add("eventId", eventId);
        fields.Add("objectId", correlation.ToString("D"));
        fields.Add("exchangeScope", approvedScope);
        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex ExchangeScope();
}
