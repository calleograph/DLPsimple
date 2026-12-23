#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$Uninstall,
    [string]$Token = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$serviceName = 'DLPsimpleDeviceControl'
$program = [Environment]::GetFolderPath('ProgramFiles')
$common = [Environment]::GetFolderPath('CommonApplicationData')
$client = Join-Path $program 'DLPsimple\DLPsimple.Client.exe'
$data = Join-Path $common 'DLPsimple'
$state = Join-Path $data 'device-control'
$shared = Join-Path $data 'shared'
$status = Join-Path $shared 'usb-control-status.json'
$stealthFlag = Join-Path $data 'stealth.flag'
$tamperFlag = Join-Path $data 'tamper.flag'
$tamperToken = Join-Path $data 'tamper.token'

function Test-IsElevatedIdentity {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        if ($identity.User.Value -eq 'S-1-5-18') { return $true }
        $principal = New-Object Security.Principal.WindowsPrincipal -ArgumentList $identity
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch { return $false }
}

function Assert-TamperToken {
    if (!(Test-Path -LiteralPath $tamperFlag)) { return }
    $expected = if (Test-Path -LiteralPath $tamperToken) { (Get-Content -LiteralPath $tamperToken -Raw -Encoding ASCII).Trim() } else { '' }
    $provided = ([string]$Token).Trim()
    if ($provided.Length -eq 0 -and (Test-Path -LiteralPath $tamperToken) -and (Test-IsElevatedIdentity)) {
        $provided = $expected
    }
    if (($expected -notmatch '^[0-9A-Fa-f]{32,}$') -or ($provided.Length -eq 0) -or
        (-not $provided.Equals($expected, [StringComparison]::OrdinalIgnoreCase))) {
        Write-Error 'Для управления защищённым агентом укажите токен удаления (tamper.token).'
        exit 1
    }
}

function Wait-ServiceStatus([string]$Name, [string]$Wanted, [int]$Milliseconds = 15000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($Milliseconds)
    do {
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -eq $service -or [string]$service.Status -eq $Wanted) { return $true }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Stop-DeviceControl {
    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($null -eq $service) { return }
    if ([string]$service.Status -ne 'Stopped') {
        Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
        $null = Wait-ServiceStatus $serviceName 'Stopped'
    }
}

if ($Uninstall) {
    Assert-TamperToken
    Stop-DeviceControl
    Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 1000
    if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
        & sc.exe delete $serviceName | Out-Null
    }
    Remove-Item -LiteralPath $status -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $state -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $tamperFlag, $tamperToken -Force -ErrorAction SilentlyContinue
    exit 0
}

if ($Install) {
    if (!(Test-Path -LiteralPath $data -PathType Container)) { New-Item -ItemType Directory -Path $data -Force | Out-Null }
    if (!(Test-Path -LiteralPath $shared -PathType Container)) { New-Item -ItemType Directory -Path $shared -Force | Out-Null }
    if (!(Test-Path -LiteralPath $state -PathType Container)) { New-Item -ItemType Directory -Path $state -Force | Out-Null }
    & icacls.exe $state '/inheritance:r' '/grant:r' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    Stop-DeviceControl
    $binary = '"' + $client + '" --device-control'
    if (!(Get-Service -Name $serviceName -ErrorAction SilentlyContinue)) {
        New-Service -Name $serviceName -BinaryPathName $binary -DisplayName 'DLPsimple Device Control' `
            -Description 'DLPsimple: control and inventory of removable media' -StartupType Automatic | Out-Null
    }
    if (Test-Path -LiteralPath $stealthFlag) {
        & sc.exe config $serviceName DisplayName= 'Windows Device Management' | Out-Null
        & sc.exe description $serviceName 'Windows device management service' | Out-Null
    }
    & sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null
    Start-Service -Name $serviceName
    if (!(Wait-ServiceStatus $serviceName 'Running' 15000)) { throw 'Device control service did not reach Running state.' }
    exit 0
}
