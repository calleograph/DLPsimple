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

function Invoke-Distro {
    & wsl.exe --distribution $distro --user root -- @args
    if ($LASTEXITCODE -ne 0) { throw 'Linux verification command failed.' }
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
$keepLinux = Start-Process wsl.exe -ArgumentList "--distribution $distro --user root -- sleep 1800" -PassThru
try {
    $linuxRepo = (Invoke-Distro wslpath -au $root.Replace('\', '/')).Trim()
    $linuxWork = (Invoke-Distro wslpath -au $work.Replace('\', '/')).Trim()
    $linuxRelease = (Invoke-Distro wslpath -au $downloads.Replace('\', '/')).Trim()
    Write-Host 'Preparing published release assets and Docker in WSL2'
    Invoke-Distro bash "$linuxRepo/scripts/release/direct-linux-guest.sh" "$linuxRepo" "$linuxWork" "$linuxRelease"
    $hosts = Join-Path $env:SystemRoot 'System32/drivers/etc/hosts'
    Add-Content -LiteralPath $hosts -Encoding Ascii -Value "`r`n127.0.0.1 dlp.test"
    $serverCertificate = Import-Certificate -FilePath (Join-Path $work 'linux-ca.cer') -CertStoreLocation 'Cert:\CurrentUser\Root'
    $signerPath = Join-Path $downloads 'dlpsimple-test-signer.cer'
    $signerCertificate = Import-Certificate -FilePath $signerPath -CertStoreLocation 'Cert:\LocalMachine\Root'
    $null = Import-Certificate -FilePath $signerPath -CertStoreLocation 'Cert:\LocalMachine\TrustedPublisher'
    try {
        $health = Invoke-RestMethod "$origin/healthz" -TimeoutSec 15
        if ($health.status -ne 'ok') { throw 'Windows could not reach the Linux HTTPS endpoint.' }
        $installer = Join-Path $downloads 'DLPsimple-Setup-win-x64.exe'
        $check = Get-AuthenticodeSignature -FilePath $installer
        if ($check.Status -ne 'Valid' -or $check.SignerCertificate.Thumbprint -ne $signerCertificate.Thumbprint) {
            throw 'Unexpected signer on the published Windows installer.'
        }
        Write-Host "Published installer Authenticode verified: $($check.Status)"
        & (Join-Path $PSScriptRoot 'direct-windows-client.ps1') -Installer $installer -Work $work -Output $output -Origin $origin -Distro $distro
    }
    finally {
        Remove-Item -LiteralPath "Cert:\CurrentUser\Root\$($serverCertificate.Thumbprint)" -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$($signerCertificate.Thumbprint)" -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "Cert:\LocalMachine\TrustedPublisher\$($signerCertificate.Thumbprint)" -ErrorAction SilentlyContinue
    }
}
finally {
    Stop-Process -Id $keepLinux.Id -ErrorAction SilentlyContinue
    & wsl.exe --unregister $distro
}
