using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class AdministrativeAuditSmoke
{
    private const string PowerShellLog = "Microsoft-Windows-PowerShell/Operational";
    private readonly ConcurrentDictionary<(int Id, string Subject, string Result), ClientEvent> observed = new();
    private readonly string account;

    public AdministrativeAuditSmoke()
    {
        using var identity = WindowsIdentity.GetCurrent();
        account = identity.User!.Value;
    }

    public bool Receive(ClientEvent entry)
    {
        var fields = entry.Context;
        if (entry.Account != account ||
            !int.TryParse(fields.GetValueOrDefault("eventId"), NumberStyles.None, CultureInfo.InvariantCulture, out var eventId) ||
            !long.TryParse(fields.GetValueOrDefault("recordId"), NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) ||
            recordId <= 0)
            return false;

        if (entry.Category == "administration" && entry.Source == "windows-security")
        {
            if (eventId is 4720 or 4722 or 4724 or 4725 or 4726 or 4738)
            {
                if (fields.Count != 3 || fields.GetValueOrDefault("targetSid") is not { } target || entry.Session is null)
                    return false;
                observed.AddOrUpdate((eventId, target, entry.Result), entry,
                    (_, previous) => recordId > RecordId(previous) ? entry : previous);
                return true;
            }
            if (eventId == 4719)
                return fields.Count == 4 && fields.ContainsKey("objectId") && fields.ContainsKey("auditChange");
            if (fields.Keys.Any(key => key is not ("eventId" or "recordId" or "groupSid" or "memberSid")))
                return false;
            if (eventId is 4732 or 4733 && fields.GetValueOrDefault("memberSid") == account &&
                fields.GetValueOrDefault("groupSid") is { } group)
                observed.TryAdd((eventId, group, entry.Result), entry);
            return true;
        }

        if (entry.Category != "powershell" || entry.Source is not ("windows-powershell" or "powershell-7"))
            return false;
        if (eventId == 4104)
            return fields.Keys.All(key => key is "eventId" or "recordId" or "scriptBlockId" or "messageNumber" or "messageTotal");
        if (eventId is not (4105 or 4106) || fields.Count != 4 ||
            !Guid.TryParseExact(fields.GetValueOrDefault("scriptBlockId"), "D", out var script) ||
            !Guid.TryParseExact(fields.GetValueOrDefault("runspaceId"), "D", out var runspace) || runspace == Guid.Empty)
            return false;

        if (entry.Source == "windows-powershell")
            observed.TryAdd((eventId, script.ToString("D"), entry.Result), entry);
        return true;
    }

    public async Task VerifyAsync(Task clientExited)
    {
        var since = DateTime.UtcNow;
        var windowsPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(windowsPowerShell)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", """
            $ErrorActionPreference = 'Stop'
            $member = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            function New-FixturePassword {
                ConvertTo-SecureString ('DLp9!' + [Guid]::NewGuid().ToString('N')) -AsPlainText -Force
            }
            Add-Type @'
            using System;
            using System.Runtime.InteropServices;
            public static class SyntheticLogon {
                [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
                private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);
                [DllImport("kernel32.dll", SetLastError = true)]
                private static extern bool CloseHandle(IntPtr handle);
                public static bool Interactive(string user, string domain, string password) {
                    IntPtr token;
                    return LogonUser(user, domain, password, 2, 0, out token) && CloseHandle(token);
                }
            }
            '@
            $group = $null
            $user = $null
            $stage = 'group'
            try {
                $group = New-LocalGroup -Name ('DLP-audit-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
                Add-LocalGroupMember -SID $group.SID -Member $member
                Remove-LocalGroupMember -SID $group.SID -Member $member
                $stage = 'account-create'
                $initial = 'DLp9!' + [Guid]::NewGuid().ToString('N')
                $user = New-LocalUser -Name ('dlp-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)) -Disabled -Password (ConvertTo-SecureString $initial -AsPlainText -Force)
                $stage = 'account-configure'
                Set-LocalUser -SID $user.SID -AccountExpires ([DateTime]::Now.AddDays(7))
                $stage = 'account-toggle'
                Enable-LocalUser -SID $user.SID
                $stage = 'interactive-logon-native'
                if (![SyntheticLogon]::Interactive($user.Name, $env:COMPUTERNAME, $initial)) {
                    throw 'Windows rejected the synthetic interactive logon.'
                }
                $initial = $null
                Disable-LocalUser -SID $user.SID
                $stage = 'account-reset-allowed'
                Set-LocalUser -SID $user.SID -Password (New-FixturePassword)
                $stage = 'account-reset-rejected'
                $rejected = $false
                try { Set-LocalUser -SID $user.SID -Password (ConvertTo-SecureString 'a' -AsPlainText -Force) }
                catch { $rejected = $true }
                if (!$rejected) { throw 'The short synthetic password was unexpectedly accepted.' }
                $stage = 'account-delete'
                $target = $user.SID.Value
                Remove-LocalUser -SID $user.SID
                $user = $null
                $stage = 'powershell'
                $block = [ScriptBlock]::Create("throw 'DLP native synthetic failure'")
                try { $block.Invoke() } catch { }
                [Console]::WriteLine($group.SID.Value + '|' + $block.Id.ToString('D') + '|' + $target)
            }
            catch {
                [Console]::Error.WriteLine($stage + ': ' + $_.Exception.GetType().Name)
                exit 1
            }
            finally {
                if ($user) { Remove-LocalUser -SID $user.SID }
                if ($group) { Remove-LocalGroup -SID $group.SID }
            }
            """ })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The synthetic PowerShell process did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The synthetic administrative operation failed: " + await error);
        var emitted = (await output).Trim().Split('|');
        if (emitted is not [var groupSid, var scriptId, var targetSid] || !Guid.TryParseExact(scriptId, "D", out _))
            throw new InvalidOperationException("The synthetic administrative operation did not return valid identifiers.");

        var accountEvents = new[]
        {
            (4720, "success", "account-created"), (4722, "success", "account-enabled"),
            (4725, "success", "account-disabled"), (4724, "success", "account-password-reset-attempted"),
            (4724, "failure", "account-password-reset-attempted"), (4726, "success", "account-deleted")
        };
        var wanted = new[] { (4732, groupSid, "success"), (4733, groupSid, "success"), (4738, targetSid, "success"),
            (4105, scriptId, "started"), (4106, scriptId, "completed") }
            .Concat(accountEvents.Select(item => (item.Item1, targetSid, item.Item2))).ToArray();
        for (var attempt = 0; attempt < 120 && !clientExited.IsCompleted && wanted.Any(key => !observed.ContainsKey(key)); attempt++)
            await Task.Delay(TimeSpan.FromMilliseconds(500));

        if (wanted.Any(key => !observed.ContainsKey(key)))
            throw new InvalidOperationException("Installed agent did not deliver native records: " +
                string.Join(", ", wanted.Where(key => !observed.ContainsKey(key)).Select(key => $"{key.Item1}:{key.Item3}")));

        var added = observed[(4732, groupSid, "success")];
        var removed = observed[(4733, groupSid, "success")];
        var started = observed[(4105, scriptId, "started")];
        var ended = observed[(4106, scriptId, "completed")];
        if (added is not { Action: "group-member-added", Result: "success" } ||
            removed is not { Action: "group-member-removed", Result: "success" } ||
            started is not { Action: "script-invocation-started", Result: "started" } ||
            ended is not { Action: "script-invocation-ended", Result: "completed" } ||
            started.Context["runspaceId"] != ended.Context["runspaceId"])
            throw new InvalidOperationException("The delivered operations did not have the expected action, outcome and correlation fields.");

        VerifyNativeRecord("Security", added, "TargetSid", "groupSid");
        VerifyNativeRecord("Security", removed, "TargetSid", "groupSid");
        var modified = observed[(4738, targetSid, "success")];
        if (modified.Action != "account-modified")
            throw new InvalidOperationException("The delivered account configuration change had an inappropriate action.");
        VerifyNativeRecord("Security", modified, "TargetSid", "targetSid");
        VerifyNativeRecord(PowerShellLog, started, "ScriptBlockId", "scriptBlockId");
        VerifyNativeRecord(PowerShellLog, ended, "RunspaceId", "runspaceId");
        long previous = 0;
        foreach (var (eventId, result, action) in accountEvents)
        {
            var entry = observed[(eventId, targetSid, result)];
            var id = RecordId(entry);
            if (entry.Action != action || id <= previous)
                throw new InvalidOperationException("The account operations did not have the expected actions and native order.");
            VerifyNativeRecord("Security", entry, "TargetSid", "targetSid");
            previous = id;
        }

        foreach (var key in wanted)
        {
            var entry = observed[key];
            var channel = entry.Source == "windows-security" ? "Security" : PowerShellLog;
            Console.WriteLine("DLP_NATIVE_ADMIN_EVENT " + JsonSerializer.Serialize(new
            {
                hostname = Environment.MachineName, channel, entry
            }, JsonSerializerOptions.Web));
        }
        await VerifySessionProjection(targetSid, since);
        Console.WriteLine("Installed EXE delivered native group and account operations, both 4724 results, and PowerShell invocation boundaries via HTTPS.");
    }

    private static async Task VerifySessionProjection(string account, DateTime since)
    {
        using var project = new TemporaryAuditStorage();
        var storage = new Storage(project.Path);
        var collector = new EventCollector(storage, account);
        var deviceId = Guid.NewGuid();
        var policy = new ClientPolicy(1, true, ["session"], [], null, null);
        for (var attempt = 0; attempt < 25; ++attempt)
        {
            var status = collector.Read(deviceId, policy, since, CancellationToken.None);
            var sessions = storage.Peek(50).Select(item => item.Event).ToArray();
            var logon = sessions.FirstOrDefault(entry => entry.Action == "interactive-logon" &&
                entry.Context.GetValueOrDefault("logonType") == "2");
            var logoff = sessions.FirstOrDefault(entry => entry.Action == "interactive-logoff" &&
                entry.Session == logon?.Session);
            if (logon is not null && logoff is not null)
            {
                VerifyNativeRecord("Security", logon, "LogonType", "logonType", sessionEvent: true);
                VerifyNativeRecord("Security", logoff, "LogonType", "logonType", sessionEvent: true);
                if (status["windows-session-audit"] != "matching-events-observed" || logoff.OccurredAt < logon.OccurredAt)
                    throw new InvalidOperationException("The native interactive session was misordered or not reported by its source.");
                Console.WriteLine("DLP_NATIVE_SESSION_PROJECTION " + JsonSerializer.Serialize(new
                {
                    hostname = Environment.MachineName, logon, logoff
                }, JsonSerializerOptions.Web));
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(400));
        }
        throw new InvalidOperationException("The Windows Security reader did not project the synthetic account's real 4624 and 4634 pair.");
    }

    private static void VerifyNativeRecord(string channel, ClientEvent entry, string name, string key, bool sessionEvent = false)
    {
        var fields = entry.Context;
        var query = $"*[System[(EventID={fields["eventId"]}) and (EventRecordID={fields["recordId"]})]]";
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query));
        using var record = reader.ReadEvent() as EventLogRecord;
        if (record is null || record.TimeCreated?.ToUniversalTime() != entry.OccurredAt)
            throw new InvalidOperationException("The original Windows record was missing or had a different timestamp.");
        var native = XDocument.Parse(record.ToXml());
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        var data = native.Root?.Element(ns + "EventData");
        string? Read(string fieldName) => data?.Elements(ns + "Data")
            .SingleOrDefault(item => item.Attribute("Name")?.Value == fieldName)?.Value;
        var field = Read(name);
        if (Guid.TryParse(field, out var guid))
            field = guid.ToString("D");
        var actor = channel == "Security" ? Read(sessionEvent ? "TargetUserSid" : "SubjectUserSid") : record.UserId?.Value;
        if (!string.Equals(field, fields[key], StringComparison.OrdinalIgnoreCase) || actor != entry.Account)
            throw new InvalidOperationException("The HTTPS event did not match its original Windows Event Log record.");
        if (channel != "Security")
            return;

        var keywords = (StandardEventKeywords)(record.Keywords ?? 0);
        var outcome = entry.Result == "success" ? StandardEventKeywords.AuditSuccess : StandardEventKeywords.AuditFailure;
        if (!string.Equals(Read(sessionEvent ? "TargetLogonId" : "SubjectLogonId"), entry.Session, StringComparison.OrdinalIgnoreCase) ||
            !keywords.HasFlag(outcome) ||
            (fields.TryGetValue("memberSid", out var member) && Read("MemberSid") != member))
            throw new InvalidOperationException("The actor session, group member or native audit outcome did not match the delivered fields.");
    }

    private static long RecordId(ClientEvent entry) => long.Parse(entry.Context["recordId"], CultureInfo.InvariantCulture);

    private sealed class TemporaryAuditStorage : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("dlpsimple-audit-projection-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
