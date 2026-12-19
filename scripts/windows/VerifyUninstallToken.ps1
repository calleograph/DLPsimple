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
if ($expected.Length -lt 32) { exit 1 }
if ([string]::Equals($Token.Trim(), $expected, [StringComparison]::OrdinalIgnoreCase)) { exit 0 }
exit 1
