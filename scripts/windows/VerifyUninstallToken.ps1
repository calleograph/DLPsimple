#Requires -Version 5.1
[CmdletBinding()]
param([string]$Token = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'DLPsimple'
$flag = Join-Path $data 'tamper.flag'
if (!(Test-Path -LiteralPath $flag)) { exit 0 }
$tokenPath = Join-Path $data 'tamper.token'
if (!(Test-Path -LiteralPath $tokenPath)) { exit 1 }
$expected = (Get-Content -LiteralPath $tokenPath -Raw -Encoding ASCII).Trim()
if ($expected -notmatch '^[0-9A-Fa-f]{32,}$') { exit 1 }

function Test-IsElevatedIdentity {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        if ($identity.User.Value -eq 'S-1-5-18') { return $true }
        $principal = New-Object Security.Principal.WindowsPrincipal -ArgumentList $identity
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch { return $false }
}

$provided = ([string]$Token).Trim()
if ($provided.Length -eq 0 -and (Test-IsElevatedIdentity)) {
    $provided = $expected
}
if ($provided.Length -eq 0) { exit 1 }
if ([string]::Equals($provided, $expected, [StringComparison]::OrdinalIgnoreCase)) { exit 0 }
exit 1
