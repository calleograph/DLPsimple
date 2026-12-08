using System.Globalization;
using System.Text.RegularExpressions;

internal static partial class Devices
{
    private static bool ValidateForwardedOperation(string? kind, string category, string source, string action,
        string result, string account, string session, Dictionary<string, string> fields)
    {
        var directoryChange = action is "directory-attribute-value-added" or "directory-attribute-value-removed";
        var usbRecognition = action == "usb-disk-recognized" && source != WindowsAssetAudit.UsbSource;
        var groupChange = kind == "wef" && (action == "group-member-removed" ||
            action == "group-member-added" && result == "success");
        if (!directoryChange && !usbRecognition && !groupChange)
        {
            fields.Remove("directoryAttribute");
            return true;
        }

        if (kind != "wef" || source != "windows-event-forwarding" || result != "success" ||
            fields.GetValueOrDefault("originHost") is not { Length: > 0 and <= 253 } origin ||
            Uri.CheckHostName(origin) != UriHostNameType.Dns ||
            !long.TryParse(fields.GetValueOrDefault("recordId"), NumberStyles.None, CultureInfo.InvariantCulture,
                out var recordId) || recordId <= 0)
            return false;

        string[] allowed;
        if (directoryChange)
        {
            if (category != "directory" || fields.GetValueOrDefault("eventId") != "5136" ||
                fields.GetValueOrDefault("directoryAttribute") is not ("member" or "userAccountControl" or
                    "servicePrincipalName" or "nTSecurityDescriptor") ||
                !IsId(fields.GetValueOrDefault("objectId")) || !IsId(fields.GetValueOrDefault("operationId")) ||
                !Regex.IsMatch(account, @"^S-1-[0-9]+(?:-[0-9]+)+$") ||
                !Regex.IsMatch(session, @"^0x[0-9a-fA-F]{1,16}$"))
                return false;
            allowed = ["eventId", "recordId", "originHost", "directoryAttribute", "objectId", "operationId"];
        }
        else if (usbRecognition)
        {
            if (category != "security" || fields.GetValueOrDefault("eventId") != "6416" ||
                fields.GetValueOrDefault("protocol") != "usbstor" || account.Length != 0 || session.Length != 0)
                return false;
            allowed = ["eventId", "recordId", "originHost", "protocol"];
        }
        else
        {
            var eventId = fields.GetValueOrDefault("eventId");
            if (category != "directory" ||
                (action == "group-member-added" ? eventId is not ("4728" or "4732" or "4756") :
                    eventId is not ("4729" or "4733" or "4757")) ||
                !IsSid(account) || !IsSid(fields.GetValueOrDefault("groupSid")) || !IsSid(fields.GetValueOrDefault("memberSid")) ||
                !Regex.IsMatch(session, @"^0x[0-9a-fA-F]{1,16}$"))
                return false;
            allowed = ["eventId", "recordId", "originHost", "groupSid", "memberSid"];
        }

        foreach (var key in fields.Keys.Where(key => !allowed.Contains(key)).ToArray())
            fields.Remove(key);
        return true;

        static bool IsId(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
        static bool IsSid(string? value) => value is not null && Regex.IsMatch(value, @"^S-1-[0-9]+(?:-[0-9]+)+$");
    }
}
