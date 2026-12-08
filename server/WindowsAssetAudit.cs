using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DLPsimple.AuditProtocol;

internal static class WindowsAssetAudit
{
    private const string FileSource = "windows-file-audit";
    internal const string UsbSource = "windows-usb-audit";
    private static readonly string[] FileFields =
        ["eventId", "recordId", "scopeId", "relativePath", "accessMask", "application", "policyVersion"];
    private static readonly string[] UsbFields = ["eventId", "recordId", "protocol"];

    internal static bool Validate(string? kind, string category, string source, string action, string result,
        string account, string session, JsonElement policy, HashSet<string?> apps, Dictionary<string, string> fields)
    {
        var files = source == FileSource || kind == "windows" && category == "file" ||
            action is "file-read" or "file-written" or "file-read-written" or "file-access-denied";
        var usb = source == UsbSource || category == "usb";
        if (!files && !usb)
        {
            fields.Remove("scopeId");
            fields.Remove("relativePath");
            fields.Remove("accessMask");
            return true;
        }

        if (kind != "windows" || files && usb ||
            !long.TryParse(fields.GetValueOrDefault("recordId"), NumberStyles.None, CultureInfo.InvariantCulture,
                out var recordId) || recordId <= 0)
            return false;
        var eventId = fields.GetValueOrDefault("eventId");
        if (usb)
        {
            if (source != UsbSource || category != "usb" || action != "usb-disk-recognized" ||
                eventId != "6416" || result != "success" || account.Length != 0 || session.Length != 0 ||
                fields.GetValueOrDefault("protocol") != "usbstor")
                return false;
            Keep(UsbFields);
            return true;
        }

        var accessMask = fields.GetValueOrDefault("accessMask");
        if (source != FileSource || category != "file" || eventId is not ("4656" or "4663") ||
            result != (eventId == "4656" ? "failure" : "success") ||
            !Regex.IsMatch(account, @"^S-1-[0-9]+(?:-[0-9]+)+$") ||
            !Regex.IsMatch(session, @"^0x[0-9a-f]{1,16}$") || session.AsSpan(2).IndexOfAnyExcept('0') < 0 ||
            accessMask is not ['0', 'x', >= '1' and <= '7'] ||
            action != WindowsFileScope.Action(eventId == "4656" ? 4656 : 4663, (uint)(accessMask[2] - '0')) ||
            !WindowsFileScope.IsRelativePath(fields.GetValueOrDefault("relativePath")) ||
            fields.GetValueOrDefault("policyVersion") != policy.GetProperty("version").GetInt32().ToString(CultureInfo.InvariantCulture) ||
            fields.GetValueOrDefault("scopeId") is not { Length: > 0 and <= 48 } id ||
            !policy.GetProperty("fileScopes").EnumerateArray().Any(item => item.GetString()!.StartsWith(id + "|", StringComparison.Ordinal)))
            return false;
        if (fields.TryGetValue("application", out var application) && !apps.Contains(application))
            fields.Remove("application");
        Keep(FileFields);
        return true;

        void Keep(string[] allowed)
        {
            foreach (var key in fields.Keys.Where(key => !allowed.Contains(key)).ToArray())
                fields.Remove(key);
        }
    }
}
