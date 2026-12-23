#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Stealth,
    [switch]$Tamper
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$common = [Environment]::GetFolderPath('CommonApplicationData')
$data = Join-Path $common 'DLPsimple'
if (!(Test-Path -LiteralPath $data -PathType Container)) { New-Item -ItemType Directory -Path $data -Force | Out-Null }
$config = Join-Path $data 'client.json'

if ($Stealth) {
    if (Test-Path -LiteralPath $config) {
        $json = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
        $json | Add-Member -NotePropertyName hidden -NotePropertyValue $true -Force
        [IO.File]::WriteAllText($config, ($json | ConvertTo-Json -Compress), (New-Object System.Text.UTF8Encoding($false)))
    }
    Set-Content -LiteralPath (Join-Path $data 'stealth.flag') -Value '1' -Encoding ASCII
    $key = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{D45FBA6B-5C4E-4419-A8A6-EDB467B75509}_is1'
    Remove-Item -LiteralPath $key -Recurse -Force -ErrorAction SilentlyContinue
}

if ($Tamper) {
    $tokenPath = Join-Path $data 'tamper.token'
    if (!(Test-Path -LiteralPath $tokenPath)) {
        $bytes = New-Object byte[] 24
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $token = ($bytes | ForEach-Object { $_.ToString('x2') }) -join ''
        Set-Content -LiteralPath $tokenPath -Value $token -Encoding ASCII
    }
    & icacls.exe $tokenPath '/inheritance:r' '/grant:r' '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to protect tamper.token with icacls (exit code $LASTEXITCODE)." }
    Set-Content -LiteralPath (Join-Path $data 'tamper.flag') -Value '1' -Encoding ASCII
}

exit 0
