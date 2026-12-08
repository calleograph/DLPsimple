param([Parameter(Mandatory)][string]$Installer)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The administration acceptance changes audit policy only on an ephemeral GitHub-hosted runner.'
}

$audit = Join-Path $env:SystemRoot 'System32/auditpol.exe'
$backup = Join-Path $env:RUNNER_TEMP "dlpsimple-audit-$PID.csv"
$securityBackup = Join-Path $env:RUNNER_TEMP "dlpsimple-account-policy-$PID.inf"
$net = Join-Path $env:SystemRoot 'System32/net.exe'
$secedit = Join-Path $env:SystemRoot 'System32/secedit.exe'
$originalMinimum = $null
$changedMinimum = $false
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
    & $audit '/set' '/subcategory:{0CCE9235-69AE-11D9-BED3-505054503030}' '/success:enable' '/failure:enable'
    if ($LASTEXITCODE -ne 0) { throw 'Could not enable success and failure auditing of synthetic local account operations.' }
    foreach ($subcategory in '{0CCE9215-69AE-11D9-BED3-505054503030}', '{0CCE9216-69AE-11D9-BED3-505054503030}') {
        & $audit '/set' "/subcategory:$subcategory" '/success:enable'
        if ($LASTEXITCODE -ne 0) { throw 'Could not enable the isolated native logon and logoff audit.' }
    }
    & $secedit '/export' '/cfg' $securityBackup '/areas' 'SECURITYPOLICY' '/quiet'
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the runner local password policy.' }
    $minimumPolicy = Select-String -LiteralPath $securityBackup -Pattern '^MinimumPasswordLength\s*=\s*(\d+)\s*$'
    if (!$minimumPolicy) { throw 'The runner minimum password length is missing.' }
    $originalMinimum = [int]$minimumPolicy.Matches[0].Groups[1].Value
    if ($originalMinimum -lt 8) {
        & $net 'accounts' '/minpwlen:8'
        if ($LASTEXITCODE -ne 0) { throw 'Could not set a minimum length for the isolated password-policy rejection test.' }
        $changedMinimum = $true
    }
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
        try {
            if ($changedMinimum) {
                & $net 'accounts' "/minpwlen:$originalMinimum"
                if ($LASTEXITCODE -ne 0) { throw 'Could not restore the runner minimum password length.' }
            }
        }
        finally {
            & $audit '/restore' "/file:$backup"
            if ($LASTEXITCODE -ne 0) { throw 'Could not restore the runner audit policy.' }
            Remove-Item -LiteralPath $backup
            if (Test-Path -LiteralPath $securityBackup) { Remove-Item -LiteralPath $securityBackup }
        }
    }
}
