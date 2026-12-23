#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$Download,
    [switch]$Apply,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.Security

$taskName = 'DLPsimple Agent Update'
$legacyTaskName = 'DLPsimple Auto Update'
$program = [Environment]::GetFolderPath('ProgramFiles')
$common = [Environment]::GetFolderPath('CommonApplicationData')
if ([string]::IsNullOrEmpty($program)) { $program = '.' }
if ([string]::IsNullOrEmpty($common)) { $common = '.' }
$client = Join-Path $program 'DLPsimple\DLPsimple.Client.exe'
$serviceName = 'DLPsimpleDeviceControl'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D45FBA6B-5C4E-4419-A8A6-EDB467B75509}_is1'
$uninstallRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall'

$script:scriptFile = $PSCommandPath
$script:dataDirOverride = $null
$script:staging = $null
$script:http = $null
$script:deadline = $null
$script:stopped = $false
$script:installerStarted = $false
$script:rollbackDone = $false
$script:applyTarget = $null
$script:applyOldVersion = $null
$script:applyPackageShaLower = $null
$script:applyOldDisplayVersion = $null

function Get-DataDir {
    if ($script:dataDirOverride) { return $script:dataDirOverride }
    return (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'DLPsimple')
}

function Get-LogPath { Join-Path (Get-DataDir) 'auto-update.log' }
function Get-PendingDir { Join-Path (Get-DataDir) 'pending-update' }
function Get-PendingExePath { Join-Path (Get-PendingDir) 'DLPsimple-Setup-win-x64.exe' }
function Get-PendingMsiPath { Join-Path (Get-PendingDir) 'DLPsimple-Agent-win-x64.msi' }
function Get-PendingManifestPath { Join-Path (Get-PendingDir) 'pending.json' }
function Get-FailuresPath { Join-Path (Get-DataDir) 'update-failures.json' }
function Get-StatusPath { Join-Path (Get-DataDir) 'auto-update-status.json' }
function Get-BackupDir { Join-Path (Get-DataDir) 'update-backup' }

function Get-PropValue($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    if ($Object -is [Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Get-AsciiCode([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return 'error' }
    $clean = ($Text -replace '[^A-Za-z0-9._-]+', '-').Trim('-')
    if ($clean.Length -gt 48) { $clean = $clean.Substring(0, 48) }
    if ($clean.Length -eq 0) { return 'error' }
    return $clean
}

function Write-AutoUpdateLog([string]$Message) {
    try {
        $log = Get-LogPath
        $directory = Split-Path -Parent $log
        if (!(Test-Path -LiteralPath $directory -PathType Container)) { return }
        if ((Test-Path -LiteralPath $log -PathType Leaf) -and (Get-Item -LiteralPath $log).Length -gt 131072) {
            $tail = Get-Content -LiteralPath $log -Tail 100 -ErrorAction SilentlyContinue
            Set-Content -LiteralPath $log -Value $tail -Encoding UTF8
        }
        Add-Content -LiteralPath $log -Value ("{0} {1}" -f [DateTime]::UtcNow.ToString('o'), $Message) -Encoding UTF8
    }
    catch { }
}

function Clear-PendingUpdate {
    $manifest = Get-PendingManifestPath
    $exe = Get-PendingExePath
    $msi = Get-PendingMsiPath
    Remove-Item -LiteralPath $manifest, $exe, $msi, ($exe + '.new'), ($msi + '.new'), ($manifest + '.tmp') `
        -Force -ErrorAction SilentlyContinue
}

function Get-ManifestKind($Manifest) {
    $property = $null
    if ($null -ne $Manifest) { $property = $Manifest.PSObject.Properties['kind'] }
    if ($null -ne $property -and [string]$property.Value -eq 'msi') { return 'msi' }
    return 'exe'
}

function Test-MsiInstall {
    try {
        $entries = @(Get-ItemProperty -Path ($uninstallRoot + '\*') -ErrorAction SilentlyContinue)
        foreach ($entry in $entries) {
            $name = [string](Get-PropValue $entry 'DisplayName')
            $child = [string](Get-PropValue $entry 'PSChildName')
            if ($name -like 'DLPsimple*' -and $child -match '^\{[0-9A-Fa-f-]{36}\}$') { return $true }
        }
        return $false
    }
    catch { return $false }
}

function Test-MsiOleHeader([string]$Path) {
    try {
        if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
        $stream = [IO.File]::OpenRead($Path)
        try {
            $header = New-Object byte[] 8
            $read = $stream.Read($header, 0, 8)
            if ($read -lt 8) { return $false }
            $expected = [byte[]](0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1)
            for ($i = 0; $i -lt 8; $i++) {
                if ($header[$i] -ne $expected[$i]) { return $false }
            }
            return $true
        }
        finally { $stream.Dispose() }
    }
    catch { return $false }
}

function Get-TargetPackageInfo($Plan, [string]$TargetVersion) {
    $msiUrl = [string](Get-PropValue $Plan 'msiDownloadUrl')
    $msiSha = [string](Get-PropValue $Plan 'msiSha256')
    $msiSize = Get-PropValue $Plan 'msiSize'
    $msiValid = ($msiUrl.Length -gt 0) -and ($msiSha -match '^[0-9A-Fa-f]{64}$') -and
        ($null -ne $msiSize) -and ($msiSize -is [ValueType]) -and
        ([long]$msiSize -ge 1) -and ([long]$msiSize -le 256MB)
    if ((Test-MsiInstall) -and $msiValid) {
        return @{
            Kind = 'msi'
            Url = $msiUrl
            Sha256 = $msiSha.ToUpperInvariant()
            Size = [long]$msiSize
        }
    }
    $exeUrl = [string](Get-PropValue $Plan 'downloadUrl')
    $exeSha = [string](Get-PropValue $Plan 'sha256')
    $exeSize = Get-PropValue $Plan 'size'
    return @{
        Kind = 'exe'
        Url = $exeUrl
        Sha256 = $exeSha.ToUpperInvariant()
        Size = [long]$exeSize
    }
}

function Test-PackageLocation([Uri]$Origin, [string]$RawUrl, [string]$TargetVersion, [string]$Kind) {
    if ([string]::IsNullOrWhiteSpace($RawUrl)) { return $false }
    if ($RawUrl -match '\s') { return $false }
    $uri = $null
    try { $uri = [Uri]::new($Origin, $RawUrl) }
    catch { return $false }
    if ($uri.Scheme -ne 'https') { return $false }
    if ($uri.UserInfo.Length -ne 0) { return $false }
    if ($uri.Fragment.Length -ne 0) { return $false }
    if ($uri.GetLeftPart([UriPartial]::Authority) -ne $Origin.GetLeftPart([UriPartial]::Authority)) { return $false }
    if ($uri.AbsolutePath -ne '/api/v1/device/update/package') { return $false }
    $query = $uri.Query
    if ($query -eq '?') { $query = '' }
    $versionSeen = $false
    $formatSeen = $false
    if ($query.Length -gt 0) {
        if (!$query.StartsWith('?')) { return $false }
        $rest = $query.Substring(1)
        if ($rest.Length -eq 0) { return $false }
        foreach ($pair in ($rest -split '&')) {
            if ($pair.Length -eq 0) { return $false }
            $equals = $pair.IndexOf('=')
            if ($equals -lt 1) { return $false }
            $key = $pair.Substring(0, $equals)
            $value = $pair.Substring($equals + 1)
            if ($key -eq 'version') {
                if ($versionSeen) { return $false }
                $versionSeen = $true
                try { $decoded = [Uri]::UnescapeDataString($value) }
                catch { return $false }
                if ($decoded -cne $TargetVersion) { return $false }
            }
            elseif ($key -eq 'format') {
                if ($formatSeen) { return $false }
                if ($Kind -ne 'msi') { return $false }
                if ($value -cne 'msi') { return $false }
                $formatSeen = $true
            }
            else { return $false }
        }
    }
    if ($Kind -eq 'msi' -and !$versionSeen) { return $false }
    return $true
}

function Write-AtomicTextFile([string]$Path, [string]$Content) {
    $tmp = $Path + '.' + $PID + '.tmp'
    try {
        [IO.File]::WriteAllText($tmp, $Content, [Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $tmp -Destination $Path -Force -ErrorAction Stop
    }
    finally {
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
}

function Write-UpdateStatus($State, $Target, [string]$Code) {
    try {
        $allowed = @('current', 'downloaded', 'applying', 'rolled-back', 'failed')
        if ($allowed -notcontains [string]$State) { return }
        $targetValue = $null
        if ($null -ne $Target) {
            $text = [string]$Target
            if ($text.Length -gt 0) { $targetValue = $text }
        }
        $payload = [ordered]@{
            state = [string]$State
            target = $targetValue
            code = [string]$Code
            at = [DateTimeOffset]::UtcNow.ToString('o')
        }
        $json = $payload | ConvertTo-Json -Compress
        Write-AtomicTextFile (Get-StatusPath) $json
    }
    catch { }
}

function Get-FailureRecord {
    try {
        $path = Get-FailuresPath
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
        $raw = [IO.File]::ReadAllText($path)
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        return ($raw | ConvertFrom-Json)
    }
    catch { return $null }
}

function Test-UpdateCooldown([string]$VersionText, [string]$PackageSha) {
    $record = Get-FailureRecord
    if ($null -eq $record) { return $false }
    try {
        $recordVersion = [string](Get-PropValue $record 'version')
        $recordSha = ([string](Get-PropValue $record 'sha256')).ToLowerInvariant()
        $failedAtText = [string](Get-PropValue $record 'failedAt')
        if ($recordVersion -ne $VersionText) { return $false }
        if ($PackageSha.Length -eq 0 -or $recordSha -ne $PackageSha.ToLowerInvariant()) { return $false }
        $failedAt = [DateTimeOffset]::Parse($failedAtText, [Globalization.CultureInfo]::InvariantCulture)
        $age = [DateTimeOffset]::UtcNow - $failedAt
        return ($age.TotalHours -lt 6)
    }
    catch { return $false }
}

function Write-FailureRecord([string]$VersionText, [string]$PackageShaLower, [string]$Code, [string]$Rollback) {
    try {
        $payload = [ordered]@{
            version = $VersionText
            sha256 = $PackageShaLower.ToLowerInvariant()
            failedAt = [DateTimeOffset]::UtcNow.ToString('o')
            code = [string]$Code
            rollback = [string]$Rollback
        }
        $json = $payload | ConvertTo-Json -Compress
        $directory = Get-DataDir
        if (!(Test-Path -LiteralPath $directory -PathType Container)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }
        Write-AtomicTextFile (Get-FailuresPath) $json
    }
    catch { }
}

function Get-ApplyFailureCode([bool]$ExitOk, [bool]$VersionOk, [bool]$SigOk, [bool]$ServiceOk, [bool]$AgentOk) {
    if (!$ExitOk) { return 'install-exit' }
    if (!$VersionOk) { return 'version-mismatch' }
    if (!$SigOk) { return 'signature-invalid' }
    if (!$ServiceOk) { return 'service-not-running' }
    if (!$AgentOk) { return 'agent-not-running' }
    return $null
}

function Test-SafeServerUrl([string]$Url) {
    if ([string]::IsNullOrWhiteSpace($Url)) { return $false }
    if ($Url.Length -gt 512) { return $false }
    if (!$Url.StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) { return $false }
    if ($Url -notmatch '^[A-Za-z0-9:/.+-]+$') { return $false }
    return $true
}

function Get-MsiServerUrlFromConfig([string]$DataDir) {
    try {
        $configPath = Join-Path $DataDir 'client.json'
        if (!(Test-Path -LiteralPath $configPath -PathType Leaf)) { return $null }
        $raw = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        $configuration = $raw | ConvertFrom-Json
        $url = [string](Get-PropValue $configuration 'serverUrl')
        if (Test-SafeServerUrl $url) { return $url }
        return $null
    }
    catch { return $null }
}

function Get-MsiInstallerArguments([string]$PackagePath, [string]$DataDir, $ServerUrl = $null) {
    $logPath = Join-Path $DataDir 'msi-update.log'
    $arguments = '/i "' + $PackagePath + '" /qn /norestart /L*v "' + $logPath + '"'
    if ($null -eq $ServerUrl) {
        $ServerUrl = Get-MsiServerUrlFromConfig $DataDir
    }
    $text = [string]$ServerUrl
    if (Test-SafeServerUrl $text) {
        $arguments += ' SERVER_URL="' + $text + '"'
    }
    return $arguments
}

function Get-ExeInstallerArguments {
    return '/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTEXITCODE=3010 /NOFORCECLOSEAPPLICATIONS /NORESTARTAPPLICATIONS'
}

function Register-UpdateTask {
    $scriptPath = '"' + $script:scriptFile + '"'
    $commonArgs = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File ' + $scriptPath
    $actions = @(
        (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ($commonArgs + ' -Download')),
        (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ($commonArgs + ' -Apply'))
    )
    $trigger = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes 5) `
        -RepetitionDuration (New-TimeSpan -Days 3650)
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 60)
    Remove-UpdateTask $legacyTaskName
    $registration = @{
        TaskName = $taskName; Action = $actions; Trigger = $trigger; Principal = $principal
        Settings = $settings; Force = $true
    }
    try { Register-ScheduledTask @registration -ErrorAction Stop | Out-Null }
    catch {
        Remove-UpdateTask $taskName
        Register-ScheduledTask @registration -ErrorAction Stop | Out-Null
    }
}

function Ensure-UpdateTaskLimit {
    try {
        $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($null -eq $task) { return }
        $limit = [string]$task.Settings.ExecutionTimeLimit
        if ($limit -in @('PT1H', 'PT60M', '60:00:00')) { return }
        Register-UpdateTask
        Write-AutoUpdateLog 'task-limit-updated: 60m'
    }
    catch { }
}

function Remove-UpdateTask([string]$Name) {
    try { Unregister-ScheduledTask -TaskName $Name -Confirm:$false -ErrorAction Stop | Out-Null; return } catch { }
    try { & schtasks.exe /Delete /TN $Name /F 2>$null | Out-Null } catch { }
}

function Restart-Clients {
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return }
    $owners = @{}
    foreach ($explorer in @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" -ErrorAction SilentlyContinue)) {
        try {
            $owner = Invoke-CimMethod -InputObject $explorer -MethodName GetOwner -ErrorAction SilentlyContinue
            if ($owner.User) {
                $key = if ($owner.Domain) { "$($owner.Domain)\$($owner.User)" } else { [string]$owner.User }
                $owners[$key] = $true
            }
        }
        catch { }
    }
    foreach ($user in $owners.Keys) {
        $name = 'DLPsimpleStart-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
        try {
            $action = New-ScheduledTaskAction -Execute $client
            $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
            Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Force | Out-Null
            Start-ScheduledTask -TaskName $name
            Start-Sleep -Seconds 2
        }
        catch { }
        finally { try { Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue } catch { } }
    }
}

function Read-MachineRegistration {
    $registration = Join-Path (Get-DataDir) 'shared\registration'
    if (!(Test-Path -LiteralPath $registration -PathType Leaf)) { return $null }
    $bytes = [IO.File]::ReadAllBytes($registration)
    $entropy = [Text.Encoding]::UTF8.GetBytes('DLPsimple.Client.MachineRegistration.v1')
    $plain = [Security.Cryptography.ProtectedData]::Unprotect($bytes, $entropy,
        [Security.Cryptography.DataProtectionScope]::LocalMachine)
    $state = [Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json
    $origin = [Uri]([string]$state.origin)
    $token = [string]$state.credentials.deviceToken
    if ($origin.Scheme -ne 'https' -or $origin.AbsolutePath -ne '/' -or $origin.UserInfo -or $origin.Query -or
        $origin.Fragment -or $token -notmatch '^[a-f0-9]{64}$') { return $null }
    return @{ Origin = $origin; Token = $token }
}

function Get-ClientVersion {
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return $null }
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($client)
    return [Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart)
}

function Test-InstalledClientVersion([string]$TargetVersion) {
    try {
        if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return $false }
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($client)
        $product = ([string]$info.ProductVersion).Trim()
        $productOk = ($product -ceq $TargetVersion) -or $product.StartsWith($TargetVersion + '+', [StringComparison]::Ordinal)
        $parsed = [Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart)
        $fileOk = ($parsed.ToString(3) -eq $TargetVersion)
        return ($productOk -and $fileOk)
    }
    catch { return $false }
}

function Test-InstalledClientSignature([string]$ExpectedThumbprint) {
    try {
        if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return $false }
        $signature = Get-AuthenticodeSignature -LiteralPath $client
        return ($signature.Status -eq 'Valid' -and $null -ne $signature.SignerCertificate -and
            $signature.SignerCertificate.Thumbprint -eq $ExpectedThumbprint)
    }
    catch { return $false }
}

function Test-DeviceServiceRunning {
    try {
        $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
        if ($null -eq $service) { return $false }
        if ($service.Status -ne 'Running') {
            try { Start-Service -Name $serviceName -ErrorAction SilentlyContinue } catch { }
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        do {
            $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            if ($null -ne $service -and $service.Status -eq 'Running') { return $true }
            Start-Sleep -Milliseconds 500
        } while ([DateTime]::UtcNow -lt $deadline)
        return $false
    }
    catch { return $false }
}

function Test-AgentProcessesRunning {
    try {
        $agentProcesses = @(Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue)
        if ($agentProcesses.Count -lt 1) { return $false }
        $explorer = @(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue)
        if ($explorer.Count -eq 0) { return $true }
        foreach ($process in $agentProcesses) {
            try { if ($process.SessionId -ne 0) { return $true } } catch { }
        }
        return $false
    }
    catch { return $false }
}

function Save-InstallBackup([string]$SourceDir, [string]$ExpectedVersion = '') {
    $backupDir = Get-BackupDir
    $markerPath = $backupDir + '.version.txt'
    if ($ExpectedVersion.Length -gt 0 -and (Test-Path -LiteralPath $markerPath -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $backupDir 'DLPsimple.Client.exe') -PathType Leaf)) {
        $savedVersion = [IO.File]::ReadAllText($markerPath).Trim()
        $backedExeExisting = Get-Item -LiteralPath (Join-Path $backupDir 'DLPsimple.Client.exe') -ErrorAction SilentlyContinue
        if ($savedVersion -eq $ExpectedVersion -and $null -ne $backedExeExisting -and $backedExeExisting.Length -gt 0) {
            Write-AutoUpdateLog ("backup-reused " + $ExpectedVersion)
            return $backupDir
        }
    }
    Remove-Item -LiteralPath $markerPath -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $backupDir) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    if (!(Test-Path -LiteralPath $SourceDir -PathType Container)) { throw 'backup-failed' }
    Copy-Item -Path (Join-Path $SourceDir '*') -Destination $backupDir -Recurse -Force -ErrorAction Stop
    $backedExe = Join-Path $backupDir 'DLPsimple.Client.exe'
    if (!(Test-Path -LiteralPath $backedExe -PathType Leaf) -or (Get-Item -LiteralPath $backedExe).Length -le 0) {
        throw 'backup-failed'
    }
    Write-AtomicTextFile $markerPath $ExpectedVersion
    return $backupDir
}

function Restore-InstallBackup([string]$DestinationDir) {
    $backupDir = Get-BackupDir
    if (!(Test-Path -LiteralPath $backupDir -PathType Container)) { throw 'backup-missing' }
    $entries = @(Get-ChildItem -LiteralPath $backupDir -Force -ErrorAction Stop)
    if ($entries.Count -eq 0) { throw 'backup-empty' }
    if (!(Test-Path -LiteralPath $DestinationDir -PathType Container)) {
        New-Item -ItemType Directory -Path $DestinationDir -Force -ErrorAction Stop | Out-Null
    }
    Copy-Item -Path (Join-Path $backupDir '*') -Destination $DestinationDir -Recurse -Force -ErrorAction Stop
    return $backupDir
}

function Invoke-ApplyRollback([string]$Target, [string]$OldVersion, [string]$PackageShaLower,
    [string]$FailCode, $OldDisplayVersion) {
    $script:rollbackDone = $true
    $restoredOk = $false
    try {
        try { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue } catch { }
        try {
            $stopped = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            while ($null -ne $stopped -and $stopped.Status -ne 'Stopped' -and [DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 250
                $stopped.Refresh()
            }
        }
        catch { }
        try {
            Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue |
                Stop-Process -Force -ErrorAction SilentlyContinue
        }
        catch { }
        Start-Sleep -Seconds 1
        $installDir = Split-Path -Parent $client
        Restore-InstallBackup $installDir | Out-Null
        if ($null -ne $OldDisplayVersion -and ([string]$OldDisplayVersion).Length -gt 0 -and
            (Test-Path -LiteralPath $uninstallKey)) {
            Set-ItemProperty -LiteralPath $uninstallKey -Name DisplayVersion -Value ([string]$OldDisplayVersion) `
                -ErrorAction SilentlyContinue
        }
        try { Register-UpdateTask } catch { Write-AutoUpdateLog 'rollback-task-failed' }
        $serviceOk = $false
        try {
            $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            if ($null -ne $service -and $service.Status -ne 'Running') {
                Start-Service -Name $serviceName -ErrorAction SilentlyContinue
            }
            $deadline = [DateTime]::UtcNow.AddSeconds(20)
            do {
                $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
                if ($null -ne $service -and $service.Status -eq 'Running') { $serviceOk = $true; break }
                Start-Sleep -Milliseconds 500
            } while ([DateTime]::UtcNow -lt $deadline)
        }
        catch { }
        try { Restart-Clients } catch { Write-AutoUpdateLog 'restart-failed' }
        $restoredVersion = $null
        try {
            if (Test-Path -LiteralPath $client -PathType Leaf) {
                $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($client)
                $restoredVersion = ([Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart)).ToString(3)
            }
        }
        catch { }
        $restoredOk = ($serviceOk -and ($restoredVersion -eq $OldVersion))
    }
    catch {
        $restoredOk = $false
    }
    Clear-PendingUpdate
    if ($restoredOk) {
        Write-FailureRecord $Target $PackageShaLower $FailCode 'restored'
        Write-UpdateStatus 'rolled-back' $Target 'restored'
        Write-AutoUpdateLog ("rolled-back " + $Target + " -> " + $OldVersion)
        $script:stopped = $false
        return $true
    }
    Write-FailureRecord $Target $PackageShaLower $FailCode 'failed'
    Write-UpdateStatus 'failed' $Target 'rollback-failed'
    Write-AutoUpdateLog ("rollback-failed " + $Target)
    return $false
}

function Invoke-Download {
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) { Clear-PendingUpdate; return }
    $registration = Read-MachineRegistration
    if ($null -eq $registration) { Clear-PendingUpdate; return }

    $current = Get-ClientVersion
    $currentSignature = Get-AuthenticodeSignature -LiteralPath $client
    if ($currentSignature.Status -ne 'Valid' -or !$currentSignature.SignerCertificate) {
        Write-AutoUpdateLog 'skipped-invalid-client-signature'
        return
    }
    $signer = $currentSignature.SignerCertificate.Thumbprint

    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $script:http = [Net.Http.HttpClient]::new($handler)
    $script:http.Timeout = [TimeSpan]::FromSeconds(60)
    $script:http.MaxResponseContentBufferSize = 16384
    $script:http.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $registration.Token)
    $script:deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(15))

    $response = $script:http.GetAsync([Uri]::new($registration.Origin, '/api/v1/device/update'), $script:deadline.Token).GetAwaiter().GetResult()
    try {
        if ($response.StatusCode -eq [Net.HttpStatusCode]::NoContent) {
            Clear-PendingUpdate
            Write-UpdateStatus 'current' $null 'no-update'
            return
        }
        $null = $response.EnsureSuccessStatusCode()
        $plan = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    }
    finally { $response.Dispose() }

    $target = $null
    $planVersion = [string](Get-PropValue $plan 'version')
    $planSha = [string](Get-PropValue $plan 'sha256')
    $planSize = Get-PropValue $plan 'size'
    if ($planVersion -notmatch '^[0-9]{1,6}(\.[0-9]{1,6}){2}$' -or
        ![Version]::TryParse($planVersion, [ref]$target) -or
        $planSha -notmatch '^[0-9A-Fa-f]{64}$' -or
        $null -eq $planSize -or $planSize -isnot [ValueType] -or
        [long]$planSize -lt 1 -or [long]$planSize -gt 256MB) {
        Clear-PendingUpdate
        Write-AutoUpdateLog 'plan-invalid: pending update cleared'
        Write-UpdateStatus 'failed' $null 'plan-invalid'
        return
    }

    $isMsi = Test-MsiInstall
    $targetInfo = Get-TargetPackageInfo $plan $target.ToString(3)
    $kind = [string]$targetInfo.Kind
    $packageUrl = [string]$targetInfo.Url
    $packageSha = [string]$targetInfo.Sha256
    $packageSize = [long]$targetInfo.Size
    if ($isMsi -and $kind -eq 'exe') {
        Write-AutoUpdateLog 'msi-package-unavailable: fallback to exe'
    }
    if (!(Test-PackageLocation $registration.Origin $packageUrl $target.ToString(3) $kind)) {
        Clear-PendingUpdate
        Write-AutoUpdateLog 'plan-origin-mismatch: pending update cleared'
        Write-UpdateStatus 'failed' $target.ToString(3) 'plan-origin-mismatch'
        return
    }
    if ($target -le $current) {
        Clear-PendingUpdate
        Write-AutoUpdateLog "current $current"
        Write-UpdateStatus 'current' $current.ToString(3) 'no-update'
        return
    }
    if (Test-UpdateCooldown $target.ToString(3) $packageSha) {
        Clear-PendingUpdate
        Write-AutoUpdateLog ("cooldown-skipped " + $target)
        return
    }

    $pendingDir = Get-PendingDir
    if (!(Test-Path -LiteralPath $pendingDir -PathType Container)) {
        New-Item -ItemType Directory -Path $pendingDir -Force | Out-Null
    }
    $finalPackage = if ($kind -eq 'msi') { Get-PendingMsiPath } else { Get-PendingExePath }
    $oppositePackage = if ($kind -eq 'msi') { Get-PendingExePath } else { Get-PendingMsiPath }
    $staging = $finalPackage + '.new'
    $script:staging = $staging
    Remove-Item -LiteralPath (Get-PendingManifestPath), $finalPackage, $oppositePackage,
        ($finalPackage + '.new'), ($oppositePackage + '.new'), ((Get-PendingManifestPath) + '.tmp') `
        -Force -ErrorAction SilentlyContinue

    $packageUri = [Uri]::new($registration.Origin, $packageUrl)
    $response = $script:http.GetAsync($packageUri,
        [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $script:deadline.Token).GetAwaiter().GetResult()
    try {
        if ($response.StatusCode -eq [Net.HttpStatusCode]::Conflict) {
            Clear-PendingUpdate
            $script:staging = $null
            Write-AutoUpdateLog 'package-changed: server returned 409, retry on next run'
            return
        }
        $null = $response.EnsureSuccessStatusCode()
        if ($response.Content.Headers.ContentLength -ne $packageSize) { throw 'unexpected-size' }
        $incoming = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $file = [IO.File]::Open($staging, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $buffer = [byte[]]::new(65536)
            while (($read = $incoming.ReadAsync($buffer, 0, $buffer.Length, $script:deadline.Token).GetAwaiter().GetResult()) -gt 0) {
                if ($file.Length + $read -gt $packageSize) { throw 'package-too-large' }
                $file.Write($buffer, 0, $read)
            }
            if ($file.Length -ne $packageSize) { throw 'incomplete-package' }
        }
        finally { $file.Dispose() }
    }
    finally { $response.Dispose() }

    $actualHash = (Get-FileHash -LiteralPath $staging -Algorithm SHA256).Hash
    if ($actualHash -ne $packageSha.ToUpperInvariant()) {
        Write-UpdateStatus 'failed' $target.ToString(3) 'package-verify-failed'
        throw 'hash-mismatch'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $staging
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $signer) {
        Write-UpdateStatus 'failed' $target.ToString(3) 'package-verify-failed'
        throw 'signature-mismatch'
    }
    if ($kind -eq 'msi') {
        if (!(Test-MsiOleHeader $staging)) {
            Write-UpdateStatus 'failed' $target.ToString(3) 'package-verify-failed'
            throw 'package-format-mismatch'
        }
    }
    else {
        $packageInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($staging)
        if (([string]$packageInfo.ProductName).Trim() -cne 'DLPsimple' -or
            ([string]$packageInfo.ProductVersion).Trim() -cne $target.ToString(3)) {
            Write-UpdateStatus 'failed' $target.ToString(3) 'package-verify-failed'
            throw 'package-version-mismatch'
        }
    }

    Move-Item -LiteralPath $staging -Destination $finalPackage -Force
    $script:staging = $null
    $manifestPath = (Get-PendingManifestPath) + '.tmp'
    $manifestJson = [ordered]@{
        version = $target.ToString(3)
        kind = $kind
        sha256 = $actualHash
        size = $packageSize
    } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($manifestPath, $manifestJson, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $manifestPath -Destination (Get-PendingManifestPath) -Force
    Write-UpdateStatus 'downloaded' $target.ToString(3) 'ok'
    Write-AutoUpdateLog "downloaded $target"
}

function Invoke-InstallerWithTimeout([string]$FilePath, [string]$Arguments, [int]$TimeoutSeconds) {
    $proc = Start-Process -FilePath $FilePath -ArgumentList $Arguments -PassThru
    # Capture process handle immediately so ExitCode stays available on Windows PowerShell 5.1.
    $null = $proc.Handle
    try {
        if (!$proc.WaitForExit($TimeoutSeconds * 1000)) {
            Write-AutoUpdateLog ("install-timeout: stopping pid " + $proc.Id)
            try { & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null } catch { }
            try { $proc.WaitForExit(10000) | Out-Null } catch { }
            Start-Sleep -Seconds 3
            throw ('install-timeout after ' + $TimeoutSeconds + 's')
        }
        $proc.Refresh()
        $code = $proc.ExitCode
        if ($null -eq $code) { throw 'install-exit-code-unavailable' }
        return [int]$code
    }
    finally {
        try { $proc.Dispose() } catch { }
    }
}

function Invoke-Apply {
    Ensure-UpdateTaskLimit
    $manifestPath = Get-PendingManifestPath
    if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { return }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $kind = Get-ManifestKind $manifest
    $packagePath = if ($kind -eq 'msi') { Get-PendingMsiPath } else { Get-PendingExePath }
    if (!(Test-Path -LiteralPath $packagePath -PathType Leaf)) {
        Clear-PendingUpdate
        Write-AutoUpdateLog 'pending-incomplete: pending update cleared'
        return
    }
    $target = $null
    $manifestVersion = [string](Get-PropValue $manifest 'version')
    $manifestSha = [string](Get-PropValue $manifest 'sha256')
    $manifestSize = Get-PropValue $manifest 'size'
    if ($manifestVersion -notmatch '^[0-9]{1,6}(\.[0-9]{1,6}){2}$' -or
        ![Version]::TryParse($manifestVersion, [ref]$target) -or
        $manifestSha -notmatch '^[0-9A-Fa-f]{64}$' -or
        $null -eq $manifestSize -or $manifestSize -isnot [ValueType] -or
        [long]$manifestSize -lt 1 -or [long]$manifestSize -gt 256MB) {
        throw 'invalid-pending-manifest'
    }
    $packageShaLower = $manifestSha.ToLowerInvariant()
    if (Test-UpdateCooldown $target.ToString(3) $packageShaLower) {
        Clear-PendingUpdate
        Write-AutoUpdateLog ("apply-cooldown-skipped " + $target)
        return
    }
    $current = Get-ClientVersion
    if ($null -eq $current) { return }
    if ($target -le $current) {
        Clear-PendingUpdate
        try {
            $existingService = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            if ($null -ne $existingService -and $existingService.Status -ne 'Running') {
                Start-Service -Name $serviceName -ErrorAction SilentlyContinue
            }
        } catch { }
        Write-UpdateStatus 'current' $current.ToString(3) 'ok'
        return
    }
    $packageFile = Get-Item -LiteralPath $packagePath
    if ($packageFile.Length -ne [long]$manifestSize) { throw 'pending-size-mismatch' }
    $actualHash = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash
    if ($actualHash -ne $manifestSha.ToUpperInvariant()) { throw 'pending-hash-mismatch' }
    $currentSignature = Get-AuthenticodeSignature -LiteralPath $client
    $signature = Get-AuthenticodeSignature -LiteralPath $packagePath
    if ($currentSignature.Status -ne 'Valid' -or $signature.Status -ne 'Valid' -or
        !$currentSignature.SignerCertificate -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $currentSignature.SignerCertificate.Thumbprint) {
        throw 'pending-signature-mismatch'
    }
    if ($kind -eq 'msi') {
        if (!(Test-MsiOleHeader $packagePath)) { throw 'pending-format-mismatch' }
    }
    else {
        $packageInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($packagePath)
        if (([string]$packageInfo.ProductName).Trim() -cne 'DLPsimple' -or
            ([string]$packageInfo.ProductVersion).Trim() -cne $target.ToString(3)) {
            throw 'pending-version-mismatch'
        }
    }
    $expectedThumb = $currentSignature.SignerCertificate.Thumbprint
    $oldVersion = $current.ToString(3)
    $script:applyTarget = $target.ToString(3)
    $script:applyOldVersion = $oldVersion
    $script:applyPackageShaLower = $packageShaLower
    $installDir = Split-Path -Parent $client
    $oldDisplayVersion = $null
    try {
        $key = Get-ItemProperty -LiteralPath $uninstallKey -ErrorAction Stop
        $value = Get-PropValue $key 'DisplayVersion'
        if ($null -ne $value) { $oldDisplayVersion = [string]$value }
    }
    catch { $oldDisplayVersion = $null }
    $script:applyOldDisplayVersion = $oldDisplayVersion

    Write-UpdateStatus 'applying' $target.ToString(3) 'ok'
    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        $script:stopped = $true
        Stop-Service -Name 'DLPsimpleDeviceControl' -Force -ErrorAction SilentlyContinue
        $stopDeadline = [DateTime]::UtcNow.AddSeconds(15)
        do {
            Start-Sleep -Milliseconds 250
            $service.Refresh()
        } while ($service.Status -ne 'Stopped' -and [DateTime]::UtcNow -lt $stopDeadline)
        if ($service.Status -ne 'Stopped') { throw 'service-stop-timeout' }
    }
    $processes = @(Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue)
    if ($processes.Count -gt 0) {
        $script:stopped = $true
        $processes | Stop-Process -Force
        Start-Sleep -Seconds 1
    }

    Save-InstallBackup $installDir $oldVersion | Out-Null
    Write-AutoUpdateLog "installing $target from $current"

    $exitCode = -1
    if ($kind -eq 'msi') {
        $msiArgs = Get-MsiInstallerArguments -PackagePath $packagePath -DataDir (Get-DataDir)
        $script:installerStarted = $true
        $exitCode = Invoke-InstallerWithTimeout -FilePath 'msiexec.exe' -Arguments $msiArgs -TimeoutSeconds 1200
        $exitOk = $exitCode -in @(0, 1641, 3010)
    }
    else {
        $exeArgs = Get-ExeInstallerArguments
        $script:installerStarted = $true
        $exitCode = Invoke-InstallerWithTimeout -FilePath $packagePath -Arguments $exeArgs -TimeoutSeconds 1200
        $exitOk = $exitCode -in @(0, 3010)
    }

    $versionOk = $false
    $sigOk = $false
    $serviceOk = $false
    $agentOk = $false
    if ($exitOk) {
        $versionOk = Test-InstalledClientVersion $target.ToString(3)
        $sigOk = Test-InstalledClientSignature $expectedThumb
        $serviceOk = Test-DeviceServiceRunning
        try { Restart-Clients } catch { }
        Start-Sleep -Seconds 6
        $agentOk = Test-AgentProcessesRunning
    }
    $failCode = Get-ApplyFailureCode $exitOk $versionOk $sigOk $serviceOk $agentOk
    if ($null -eq $failCode) {
        Clear-PendingUpdate
        Remove-Item -LiteralPath (Get-FailuresPath) -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath (Get-BackupDir), ((Get-BackupDir) + '.version.txt') -Recurse -Force -ErrorAction SilentlyContinue
        try { Register-UpdateTask } catch { Write-AutoUpdateLog 'task-repair-failed' }
        Write-UpdateStatus 'current' $target.ToString(3) 'ok'
        Write-AutoUpdateLog "updated $oldVersion -> $target"
        $script:stopped = $false
        return
    }

    Write-AutoUpdateLog ("apply-failed " + $target + ": " + $failCode)
    $restored = Invoke-ApplyRollback -Target $target.ToString(3) -OldVersion $oldVersion `
        -PackageShaLower $packageShaLower -FailCode $failCode -OldDisplayVersion $oldDisplayVersion
    if ($restored) { return }
    throw 'rollback-failed'
}

function Assert-SelfTest([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Invoke-SelfTest {
    $checks = 0
    $root = Join-Path ([IO.Path]::GetTempPath()) ('dlp-au-selftest-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    $script:dataDirOverride = $root
    try {
        Assert-SelfTest ((Get-ApplyFailureCode $false $true $true $true $true) -eq 'install-exit') 'failure code install-exit'
        $checks++
        Assert-SelfTest ((Get-ApplyFailureCode $true $false $true $true $true) -eq 'version-mismatch') 'failure code version-mismatch'
        $checks++
        Assert-SelfTest ((Get-ApplyFailureCode $true $true $false $true $true) -eq 'signature-invalid') 'failure code signature-invalid'
        $checks++
        Assert-SelfTest ((Get-ApplyFailureCode $true $true $true $false $true) -eq 'service-not-running') 'failure code service-not-running'
        $checks++
        Assert-SelfTest ((Get-ApplyFailureCode $true $true $true $true $false) -eq 'agent-not-running') 'failure code agent-not-running'
        $checks++
        Assert-SelfTest ($null -eq (Get-ApplyFailureCode $true $true $true $true $true)) 'failure code null when healthy'
        $checks++

        $sha = 'a' * 64
        Write-FailureRecord '9.9.9' $sha 'install-exit' 'restored'
        Assert-SelfTest (Test-UpdateCooldown '9.9.9' $sha) 'cooldown active for same version and sha'
        $checks++
        Assert-SelfTest (!(Test-UpdateCooldown '9.9.9' ('b' * 64))) 'cooldown inactive for different sha'
        $checks++
        Assert-SelfTest (!(Test-UpdateCooldown '9.9.8' $sha)) 'cooldown inactive for different version'
        $checks++
        $oldTime = [DateTimeOffset]::UtcNow.AddHours(-7).ToString('o')
        $oldPayload = ([ordered]@{ version = '9.9.9'; sha256 = $sha; failedAt = $oldTime; code = 'install-exit'; rollback = 'restored' } |
            ConvertTo-Json -Compress)
        [IO.File]::WriteAllText((Get-FailuresPath), $oldPayload, [Text.UTF8Encoding]::new($false))
        Assert-SelfTest (!(Test-UpdateCooldown '9.9.9' $sha)) 'cooldown expired after six hours'
        $checks++
        Remove-Item -LiteralPath (Get-FailuresPath) -Force -ErrorAction SilentlyContinue
        Assert-SelfTest (!(Test-UpdateCooldown '9.9.9' $sha)) 'cooldown false without failure record'
        $checks++

        $source = Join-Path $root 'src'
        $nested = Join-Path $source 'sub'
        New-Item -ItemType Directory -Path $nested -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $source 'DLPsimple.Client.exe'), 'OLD-VERSION-BINARY', [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $nested 'core.dll'), 'OLD-CORE', [Text.UTF8Encoding]::new($false))
        Save-InstallBackup $source | Out-Null
        Assert-SelfTest (Test-Path -LiteralPath (Join-Path (Get-BackupDir) 'DLPsimple.Client.exe') -PathType Leaf) 'backup contains client exe'
        $checks++
        [IO.File]::WriteAllText((Join-Path $source 'DLPsimple.Client.exe'), 'BROKEN', [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $nested 'core.dll'), 'BROKEN', [Text.UTF8Encoding]::new($false))
        Restore-InstallBackup $source | Out-Null
        Assert-SelfTest ([IO.File]::ReadAllText((Join-Path $source 'DLPsimple.Client.exe')) -eq 'OLD-VERSION-BINARY') 'restore client exe content'
        $checks++
        Assert-SelfTest ([IO.File]::ReadAllText((Join-Path $nested 'core.dll')) -eq 'OLD-CORE') 'restore nested file content'
        $checks++
        $emptySource = Join-Path $root 'empty-src'
        New-Item -ItemType Directory -Path $emptySource -Force | Out-Null
        $threw = $false
        try { Save-InstallBackup $emptySource | Out-Null } catch { $threw = $true }
        Assert-SelfTest $threw 'backup without client exe throws'
        $checks++

        foreach ($state in @('current', 'downloaded', 'applying', 'rolled-back', 'failed')) {
            Write-UpdateStatus $state '1.2.3' 'ok'
            $parsed = [IO.File]::ReadAllText((Get-StatusPath)) | ConvertFrom-Json
            Assert-SelfTest ($parsed.state -eq $state -and $parsed.target -eq '1.2.3' -and $parsed.code -eq 'ok') "status round-trip $state"
            $checks++
        }
        $legacyManifest = ('{"version":"9.9.9","sha256":"' + $sha + '","size":100}') | ConvertFrom-Json
        Assert-SelfTest ((Get-ManifestKind $legacyManifest) -eq 'exe') 'manifest kind defaults to exe'
        $checks++
        $msiManifest = ('{"version":"9.9.9","kind":"msi","sha256":"' + $sha + '","size":100}') | ConvertFrom-Json
        Assert-SelfTest ((Get-ManifestKind $msiManifest) -eq 'msi') 'manifest kind msi detected'
        $checks++
        Assert-SelfTest ((Get-ExeInstallerArguments).Contains('/VERYSILENT')) 'exe installer arguments contain /VERYSILENT'
        $checks++
        $msiArgs = Get-MsiInstallerArguments -PackagePath 'C:\Program Files\DLPsimple\pkg.msi' -DataDir $root -ServerUrl 'https://dlp.example.test'
        Assert-SelfTest ($msiArgs.Contains('"C:\Program Files\DLPsimple\pkg.msi"')) 'msi arguments quote package path'
        $checks++
        Assert-SelfTest ($msiArgs.Contains('/qn') -and $msiArgs.Contains('/norestart')) 'msi arguments use quiet install'
        $checks++
        Assert-SelfTest ($msiArgs.Contains('SERVER_URL="https://dlp.example.test"')) 'msi arguments include safe server url'
        $checks++
        $unsafeArgs = Get-MsiInstallerArguments -PackagePath 'C:\pkg.msi' -DataDir $root -ServerUrl 'https://evil/" -x'
        Assert-SelfTest (!$unsafeArgs.Contains('SERVER_URL')) 'msi arguments omit unsafe server url'
        $checks++
        $expectedLog = Join-Path $root 'msi-update.log'
        $expectedArgs = '/i "C:\pkg.msi" /qn /norestart /L*v "' + $expectedLog + '"'
        Assert-SelfTest ($unsafeArgs -eq $expectedArgs) 'msi arguments log path'
        $checks++
        $olePath = Join-Path $root 'fake.msi'
        [IO.File]::WriteAllBytes($olePath, [byte[]](0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1))
        Assert-SelfTest (Test-MsiOleHeader $olePath) 'msi ole header accepted'
        $checks++
        $textPath = Join-Path $root 'text.msi'
        [IO.File]::WriteAllText($textPath, 'NOT-AN-MSI-FILE-CONTENT', [Text.UTF8Encoding]::new($false))
        Assert-SelfTest (!(Test-MsiOleHeader $textPath)) 'text file rejected as msi'
        $checks++
        Assert-SelfTest (!(Test-MsiOleHeader (Join-Path $root 'missing.msi'))) 'missing file rejected as msi'
        $checks++

        [IO.File]::WriteAllText((Join-Path $source 'DLPsimple.Client.exe'), 'GOOD-OLD', [Text.UTF8Encoding]::new($false))
        Save-InstallBackup $source '0.40.0' | Out-Null
        [IO.File]::WriteAllText((Join-Path $source 'DLPsimple.Client.exe'), 'HALF-MIXED', [Text.UTF8Encoding]::new($false))
        Save-InstallBackup $source '0.40.0' | Out-Null
        $dest2 = Join-Path $root 'restored-new-dir'
        Restore-InstallBackup $dest2 | Out-Null
        Assert-SelfTest ([IO.File]::ReadAllText((Join-Path $dest2 'DLPsimple.Client.exe')) -eq 'GOOD-OLD') 'existing good backup preserved on retry'
        $checks++
        Assert-SelfTest (!(Test-Path -LiteralPath (Join-Path $dest2 'backup-version.txt'))) 'backup marker not copied into install dir'
        $checks++
        [IO.File]::WriteAllText((Join-Path $source 'DLPsimple.Client.exe'), 'NEWER-OLD-VERSION', [Text.UTF8Encoding]::new($false))
        Save-InstallBackup $source '0.40.1' | Out-Null
        Restore-InstallBackup $dest2 | Out-Null
        Assert-SelfTest ([IO.File]::ReadAllText((Join-Path $dest2 'DLPsimple.Client.exe')) -eq 'NEWER-OLD-VERSION') 'backup replaced for different version'
        $checks++
        Assert-SelfTest (@(Get-ChildItem -LiteralPath $root -Filter '*.tmp' -Force -ErrorAction SilentlyContinue).Count -eq 0) 'no leftover atomic write temp files'
        $checks++
        $okExit = Invoke-InstallerWithTimeout -FilePath $env:ComSpec -Arguments '/c exit 0' -TimeoutSeconds 30
        Assert-SelfTest ($okExit -eq 0) 'installer timeout helper returns exit code 0'
        $checks++
        $failExit = Invoke-InstallerWithTimeout -FilePath $env:ComSpec -Arguments '/c exit 7' -TimeoutSeconds 30
        Assert-SelfTest ($failExit -eq 7) 'installer timeout helper preserves non-zero exit code 7'
        $checks++
    }
    finally {
        $script:dataDirOverride = $null
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Output ("SELFTEST OK ($checks checks)")
}

if ($SelfTest) {
    try {
        Invoke-SelfTest
        exit 0
    }
    catch {
        Write-Output ('SELFTEST FAIL: ' + $_.Exception.Message)
        exit 1
    }
}

if ($Install) {
    Register-UpdateTask
    Write-AutoUpdateLog 'task-registered'
    try { Restart-Clients } catch { }
    exit 0
}

if ($Uninstall) {
    Remove-UpdateTask $taskName
    Remove-UpdateTask $legacyTaskName
    exit 0
}

$mutex = $null
$failed = $false
$applyMode = $Apply -and -not $Download
try {
    $mutex = [Threading.Mutex]::new($false, 'Global\DLPsimpleAutoUpdate')
    if ($mutex.WaitOne(0)) {
        if ($applyMode) { Invoke-Apply } else { Invoke-Download }
    }
}
catch {
    $failed = $true
    $failure = $_.Exception
    while ($failure.InnerException) { $failure = $failure.InnerException }
    $detail = "$($failure.GetType().Name): $($failure.Message)"
    $detail = ($detail -replace '[\r\n\t]+', ' ')
    if ($detail.Length -gt 240) { $detail = $detail.Substring(0, 240) }
    Write-AutoUpdateLog ('failed: ' + $detail)
    if ($applyMode) {
        if ($script:installerStarted -and !$script:rollbackDone) {
            $restored = $false
            try {
                $restored = Invoke-ApplyRollback -Target ([string]$script:applyTarget) `
                    -OldVersion ([string]$script:applyOldVersion) `
                    -PackageShaLower ([string]$script:applyPackageShaLower) `
                    -FailCode 'apply-exception' -OldDisplayVersion $script:applyOldDisplayVersion
            }
            catch { $restored = $false }
            if ($restored) { $failed = $false }
        }
        elseif (!$script:rollbackDone) {
            Clear-PendingUpdate
            Write-AutoUpdateLog 'pre-install-validation-failed: pending update cleared'
            $code = Get-AsciiCode ([string]$failure.Message)
            Write-UpdateStatus 'failed' $script:applyTarget $code
        }
        try { Write-AutoUpdateLog ("installed " + (Get-ClientVersion)) } catch { }
    }
}
finally {
    if ($script:stopped) {
        try { Restart-Clients } catch { Write-AutoUpdateLog 'restart-failed' }
        try {
            $service = Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue
            if ($service -and $service.Status -eq 'Stopped') {
                Start-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue
            }
        } catch { Write-AutoUpdateLog 'service-restart-failed' }
    }
    if ($script:staging) { Remove-Item -LiteralPath $script:staging -Force -ErrorAction SilentlyContinue }
    if ($script:deadline) { $script:deadline.Dispose() }
    if ($script:http) { $script:http.Dispose() }
    if ($mutex) {
        try { $mutex.ReleaseMutex() } catch { }
        $mutex.Dispose()
    }
}
if ($failed -and $applyMode) { exit 1 }
exit 0
