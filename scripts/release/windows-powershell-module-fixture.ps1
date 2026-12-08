param([Parameter(Mandatory)][string]$Group, [switch]$Child)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $Group -notmatch '^DLPVerify[0-9a-f]{8}$') {
    throw 'The verification uses a disposable group on a hosted Windows runner.'
}
$description = 'DLPsyntheticAdministrativeDescription060'
if ($Child) {
    $module = Import-Module Microsoft.PowerShell.LocalAccounts -PassThru
    $module.LogPipelineExecutionDetails = $true
    Set-LocalGroup -Name $Group -Description $description
    exit 0
}

$actor = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$start = [DateTime]::Now
$process = Start-Process -FilePath "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -Wait -PassThru `
    -ArgumentList @('-NoProfile','-NonInteractive','-File',('"' + $PSCommandPath + '"'),'-Group',$Group,'-Child')
if ($process.ExitCode -ne 0 -or (Get-LocalGroup -Name $Group).Description -ne $description) {
    throw 'The approved PowerShell operation was not verified on the group.'
}
$until = [DateTime]::Now.AddSeconds(35)
do {
    $entries = Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-PowerShell/Operational'; Id = 4103;
        StartTime = $start } -ErrorAction SilentlyContinue
    foreach ($entry in $entries) {
        if ($entry.ProcessId -ne $process.Id -or $entry.UserId.Value -ne $actor -or
            $entry.ProviderName -ne 'Microsoft-Windows-PowerShell') { continue }
        $selector = [System.Diagnostics.Eventing.Reader.EventLogPropertySelector]::new([string[]]@("Event/EventData/Data[@Name='ContextInfo']"))
        try { $context = [string]$entry.GetPropertyValues($selector)[0] }
        finally { $selector.Dispose() }
        $pattern = '(?m)^\s*Runspace ID = ([0-9a-fA-F-]{36})\r?$\n\s*Pipeline ID = \d+\r?$\n\s*Command Name = Set-LocalGroup\r?$\n\s*Command Type = Cmdlet\r?$'
        if ($context -match $pattern) {
            return [ordered]@{
                id = 4103; recordId = $entry.RecordId.ToString(); created = $entry.TimeCreated.ToUniversalTime().ToString('o')
                actorSid = $actor; commandName = 'Set-LocalGroup'; runspaceId = ([guid]$Matches[1]).ToString('D'); stateVerified = $true
            }
        }
    }
    Start-Sleep -Seconds 1
} while ([DateTime]::Now -lt $until)
throw 'The module did not emit the expected native 4103 event.'
