using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class NextcloudActivity
{
    internal const string Source = "nextcloud-activity";

    internal static bool Validate(string? kind, Guid deviceId, Guid eventId, string action, string result,
        string account, string session, Dictionary<string, string> fields)
    {
        if (kind != "corporate" || result != "success" || session.Length != 0 ||
            action is not ("file-created" or "file-changed" or "file-deleted" or "file-restored") ||
            !Account().IsMatch(account) || fields.Count != 2 ||
            !NativeId(fields.GetValueOrDefault("objectId")) ||
            !fields.TryGetValue("operationId", out var native) || !NativeId(native))
            return false;

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes($"{Source}:{deviceId:D}:{native}"), digest);
        digest[6] = (byte)((digest[6] & 15) | 128);
        digest[8] = (byte)((digest[8] & 63) | 128);
        return new Guid(digest[..16], bigEndian: true) == eventId;
    }

    private static bool NativeId(string? value) =>
        value is { Length: > 0 } && value[0] != '0' &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
        id is > 0 and <= 9_007_199_254_740_991L;

    [GeneratedRegex(@"\Anextcloud:[a-zA-Z0-9._@-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Account();
}
