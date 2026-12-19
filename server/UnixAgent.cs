using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class UnixAgent
{
    internal static bool Validate(string? kind, string category, string source, string action, string result,
        string account, string session, JsonElement policy, Dictionary<string, string> fields)
    {
        if (kind is not ("linux" or "macos") || result != "observed" ||
            account.Length is <= 0 or > 160 || account.Any(char.IsControl) || session.Length > 96 ||
            !policy.TryGetProperty("enabled", out var enabled) || !enabled.GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => item.GetString() == category))
            return false;
        var prefix = kind == "linux" ? "linux-" : "macos-";
        if (source == prefix + "preload" || source == prefix + "file")
        {
            if (category != "file" ||
                action is not ("file-opened" or "file-created" or "file-written" or "file-changed" or
                    "file-deleted" or "file-renamed"))
                return false;
            var scopeId = fields.GetValueOrDefault("scopeId") ?? "";
            if (!Regex.IsMatch(scopeId, @"\A[a-z0-9][a-z0-9._-]{0,47}\z") ||
                !PolicyArrayContainsPrefix(policy, "unixPaths", scopeId + "|") ||
                !ValidRelative(fields.GetValueOrDefault("relativePath")))
                return false;
            if (fields.TryGetValue("previousPath", out var previous) && !ValidRelative(previous))
                return false;
            if (fields.TryGetValue("fileSize", out var sizeText) &&
                (!long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0 || size > 1_000_000_000_000_000L))
                return false;
            if (fields.TryGetValue("policyVersion", out var versionText) &&
                (!uint.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version == 0))
                return false;
            if (fields.TryGetValue("application", out var fileApplication) && !ValidApplicationName(fileApplication))
                return false;
            Keep(fields, ["scopeId", "relativePath", "previousPath", "application", "policyVersion", "fileSize"]);
            return true;
        }
        if (source == prefix + "logfile")
        {
            if (category != "file" || action != "log-changed" ||
                fields.GetValueOrDefault("logPath") is not { Length: > 0 and <= 240 } logPath ||
                !logPath.StartsWith('/') || logPath.Any(char.IsControl) ||
                !PolicyArrayContains(policy, "unixLogPaths", logPath))
                return false;
            if (fields.TryGetValue("logLine", out var line) &&
                (line.Length > 240 || line.Any(character => char.IsControl(character) && character is not '\t')))
                return false;
            if (fields.TryGetValue("application", out var application) && !ValidApplicationName(application))
                return false;
            Keep(fields, ["logPath", "logLine", "application"]);
            return true;
        }
        if (source == prefix + "window")
        {
            if (category != "application" || action is not ("foreground-observed" or "foreground-entered") ||
                fields.GetValueOrDefault("application") is not { Length: > 0 and <= 160 } application ||
                !ValidApplicationName(application) ||
                fields.GetValueOrDefault("wmClass") is not { Length: > 0 and <= 160 } wmClass ||
                !Regex.IsMatch(wmClass, @"\A[A-Za-z0-9][A-Za-z0-9 ._+:-]{0,159}\z"))
                return false;
            if (!PolicyAllowsApplication(policy, application) || PolicyExcluded(policy, application) ||
                PolicyExcluded(policy, wmClass))
                return false;
            Keep(fields, ["application", "wmClass"]);
            return true;
        }
        if (source == prefix + "tty")
        {
            if (category != "process" || action != "command-observed" ||
                fields.GetValueOrDefault("application") is not { Length: > 0 and <= 64 } ttyApp ||
                !Regex.IsMatch(ttyApp, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z") ||
                fields.GetValueOrDefault("tty") is not { Length: > 0 and <= 96 } tty ||
                !Regex.IsMatch(tty, @"\A[A-Za-z0-9][A-Za-z0-9._/:-]{0,95}\z"))
                return false;
            if (fields.TryGetValue("commandText", out var command) &&
                (command.Length is 0 or > 4096 || command.Any(character => char.IsControl(character) &&
                    character is not ('\n' or '\r' or '\t' or '\b'))))
                return false;
            Keep(fields, ["application", "tty", "commandText"]);
            return true;
        }
        if (source == prefix + "clipboard")
        {
            if (category != "clipboard" || action != "text-copied" ||
                fields.GetValueOrDefault("application") is not { Length: > 0 and <= 160 } app ||
                !ValidApplicationName(app) ||
                fields.GetValueOrDefault("clipboardText") is not { Length: > 0 and <= 4096 } text ||
                text.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                return false;
            Keep(fields, ["application", "clipboardText"]);
            return true;
        }
        if (source == prefix + "session")
        {
            if (category != "session" || action is not ("session-started" or "session-ended"))
                return false;
            if (fields.TryGetValue("application", out var sessionApp) && !ValidApplicationName(sessionApp))
                return false;
            Keep(fields, ["application"]);
            return true;
        }
        return false;
    }

    internal static void Keep(Dictionary<string, string> fields, string[] allowed)
    {
        foreach (var key in fields.Keys.Where(key => !allowed.Contains(key)).ToArray())
            fields.Remove(key);
    }

    private static bool ValidApplicationName(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9_][A-Za-z0-9 ._+-]{0,159}\z");

    private static bool ValidRelative(string? value) =>
        value is { Length: > 0 and <= 1024 } && !value.StartsWith('/') && !value.Any(char.IsControl) &&
        !value.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Length > 255 ||
            segment.Trim().Length != segment.Length);

    private static bool PolicyAllowsApplication(JsonElement policy, string application)
    {
        if (!policy.TryGetProperty("applications", out var apps) || apps.ValueKind != JsonValueKind.Array)
            return true;
        return apps.EnumerateArray().Any(item => item.GetString() is { } value &&
            (value == "*" || string.Equals(value, application, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool PolicyExcluded(JsonElement policy, string value) =>
        policy.TryGetProperty("unixExcludedApplications", out var excluded) && excluded.ValueKind == JsonValueKind.Array &&
        excluded.EnumerateArray().Any(item => item.GetString() is { } entry &&
            string.Equals(entry, value, StringComparison.OrdinalIgnoreCase));

    private static bool PolicyArrayContains(JsonElement policy, string name, string value) =>
        policy.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array &&
        items.EnumerateArray().Any(item => item.GetString() == value);

    private static bool PolicyArrayContainsPrefix(JsonElement policy, string name, string prefix) =>
        policy.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array &&
        items.EnumerateArray().Any(item => item.GetString()?.StartsWith(prefix, StringComparison.Ordinal) == true);
}
