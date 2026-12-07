param(
    [Parameter(Mandatory)][string]$ReleaseDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The verification uses the certificate stores of a disposable GitHub runner.'
}
$fixtures = Join-Path $env:RUNNER_TEMP 'dlp-central-update-test'
New-Item -ItemType Directory -Path $fixtures | Out-Null
$publish = Join-Path $fixtures 'publish'
$oldInstaller = Join-Path $fixtures 'DLPsimple-Setup-win-x64.exe'
$releaseInstaller = Join-Path $ReleaseDirectory 'DLPsimple-Setup-win-x64.exe'
$releaseCert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
    (Join-Path $ReleaseDirectory 'dlpsimple-test-signer.cer'))
$releaseHash = (Get-Content -LiteralPath (Join-Path $ReleaseDirectory 'SHA256SUMS') |
    Where-Object { $_ -match '^([0-9a-f]{64})  DLPsimple-Setup-win-x64\.exe$' }) -replace '\s+.*$'
if (@($releaseHash).Count -ne 1 -or $releaseHash -notmatch '^[0-9a-f]{64}$') { throw 'A single release installer hash is required.' }
$operator = (Resolve-Path scripts/windows/Install-ApprovedClient.ps1).Path
$config = Join-Path $env:ProgramData 'DLPsimple/client.json'
$trust = [System.Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$trust.Open('ReadWrite')
$oldSigner = $null
$oldPublic = $null
$addedReleaseCert = $false
try {
    if ($trust.Certificates.Find('FindByThumbprint', $releaseCert.Thumbprint, $false).Count -eq 0) {
        $trust.Add($releaseCert)
        $addedReleaseCert = $true
    }
    $oldSigner = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=DLPsimple synthetic upgrade fixture' `
        -CertStoreLocation Cert:\CurrentUser\My -KeyLength 2048 -NotAfter ([DateTime]::Now.AddDays(1))
    $oldPublic = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($oldSigner.RawData)
    $trust.Add($oldPublic)
    dotnet publish client/DLPsimple.Client.csproj -c Release -r win-x64 --self-contained true '-p:Version=0.0.9' -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'The previous-version fixture failed to build.' }
    & $env:DLP_ISCC '/DAppBuildVersion=0.0.9' "/DPublishDir=$publish" "/DInstallerDir=$fixtures" client/installer/DLPsimple.iss
    if ($LASTEXITCODE -ne 0) { throw 'The previous-version installer failed to build.' }
    $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $signTool = Get-ChildItem -LiteralPath $sdk -Filter signtool.exe -Recurse -File |
        Where-Object { $_.Directory.Name -eq 'x64' } | Select-Object -First 1
    & $signTool.FullName sign /sha1 $oldSigner.Thumbprint /fd SHA256 $oldInstaller
    if ($LASTEXITCODE -ne 0) { throw 'The previous-version installer failed to sign.' }
    $oldHash = (Get-FileHash -LiteralPath $oldInstaller -Algorithm SHA256).Hash

    function Run-Package([string]$Path, [string]$Hash, [string]$Signer, [string]$Version, [switch]$Rollback, [string]$ExpectedFailure) {
        $arguments = @('-NoProfile', '-File', $operator, '-InstallerPath', $Path,
            '-ExpectedSha256', $Hash, '-ExpectedSignerThumbprint', $Signer, '-ExpectedVersion', $Version)
        if ($Rollback) { $arguments += '-Rollback' }
        $output = & pwsh @arguments
        $exitCode = $LASTEXITCODE
        $output | Write-Output
        if ($ExpectedFailure) {
            if ($exitCode -ne 1 -or !($output -match "status=failed stage=$ExpectedFailure target=")) {
                throw "Expected controlled failure at $ExpectedFailure."
            }
        } elseif ($exitCode -ne 0 -or !($output -match "status=installed target=$([regex]::Escape($Version)) installed=")) {
            throw "Expected version $Version to install successfully."
        }
    }

    Run-Package $oldInstaller $oldHash $oldSigner.Thumbprint '0.0.9'
    $configHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
    Run-Package $releaseInstaller ('0' * 64) $releaseCert.Thumbprint '0.1.0' -ExpectedFailure verify-sha256
    Run-Package $releaseInstaller $releaseHash $oldSigner.Thumbprint '0.1.0' -ExpectedFailure verify-signer
    Run-Package $oldInstaller $oldHash $oldSigner.Thumbprint '0.1.0' -ExpectedFailure verify-package-version
    Run-Package $releaseInstaller $releaseHash $releaseCert.Thumbprint '0.1.0'
    Run-Package $oldInstaller $oldHash $oldSigner.Thumbprint '0.0.9' -ExpectedFailure select-version
    Run-Package $oldInstaller $oldHash $oldSigner.Thumbprint '0.0.9' -Rollback
    dotnet run --project client/tests/DLPsimple.Client.Tests.csproj -c Release -- --windows-rollout $releaseInstaller $releaseHash $releaseCert.Thumbprint
    if ($LASTEXITCODE -ne 0) { throw 'The native Windows rollout smoke failed.' }
    if ($configHash -ne (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash) { throw 'Device configuration changed.' }
    Write-Output 'Central Windows update, downgrade guard, explicit rollback and preserved configuration passed.'
}
finally {
    if ($oldPublic) {
        $trust.Remove($oldPublic)
        $oldPublic.Dispose()
    }
    if ($oldSigner) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($oldSigner.Thumbprint)" -DeleteKey }
    if ($addedReleaseCert) { $trust.Remove($releaseCert) }
    $trust.Dispose()
    $releaseCert.Dispose()
}
