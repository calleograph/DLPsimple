using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DLPsimple.AuditProtocol;

internal static class WindowsAssetAudit
{
    private const string FileSource = "windows-file-audit";
    private const string FileOpsSource = "windows-file-ops";
    internal const string UsbSource = "windows-usb-audit";
    internal const string UsbDeviceSource = "windows-usb-device";
    internal const string UsbControlSource = "windows-usb-control";
    private static readonly string[] FileFields =
        ["eventId", "recordId", "scopeId", "relativePath", "accessMask", "application", "policyVersion"];
    private static readonly string[] InitiatorFields = ["initiatorPid", "initiatorApplication", "initiatorSource"];
    private static readonly string[] FileOpsFields = ["scopeId", "relativePath", "previousPath", "application",
        "policyVersion", "shadowId", "sha256", "fileName", "fileSize", "mediaType", "shadowTruncated",
        .. InitiatorFields];
    private static readonly string[] UsbFields = ["eventId", "recordId", "protocol"];
    private static readonly string[] UsbDeviceFields = ["mountPoint", "volumeLabel", "fileSystem", "volumeSerial"];
    private static readonly string[] UsbControlFields = ["deviceClass", "deviceInstanceId", "volumeSerial",
        "hardwareSerial", "vidPid", "mountPoint", "volumeLabel", "fileSystem", "totalBytes", "usbPolicyMode",
        "usbDecision"];
    private static readonly string[] UsbControlCopyFields = [.. UsbControlFields, "relativePath", "fileName",
        "fileSize", "mediaType", .. InitiatorFields];
    private static readonly string[] UsbControlBlockedFields = [.. UsbControlFields, "relativePath", "fileName",
        .. InitiatorFields];
    private static readonly string[] UsbControlMassFields = [.. UsbControlFields, "fileCount", "windowSeconds", .. InitiatorFields];

    internal static bool ValidateUsbControl(string category, string action, string result, string account,
        string session, JsonElement policy, Dictionary<string, string> fields)
    {
        var mount = action is "usb-volume-mounted" or "usb-volume-unmounted";
        var enforcement = action is "usb-device-blocked" or "usb-device-readonly";
        var copy = action == "usb-file-copied";
        var blockedWrite = action == "usb-write-blocked";
        var massCopy = action == "usb-mass-copy";
        if (category != "usb" || result != "observed" || !Devices.IsSid(account) ||
            session is not { Length: > 0 and <= 32 } || !session.All(char.IsAsciiDigit) ||
            (!mount && !enforcement && !copy && !blockedWrite && !massCopy))
            return false;
        if (fields.GetValueOrDefault("deviceClass") is not ("flash" or "external-disk" or "cd-dvd" or "mtp" or "unknown") ||
            fields.GetValueOrDefault("deviceInstanceId") is not { Length: > 0 and <= 300 } instanceId ||
            instanceId.Any(char.IsControl) ||
            fields.GetValueOrDefault("volumeSerial") is not { Length: > 0 and <= 120 } serial ||
            serial.Any(char.IsControl) ||
            fields.GetValueOrDefault("usbPolicyMode") is not ("monitor" or "block" or "readonly") ||
            fields.GetValueOrDefault("usbDecision") is not ("allowed" or "blocked" or "readonly" or "monitored"))
            return false;
        if (fields.TryGetValue("vidPid", out var vidPid) && !Regex.IsMatch(vidPid, @"\AVID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4}\z"))
            return false;
        if (fields.TryGetValue("hardwareSerial", out var hardware) && (hardware.Length > 120 || hardware.Any(char.IsControl)))
            return false;
        if (fields.TryGetValue("mountPoint", out var mountPoint) && mountPoint.Length > 0 &&
            (mountPoint is not { Length: 2 or 3 } || !Regex.IsMatch(mountPoint, @"\A[A-Za-z]:\\?\z")))
            return false;
        if (fields.TryGetValue("volumeLabel", out var label) && (label.Length > 64 || label.Any(char.IsControl)))
            return false;
        if (fields.TryGetValue("fileSystem", out var fileSystem) && (fileSystem.Length > 16 || fileSystem.Any(char.IsControl)))
            return false;
        if (fields.TryGetValue("totalBytes", out var total) &&
            (!ulong.TryParse(total, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes > 10_000_000_000_000_000UL))
            return false;
        if (enforcement)
        {
            if (!policy.TryGetProperty("usbControlEnabled", out var enabled) || !enabled.GetBoolean())
                return false;
            if (action == "usb-device-blocked" &&
                (fields.GetValueOrDefault("usbPolicyMode") != "block" || fields.GetValueOrDefault("usbDecision") != "blocked"))
                return false;
            if (action == "usb-device-readonly" &&
                (fields.GetValueOrDefault("usbPolicyMode") != "readonly" || fields.GetValueOrDefault("usbDecision") != "readonly"))
                return false;
        }
        if (massCopy)
        {
            if (!policy.TryGetProperty("usbMassCopyEnabled", out var massEnabled) || !massEnabled.GetBoolean() ||
                !int.TryParse(fields.GetValueOrDefault("fileCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var fileCount) ||
                fileCount < 2 || fileCount > 100000 ||
                !int.TryParse(fields.GetValueOrDefault("windowSeconds"), NumberStyles.None, CultureInfo.InvariantCulture, out var window) ||
                window is < 10 or > 3600 ||
                !policy.TryGetProperty("usbMassCopyFiles", out var thresholdValue) ||
                fileCount < thresholdValue.GetInt32() ||
                !ValidateInitiator(fields))
                return false;
            Keep(UsbControlMassFields);
            return true;
        }
        if (copy || blockedWrite)
        {
            if (!WindowsFileScope.IsRelativePath(fields.GetValueOrDefault("relativePath")) ||
                fields.GetValueOrDefault("fileName") is not { Length: > 0 and <= 160 } name ||
                name.Any(character => char.IsControl(character) || character is '/' or '\\' or ':') ||
                blockedWrite && (fields.GetValueOrDefault("usbDecision") is not ("blocked" or "readonly") ||
                    fields.GetValueOrDefault("initiatorSource") is not ("etw" or "active-user-fallback")) ||
                !ValidateInitiator(fields))
                return false;
            if (copy)
            {
                if (fields.GetValueOrDefault("fileSize") is not { Length: > 0 and <= 12 } sizeText ||
                    !long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size <= 0 ||
                    fields.GetValueOrDefault("mediaType") is not { Length: > 0 and <= 128 } media ||
                    !Regex.IsMatch(media, @"\A[A-Za-z0-9][A-Za-z0-9.+-]*/[A-Za-z0-9][A-Za-z0-9.+-]*\z"))
                    return false;
                Keep(UsbControlCopyFields);
            }
            else
                Keep(UsbControlBlockedFields);
            return true;
        }
        Keep(UsbControlFields);
        return true;

        void Keep(string[] allowed)
        {
            foreach (var key in fields.Keys.Where(key => !allowed.Contains(key)).ToArray())
                fields.Remove(key);
        }
    }

    internal static bool ValidateInitiator(Dictionary<string, string> fields)
    {
        var present = fields.Keys.Any(key => key is "initiatorPid" or "initiatorApplication" or "initiatorSource");
        if (!present)
            return true;
        if (fields.GetValueOrDefault("initiatorSource") is not ("etw" or "print-owner" or "active-user-fallback"))
            return false;
        if (fields.GetValueOrDefault("initiatorSource") != "etw")
            return !fields.ContainsKey("initiatorPid") && !fields.ContainsKey("initiatorApplication");
        if (fields.GetValueOrDefault("initiatorPid") is not { Length: > 0 and <= 10 } pidText ||
            !uint.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 4)
            return false;
        return !fields.TryGetValue("initiatorApplication", out var application) ||
            application is { Length: > 0 and <= 100 } &&
            Regex.IsMatch(application, @"\A[a-z0-9][a-z0-9 ._-]{0,95}\.exe\z");
    }

    internal static bool ValidateShadowFields(Dictionary<string, string> fields, bool require)
    {
        if (!fields.Keys.Any(key => key is "shadowId" or "sha256" or "mediaType" or "shadowTruncated"))
            return !require;
        if (!Guid.TryParseExact(fields.GetValueOrDefault("shadowId"), "D", out var shadowId) || shadowId == Guid.Empty ||
            fields.GetValueOrDefault("sha256") is not { Length: 64 } hash || !hash.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            fields.GetValueOrDefault("fileName") is not { Length: > 0 and <= 160 } name || name is "." or ".." ||
            name.Any(character => char.IsControl(character) || character is '/' or '\\' || character == ':') ||
            fields.GetValueOrDefault("fileSize") is not { Length: > 0 and <= 12 } sizeText ||
            !long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size <= 0 ||
            fields.GetValueOrDefault("mediaType") is not { Length: > 0 and <= 128 } media ||
            !Regex.IsMatch(media, @"\A[A-Za-z0-9][A-Za-z0-9.+-]*/[A-Za-z0-9][A-Za-z0-9.+-]*\z") ||
            fields.GetValueOrDefault("shadowTruncated") is not ("true" or "false"))
            return false;
        return true;
    }

    internal static bool Validate(string? kind, string category, string source, string action, string result,
        string account, string session, JsonElement policy, HashSet<string?> apps, Dictionary<string, string> fields)
    {
        if (kind is "linux" or "macos")
            return true;
        if (category is "video" or "camera" or "microphone" ||
            source is "windows-video" or "windows-camera" or "windows-microphone")
            return Recordings.ValidateEvent(kind, category, source, action, result, account, session, policy, fields);
        if (source == UsbControlSource)
            return true;
        if (source == FileOpsSource)
        {
            if (kind != "windows" || category != "file" ||
                action is not ("file-created" or "file-changed" or "file-deleted" or "file-renamed" or "file-copied" or "file-moved") ||
                result != "observed" || !Devices.IsSid(account) || !ValidSession(session) ||
                !WindowsFileScope.IsRelativePath(fields.GetValueOrDefault("relativePath")) ||
                fields.GetValueOrDefault("policyVersion") != policy.GetProperty("version").GetInt32().ToString(CultureInfo.InvariantCulture) ||
                fields.GetValueOrDefault("scopeId") is not { Length: > 0 and <= 48 } scopeId ||
                !policy.GetProperty("fileScopes").EnumerateArray().Any(item => item.GetString()!.StartsWith(scopeId + "|", StringComparison.Ordinal)))
                return false;
            if (fields.TryGetValue("previousPath", out var previous) && !WindowsFileScope.IsRelativePath(previous))
                return false;
            if (fields.TryGetValue("application", out var fileApplication) && !apps.Contains(fileApplication))
                fields.Remove("application");
            if (!ValidateShadowFields(fields, require: false) || !ValidateInitiator(fields))
                return false;
            if (fields.ContainsKey("shadowId") &&
                (!policy.TryGetProperty("fileShadowCopyEnabled", out var fileEnabled) || !fileEnabled.GetBoolean()))
                return false;
            Keep(FileOpsFields);
            return true;
        }
        if (source == UsbDeviceSource)
        {
            if (kind != "windows" || category != "usb" || action is not ("usb-volume-mounted" or "usb-volume-unmounted") ||
                result != "observed" || !Devices.IsSid(account) || !ValidSession(session) ||
                fields.GetValueOrDefault("mountPoint") is not { Length: 2 or 3 } point ||
                !Regex.IsMatch(point, @"\A[A-Za-z]:\\?\z") ||
                fields.TryGetValue("volumeLabel", out var label) && (label.Length > 64 || label.Any(char.IsControl)) ||
                fields.TryGetValue("fileSystem", out var fileSystem) && (fileSystem.Length > 16 || fileSystem.Any(char.IsControl)) ||
                fields.TryGetValue("volumeSerial", out var serial) && !Regex.IsMatch(serial, @"\A[0-9a-fA-F]{1,16}\z"))
                return false;
            Keep(UsbDeviceFields);
            return true;
        }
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

        static bool ValidSession(string value) =>
            value is { Length: > 0 and <= 32 } && value.All(char.IsAsciiDigit);
    }
}
