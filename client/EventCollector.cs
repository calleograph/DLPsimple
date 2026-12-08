using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;

namespace DLPsimple.Client;

internal sealed record LogCursor(string Bookmark, DateTime Timestamp, DateTime? LastAdministration = null);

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
        if (policy.Allows("administration"))
            securityIds.Add("EventID=1102 or EventID=4697 or EventID=4698 or EventID=4699 or EventID=4700 or EventID=4701 or EventID=4702 or " +
                "EventID=4720 or EventID=4722 or EventID=4724 or EventID=4725 or EventID=4726 or " +
                "EventID=4728 or EventID=4729 or EventID=4732 or EventID=4733 or EventID=4756 or EventID=4757");

        var security = securityIds.Count > 0
            ? ReadChannel(deviceId, Security, securityIds, "security.cursor", policy, since, cancellationToken)
            : (Status: "disabled", LastAdministration: (DateTime?)null);
        var administration = !policy.Allows("administration") ? "disabled" : security.Status;
        if (administration is "ready" or "bookmark-recovered")
            administration = security.LastAdministration >= since ? "matching-events-observed" : "no-matching-events";

        return new()
        {
            ["windows-security"] = security.Status,
            ["windows-administration"] = administration,
            ["windows-powershell"] = policy.Allows("powershell")
                ? ReadChannel(deviceId, WindowsPowerShell, [PowerShellEvents], "powershell.cursor", policy, since, cancellationToken).Status
                : "disabled",
            ["powershell-7"] = policy.Allows("powershell")
                ? ReadChannel(deviceId, PowerShellCore, [PowerShellEvents], "powershell-core.cursor", policy, since, cancellationToken).Status
                : "disabled"
        };
    }

    private (string Status, DateTime? LastAdministration) ReadChannel(
        Guid deviceId, string channel, IReadOnlyList<string> ids, string stateFile, ClientPolicy policy, DateTime since,
        CancellationToken cancellationToken)
    {
        if (storage.Count >= Storage.MaxQueue)
            return ("queue-full", null);

        try
        {
            var cursor = storage.ReadState<LogCursor>(stateFile);
            if (cursor is null || cursor.Timestamp < since)
                return ReadBatch(deviceId, channel, ids, stateFile, policy, since, null, null, cancellationToken);

            try
            {
                return ReadBatch(deviceId, channel, ids, stateFile, policy, since, cursor.Bookmark, cursor.LastAdministration, cancellationToken);
            }
            catch (EventLogReadingException)
            {
                var (status, last) = ReadBatch(deviceId, channel, ids, stateFile, policy, cursor.Timestamp, null,
                    cursor.LastAdministration, cancellationToken);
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

    private (string Status, DateTime? LastAdministration) ReadBatch(
        Guid deviceId, string channel, IReadOnlyList<string> ids, string stateFile, ClientPolicy policy, DateTime since,
        string? bookmark, DateTime? lastAdministration, CancellationToken cancellationToken)
    {
        // Structured selectors keep each Security query below the Event Log compound XPath limit.
        var query = new XElement("QueryList", new XElement("Query", new XAttribute("Id", 0), new XAttribute("Path", channel),
            ids.Select(selector => new XElement("Select", new XAttribute("Path", channel),
                FormattableString.Invariant($"*[System[({selector}) and TimeCreated[@SystemTime >= '{since:O}']]]")))))
            .ToString(SaveOptions.DisableFormatting);
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query),
            bookmark is null ? null : new EventBookmark(bookmark));
        LogCursor? next = null;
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
            var fields = ReadFields(record, account);
            var keywords = (StandardEventKeywords)(record.Keywords ?? 0);
            var entry = fields is null ? null :
                WindowsEvents.Convert(deviceId, channel, provider, record.Id, recordId, utc, fields, policy,
                    keywords.HasFlag(StandardEventKeywords.AuditSuccess), keywords.HasFlag(StandardEventKeywords.AuditFailure));
            // The profile collector covers its own account. WEC or a separately approved system collector covers machine-wide administration.
            if (entry?.Account == account)
            {
                if (!storage.Add(entry))
                {
                    status = "queue-full";
                    break;
                }
                if (entry.Category == "administration" && (lastAdministration is null || lastAdministration < utc))
                    lastAdministration = utc;
            }
            next = new LogCursor(record.Bookmark.BookmarkXml, utc, lastAdministration);
        }
        if (next is not null)
            storage.WriteState(stateFile, next);

        return (status, lastAdministration);
    }

    private static Dictionary<string, string?>? ReadFields(EventLogRecord record, string account)
    {
        string[] fields = record.Id switch
        {
            4688 => ["SubjectLogonId", "NewProcessName", "NewProcessId", "ProcessId"],
            4689 => ["SubjectLogonId", "ProcessName", "ProcessId", "Status"],
            >= 4697 and <= 4702 => ["SubjectLogonId"],
            4720 or 4722 or 4724 or 4725 or 4726 => ["SubjectLogonId", "TargetSid"],
            4728 or 4729 or 4732 or 4733 or 4756 or 4757 => ["SubjectLogonId", "TargetSid", "MemberSid"],
            1102 => ["SubjectLogonId"],
            4104 => ["ScriptBlockId", "MessageNumber", "MessageTotal"],
            4105 or 4106 => ["ScriptBlockId", "RunspaceId"],
            _ => []
        };
        if (fields.Length == 0)
            return null;

        var scripting = record.Id is 4104 or 4105 or 4106;
        var actorKey = scripting ? "UserID" : "SubjectUserSid";
        string? actor;
        if (scripting)
            actor = record.UserId?.Value;
        else
        {
            using var actorSelector = new EventLogPropertySelector([PathFor(actorKey)]);
            actor = ToField(record.GetPropertyValues(actorSelector).SingleOrDefault());
        }
        if (actor != account)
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
