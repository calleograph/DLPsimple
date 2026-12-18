#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$Uninstall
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

function Wait-ServiceState([string]$Name, [string]$State, [int]$Milliseconds = 15000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($Milliseconds)
    do {
        $output = & sc.exe query $Name 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { return $true }
        if ($output -match ("\b" + [regex]::Escape($State) + "\b")) { return $true }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    return $false
}

function Invoke-Sc([string[]]$Arguments) {
    & sc.exe @Arguments | Out-Null
    return $LASTEXITCODE
}

function Stop-Service {
    $null = Invoke-Sc @('stop', $serviceName)
    $null = Wait-ServiceState $serviceName 'STOPPED'
}

if ($Uninstall) {
    Stop-Service
    $null = Invoke-Sc @('delete', $serviceName)
    Remove-Item -LiteralPath $status -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $state -Recurse -Force -ErrorAction SilentlyContinue
    exit 0
}

if ($Install) {
    if (!(Test-Path -LiteralPath $data -PathType Container)) { New-Item -ItemType Directory -Path $data -Force | Out-Null }
    if (!(Test-Path -LiteralPath $shared -PathType Container)) { New-Item -ItemType Directory -Path $shared -Force | Out-Null }
    if (!(Test-Path -LiteralPath $state -PathType Container)) { New-Item -ItemType Directory -Path $state -Force | Out-Null }
    & icacls.exe $state '/inheritance:r' '/grant:r' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    Stop-Service
    $binary = '"' + $client + '" --device-control'
    if ((Invoke-Sc @('query', $serviceName)) -ne 0) {
        if ((Invoke-Sc @('create', $serviceName, 'binPath=', $binary, 'start=', 'auto', 'obj=', 'LocalSystem',
            'DisplayName=', 'DLPsimple Device Control')) -ne 0) { throw 'sc create failed' }
    }
    else {
        if ((Invoke-Sc @('config', $serviceName, 'binPath=', $binary, 'start=', 'auto', 'obj=', 'LocalSystem',
            'DisplayName=', 'DLPsimple Device Control')) -ne 0) { throw 'sc config failed' }
    }
    $null = Invoke-Sc @('description', $serviceName, 'DLPsimple: control and inventory of removable media')
    $null = Invoke-Sc @('failure', $serviceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/5000')
    if ((Invoke-Sc @('start', $serviceName)) -ne 0) { throw 'sc start failed' }
    $null = Wait-ServiceState $serviceName 'RUNNING' 15000
    exit 0
}
