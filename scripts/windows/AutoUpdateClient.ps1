#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.Security

$taskName = 'DLPsimple Auto Update'
$program = [Environment]::GetFolderPath('ProgramFiles')
$common = [Environment]::GetFolderPath('CommonApplicationData')
$client = Join-Path $program 'DLPsimple\DLPsimple.Client.exe'
$log = Join-Path $common 'DLPsimple\auto-update.log'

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

if ($Install) {
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument (
        '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"')
    $trigger = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddMinutes(5)) -RepetitionInterval (New-TimeSpan -Minutes 30) `
        -RepetitionDuration (New-TimeSpan -Days 3650)
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 1)
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal `
        -Settings $settings -Force | Out-Null
    Write-AutoUpdateLog 'task-registered'
    exit 0
}

if ($Uninstall) {
    try { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop } catch { }
    exit 0
}

function Invoke-AutoUpdateCheck {
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return }
    $registration = Join-Path $common 'DLPsimple\shared\registration'
    if (!(Test-Path -LiteralPath $registration -PathType Leaf)) { return }
    $bytes = [IO.File]::ReadAllBytes($registration)
    $entropy = [Text.Encoding]::UTF8.GetBytes('DLPsimple.Client.MachineRegistration.v1')
    $plain = [Security.Cryptography.ProtectedData]::Unprotect($bytes, $entropy,
        [Security.Cryptography.DataProtectionScope]::LocalMachine)
    $state = [Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json
    $origin = [Uri]([string]$state.origin)
    $token = [string]$state.credentials.deviceToken
    if ($origin.Scheme -ne 'https' -or $origin.AbsolutePath -ne '/' -or $origin.UserInfo -or $origin.Query -or
        $origin.Fragment -or $token -notmatch '^[a-f0-9]{64}$') { return }

    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($client)
    $current = [Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart)
    $currentSignature = Get-AuthenticodeSignature -LiteralPath $client
    if (!$currentSignature.SignerCertificate) {
        Write-AutoUpdateLog 'skipped-unsigned-client'
        return
    }
    $signer = $currentSignature.SignerCertificate.Thumbprint

    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $script:http = [Net.Http.HttpClient]::new($handler)
    $script:http.Timeout = [TimeSpan]::FromSeconds(60)
    $script:http.MaxResponseContentBufferSize = 16384
    $script:http.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $token)
    $script:deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(15))

    $response = $script:http.GetAsync([Uri]::new($origin, '/api/v1/device/update'), $script:deadline.Token).GetAwaiter().GetResult()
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
        $plan.size -isnot [ValueType] -or $plan.size -lt 1 -or $plan.size -gt 256MB -or
        "$($plan.downloadUrl)" -ne '/api/v1/device/update/package') {
        throw 'invalid-plan'
    }
    if ($target -le $current) {
        Write-AutoUpdateLog "current $current"
        return
    }

    $script:work = Join-Path $common ('DLPsimple\update-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $script:work -Force | Out-Null
    $package = Join-Path $script:work 'DLPsimple-Setup-win-x64.exe'
    $response = $script:http.GetAsync([Uri]::new($origin, '/api/v1/device/update/package'),
        [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $script:deadline.Token).GetAwaiter().GetResult()
    try {
        $null = $response.EnsureSuccessStatusCode()
        if ($response.Content.Headers.ContentLength -ne $plan.size) { throw 'unexpected-size' }
        $incoming = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $file = [IO.File]::Open($package, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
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

    $actualHash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    if ($actualHash -ne ([string]$plan.sha256).ToUpperInvariant()) { throw 'hash-mismatch' }
    $signature = Get-AuthenticodeSignature -LiteralPath $package
    if (!$signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $signer -or
        $signature.Status -in @('NotSigned', 'HashMismatch', 'NotSupportedFileFormat')) {
        throw 'signature-mismatch'
    }
    $packageInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($package)
    if (([string]$packageInfo.ProductName).Trim() -cne 'DLPsimple' -or
        ([string]$packageInfo.ProductVersion).Trim() -cne $target.ToString(3)) {
        throw 'package-version-mismatch'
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
    $result = Start-Process -FilePath $package -ArgumentList @('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES',
        '/NORESTART', '/RESTARTEXITCODE=3010', '/NOFORCECLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS') -Wait -PassThru
    if ($result.ExitCode -notin @(0, 3010)) { throw "installer-exit-$($result.ExitCode)" }
    $installedInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($client)
    $installed = [Version]::new($installedInfo.FileMajorPart, $installedInfo.FileMinorPart, $installedInfo.FileBuildPart)
    if ($installed -ne $target) { throw 'installed-version-mismatch' }
    Write-AutoUpdateLog "updated $current -> $installed"
}

$mutex = $null
$script:work = $null
$script:http = $null
$script:deadline = $null
$script:stopped = $false
try {
    $mutex = [Threading.Mutex]::new($false, 'Global\DLPsimpleAutoUpdate')
    if ($mutex.WaitOne(0)) {
        Invoke-AutoUpdateCheck
    }
}
catch {
    $failure = $_.Exception
    while ($failure.InnerException) { $failure = $failure.InnerException }
    $detail = "$($failure.GetType().Name): $($failure.Message)"
    $detail = ($detail -replace '[\r\n\t]+', ' ')
    if ($detail.Length -gt 240) { $detail = $detail.Substring(0, 240) }
    Write-AutoUpdateLog ('failed: ' + $detail)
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
    if ($script:deadline) { $script:deadline.Dispose() }
    if ($script:http) { $script:http.Dispose() }
    if ($script:work) { Remove-Item -LiteralPath $script:work -Recurse -Force -ErrorAction SilentlyContinue }
    if ($mutex) {
        try { $mutex.ReleaseMutex() } catch { }
        $mutex.Dispose()
    }
}
exit 0
