using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;

namespace DLPsimple.Client;

internal sealed record LogCursor(string Bookmark, DateTime Timestamp, DateTime? LastAdministration = null,
    DateTime? LastSession = null, DateTime? LastFileAudit = null, DateTime? LastUsbAudit = null);

[SupportedOSPlatform("windows")]
internal sealed class EventCollector(Storage storage, string account)
{
    internal const string Security = "Security";
    internal const string WindowsPowerShell = "Microsoft-Windows-PowerShell/Operational";
    internal const string PowerShellCore = "PowerShellCore/Operational";
    private const string PowerShellEvents = "EventID=4104 or EventID=4105 or EventID=4106";

    public Dictionary<string, string> Read(Guid deviceId, ClientPolicy policy, DateTime since, CancellationToken cancellationToken)
    {
        var securityIds = new List<string>();
        if (policy.Allows("process"))
            securityIds.Add("EventID=4688 or EventID=4689");
        if (policy.Allows("session"))
            securityIds.Add("EventID=4624 or EventID=4634 or EventID=4647 or EventID=4800 or EventID=4801");
        if (policy.Allows("administration"))
            securityIds.Add("EventID=1102 or EventID=4697 or EventID=4698 or EventID=4699 or EventID=4700 or EventID=4701 or EventID=4702 or " +
                "EventID=4719 or EventID=4720 or EventID=4722 or EventID=4724 or EventID=4725 or EventID=4726 or " +
                "EventID=4728 or EventID=4729 or EventID=4732 or EventID=4733 or EventID=4738 or EventID=4756 or EventID=4757");

        var security = securityIds.Count > 0
            ? ReadChannel(deviceId, Security, securityIds, "security.cursor", policy, since, cancellationToken)
            : (Status: "disabled", Cursor: (LogCursor?)null);

        return new()
        {
            ["windows-security"] = security.Status,
            ["windows-administration"] = policy.Allows("administration")
                ? EventStatus(security.Status, security.Cursor?.LastAdministration) : "disabled",
            ["windows-session-audit"] = policy.Allows("session")
                ? EventStatus(security.Status, security.Cursor?.LastSession) : "disabled",
            [PrintAudit.Source] = ReadPrintStatus(deviceId, policy, since, cancellationToken),
            ["windows-file-audit"] = AssetStatus(isUsb: false),
            ["windows-usb-audit"] = AssetStatus(isUsb: true),
            ["windows-powershell"] = policy.Allows("powershell")
                ? ReadChannel(deviceId, WindowsPowerShell, ["EventID=4103 or " + PowerShellEvents], "powershell.cursor", policy, since, cancellationToken).Status
                : "disabled",
            ["powershell-7"] = policy.Allows("powershell")
                ? ReadChannel(deviceId, PowerShellCore, [PowerShellEvents], "powershell-core.cursor", policy, since, cancellationToken).Status
                : "disabled"
        };

        string EventStatus(string status, DateTime? last) => status is "ready" or "bookmark-recovered"
                ? (last >= since ? "matching-events-observed" : "no-matching-events")
                : status;

        string AssetStatus(bool isUsb)
        {
            if (!policy.Allows(isUsb ? "usb" : "file"))
                return "disabled";
            if (!isUsb && policy.FileScopes is not { Length: > 0 })
                return "file-scope-missing";
            var (status, cursor) = ReadChannel(deviceId, Security, [isUsb ? "EventID=6416" : "EventID=4656 or EventID=4663"],
                isUsb ? "usb-audit.cursor" : "file-audit.cursor", policy, since, cancellationToken);
            return EventStatus(status, isUsb ? cursor?.LastUsbAudit : cursor?.LastFileAudit);
        }
    }

    private string ReadPrintStatus(Guid device, ClientPolicy policy, DateTime since, CancellationToken cancellationToken)
    {
        if (!policy.Allows("print") || policy.Printers is not { Length: > 0 })
            return "disabled";
        try
        {
            using var configuration = new EventLogConfiguration(PrintAudit.Channel);
            if (!configuration.IsEnabled)
                return "audit-disabled";
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException)
        {
            // ReadChannel diagnoses readability even if the profile cannot read configuration.
        }
        return ReadChannel(device, PrintAudit.Channel, ["EventID=307"], "print.cursor", policy, since, cancellationToken).Status;
    }

    private (string Status, LogCursor? Cursor) ReadChannel(
        Guid deviceId, string channel, IReadOnlyList<string> ids, string stateFile, ClientPolicy policy, DateTime since,
        CancellationToken cancellationToken)
    {
        if (storage.Count >= Storage.MaxQueue)
            return ("queue-full", null);

        try
        {
            var cursor = storage.ReadState<LogCursor>(stateFile);
            if (cursor is null || cursor.Timestamp < since)
                return ReadBatch(deviceId, channel, ids, stateFile, policy, since, null, resume: false, cancellationToken);

            try
            {
                return ReadBatch(deviceId, channel, ids, stateFile, policy, since, cursor, resume: true, cancellationToken);
            }
            catch (EventLogReadingException)
            {
                var (status, last) = ReadBatch(deviceId, channel, ids, stateFile, policy, cursor.Timestamp, cursor,
                    resume: false, cancellationToken);
                return (status == "ready" ? "bookmark-recovered" : status, last);
            }
        }
        catch (UnauthorizedAccessException)
        {
            return ("access-denied", null);
        }
        catch (EventLogNotFoundException)
        {
            return ("not-installed", null);
        }
        catch (EventLogException)
        {
            return ("unavailable", null);
        }
        catch (Exception exception) when (exception is IOException or CryptographicException or JsonException)
        {
            return ("read-error", null);
        }
    }

    private (string Status, LogCursor? Cursor) ReadBatch(
        Guid deviceId, string channel, IReadOnlyList<string> ids, string stateFile, ClientPolicy policy, DateTime since,
        LogCursor? cursor, bool resume, CancellationToken cancellationToken)
    {
        // Structured selectors keep each Security query below the Event Log compound XPath limit.
        var query = new XElement("QueryList", new XElement("Query", new XAttribute("Id", 0), new XAttribute("Path", channel),
            ids.Select(selector => new XElement("Select", new XAttribute("Path", channel),
                FormattableString.Invariant($"*[System[({selector}) and TimeCreated[@SystemTime >= '{since:O}']]]")))))
            .ToString(SaveOptions.DisableFormatting);
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query),
            resume ? new EventBookmark(cursor!.Bookmark) : null);
        LogCursor? next = null;
        var lastAdministration = cursor?.LastAdministration;
        var lastSession = cursor?.LastSession;
        var lastFileAudit = cursor?.LastFileAudit;
        var lastUsbAudit = cursor?.LastUsbAudit;
        var filePaths = stateFile == "file-audit.cursor" ? new WindowsFilePaths(policy.FileScopes) : null;
        var status = "ready";
        for (var index = 0; index < 256; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var record = reader.ReadEvent() as EventLogRecord;
            if (record is null)
                break;
            if (record.RecordId is not { } recordId || record.TimeCreated is not { } created || record.ProviderName is not { } provider)
                continue;

            var utc = created.ToUniversalTime();
            var entry = channel == PrintAudit.Channel
                ? ReadPrint(record, deviceId, provider, recordId, utc, policy)
                : ReadWindowsEvent(record, deviceId, channel, provider, recordId, utc, policy, filePaths);
            // The profile collector covers its own account. WEC or a separately approved system collector covers machine-wide administration.
            if (entry is not null && (entry.Account == account || entry.Category == "usb"))
            {
                if (!storage.Add(entry))
                {
                    status = "queue-full";
                    break;
                }
                if (entry.Category == "administration" && (lastAdministration is null || lastAdministration < utc))
                    lastAdministration = utc;
                if (entry.Category == "session" && (lastSession is null || lastSession < utc))
                    lastSession = utc;
                if (entry.Category == "file" && (lastFileAudit is null || lastFileAudit < utc))
                    lastFileAudit = utc;
                if (entry.Category == "usb" && (lastUsbAudit is null || lastUsbAudit < utc))
                    lastUsbAudit = utc;
            }
            next = new LogCursor(record.Bookmark.BookmarkXml, utc, lastAdministration, lastSession, lastFileAudit, lastUsbAudit);
        }
        if (next is not null)
            storage.WriteState(stateFile, next);

        return (status, next ?? cursor);
    }

    private ClientEvent? ReadWindowsEvent(EventLogRecord record, Guid deviceId, string channel, string provider,
        long recordId, DateTime utc, ClientPolicy policy, WindowsFilePaths? filePaths)
    {
        var fields = ReadFields(record, account);
        if (filePaths is not null && fields is not null)
            fields["ObjectName"] = filePaths.ToDos(fields.GetValueOrDefault("ObjectName"));
        var keywords = (StandardEventKeywords)(record.Keywords ?? 0);
        return fields is null ? null :
            WindowsEvents.Convert(deviceId, channel, provider, record.Id, recordId, utc, fields, policy,
                keywords.HasFlag(StandardEventKeywords.AuditSuccess), keywords.HasFlag(StandardEventKeywords.AuditFailure));
    }

    private ClientEvent? ReadPrint(EventLogRecord record, Guid device, string provider, long recordId, DateTime utc,
        ClientPolicy policy)
    {
        var eventSid = record.UserId?.Value;
        if (record.Id != 307 || provider != PrintAudit.Provider || eventSid != account)
            return null;

        const string prefix = "Event/UserData/DocumentPrinted/";
        using var selector = new EventLogPropertySelector([prefix + "Param1", prefix + "Param5", prefix + "Param8", prefix + "Param4"]);
        var properties = record.GetPropertyValues(selector);
        return properties.Count == 4 && properties[3] is string computer &&
            string.Equals(computer.TrimStart('\\'), Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            ? PrintAudit.Project(device, recordId, utc, account, eventSid,
            properties[1] as string, Convert.ToString(properties[0], CultureInfo.InvariantCulture),
            Convert.ToString(properties[2], CultureInfo.InvariantCulture), policy) : null;
    }

    private static Dictionary<string, string?>? ReadFields(EventLogRecord record, string account)
    {
        string[] fields = record.Id switch
        {
            4624 or 4634 => ["TargetLogonId", "LogonType"],
            4647 => ["TargetLogonId"],
            4800 or 4801 => ["TargetLogonId", "SessionId"],
            4656 or 4663 => ["SubjectLogonId", "ObjectType", "ObjectName", "AccessMask", "ProcessName"],
            4688 => ["SubjectLogonId", "NewProcessName", "NewProcessId", "ProcessId", "ProcessCommandLine", "CommandLine"],
            4689 => ["SubjectLogonId", "ProcessName", "ProcessId", "Status"],
            >= 4697 and <= 4702 => ["SubjectLogonId"],
            4719 => ["SubjectLogonId", "SubcategoryGuid", "AuditPolicyChanges"],
            4720 or 4722 or 4724 or 4725 or 4726 or 4738 => ["SubjectLogonId", "TargetSid"],
            4728 or 4729 or 4732 or 4733 or 4756 or 4757 => ["SubjectLogonId", "TargetSid", "MemberSid"],
            1102 => ["SubjectLogonId"],
            4103 => ["ContextInfo"],
            4104 => ["ScriptBlockId", "MessageNumber", "MessageTotal", "ScriptBlockText"],
            4105 or 4106 => ["ScriptBlockId", "RunspaceId"],
            6416 => ["ClassId", "DeviceId"],
            _ => []
        };
        if (fields.Length == 0)
            return null;

        var scripting = record.Id is 4103 or 4104 or 4105 or 4106;
        var actorKey = record.Id switch
        {
            4103 or 4104 or 4105 or 4106 => "UserID",
            4624 or 4634 or 4647 or 4800 or 4801 => "TargetUserSid",
            _ => "SubjectUserSid"
        };
        string? actor;
        if (record.Id == 6416)
            actor = null;
        else if (scripting)
            actor = record.UserId?.Value;
        else
        {
            using var actorSelector = new EventLogPropertySelector([PathFor(actorKey)]);
            actor = ToField(record.GetPropertyValues(actorSelector).SingleOrDefault());
        }
        if (record.Id != 6416 && actor != account)
            return null;

        using var selector = new EventLogPropertySelector(fields.Select(PathFor));
        var values = record.GetPropertyValues(selector);
        var result = new Dictionary<string, string?> { [actorKey] = actor };
        for (var index = 0; index < fields.Length && index < values.Count; index++)
            result[fields[index]] = ToField(values[index]);
        return result;

        string PathFor(string name) => record.Id == 1102
            ? $"Event/UserData/LogFileCleared/{name}"
            : $"Event/EventData/Data[@Name='{name}']";

        static string? ToField(object? value) => value is SecurityIdentifier sid
            ? sid.Value
            : Convert.ToString(value, CultureInfo.InvariantCulture);
    }
}
