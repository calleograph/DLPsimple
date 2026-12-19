using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class NetworkChannels
{
    internal static readonly string[] Services =
        ["http", "https", "smtp", "imap", "pop3", "ftp", "dns", "proxy", "vpn", "p2p", "other"];
    internal static readonly string[] QueryTypes =
        ["A", "AAAA", "CNAME", "MX", "NS", "PTR", "SRV", "TXT", "HTTPS", "SVCB", "SOA", "CAA", "NAPTR", "DS", "TLSA", "ANY", "OTHER"];
    internal static readonly string[] MailDirections = ["incoming", "outgoing", "draft"];
    internal static readonly string[] MailProtocols = ["local-store", "imap", "pop3", "smtp", "mapi", "exchange", "web"];
    private static readonly string[] ConnectionFields =
        ["protocol", "application", "processId", "remoteAddress", "remotePort", "localPort", "networkService"];
    private static readonly string[] DnsFields = ["domain", "queryType"];
    private static readonly string[] MailFields =
        ["application", "direction", "protocol", "subject", "sender", "recipients", "messageText", "attachmentCount", "attachmentNames"];
    private static readonly string[] BrowserPageFields = ["pageUrl"];
    private static readonly string[] BrowserRequestFields =
        ["requestUrl", "requestStatus", "requestType", "requestMethod", "requestError"];
    private static readonly string[] BrowserDownloadFields = ["requestUrl", "fileName", "fileSize", "mediaType"];
    private static readonly string[] BrowserUploadFields = ["pageUrl", "fileName", "fileSize", "mediaType"];
    private static readonly string[] BrowserFormFields = ["pageUrl", "formAction", "formMethod", "formFieldCount", "formFields"];
    private static readonly string[] MessengerFields =
        ["pageUrl", "service", "direction", "messageText", "recipients", "attachmentCount", "attachmentNames"];
    private static readonly string[] BrowserAllowedFields =
        [.. BrowserPageFields, .. BrowserRequestFields, .. BrowserDownloadFields.Except(["requestUrl"]),
         "formAction", "formMethod", "formFieldCount", "formFields", "service", "direction", "messageText",
         "recipients", "attachmentCount", "attachmentNames"];

    internal static bool ValidateWindows(string category, string source, string action, string result,
        string account, string session, Dictionary<string, string> fields, JsonElement policy)
    {
        if (!Devices.IsSid(account) || session is not { Length: > 0 and <= 32 } || !session.All(char.IsAsciiDigit))
            return false;
        if (category == "network")
        {
            if (source != "windows-network" || result != "observed")
                return false;
            if (action == "connection-opened")
            {
                if (fields.GetValueOrDefault("protocol") is not ("tcp" or "udp") ||
                    fields.GetValueOrDefault("application") is not { Length: > 0 and <= 100 } application ||
                    !Regex.IsMatch(application, @"\A[a-z0-9][a-z0-9 ._-]{0,95}\.exe\z") ||
                    fields.GetValueOrDefault("processId") is not { Length: > 0 and <= 10 } pid ||
                    !uint.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
                    processId == 0 ||
                    fields.GetValueOrDefault("remoteAddress") is not { Length: > 0 and <= 64 } remote ||
                    !IPAddress.TryParse(remote, out var address) ||
                    IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                    !ValidPort(fields.GetValueOrDefault("remotePort")) ||
                    !ValidPort(fields.GetValueOrDefault("localPort")) ||
                    fields.GetValueOrDefault("networkService") is not { } service ||
                    !Services.Contains(service) ||
                    IsExcludedApplication(policy, application))
                    return false;
                Keep(fields, ConnectionFields);
                return true;
            }
            if (action == "udp-endpoint-observed")
            {
                if (fields.GetValueOrDefault("protocol") != "udp" ||
                    fields.GetValueOrDefault("application") is not { Length: > 0 and <= 100 } udpApplication ||
                    !Regex.IsMatch(udpApplication, @"\A[a-z0-9][a-z0-9 ._-]{0,95}\.exe\z") ||
                    fields.GetValueOrDefault("processId") is not { Length: > 0 and <= 10 } udpPid ||
                    !uint.TryParse(udpPid, NumberStyles.None, CultureInfo.InvariantCulture, out var udpProcess) ||
                    udpProcess == 0 ||
                    fields.GetValueOrDefault("localAddress") is not { Length: > 0 and <= 64 } local ||
                    !IPAddress.TryParse(local, out _) ||
                    !ValidPort(fields.GetValueOrDefault("localPort")) ||
                    fields.GetValueOrDefault("networkService") is not { } udpService ||
                    !Services.Contains(udpService) || IsExcludedApplication(policy, udpApplication))
                    return false;
                Keep(fields, ["protocol", "application", "processId", "localAddress", "localPort", "networkService"]);
                return true;
            }
            if (action == "dns-query")
            {
                if (fields.GetValueOrDefault("domain") is not { Length: > 0 and <= 253 } domain ||
                    !ValidDnsName(domain) || fields.GetValueOrDefault("queryType") is not { } queryType ||
                    !QueryTypes.Contains(queryType) || IsExcludedDomain(policy, domain))
                    return false;
                fields["domain"] = domain.ToLowerInvariant();
                Keep(fields, DnsFields);
                return true;
            }
            return false;
        }
        if (category == "mail")
        {
            if (source != "windows-mail" || action != "mail-message" || result != "observed")
                return false;
            if (fields.GetValueOrDefault("application") is not { Length: > 0 and <= 100 } mailApp ||
                !Regex.IsMatch(mailApp, @"\A[a-z0-9][a-z0-9 ._-]{0,95}\.exe\z") ||
                fields.GetValueOrDefault("direction") is not { } direction || !MailDirections.Contains(direction) ||
                fields.GetValueOrDefault("protocol") is not { } protocol || !MailProtocols.Contains(protocol))
                return false;
            if (fields.TryGetValue("sender", out var sender) && !SafeText(sender, 320))
                return false;
            if (fields.TryGetValue("recipients", out var recipients) && !SafeText(recipients, 1000))
                return false;
            if (fields.TryGetValue("subject", out var subject) && !SafeText(subject, 500))
                return false;
            if (fields.TryGetValue("messageText", out var body) && !SafeBody(body))
                return false;
            if (!fields.ContainsKey("subject") && !fields.ContainsKey("messageText"))
                return false;
            if (fields.TryGetValue("attachmentCount", out var count) &&
                (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var attachments) ||
                 attachments is < 0 or > 100))
                return false;
            if (fields.TryGetValue("attachmentNames", out var names) && !SafeText(names, 1000))
                return false;
            if (fields.ContainsKey("attachmentNames") &&
                (!fields.TryGetValue("attachmentCount", out var attachmentCount) ||
                 !int.TryParse(attachmentCount, NumberStyles.None, CultureInfo.InvariantCulture, out var attachmentValue) ||
                 attachmentValue <= 0))
                return false;
            Keep(fields, MailFields);
            return true;
        }
        return false;
    }

    internal static bool ValidateBrowser(string category, string source, string action, string result,
        Dictionary<string, string> fields, JsonElement policy)
    {
        if (category == "browser" && (action is "page-opened" or "request-completed"))
            return true; // Legacy field, source and result checks stay in Devices.Ingest.
        if (source != "managed-browser")
            return false;
        if (category == "browser")
        {
            if (result != "observed")
                return false;
            if (action == "file-downloaded")
            {
                if (fields.GetValueOrDefault("requestUrl") is not { Length: > 0 and <= 2048 } ||
                    fields.GetValueOrDefault("fileName") is not { Length: > 0 and <= 200 } name || !SafeFileName(name) ||
                    (fields.TryGetValue("fileSize", out var size) && !NonNegative(size, 10_000_000_000_000_000UL)) ||
                    (fields.TryGetValue("mediaType", out var media) && !ValidMime(media)))
                    return false;
                Keep(fields, BrowserDownloadFields);
                return true;
            }
            if (action == "file-uploaded")
            {
                if (fields.GetValueOrDefault("pageUrl") is not { Length: > 0 and <= 2048 } ||
                    fields.GetValueOrDefault("fileName") is not { Length: > 0 and <= 200 } name || !SafeFileName(name) ||
                    (fields.TryGetValue("fileSize", out var size) && !NonNegative(size, 10_000_000_000_000_000UL)) ||
                    (fields.TryGetValue("mediaType", out var media) && !ValidMime(media)))
                    return false;
                Keep(fields, BrowserUploadFields);
                return true;
            }
            if (action == "form-submitted")
            {
                if (fields.GetValueOrDefault("pageUrl") is not { Length: > 0 and <= 2048 } ||
                    fields.GetValueOrDefault("formAction") is not { Length: > 0 and <= 2048 } ||
                    fields.GetValueOrDefault("formMethod") is not ("GET" or "POST") ||
                    fields.GetValueOrDefault("formFieldCount") is not { Length: > 0 and <= 4 } countText ||
                    !int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                    count is < 0 or > 500 ||
                    (fields.TryGetValue("formFields", out var types) &&
                     (types.Length > 300 || !Regex.IsMatch(types, @"\A[a-z,]{1,300}\z"))))
                    return false;
                Keep(fields, BrowserFormFields);
                return true;
            }
            return false;
        }
        if (category == "messenger")
        {
            if (action != "messenger-message" || result != "observed")
                return false;
            if (fields.GetValueOrDefault("pageUrl") is not { Length: > 0 and <= 2048 } page ||
                !Uri.TryCreate(page, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                !HostAllowed(policy, uri.Host) ||
                fields.GetValueOrDefault("service") is not { Length: > 0 and <= 253 } service ||
                !ValidHost(service) ||
                fields.GetValueOrDefault("direction") is not ("incoming" or "outgoing") ||
                fields.GetValueOrDefault("messageText") is not { } body || !SafeBody(body))
                return false;
            if (fields.TryGetValue("recipients", out var recipients) && !SafeText(recipients, 500))
                return false;
            if (fields.TryGetValue("attachmentCount", out var attachmentText) &&
                (!int.TryParse(attachmentText, NumberStyles.None, CultureInfo.InvariantCulture, out var attachments) ||
                 attachments is < 0 or > 100))
                return false;
            if (fields.TryGetValue("attachmentNames", out var names) && !SafeText(names, 1000))
                return false;
            if (fields.ContainsKey("attachmentNames") &&
                (!fields.TryGetValue("attachmentCount", out var attachmentCount) ||
                 !int.TryParse(attachmentCount, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0))
                return false;
            fields["service"] = service.ToLowerInvariant();
            Keep(fields, MessengerFields);
            return true;
        }
        return false;
    }

    internal static bool IsExcludedApplication(JsonElement policy, string application)
    {
        if (!policy.TryGetProperty("networkExcludedApplications", out var excluded) || excluded.ValueKind != JsonValueKind.Array)
            return false;
        return excluded.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
            string.Equals(item.GetString(), application, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsExcludedDomain(JsonElement policy, string host)
    {
        if (!policy.TryGetProperty("networkExcludedDomains", out var excluded) || excluded.ValueKind != JsonValueKind.Array)
            return false;
        return excluded.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
            HostMatches(item.GetString(), host));
    }

    internal static bool HostAllowed(JsonElement policy, string host)
    {
        if (!policy.TryGetProperty("webCommunicationHosts", out var hosts) || hosts.ValueKind != JsonValueKind.Array)
            return false;
        return hosts.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
            HostMatches(item.GetString(), host));
    }

    internal static bool HostMatches(string? entry, string host)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;
        var suffix = entry.Trim().TrimStart('*', '.').TrimEnd('.').ToLowerInvariant();
        var target = host.Trim().TrimEnd('.').ToLowerInvariant();
        return suffix.Length > 0 && (target == suffix || target.EndsWith("." + suffix, StringComparison.Ordinal));
    }

    internal static bool ValidHost(string value) =>
        value.Length is > 0 and <= 253 && !value.Contains("..", StringComparison.Ordinal) &&
        value.Split('.').All(label => label.Length is > 0 and <= 63 &&
            (char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) ||
             label.Length == 1) &&
            label.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')) && !value.Any(char.IsControl);

    private static bool ValidDnsName(string value) =>
        value.Split('.').All(label => label.Length is > 0 and <= 63 &&
            label.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) &&
        !value.Any(char.IsControl);

    private static bool ValidPort(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535;

    private static bool NonNegative(string value, ulong maximum) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed <= maximum;

    private static bool SafeFileName(string value) =>
        value is not "." and not ".." && !value.Any(character => char.IsControl(character) || character is '/' or '\\' or ':');

    private static bool ValidMime(string value) =>
        value.Length is > 0 and <= 128 && Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9.+-]*/[A-Za-z0-9][A-Za-z0-9.+-]*\z");

    private static bool SafeText(string value, int maximum) =>
        value.Length <= maximum && !value.Any(char.IsControl);

    private static bool SafeBody(string value) =>
        value.Length is > 0 and <= 4096 &&
        !value.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t'));

    private static void Keep(Dictionary<string, string> fields, string[] allowed)
    {
        foreach (var key in fields.Keys.Where(key => !allowed.Contains(key)).ToArray())
            fields.Remove(key);
    }
}
