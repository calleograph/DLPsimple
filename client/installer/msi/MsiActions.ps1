param(
    [Parameter(Mandatory)][ValidateSet('install', 'uninstall', 'stop')][string]$Mode,
    [string]$ServerUrl = '',
    [string]$ClientJson = '',
    [string]$Stealth = '',
    [string]$Tamper = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($null -eq $ServerUrl) { $ServerUrl = '' }
if ($null -eq $ClientJson) { $ClientJson = '' }
if ($null -eq $Stealth) { $Stealth = '' }
if ($null -eq $Tamper) { $Tamper = '' }

$program = [Environment]::GetFolderPath('ProgramFiles')
$app = Join-Path $program 'DLPsimple'
$common = [Environment]::GetFolderPath('CommonApplicationData')
$data = Join-Path $common 'DLPsimple'
$shared = Join-Path $data 'shared'
$config = Join-Path $data 'client.json'
$autoUpdate = Join-Path $app 'AutoUpdateClient.ps1'
$deviceControl = Join-Path $app 'DeviceControlService.ps1'
$protectionScript = Join-Path $app 'ConfigureAgentProtection.ps1'
$verifyScript = Join-Path $app 'VerifyUninstallToken.ps1'
$taskName = 'DLPsimple Agent Update'
$legacyTaskName = 'DLPsimple Auto Update'
$serviceName = 'DLPsimpleDeviceControl'
$tamperFlag = Join-Path $data 'tamper.flag'
$tamperToken = Join-Path $data 'tamper.token'
$actionLog = Join-Path $data 'msi-actions.log'
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

function Test-ProtectionFlag([string]$Value) {
    return (($Value -eq '1') -or ($Value -eq 'true'))
}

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

function Get-HttpsOrigin([string]$Value) {
    $uri = $null
    $text = ([string]$Value).Trim()
    if ($text.Length -eq 0) { return $null }
    if (![Uri]::TryCreate($text, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or
        $uri.UserInfo -or $uri.Query -or $uri.Fragment -or ($uri.AbsolutePath -ne '/' -and $uri.AbsolutePath -ne '')) {
        return $null
    }
    return $uri.GetLeftPart([UriPartial]::Authority) + '/'
}

function New-ClientConfigurationFromBundle([string]$BundlePath, [bool]$StealthOn) {
    $raw = Get-Content -LiteralPath $BundlePath -Raw -Encoding UTF8
    if ([string]::IsNullOrWhiteSpace($raw)) { throw 'CLIENT_JSON file is empty.' }
    $source = $raw | ConvertFrom-Json
    if ($null -eq $source) { throw 'CLIENT_JSON file contains no JSON object.' }
    $urlProperty = $source.PSObject.Properties['serverUrl']
    if ($null -eq $urlProperty) { throw 'CLIENT_JSON must contain serverUrl.' }
    $origin = Get-HttpsOrigin ([string]$urlProperty.Value)
    if ($null -eq $origin) {
        throw 'CLIENT_JSON serverUrl must be an HTTPS origin without credentials, path, query or fragment.'
    }
    $managed = $true
    $managedProperty = $source.PSObject.Properties['managedUi']
    if ($null -ne $managedProperty -and $managedProperty.Value -is [bool]) {
        $managed = [bool]$managedProperty.Value
    }
    $hidden = $StealthOn
    $hiddenProperty = $source.PSObject.Properties['hidden']
    if ($null -ne $hiddenProperty -and $hiddenProperty.Value -is [bool]) {
        $hidden = ([bool]$hiddenProperty.Value) -or $StealthOn
    }
    $payload = [ordered]@{
        serverUrl = $origin
        managedUi = $managed
        hidden = $hidden
    }
    $keyProperty = $source.PSObject.Properties['enrollmentKey']
    if ($null -ne $keyProperty -and $keyProperty.Value -is [string] -and
        ([string]$keyProperty.Value) -match '^[A-Za-z0-9._-]{16,200}$') {
        $payload['enrollmentKey'] = [string]$keyProperty.Value
    }
    $json = $payload | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($config, $json, [Text.UTF8Encoding]::new($false))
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
        $token = ''
        if (Test-Path -LiteralPath $tamperToken -PathType Leaf) {
            try {
                $token = (Get-Content -LiteralPath $tamperToken -Raw -Encoding ASCII).Trim()
                if ($token -notmatch '^[0-9A-Fa-f]{32,}$') { $token = '' }
            }
            catch { $token = '' }
        }
        if (Test-Path -LiteralPath $deviceControl -PathType Leaf) {
            $uninstallArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $deviceControl, '-Uninstall')
            if ($token.Length -ge 32) { $uninstallArgs += @('-Token', $token) }
            try {
                & $windowsPowerShell @uninstallArgs
                if ($LASTEXITCODE -ne 0) {
                    Write-ActionLog "device-control-uninstall-exit=$LASTEXITCODE"
                }
            }
            catch {
                Write-ActionLog ('device-control-uninstall-error: ' + ($_.Exception.Message -replace '[\r\n]+', ' '))
            }
        }
        try {
            if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
                try { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue } catch { }
                & sc.exe delete $serviceName | Out-Null
            }
        }
        catch { }
        try {
            Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        }
        catch { }
        Start-Sleep -Milliseconds 1000
        foreach ($task in @($taskName, $legacyTaskName)) {
            try { Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction Stop } catch { }
            try { & cmd.exe /d /c "schtasks.exe /Delete /TN `"$task`" /F >nul 2>nul" } catch { }
        }
        try { Remove-Item -LiteralPath $tamperFlag, $tamperToken -Force -ErrorAction SilentlyContinue } catch { }
        Write-ActionLog 'uninstall-ok'
        exit 0
    }

    $stealthOn = Test-ProtectionFlag $Stealth
    $tamperOn = Test-ProtectionFlag $Tamper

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
        $bundleConfig = $ClientJson.Trim()
        if ($bundleConfig.Length -gt 0) {
            if (!(Test-Path -LiteralPath $bundleConfig -PathType Leaf) -or
                (Get-Item -LiteralPath $bundleConfig -Force).Length -gt 65536) {
                throw 'CLIENT_JSON file is missing or larger than 64 KiB.'
            }
            New-ClientConfigurationFromBundle $bundleConfig $stealthOn
        }
        elseif ($ServerUrl.Trim().Length -gt 0) {
            $origin = Get-HttpsOrigin $ServerUrl
            if ($null -eq $origin) {
                throw 'SERVER_URL must be an HTTPS origin without credentials, path, query or fragment.'
            }
            $payload = [ordered]@{
                serverUrl = $origin
                managedUi = $true
                hidden = $stealthOn
            }
            $json = $payload | ConvertTo-Json -Compress
            [IO.File]::WriteAllText($config, $json, [Text.UTF8Encoding]::new($false))
        }
        else {
            $template = Join-Path $app 'client.example.json'
            Copy-Item -LiteralPath $template -Destination $config -Force
            if ($stealthOn) {
                $example = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
                $example | Add-Member -NotePropertyName hidden -NotePropertyValue $true -Force
                [IO.File]::WriteAllText($config, ($example | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
            }
        }
        Protect-ConfigFile
    }
    elseif (!(Test-Protected $config)) {
        Protect-ConfigFile
    }

    if ($stealthOn -or $tamperOn) {
        if (!(Test-Path -LiteralPath $protectionScript -PathType Leaf)) {
            throw 'ConfigureAgentProtection.ps1 is missing after installation.'
        }
        $protectionArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $protectionScript)
        if ($stealthOn) { $protectionArgs += '-Stealth' }
        if ($tamperOn) { $protectionArgs += '-Tamper' }
        & $windowsPowerShell @protectionArgs
        if ($LASTEXITCODE -ne 0) {
            throw "Agent protection configuration failed with code $LASTEXITCODE"
        }
        if (Test-Path -LiteralPath $config -PathType Leaf) { Protect-ConfigFile }
    }

    if (!(Test-Path -LiteralPath $deviceControl -PathType Leaf)) {
        throw 'DeviceControlService.ps1 is missing after installation.'
    }
    & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $deviceControl -Install
    if ($LASTEXITCODE -ne 0) { throw "Device control service registration failed with code $LASTEXITCODE" }
    if (!(Test-Path -LiteralPath $autoUpdate -PathType Leaf)) {
        throw 'AutoUpdateClient.ps1 is missing after installation.'
    }
    if (!(Test-Path -LiteralPath $verifyScript -PathType Leaf)) {
        throw 'VerifyUninstallToken.ps1 is missing after installation.'
    }
    & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $autoUpdate -Install
    if ($LASTEXITCODE -ne 0) { throw "Auto-update task registration failed with code $LASTEXITCODE" }
    if (!(Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) {
        throw 'Auto-update task was not registered.'
    }
    Write-ActionLog 'install-ok'
    exit 0
}
catch {
    $message = $_.Exception.Message -replace '[\r\n]+', ' '
    Write-ActionLog ('error: ' + $message)
    throw
}
