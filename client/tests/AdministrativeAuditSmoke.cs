using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class AdministrativeAuditSmoke
{
    private const string PowerShellLog = "Microsoft-Windows-PowerShell/Operational";
    private readonly ConcurrentDictionary<(int Id, string Subject), ClientEvent> observed = new();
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
            if (fields.Keys.Any(key => key is not ("eventId" or "recordId" or "groupSid" or "memberSid")))
                return false;
            if (eventId is 4732 or 4733 && fields.GetValueOrDefault("memberSid") == account &&
                fields.GetValueOrDefault("groupSid") is { } group)
                observed.TryAdd((eventId, group), entry);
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
            observed.TryAdd((eventId, script.ToString("D")), entry);
        return true;
    }

    public async Task VerifyAsync(Task clientExited)
    {
        var windowsPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(windowsPowerShell)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", """
            $ErrorActionPreference = 'Stop'
            $member = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $group = New-LocalGroup -Name ('DLP-audit-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
            try {
                Add-LocalGroupMember -SID $group.SID -Member $member
                Remove-LocalGroupMember -SID $group.SID -Member $member
                $block = [ScriptBlock]::Create("throw 'DLP native synthetic failure'")
                try { $block.Invoke() } catch { }
                [Console]::WriteLine($group.SID.Value + '|' + $block.Id.ToString('D'))
            }
            finally { Remove-LocalGroup -SID $group.SID }
            """ })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The synthetic PowerShell process did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The synthetic administrative operation failed: " + await error);
        var emitted = (await output).Trim().Split('|');
        if (emitted is not [var groupSid, var scriptId] || !Guid.TryParseExact(scriptId, "D", out _))
            throw new InvalidOperationException("The synthetic administrative operation did not return valid identifiers.");

        var wanted = new[] { (4732, groupSid), (4733, groupSid), (4105, scriptId), (4106, scriptId) };
        for (var attempt = 0; attempt < 120 && !clientExited.IsCompleted && wanted.Any(key => !observed.ContainsKey(key)); attempt++)
            await Task.Delay(TimeSpan.FromMilliseconds(500));

        if (wanted.Any(key => !observed.ContainsKey(key)))
            throw new InvalidOperationException("Installed agent did not deliver native records: " +
                string.Join(", ", wanted.Where(key => !observed.ContainsKey(key)).Select(key => key.Item1)));

        var added = observed[(4732, groupSid)];
        var removed = observed[(4733, groupSid)];
        var started = observed[(4105, scriptId)];
        var ended = observed[(4106, scriptId)];
        if (added is not { Action: "group-member-added", Result: "success" } ||
            removed is not { Action: "group-member-removed", Result: "success" } ||
            started is not { Action: "script-invocation-started", Result: "started" } ||
            ended is not { Action: "script-invocation-ended", Result: "completed" } ||
            started.Context["runspaceId"] != ended.Context["runspaceId"])
            throw new InvalidOperationException("The delivered operations did not have the expected action, outcome and correlation fields.");

        VerifyNativeRecord("Security", added, "TargetSid", "groupSid");
        VerifyNativeRecord("Security", removed, "TargetSid", "groupSid");
        VerifyNativeRecord(PowerShellLog, started, "ScriptBlockId", "scriptBlockId");
        VerifyNativeRecord(PowerShellLog, ended, "RunspaceId", "runspaceId");
        Console.WriteLine("Installed EXE delivered native 4732/4733 and 4105/4106 via HTTPS with no command text.");
    }

    private static void VerifyNativeRecord(string channel, ClientEvent entry, string name, string key)
    {
        var fields = entry.Context;
        var query = $"*[System[(EventID={fields["eventId"]}) and (EventRecordID={fields["recordId"]})]]";
        using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query));
        using var record = reader.ReadEvent() as EventLogRecord;
        using var selector = new EventLogPropertySelector([$"Event/EventData/Data[@Name='{name}']"]);
        var field = record?.GetPropertyValues(selector).SingleOrDefault()?.ToString();
        if (Guid.TryParse(field, out var guid))
            field = guid.ToString("D");
        if (!string.Equals(field, fields[key], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The HTTPS event did not match its original Windows Event Log record.");
    }
}
