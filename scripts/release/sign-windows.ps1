param([switch]$TestOnly)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$timestamp = $null
if ([string]::IsNullOrWhiteSpace($env:DLP_WINDOWS_PFX_BASE64) -or
    [string]::IsNullOrWhiteSpace($env:DLP_WINDOWS_PFX_PASSWORD)) {
    throw 'Для подписания нужны PFX и его пароль.'
}
if (!$TestOnly -and (
    ![Uri]::TryCreate($env:DLP_WINDOWS_TIMESTAMP_URL, [UriKind]::Absolute, [ref]$timestamp) -or
    $timestamp.Scheme -ne 'https')) {
    throw 'Для промышленного подписания нужен HTTPS-адрес службы отметок времени.'
}
if ($TestOnly -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted')) {
    throw 'Тестовое доверие допускается только на временном GitHub-hosted runner.'
}

$kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$signtool = Get-ChildItem -LiteralPath $kits -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [Version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    Select-Object -First 1
if (!$signtool) {
    throw 'Не найден signtool.exe из Windows SDK.'
}

$pfx = Join-Path $env:RUNNER_TEMP 'dlpsimple-release.pfx'
$certificates = @()
$addedTrust = @()
try {
    [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:DLP_WINDOWS_PFX_BASE64))
    $password = ConvertTo-SecureString $env:DLP_WINDOWS_PFX_PASSWORD -AsPlainText -Force
    Remove-Item Env:DLP_WINDOWS_PFX_BASE64, Env:DLP_WINDOWS_PFX_PASSWORD
    $certificates = @(Import-PfxCertificate -FilePath $pfx -CertStoreLocation Cert:\CurrentUser\My -Password $password |
        Where-Object HasPrivateKey)
    if ($certificates.Count -ne 1) {
        throw 'Для signing требуется ровно один сертификат с закрытым ключом.'
    }

    $certificate = $certificates[0]
    $thumbprint = $certificate.Thumbprint
    if ($TestOnly) {
        $constraints = $certificate.Extensions |
            Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension] } |
            Select-Object -First 1
        $usage = $certificate.Extensions |
            Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
            Select-Object -First 1
        if ($certificate.Subject -ne $certificate.Issuer -or
            ($constraints -and $constraints.CertificateAuthority) -or
            !$usage -or $usage.EnhancedKeyUsages.Value -notcontains '1.3.6.1.5.5.7.3.3') {
            throw 'В тестовом режиме требуется отдельный самоподписанный сертификат.'
        }
        $directory = 'client/artifacts/installer'
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
        $publicCertificate = Join-Path $directory 'dlpsimple-test-signer.cer'
        Export-Certificate -Cert $certificate -FilePath $publicCertificate | Out-Null
        foreach ($store in 'Root', 'TrustedPublisher') {
            $location = "Cert:\CurrentUser\$store"
            $trusted = Join-Path $location $thumbprint
            if (Test-Path -LiteralPath $trusted) {
                throw 'Доверие к этому тестовому сертификату уже настроено на runner.'
            }
            Import-Certificate -FilePath $publicCertificate -CertStoreLocation $location | Out-Null
            $addedTrust += $trusted
        }
    }

    function Sign-PackageFile([string]$Path) {
        $arguments = @('sign', '/sha1', $thumbprint, '/fd', 'SHA256')
        if (!$TestOnly) { $arguments += @('/tr', $timestamp.AbsoluteUri, '/td', 'SHA256') }
        & $signtool @arguments $Path
        if ($LASTEXITCODE -ne 0) { throw 'SignTool не подписал файл.' }
        & $signtool verify /pa /all $Path
        if ($LASTEXITCODE -ne 0) { throw 'Проверка Authenticode не пройдена.' }
    }

    foreach ($name in 'DLPsimple.Client.exe', 'DLPsimple.Client.dll', 'DLPsimple.Client.Core.dll') {
        Sign-PackageFile (Join-Path 'client/artifacts/win-x64' $name)
    }
    $version = (Get-Content VERSION -Raw).Trim()
    & $env:DLP_ISCC "/DAppBuildVersion=$version" client/installer/DLPsimple.iss
    if ($LASTEXITCODE -ne 0) { throw 'Сборка подписанного пакета завершилась ошибкой.' }
    $installer = 'client/artifacts/installer/DLPsimple-Setup-win-x64.exe'
    Sign-PackageFile $installer
    ./scripts/release/test-installer.ps1 $installer -ExpectedSigner $thumbprint
}
finally {
    foreach ($trusted in $addedTrust) {
        Remove-Item -LiteralPath $trusted -Force -ErrorAction SilentlyContinue
    }
    foreach ($certificate in $certificates) {
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -DeleteKey -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $pfx -Force -ErrorAction SilentlyContinue
}
