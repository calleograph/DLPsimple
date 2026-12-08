using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class PostfixDelivery
{
    internal const string Source = "postfix-delivery";

    internal static bool Validate(string? kind, Guid deviceId, Guid eventId, DateTimeOffset occurredAt, string action,
        string result, string account, string session, Dictionary<string, string> fields)
    {
        var outcome = (action, result) switch
        {
            ("relay-accepted", "success") => '2',
            ("relay-bounced", "failure") => '5',
            _ => '\0'
        };
        if (kind != "corporate" || outcome == '\0' || account.Length != 0 || session.Length != 0 ||
            fields.Count != 5 || !fields.TryGetValue("operationId", out var queue) || !Queue().IsMatch(queue) ||
            !fields.TryGetValue("objectId", out var route) || !Route().IsMatch(route) ||
            !fields.TryGetValue("protocol", out var protocol) || protocol is not ("smtp" or "lmtp") ||
            !fields.TryGetValue("eventId", out var dsn) || !Dsn().IsMatch(dsn) || dsn[0] != outcome ||
            !fields.TryGetValue("recordId", out var native) || !Stamp().IsMatch(native) ||
            !DateTimeOffset.TryParseExact(native[..26] + "Z", "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) || time != occurredAt)
            return false;

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes($"{Source}:{deviceId:D}:{native}:{queue}:{protocol}"), digest);
        digest[6] = (byte)((digest[6] & 15) | 128);
        digest[8] = (byte)((digest[8] & 63) | 128);
        return new Guid(digest[..16], bigEndian: true) == eventId;
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9]{4,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Queue();

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Route();

    [GeneratedRegex(@"\A[25]\.[0-9]{1,3}\.[0-9]{1,3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Dsn();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{9}Z\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Stamp();
}
