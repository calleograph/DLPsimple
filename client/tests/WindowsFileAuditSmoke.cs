using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class WindowsFileAuditSmoke
{
    public static async Task VerifyAsync(string directory, DateTime since)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        var scratch = Directory.CreateTempSubdirectory("dlpsimple-native-files-");
        try
        {
            var storage = new Storage(scratch.FullName);
            var collector = new EventCollector(storage, sid);
            var policy = new ClientPolicy(1, true, ["file"], ["pwsh.exe"], null, null,
                FileScopes: [$"fixture|{directory}"]);
            var device = Guid.NewGuid();
            var status = "not-checked";
            ClientEvent[] events = [];
            for (var attempt = 0; attempt < 30; ++attempt)
            {
                var sources = collector.Read(device, policy, since, CancellationToken.None);
                status = sources["windows-file-audit"];
                events = storage.Peek(50).Select(item => item.Event).ToArray();
                if (events.Any(item => item.Context["scopeId"] != "fixture" ||
                    item.Context["relativePath"] is not ("audit-proof.txt" or "audit-denied.txt")))
                    throw new InvalidOperationException("The collector disclosed an object outside the approved fixture.");
                var read = events.FirstOrDefault(e => e.Action is "file-read" or "file-read-written" &&
                    e.Context["relativePath"] == "audit-proof.txt");
                var write = events.FirstOrDefault(e => e.Action is "file-written" or "file-read-written" &&
                    e.Context["relativePath"] == "audit-proof.txt");
                var blocked = events.FirstOrDefault(e => e.Action == "file-access-denied" &&
                    e.Context["relativePath"] == "audit-denied.txt");
                if (read is not null && write is not null && blocked is not null)
                {
                    if (status != "matching-events-observed")
                        throw new InvalidOperationException("The Windows Security file audit status did not reflect the native results.");
                    foreach (var entry in new[] { read, write, blocked }.DistinctBy(entry => entry.Id))
                    {
                        VerifyOriginal(directory, entry);
                        Console.WriteLine("DLP_NATIVE_FILE_EVENT " + JsonSerializer.Serialize(entry, JsonSerializerOptions.Web));
                    }
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
            throw new InvalidOperationException("The native file audit did not contain both data rights and the denied write. " +
                JsonSerializer.Serialize(new { status, projected = events, original = FixtureRecords(since) }));
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static IReadOnlyList<object> FixtureRecords(DateTime since)
    {
        var records = new List<object>();
        var filter = FormattableString.Invariant(
            $"*[System[(EventID=4656 or EventID=4663) and TimeCreated[@SystemTime >= '{since:O}']]]");
        using var reader = new EventLogReader(new EventLogQuery("Security", PathType.LogName, filter));
        using var selector = new EventLogPropertySelector(new[] { "ObjectName", "ObjectType", "AccessMask" }
            .Select(name => $"Event/EventData/Data[@Name='{name}']"));
        for (var index = 0; index < 256; ++index)
        {
            using var record = reader.ReadEvent() as EventLogRecord;
            if (record is null)
                break;
            var values = record.GetPropertyValues(selector);
            if (values is [string path, var type, var mask] &&
                path.Contains("dlp-native-files", StringComparison.OrdinalIgnoreCase))
                records.Add(new { eventId = record.Id, recordId = record.RecordId, path, type, mask, record.Keywords });
        }
        return records;
    }

    private static void VerifyOriginal(string directory, ClientEvent entry)
    {
        var fields = entry.Context;
        var filter = $"*[System[(EventID={fields["eventId"]}) and (EventRecordID={fields["recordId"]})]]";
        using var reader = new EventLogReader(new EventLogQuery("Security", PathType.LogName, filter));
        using var record = reader.ReadEvent() as EventLogRecord;
        if (record is null || record.TimeCreated?.ToUniversalTime() != entry.OccurredAt)
            throw new InvalidOperationException("The timestamp of the primary Security event was lost.");
        var xml = XDocument.Parse(record.ToXml());
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        var original = xml.Root!.Element(ns + "EventData")!.Elements(ns + "Data")
            .ToDictionary(item => item.Attribute("Name")!.Value, item => item.Value);
        var mask = uint.Parse(original["AccessMask"].AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var outcome = entry.Result == "success" ? StandardEventKeywords.AuditSuccess : StandardEventKeywords.AuditFailure;
        if (entry.Account != original["SubjectUserSid"] ||
            !string.Equals(entry.Session, original["SubjectLogonId"], StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(original["ObjectName"], Path.Combine(directory, fields["relativePath"]), StringComparison.OrdinalIgnoreCase) ||
            fields["accessMask"] != FormattableString.Invariant($"0x{mask & 7:x}") ||
            !((StandardEventKeywords)(record.Keywords ?? 0)).HasFlag(outcome))
            throw new InvalidOperationException("The audit event differed from the original native Windows record.");
    }
}
