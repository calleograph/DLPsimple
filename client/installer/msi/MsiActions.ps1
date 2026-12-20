param(
    [Parameter(Mandatory)][ValidateSet('install', 'uninstall', 'stop')][string]$Mode,
    [string]$ServerUrl = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($null -eq $ServerUrl) { $ServerUrl = '' }

$program = [Environment]::GetFolderPath('ProgramFiles')
$app = Join-Path $program 'DLPsimple'
$common = [Environment]::GetFolderPath('CommonApplicationData')
$data = Join-Path $common 'DLPsimple'
$shared = Join-Path $data 'shared'
$config = Join-Path $data 'client.json'
$autoUpdate = Join-Path $app 'AutoUpdateClient.ps1'
$deviceControl = Join-Path $app 'DeviceControlService.ps1'
$taskName = 'DLPsimple Agent Update'
$legacyTaskName = 'DLPsimple Auto Update'
$serviceName = 'DLPsimpleDeviceControl'
$actionLog = Join-Path $data 'msi-actions.log'

function Write-ActionLog([string]$Message) {
    try { Add-Content -LiteralPath $actionLog -Value ("{0} {1}" -f [DateTime]::UtcNow.ToString('o'), $Message) -Encoding UTF8 } catch { }
}

function Invoke-Icacls([string]$Path, [string[]]$Arguments) {
    & icacls.exe $Path @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for $Path with code $LASTEXITCODE" }
}

function Test-Protected([string]$Path) {
    try { return [bool](Get-Acl -LiteralPath $Path).AreAccessRulesProtected } catch { return $false }
}

function Protect-DataDirectory {
    Invoke-Icacls $data @('/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F',
        '/grant:r', '*S-1-5-32-544:(OI)(CI)F', '/grant:r', '*S-1-5-32-545:(OI)(CI)RX')
}

function Protect-ConfigFile {
    Invoke-Icacls $config @('/inheritance:r', '/grant:r', '*S-1-5-18:F',
        '/grant:r', '*S-1-5-32-544:F', '/grant:r', '*S-1-5-32-545:R')
}

try {
    Write-ActionLog "mode=$Mode"
    if ($Mode -eq 'stop') {
        & sc.exe stop $serviceName | Out-Null
        for ($i = 0; $i -lt 30; $i++) {
            $query = & sc.exe query $serviceName 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0 -or $query -match '\bSTOPPED\b') { break }
            Start-Sleep -Milliseconds 500
        }
        Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 1000
        Write-ActionLog 'stop-ok'
        exit 0
    }
    if ($Mode -eq 'uninstall') {
        if (Test-Path -LiteralPath $deviceControl -PathType Leaf) {
            & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -NonInteractive `
                -ExecutionPolicy Bypass -File $deviceControl -Uninstall
        }
        else {
            & sc.exe stop $serviceName | Out-Null
            & sc.exe delete $serviceName | Out-Null
        }
        Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 1000
        foreach ($task in @($taskName, $legacyTaskName)) {
            try { Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction Stop } catch { }
            & cmd.exe /d /c "schtasks.exe /Delete /TN `"$task`" /F >nul 2>nul"
        }
        Write-ActionLog 'uninstall-ok'
        exit 0
    }

    if (!(Test-Path -LiteralPath $data -PathType Container)) {
        New-Item -ItemType Directory -Path $data -Force | Out-Null
        Protect-DataDirectory
    }
    elseif (!(Test-Protected $data)) {
        Protect-DataDirectory
    }
    if (!(Test-Path -LiteralPath $shared -PathType Container)) {
        New-Item -ItemType Directory -Path $shared -Force | Out-Null
        Invoke-Icacls $shared @('/grant:r', '*S-1-5-32-545:(OI)(CI)M')
    }
    else {
        Invoke-Icacls $shared @('/grant:r', '*S-1-5-32-545:(OI)(CI)M')
    }

    if (!(Test-Path -LiteralPath $config -PathType Leaf)) {
        $template = Join-Path $app 'client.example.json'
        $url = $ServerUrl.Trim()
        if ($url.Length -gt 0) {
            $uri = $null
            if (![Uri]::TryCreate($url, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or
                $uri.UserInfo -or $uri.Query -or $uri.Fragment -or ($uri.AbsolutePath -ne '/' -and $uri.AbsolutePath -ne '')) {
                throw 'SERVER_URL must be an HTTPS origin without credentials, path, query or fragment.'
            }
            $origin = $uri.GetLeftPart([UriPartial]::Authority) + '/'
            $json = '{"serverUrl":' + (ConvertTo-Json $origin -Compress) + ',"managedUi":true,"hidden":false}'
            [IO.File]::WriteAllText($config, $json, [Text.UTF8Encoding]::new($false))
        }
        else {
            Copy-Item -LiteralPath $template -Destination $config -Force
        }
        Protect-ConfigFile
    }
    elseif (!(Test-Protected $config)) {
        Protect-ConfigFile
    }

    if (!(Test-Path -LiteralPath $deviceControl -PathType Leaf)) {
        throw 'DeviceControlService.ps1 is missing after installation.'
    }
    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -NonInteractive `
        -ExecutionPolicy Bypass -File $deviceControl -Install
    if ($LASTEXITCODE -ne 0) { throw "Device control service registration failed with code $LASTEXITCODE" }
    if (!(Test-Path -LiteralPath $autoUpdate -PathType Leaf)) {
        throw 'AutoUpdateClient.ps1 is missing after installation.'
    }
    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -NonInteractive `
        -ExecutionPolicy Bypass -File $autoUpdate -Install
    if ($LASTEXITCODE -ne 0) { throw "Auto-update task registration failed with code $LASTEXITCODE" }
    if (!(Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) {
        throw 'Auto-update task was not registered.'
    }
    Write-ActionLog 'install-ok'
}
catch {
    $message = $_.Exception.Message -replace '[\r\n]+', ' '
    Write-ActionLog ('error: ' + $message)
    throw
}
