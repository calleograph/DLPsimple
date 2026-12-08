param([Parameter(Mandatory)][string]$Installer)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The administration acceptance changes audit policy only on an ephemeral GitHub-hosted runner.'
}

$audit = Join-Path $env:SystemRoot 'System32/auditpol.exe'
$backup = Join-Path $env:RUNNER_TEMP "dlpsimple-audit-$PID.csv"
$branch = 'SOFTWARE\Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging'
$names = @('EnableScriptBlockLogging', 'EnableScriptBlockInvocationLogging')
$previous = @{}
$registry = [Microsoft.Win32.Registry]::LocalMachine
$priorKey = $registry.OpenSubKey($branch)
if ($priorKey) {
    try {
        foreach ($name in $names) {
            if ($priorKey.GetValueNames() -contains $name) {
                $previous[$name] = @($priorKey.GetValue($name), $priorKey.GetValueKind($name))
            }
        }
    }
    finally { $priorKey.Dispose() }
}

& $audit '/backup' "/file:$backup"
if ($LASTEXITCODE -ne 0) { throw 'Could not back up the runner audit policy.' }
try {
    & $audit '/set' '/subcategory:{0CCE9237-69AE-11D9-BED3-505054503030}' '/success:enable'
    if ($LASTEXITCODE -ne 0) { throw 'Could not enable auditing of the synthetic local group.' }
    $target = $registry.CreateSubKey($branch, $true)
    try {
        foreach ($name in $names) { $target.SetValue($name, 1, [Microsoft.Win32.RegistryValueKind]::DWord) }
    }
    finally { $target.Dispose() }
    & (Join-Path $PSScriptRoot 'test-installer.ps1') $Installer -VerifyAdministrationAudit
}
finally {
    try {
        $target = $registry.OpenSubKey($branch, $true)
        if ($target) {
            try {
                foreach ($name in $names) {
                    if ($previous.ContainsKey($name)) { $target.SetValue($name, $previous[$name][0], $previous[$name][1]) }
                    else { $target.DeleteValue($name, $false) }
                }
            }
            finally { $target.Dispose() }
        }
        if (!$priorKey) { $registry.DeleteSubKey($branch, $false) }
    }
    finally {
        & $audit '/restore' "/file:$backup"
        if ($LASTEXITCODE -ne 0) { throw 'Could not restore the runner audit policy.' }
        Remove-Item -LiteralPath $backup
    }
}
