using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class NextcloudOperations
{
    internal const string Talk = "nextcloud-talk";
    internal const string Search = "nextcloud-files-search";

    internal static bool Validate(string? kind, Guid deviceId, Guid eventId, string source, string action, string result,
        string account, string session, Dictionary<string, string> fields)
    {
        if (kind != "corporate" || result != "success" || session.Length != 0 || !Account().IsMatch(account) ||
            !fields.TryGetValue("operationId", out var native) || !fields.TryGetValue("objectId", out var target))
            return false;

        if (source == Talk)
        {
            if (action != "message-posted" || !NativeId(native) || !NativeId(target) ||
                !fields.TryGetValue("appLabel", out var room) || !Code().IsMatch(room) ||
                !AllowedContent(fields, "messageText", 3))
                return false;
        }
        else if (source != Search || action != "search-executed" || !RequestId().IsMatch(native) ||
                 !Code().IsMatch(target) || !fields.TryGetValue("actionId", out var preset) || !Code().IsMatch(preset) ||
                 !int.TryParse(fields.GetValueOrDefault("resultCount"), NumberStyles.None, CultureInfo.InvariantCulture,
                     out var count) || count is < 0 or > 20 || !AllowedContent(fields, "searchQuery", 4))
        {
            return false;
        }

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes($"{source}:{deviceId:D}:{native}"), digest);
        digest[6] = (byte)((digest[6] & 15) | 128);
        digest[8] = (byte)((digest[8] & 63) | 128);
        return new Guid(digest[..16], bigEndian: true) == eventId;
    }

    private static bool AllowedContent(Dictionary<string, string> fields, string optional, int required) =>
        fields.TryGetValue(optional, out var text)
            ? fields.Count == required + 1 && text.Length is >= 1 and <= 160 && text.Trim() == text &&
                text.All(ch => !char.IsControl(ch))
            : fields.Count == required;

    private static bool NativeId(string value) =>
        value.Length > 0 && value[0] != '0' &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
        id is > 0 and <= 9_007_199_254_740_991L;

    [GeneratedRegex(@"\Anextcloud:[a-zA-Z0-9._@-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Account();

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Code();

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequestId();
}
