#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [Uri]$Server,
    [Parameter(Mandatory)] [string]$SourceKeyFile,
    [Parameter(Mandatory)] [string[]]$Computer,
    [Parameter(Mandatory)] [DateTimeOffset]$Since,
    [ValidateRange(1, 20000)] [int]$Limit = 2000
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Server.Scheme -ne 'https' -or $Server.AbsolutePath -ne '/' -or $Server.UserInfo -or
    $Server.Query -or $Server.Fragment) {
    throw 'Укажите HTTPS origin сервера DLPsimple.'
}
$key = (Get-Content -LiteralPath $SourceKeyFile -Raw).Trim()
if ($key -cnotmatch '^[a-f0-9]{64}$') { throw 'Файл ключа источника недействителен.' }
if ($Computer.Count -gt 100 -or ($Computer | Where-Object { $_ -notmatch '^[a-zA-Z0-9.-]{1,253}$' })) {
    throw 'Передайте от 1 до 100 точных имён корпоративных компьютеров.'
}
if ($Since -lt [DateTimeOffset]::UtcNow.AddDays(-31) -or $Since -gt [DateTimeOffset]::UtcNow) {
    throw 'Начало выгрузки должно находиться в пределах последних 31 суток.'
}

$headers = @{ Authorization = "Bearer $key" }
$origin = $Server.GetLeftPart([UriPartial]::Authority)
$policy = Invoke-RestMethod -Uri "$origin/api/v1/device/policy" -Headers $headers -MaximumRedirection 0 -TimeoutSec 15
if (-not $policy.enabled) { throw 'Сбор отключён действующей политикой.' }

$events = @{
    4624 = @('session', 'interactive-logon', 'TargetUserSid', 'TargetLogonId')
    4634 = @('session', 'session-ended', 'TargetUserSid', 'TargetLogonId')
    4778 = @('session', 'session-reconnected', '', 'LogonID')
    4779 = @('session', 'session-disconnected', '', 'LogonID')
    4800 = @('session', 'session-locked', 'TargetUserSid', 'TargetLogonId')
    4801 = @('session', 'session-unlocked', 'TargetUserSid', 'TargetLogonId')
    4688 = @('process', 'process-started', 'SubjectUserSid', 'SubjectLogonId')
    4728 = @('directory', 'group-member-added', 'SubjectUserSid', 'SubjectLogonId')
    4732 = @('directory', 'group-member-added', 'SubjectUserSid', 'SubjectLogonId')
    4756 = @('directory', 'group-member-added', 'SubjectUserSid', 'SubjectLogonId')
    4729 = @('directory', 'group-member-removed', 'SubjectUserSid', 'SubjectLogonId')
    4733 = @('directory', 'group-member-removed', 'SubjectUserSid', 'SubjectLogonId')
    4757 = @('directory', 'group-member-removed', 'SubjectUserSid', 'SubjectLogonId')
    5136 = @('directory', 'directory-object-modified', 'SubjectUserSid', 'SubjectLogonId')
    6416 = @('security', 'usb-disk-recognized', '', '')
    4104 = @('powershell', 'script-block-processed', '', '')
}
$ids = @($events.Keys | Where-Object { $policy.categories -contains $events[$_][0] })
if ($ids.Count -eq 0) { throw 'Политика не разрешает категории этого источника.' }

function Read-Field($Record, [string]$Name) {
    if (-not $Name) { return $null }
    $selector = [System.Diagnostics.Eventing.Reader.EventLogPropertySelector]::new(
        [string[]]@("Event/EventData/Data[@Name='$Name']"))
    try {
        $parts = $Record.GetPropertyValues($selector)
        if ($parts.Count -gt 0 -and $null -ne $parts[0]) { return [string]$parts[0] }
        return $null
    } finally { $selector.Dispose() }
}

function Send-Batch($Rows) {
    if ($Rows.Count -eq 0) { return }
    $data = @{ events = @($Rows.ToArray()) } | ConvertTo-Json -Depth 5 -Compress
    $request = @{
        Method = 'Post'; Uri = "$origin/api/v1/device/events"; Headers = $headers
        ContentType = 'application/json; charset=utf-8'; Body = [Text.Encoding]::UTF8.GetBytes($data)
        MaximumRedirection = 0; TimeoutSec = 30
    }
    Invoke-RestMethod @request
    $Rows.Clear()
}

$queue = [System.Collections.Generic.List[object]]::new()
$hash = [Security.Cryptography.SHA256]::Create()
$filter = @{ LogName = 'ForwardedEvents'; StartTime = $Since.LocalDateTime; Id = $ids }
$read = 0
try {
    Get-WinEvent -FilterHashtable $filter -MaxEvents ($Limit + 1) -Oldest -ErrorAction Stop | ForEach-Object {
        $row = $_
        try {
            $read++
            if ($read -gt $Limit) {
                throw 'Достигнут предел записей. Сузьте период. Повторный запуск не создаёт дубликаты.'
            }
            if ($Computer -notcontains $row.MachineName -or -not $row.RecordId -or -not $row.TimeCreated) { return }
            if ($row.ProviderName -notin @('Microsoft-Windows-Security-Auditing',
                'Microsoft-Windows-PowerShell', 'PowerShellCore')) { return }
            $rule = $events[[int]$row.Id]
            if (-not $rule) { return }
            if ($row.Id -eq 4104 -and $row.ProviderName -notin @('Microsoft-Windows-PowerShell', 'PowerShellCore')) { return }
            if ($row.Id -ne 4104 -and $row.ProviderName -ne 'Microsoft-Windows-Security-Auditing') { return }
            $meta = @{ originHost = $row.MachineName; eventId = [string]$row.Id; recordId = [string]$row.RecordId }
            $action = $rule[1]
            $outcome = 'observed'
            $auditSuccess = ($row.Keywords -band [long][System.Diagnostics.Eventing.Reader.StandardEventKeywords]::AuditSuccess) -ne 0
            switch ($row.Id) {
                { $_ -in 4624, 4634 } {
                    $logonType = Read-Field $row 'LogonType'
                    if ($logonType -notin @('2', '7', '10', '11', '12', '13')) { return }
                    $meta.logonType = $logonType
                }
                4688 {
                    $application = [IO.Path]::GetFileName((Read-Field $row 'NewProcessName'))
                    if (-not $application -or $policy.applications -notcontains $application) { return }
                    $meta.application = $application
                }
                { $_ -in 4728, 4729, 4732, 4733, 4756, 4757 } {
                    $group = Read-Field $row 'TargetSid'
                    $member = Read-Field $row 'MemberSid'
                    if (!$auditSuccess -or $group -cnotmatch '^S-1-(?:[0-9]+-)*[0-9]+$' -or
                        $member -cnotmatch '^S-1-(?:[0-9]+-)*[0-9]+$') { return }
                    $meta.groupSid = $group
                    $meta.memberSid = $member
                    $outcome = 'success'
                }
                5136 {
                    $object = [Guid]::Empty
                    $correlation = [Guid]::Empty
                    $attribute = Read-Field $row 'AttributeLDAPDisplayName'
                    if (!$auditSuccess -or $attribute -cnotin @('member', 'userAccountControl', 'servicePrincipalName', 'nTSecurityDescriptor') -or
                        ![Guid]::TryParse((Read-Field $row 'ObjectGUID'), [ref]$object) -or $object -eq [Guid]::Empty -or
                        ![Guid]::TryParse((Read-Field $row 'OpCorrelationID'), [ref]$correlation) -or $correlation -eq [Guid]::Empty) { return }
                    $action = switch (Read-Field $row 'OperationType') {
                        '%%14674' { 'directory-attribute-value-added' }
                        '%%14675' { 'directory-attribute-value-removed' }
                        default { $null }
                    }
                    if (!$action) { return }
                    $meta.objectId = [string]$object
                    $meta.operationId = [string]$correlation
                    $meta.directoryAttribute = $attribute
                    $outcome = 'success'
                }
                6416 {
                    $class = [Guid]::Empty
                    if (!$auditSuccess -or ![Guid]::TryParse((Read-Field $row 'ClassId'), [ref]$class) -or
                        $class -ne [Guid]'4d36e967-e325-11ce-bfc1-08002be10318' -or
                        (Read-Field $row 'DeviceId') -notlike 'USBSTOR\*') { return }
                    $meta.protocol = 'usbstor'
                    $outcome = 'success'
                }
                4104 {
                    $result = [Guid]::Empty
                    if ([Guid]::TryParse((Read-Field $row 'ScriptBlockId'), [ref]$result)) {
                        $meta.scriptBlockId = [string]$result
                    }
                }
            }
            $account = Read-Field $row $rule[2]
            if ($row.Id -eq 4104 -and $row.UserId) { $account = [string]$row.UserId }
            if ($account -notmatch '^S-1-[0-9-]+$') { $account = $null }
            $session = Read-Field $row $rule[3]
            if ($session -notmatch '^0x[a-fA-F0-9]{1,16}$') { $session = $null }
            if ($row.Id -in 4728, 4729, 4732, 4733, 4756, 4757, 5136 -and (!$account -or !$session)) { return }
            $utc = $row.TimeCreated.ToUniversalTime().ToString('o')
            $fingerprint = "$key|$($row.MachineName)|$($row.ProviderName)|$($row.Id)|$($row.RecordId)|$utc"
            $digest = $hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($fingerprint))
            $guid = [Guid]::new([byte[]]$digest[0..15])
            $queue.Add(@{
                id = [string]$guid; occurredAt = $utc; category = $rule[0]; source = 'windows-event-forwarding'
                account = $account; session = $session; action = $action; result = $outcome; context = $meta
            })
            if ($queue.Count -ge 50) { Send-Batch $queue }
        } finally { $row.Dispose() }
    }
    Send-Batch $queue
} finally { $hash.Dispose() }
