namespace DLPsimple.Client;

public static class UsbPolicy
{
    public static string Mode(ClientPolicy policy) =>
        !policy.Allows("usb") ? "disabled" :
        !policy.UsbControlEnabled ? "monitor" :
        policy.UsbControlMode is "block" or "readonly" ? policy.UsbControlMode : "monitor";

    public static string Status(ClientPolicy policy) => Mode(policy) switch
    {
        "disabled" => "disabled",
        "block" => "blocking",
        "readonly" => "readonly",
        _ => "monitor"
    };

    public static (string Decision, string PolicyMode) Decide(ClientPolicy policy, string deviceClass,
        string deviceInstanceId, string vidPid, string hardwareSerial, IReadOnlyCollection<string> volumeSerials,
        bool userExcepted)
    {
        var mode = Mode(policy);
        if (mode == "disabled")
            return ("monitored", "monitor");
        if (deviceClass is "cd-dvd" or "mtp")
            return ("monitored", mode);
        var decision = mode switch { "block" => "blocked", "readonly" => "readonly", _ => "monitored" };
        if (policy.UsbControlEnabled && policy.UsbMediaRules is { Length: > 0 } rules)
        {
            var matched = rules.Where(rule => MatchesSerial(rule.Serial, hardwareSerial, volumeSerials) ||
                MatchesSerial(rule.HardwareSerial, hardwareSerial, volumeSerials)).ToArray();
            if (matched.Any(rule => rule.Mode == "block")) decision = "blocked";
            else if (matched.Any(rule => rule.Mode == "readonly")) decision = "readonly";
            else if (matched.Any(rule => rule.Mode == "allow")) decision = "allowed";
        }
        if (decision is "blocked" or "readonly")
        {
            if (userExcepted || AllowedByList(policy, deviceClass, deviceInstanceId, vidPid, hardwareSerial, volumeSerials))
                decision = "allowed";
        }
        var policyMode = decision switch
        {
            "blocked" => "block",
            "readonly" => "readonly",
            _ => mode
        };
        if (decision is "allowed" && policyMode == "monitor")
            decision = "monitored";
        return (decision, policyMode);
    }

    public static bool AllowedByList(ClientPolicy policy, string deviceClass, string deviceInstanceId,
        string vidPid, string hardwareSerial, IReadOnlyCollection<string> volumeSerials)
    {
        var devices = policy.UsbAllowedDevices ?? [];
        var classes = policy.UsbAllowedClasses ?? [];
        if (devices.Length == 0 && classes.Length == 0)
            return false;
        if (classes.Contains(deviceClass, StringComparer.OrdinalIgnoreCase))
            return true;
        foreach (var entry in devices)
        {
            if (string.IsNullOrWhiteSpace(entry))
                continue;
            if (entry.StartsWith("vid:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = entry[4..].Split(':');
                if (parts.Length == 2 && vidPid.Length > 0 &&
                    string.Equals(vidPid, $"VID_{parts[0].ToUpperInvariant()}&PID_{parts[1].ToUpperInvariant()}",
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (entry.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                if (entry.Length > 3 && deviceInstanceId.StartsWith(entry[3..], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (MatchesSerial(entry, hardwareSerial, volumeSerials))
                return true;
        }
        return false;
    }

    public static bool MatchesSerial(string? value, string hardwareSerial, IReadOnlyCollection<string> volumeSerials)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var expected = value.Trim();
        if (hardwareSerial.Length > 0 &&
            string.Equals(hardwareSerial.Trim(), expected, StringComparison.OrdinalIgnoreCase))
            return true;
        return volumeSerials.Any(serial => string.Equals(serial, expected, StringComparison.OrdinalIgnoreCase));
    }
}
