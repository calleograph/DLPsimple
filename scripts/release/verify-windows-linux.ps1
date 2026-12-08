param([string]$CandidateInstaller, [string]$CandidateImage)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'This acceptance provisions a disposable GitHub-hosted Windows runner.'
}

$root = (Get-Location).Path
$work = Join-Path $env:RUNNER_TEMP 'dlp-direct'
$output = Join-Path $env:RUNNER_TEMP 'dlp-direct-evidence'
$downloads = Join-Path $work 'release'
$distro = 'DLP-Linux-Verification'
$origin = 'https://dlp.test:18443'
$candidate = ![string]::IsNullOrWhiteSpace($CandidateInstaller)
if ($candidate) {
    $CandidateInstaller = (Resolve-Path -LiteralPath $CandidateInstaller).Path
    $CandidateImage = (Resolve-Path -LiteralPath $CandidateImage).Path
    $candidateVersion = (Get-Content VERSION -Raw).Trim()
}

function Invoke-Distro {
    & wsl.exe --distribution $distro --user root -- @args
    if ($LASTEXITCODE -ne 0) { throw 'Linux verification command failed.' }
}

function Trust-Certificate([string]$Path, [string]$Store) {
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($Path)
    $collection = [Security.Cryptography.X509Certificates.X509Store]::new($Store, 'LocalMachine')
    try {
        $collection.Open('ReadWrite')
        $collection.Add($certificate)
        return $certificate.Thumbprint
    }
    finally {
        $collection.Dispose()
        $certificate.Dispose()
    }
}

$null = New-Item -ItemType Directory -Force $work, $output, $downloads
$ubuntu = Join-Path $work 'ubuntu-base-24.04.5-base-amd64.tar.gz'
Invoke-WebRequest -Uri 'https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/ubuntu-base-24.04.5-base-amd64.tar.gz' -OutFile $ubuntu
if ((Get-FileHash $ubuntu -Algorithm SHA256).Hash -ne 'e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86') {
    throw 'The Ubuntu Base archive failed the pinned checksum.'
}

Write-Host 'Importing the isolated Linux kernel and Ubuntu filesystem'
& wsl.exe --version
& wsl.exe --import $distro (Join-Path $work 'linux') $ubuntu --version 2
if ($LASTEXITCODE -ne 0) { throw 'Could not start an isolated WSL2 Linux instance.' }
$daemon = $null
$serverCertificate = $null
$signerCertificate = $null
try {
    $linuxRepo = (Invoke-Distro wslpath -au $root.Replace('\', '/')).Trim()
    $linuxWork = (Invoke-Distro wslpath -au $work.Replace('\', '/')).Trim()
    $linuxRelease = (Invoke-Distro wslpath -au $downloads.Replace('\', '/')).Trim()
    Invoke-Distro bash "$linuxRepo/scripts/release/direct-linux-guest.sh" runtime
    Write-Host 'Starting Linux Docker as a separate WSL process'
    $process = @{
        FilePath = 'wsl.exe'; ArgumentList = "--distribution $distro --user root -- dockerd"
        RedirectStandardOutput = (Join-Path $work 'linux-docker.log')
        RedirectStandardError = (Join-Path $work 'linux-docker.err'); PassThru = $true
    }
    $daemon = Start-Process @process
    $linuxCandidateImage = if ($candidate) { (Invoke-Distro wslpath -au $CandidateImage.Replace('\', '/')).Trim() } else { '' }
    Invoke-Distro bash "$linuxRepo/scripts/release/direct-linux-guest.sh" "$linuxRepo" "$linuxWork" "$linuxRelease" $linuxCandidateImage
    Write-Host 'Configuring Windows DNS and certificate trust for the disposable test'
    $hosts = Join-Path $env:SystemRoot 'System32/drivers/etc/hosts'
    Add-Content -LiteralPath $hosts -Encoding Ascii -Value "`r`n127.0.0.1 dlp.test"
    $serverCertificate = Trust-Certificate (Join-Path $work 'linux-ca.cer') 'Root'
    Write-Host 'Checking the original Linux HTTPS endpoint from Windows'
    $health = Invoke-RestMethod "$origin/healthz" -TimeoutSec 15
    if ($health.status -ne 'ok') { throw 'Windows could not reach the Linux HTTPS endpoint.' }
    $arguments = @{ Work = $work; Output = $output; Origin = $origin; Distro = $distro }
    if ($candidate) {
        $arguments.Installer = $CandidateInstaller
        $arguments.CandidateVersion = $candidateVersion
        Write-Host "Testing the built Windows installer and Linux image from $env:GITHUB_SHA"
    }
    else {
        $signerPath = Join-Path $downloads 'dlpsimple-test-signer.cer'
        $signerCertificate = Trust-Certificate $signerPath 'Root'
        $null = Trust-Certificate $signerPath 'TrustedPublisher'
        $installer = Join-Path $downloads 'DLPsimple-Setup-win-x64.exe'
        $check = Get-AuthenticodeSignature -FilePath $installer
        if ($check.Status -ne 'Valid' -or $check.SignerCertificate.Thumbprint -ne $signerCertificate) {
            throw 'Unexpected signer on the published Windows installer.'
        }
        Write-Host "Published installer Authenticode verified: $($check.Status)"
        $arguments.Installer = $installer
    }
    & (Join-Path $PSScriptRoot 'direct-windows-client.ps1') @arguments
}
finally {
    if ($serverCertificate) { Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$serverCertificate" -ErrorAction SilentlyContinue }
    if ($signerCertificate) {
        Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$signerCertificate" -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "Cert:\LocalMachine\TrustedPublisher\$signerCertificate" -ErrorAction SilentlyContinue
    }
    if ($daemon) { Stop-Process -Id $daemon.Id -ErrorAction SilentlyContinue }
    & wsl.exe --unregister $distro
}
