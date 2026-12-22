#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$Download,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.Security

$taskName = 'DLPsimple Agent Update'
$legacyTaskName = 'DLPsimple Auto Update'
$program = [Environment]::GetFolderPath('ProgramFiles')
$common = [Environment]::GetFolderPath('CommonApplicationData')
$client = Join-Path $program 'DLPsimple\DLPsimple.Client.exe'
$dataDir = Join-Path $common 'DLPsimple'
$log = Join-Path $dataDir 'auto-update.log'
$pendingDir = Join-Path $dataDir 'pending-update'
$pendingPackage = Join-Path $pendingDir 'DLPsimple-Setup-win-x64.exe'
$pendingManifest = Join-Path $pendingDir 'pending.json'

function Write-AutoUpdateLog([string]$Message) {
    try {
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
    Remove-Item -LiteralPath $pendingManifest, $pendingPackage, ($pendingPackage + '.new'), ($pendingManifest + '.tmp') `
        -Force -ErrorAction SilentlyContinue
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
    $registration = Join-Path $dataDir 'shared\registration'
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

function Invoke-Download {
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return }
    $registration = Read-MachineRegistration
    if ($null -eq $registration) { return }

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
        if ($response.StatusCode -eq [Net.HttpStatusCode]::NoContent) { return }
        $null = $response.EnsureSuccessStatusCode()
        $plan = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    }
    finally { $response.Dispose() }

    $target = $null
    if ("$($plan.version)" -notmatch '^[0-9]{1,6}(\.[0-9]{1,6}){2}$' -or
        ![Version]::TryParse($plan.version, [ref]$target) -or
        "$($plan.sha256)" -notmatch '^[0-9A-Fa-f]{64}$' -or
        $plan.size -isnot [ValueType] -or $plan.size -lt 1 -or $plan.size -gt 256MB) {
        Clear-PendingUpdate
        Write-AutoUpdateLog 'plan-invalid: pending update cleared'
        return
    }
    $expectedDownloadUrl = '/api/v1/device/update/package?version=' + $target.ToString(3)
    $planDownloadUrl = [string]$plan.downloadUrl
    if ($planDownloadUrl -ne '/api/v1/device/update/package' -and $planDownloadUrl -ne $expectedDownloadUrl) {
        Clear-PendingUpdate
        Write-AutoUpdateLog 'plan-mismatch: pending update cleared'
        return
    }
    $packageUri = [Uri]::new($registration.Origin, $planDownloadUrl)
    if ($packageUri.Scheme -ne 'https' -or
        $packageUri.GetLeftPart([UriPartial]::Authority) -ne $registration.Origin.GetLeftPart([UriPartial]::Authority) -or
        $packageUri.AbsolutePath -ne '/api/v1/device/update/package' -or
        ($packageUri.Query -ne '' -and $packageUri.Query -ne ('?version=' + $target.ToString(3)))) {
        Clear-PendingUpdate
        Write-AutoUpdateLog 'plan-origin-mismatch: pending update cleared'
        return
    }
    if ($target -le $current) {
        Clear-PendingUpdate
        Write-AutoUpdateLog "current $current"
        return
    }

    if (!(Test-Path -LiteralPath $pendingDir -PathType Container)) {
        New-Item -ItemType Directory -Path $pendingDir -Force | Out-Null
    }
    $staging = $pendingPackage + '.new'
    $script:staging = $staging
    Remove-Item -LiteralPath $pendingManifest, $staging -Force -ErrorAction SilentlyContinue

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
        if ($response.Content.Headers.ContentLength -ne $plan.size) { throw 'unexpected-size' }
        $incoming = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $file = [IO.File]::Open($staging, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $buffer = [byte[]]::new(65536)
            while (($read = $incoming.ReadAsync($buffer, 0, $buffer.Length, $script:deadline.Token).GetAwaiter().GetResult()) -gt 0) {
                if ($file.Length + $read -gt $plan.size) { throw 'package-too-large' }
                $file.Write($buffer, 0, $read)
            }
            if ($file.Length -ne $plan.size) { throw 'incomplete-package' }
        }
        finally { $file.Dispose() }
    }
    finally { $response.Dispose() }

    $actualHash = (Get-FileHash -LiteralPath $staging -Algorithm SHA256).Hash
    if ($actualHash -ne ([string]$plan.sha256).ToUpperInvariant()) { throw 'hash-mismatch' }
    $signature = Get-AuthenticodeSignature -LiteralPath $staging
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $signer) {
        throw 'signature-mismatch'
    }
    $packageInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($staging)
    if (([string]$packageInfo.ProductName).Trim() -cne 'DLPsimple' -or
        ([string]$packageInfo.ProductVersion).Trim() -cne $target.ToString(3)) {
        throw 'package-version-mismatch'
    }

    Move-Item -LiteralPath $staging -Destination $pendingPackage -Force
    $script:staging = $null
    $manifestPath = $pendingManifest + '.tmp'
    [ordered]@{
        version = $target.ToString(3)
        sha256 = $actualHash
        size = [long]$plan.size
    } | ConvertTo-Json -Compress | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    Move-Item -LiteralPath $manifestPath -Destination $pendingManifest -Force
    Write-AutoUpdateLog "downloaded $target"
}

function Invoke-Apply {
    if (!(Test-Path -LiteralPath $pendingManifest -PathType Leaf) -or
        !(Test-Path -LiteralPath $pendingPackage -PathType Leaf)) { return }

    $manifest = Get-Content -LiteralPath $pendingManifest -Raw -Encoding UTF8 | ConvertFrom-Json
    $target = $null
    if ("$($manifest.version)" -notmatch '^[0-9]{1,6}(\.[0-9]{1,6}){2}$' -or
        ![Version]::TryParse($manifest.version, [ref]$target) -or
        "$($manifest.sha256)" -notmatch '^[0-9A-Fa-f]{64}$' -or
        $manifest.size -isnot [ValueType] -or $manifest.size -lt 1 -or $manifest.size -gt 256MB) {
        throw 'invalid-pending-manifest'
    }
    $current = Get-ClientVersion
    if ($null -eq $current) { return }
    if ($target -le $current) {
        Clear-PendingUpdate
        return
    }
    $packageFile = Get-Item -LiteralPath $pendingPackage
    if ($packageFile.Length -ne [long]$manifest.size) { throw 'pending-size-mismatch' }
    $actualHash = (Get-FileHash -LiteralPath $pendingPackage -Algorithm SHA256).Hash
    if ($actualHash -ne ([string]$manifest.sha256).ToUpperInvariant()) { throw 'pending-hash-mismatch' }
    $currentSignature = Get-AuthenticodeSignature -LiteralPath $client
    $signature = Get-AuthenticodeSignature -LiteralPath $pendingPackage
    if ($currentSignature.Status -ne 'Valid' -or $signature.Status -ne 'Valid' -or
        !$currentSignature.SignerCertificate -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $currentSignature.SignerCertificate.Thumbprint) {
        throw 'pending-signature-mismatch'
    }
    $packageInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($pendingPackage)
    if (([string]$packageInfo.ProductName).Trim() -cne 'DLPsimple' -or
        ([string]$packageInfo.ProductVersion).Trim() -cne $target.ToString(3)) {
        throw 'pending-version-mismatch'
    }

    $service = Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue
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
    Write-AutoUpdateLog "installing $target from $current"
    $result = Start-Process -FilePath $pendingPackage -ArgumentList @('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES',
        '/NORESTART', '/RESTARTEXITCODE=3010', '/NOFORCECLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS') -Wait -PassThru
    if ($result.ExitCode -notin @(0, 3010)) { throw "installer-exit-$($result.ExitCode)" }
    $installed = Get-ClientVersion
    if ($null -eq $installed -or $installed -ne $target) { throw 'installed-version-mismatch' }
    Clear-PendingUpdate
    Write-AutoUpdateLog "updated $current -> $installed"
}

if ($Install) {
    $scriptPath = '"' + $PSCommandPath + '"'
    $commonArgs = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File ' + $scriptPath
    $actions = @(
        (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ($commonArgs + ' -Download')),
        (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ($commonArgs + ' -Apply'))
    )
    $trigger = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(1)) -RepetitionInterval (New-TimeSpan -Minutes 5) `
        -RepetitionDuration (New-TimeSpan -Days 3650)
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 1)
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
$script:staging = $null
$script:http = $null
$script:deadline = $null
$script:stopped = $false
$applyMode = $Apply -and -not $Download
$failed = $false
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
