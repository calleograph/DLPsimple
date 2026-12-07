#Requires -Version 5.1
#Requires -RunAsAdministrator

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Net.Http

$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$trustedDirectory = Join-Path $programFiles 'DLPsimple-Deployment'
$configuration = Join-Path $trustedDirectory 'deployment.json'
$installerScript = Join-Path $trustedDirectory 'Install-ApprovedClient.ps1'
$client = Join-Path $programFiles 'DLPsimple\DLPsimple.Client.exe'
$stage = 'check-windows-powershell'
$work = $null
$http = $null
$deadline = $null
$exitCode = 1
try {
    if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess -or $PSScriptRoot -ne $trustedDirectory) {
        throw 'Deploy both scripts to the protected Program Files directory and use 64-bit PowerShell.'
    }
    $paths = [ordered]@{
        'deployment-directory' = $trustedDirectory
        'sync-script' = $PSCommandPath
        'installer-script' = $installerScript
        'deployment-config' = $configuration
    }
    $stage = 'check-acl-mask'
    $administrators = @('S-1-5-18', 'S-1-5-32-544')
    $privilegedWrites = [Security.AccessControl.FileSystemRights]::Write -bor
        [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
        [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership
    $sections = [Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access
    $sidType = [Security.Principal.SecurityIdentifier]
    foreach ($name in $paths.Keys) {
        $path = $paths[$name]
        $stage = "check-path-$name"
        $attributes = [IO.File]::GetAttributes($path)
        if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'The Windows deployment requires local paths without reparse points.'
        }
        $stage = "read-security-descriptor-$name"
        $acl = if ($attributes -band [IO.FileAttributes]::Directory) {
            [IO.Directory]::GetAccessControl($path, $sections)
        }
        else {
            [IO.File]::GetAccessControl($path, $sections)
        }
        $stage = "check-owner-$name"
        $owner = $acl.GetOwner($sidType)
        if (!$owner -or $owner.Value -notin $administrators) {
            throw 'A deployment path must belong to SYSTEM or Administrators.'
        }
        $stage = "check-acl-$name"
        $rules = $acl.GetAccessRules($true, $true, $sidType)
        if ($rules | Where-Object { $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $administrators -and
                ($path -eq $configuration -or ($_.FileSystemRights -band $privilegedWrites)) }) {
            throw 'Restrict the deployment directory and scripts to privileged writers and deployment.json to privileged readers.'
        }
    }
    $stage = 'read-deployment-config'
    $settings = Get-Content -LiteralPath $configuration -Encoding UTF8 -Raw | ConvertFrom-Json
    $stage = 'check-deployment-config'
    [Uri]$origin = $null
    if (![Uri]::TryCreate([string]$settings.serverUrl, [UriKind]::Absolute, [ref]$origin) -or
        $origin.Scheme -ne 'https' -or $origin.AbsolutePath -ne '/' -or $origin.UserInfo -or $origin.Query -or $origin.Fragment -or
        "$($settings.deviceUpdateToken)" -notmatch '^[A-Za-z0-9_-]{32,128}$' -or
        "$($settings.signerThumbprint)" -notmatch '^[0-9A-Fa-f]{40}$') {
        throw 'Invalid HTTPS origin, device update key or Authenticode pin.'
    }
    $stage = 'read-installed-version'
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) {
        Write-Output 'DLPsimple status=client-not-installed'
        exit 1
    }
    $installed = [Diagnostics.FileVersionInfo]::GetVersionInfo($client)
    $version = [Version]::new($installed.FileMajorPart, $installed.FileMinorPart, $installed.FileBuildPart)

    $stage = 'read-assignment'
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $http = [Net.Http.HttpClient]::new($handler)
    $http.Timeout = [TimeSpan]::FromSeconds(60)
    $http.MaxResponseContentBufferSize = 16384
    $http.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $settings.deviceUpdateToken)
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(10))
    $assignment = $http.GetAsync([Uri]::new($origin, '/api/v1/windows-deployment/assignment'), $deadline.Token).GetAwaiter().GetResult()
    try {
        if ($assignment.StatusCode -eq [Net.HttpStatusCode]::NoContent) {
            Write-Output 'DLPsimple status=no-assignment'
            exit 0
        }
        $null = $assignment.EnsureSuccessStatusCode()
        $plan = $assignment.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    }
    finally { $assignment.Dispose() }
    $target = $null
    if ("$($plan.version)" -notmatch '^[0-9]{1,6}(\.[0-9]{1,6}){2}$' -or
        ![Version]::TryParse($plan.version, [ref]$target) -or
        "$($plan.sha256)" -notmatch '^[0-9A-Fa-f]{64}$' -or $plan.size -isnot [ValueType] -or
        $plan.size -lt 1 -or $plan.size -gt 256MB -or [long]$plan.size -ne $plan.size -or
        "$($plan.downloadUrl)" -notmatch '^/api/v1/windows-deployment/package/[0-9A-Fa-f-]{36}$' -or
        [DateTimeOffset]$plan.expiresAt -le [DateTimeOffset]::UtcNow) {
        throw 'Invalid release assignment.'
    }
    if ($target -le $version) {
        Write-Output "DLPsimple status=current target=$target installed=$version"
        exit 0
    }
    if (Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue) {
        Write-Output 'DLPsimple status=deferred reason=interactive-client-running'
        exit 0
    }

    $stage = 'download-package'
    $work = (New-Item -ItemType Directory -Path (Join-Path $trustedDirectory ('Download-' + [Guid]::NewGuid().ToString('N')))).FullName
    $package = Join-Path $work 'DLPsimple-Setup-win-x64.exe'
    $response = $http.GetAsync([Uri]::new($origin, $plan.downloadUrl), [Net.Http.HttpCompletionOption]::ResponseHeadersRead,
        $deadline.Token).GetAwaiter().GetResult()
    try {
        $null = $response.EnsureSuccessStatusCode()
        if ($response.Content.Headers.ContentLength -ne $plan.size) { throw 'Unexpected package size.' }
        $incoming = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $file = [IO.File]::Open($package, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $buffer = [byte[]]::new(65536)
            while (($read = $incoming.ReadAsync($buffer, 0, $buffer.Length, $deadline.Token).GetAwaiter().GetResult()) -gt 0) {
                if ($file.Length + $read -gt $plan.size) { throw 'The package exceeded its authorized size.' }
                $file.Write($buffer, 0, $read)
            }
            if ($file.Length -ne $plan.size) { throw 'Incomplete package.' }
        }
        finally { $file.Dispose() }
    }
    finally { $response.Dispose() }

    # Recheck the assignment before applying a package downloaded during a maintenance window.
    $stage = 'recheck-assignment'
    $confirmation = $http.GetAsync([Uri]::new($origin, '/api/v1/windows-deployment/assignment'), $deadline.Token).GetAwaiter().GetResult()
    try {
        if ($confirmation.StatusCode -eq [Net.HttpStatusCode]::NoContent) {
            Write-Output 'DLPsimple status=assignment-withdrawn'
            exit 0
        }
        $null = $confirmation.EnsureSuccessStatusCode()
        $current = $confirmation.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($current.downloadUrl -ne $plan.downloadUrl -or $current.sha256 -ne $plan.sha256 -or $current.version -ne $plan.version) {
            Write-Output 'DLPsimple status=assignment-changed'
            exit 0
        }
    }
    finally { $confirmation.Dispose() }
    if (Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue) {
        Write-Output 'DLPsimple status=deferred reason=interactive-client-running'
        exit 0
    }
    $stage = 'apply-verified-package'
    & (Join-Path $PSHOME 'powershell.exe') -NoProfile -File $installerScript -InstallerPath $package -ExpectedSha256 $plan.sha256 `
        -ExpectedSignerThumbprint $settings.signerThumbprint -ExpectedVersion $plan.version
    $exitCode = $LASTEXITCODE
}
catch {
    $errorType = $_.Exception.GetBaseException().GetType().Name
    Write-Output "DLPsimple status=failed stage=$stage error=$errorType"
}
finally {
    if ($deadline) { $deadline.Dispose() }
    if ($http) { $http.Dispose() }
    if ($work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
exit $exitCode
