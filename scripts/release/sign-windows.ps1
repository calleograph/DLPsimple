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
$publicTestLeaf = $null
try {
    if ($TestOnly) { Write-Output 'Test Authenticode: importing the signing key.' }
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
        $publicTestLeaf = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.RawData)
        foreach ($storeName in 'Root', 'TrustedPublisher') {
            Write-Output "Test Authenticode: adding the test certificate to LocalMachine/$storeName."
            $store = [System.Security.Cryptography.X509Certificates.X509Store]::new($storeName, 'LocalMachine')
            try {
                $store.Open('ReadWrite')
                if ($store.Certificates.Find('FindByThumbprint', $thumbprint, $false).Count -ne 0) {
                    throw 'Доверие к этому тестовому сертификату уже настроено на runner.'
                }
                $addedTrust += $storeName
                $store.Add($publicTestLeaf)
                if ($store.Certificates.Find('FindByThumbprint', $thumbprint, $false).Count -ne 1) {
                    throw 'Точный отпечаток тестового сертификата не найден после импорта.'
                }
            }
            finally {
                $store.Dispose()
            }
        }
    }

    function Sign-PackageFile([string]$Path) {
        if ($TestOnly) { Write-Output "Test Authenticode: signing and verifying $([IO.Path]::GetFileName($Path))." }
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
    $tool = 'client/artifacts/tool/DLPsimple.InstallerTool.exe'
    if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw 'Не найден файл утилиты удалённой установки.' }
    if ($TestOnly) { Write-Output 'Test Authenticode: building the installer.' }
    $version = (Get-Content VERSION -Raw).Trim()
    & $env:DLP_ISCC "/DAppBuildVersion=$version" client/installer/DLPsimple.iss
    if ($LASTEXITCODE -ne 0) { throw 'Сборка подписанного пакета завершилась ошибкой.' }
    $installer = 'client/artifacts/installer/DLPsimple-Setup-win-x64.exe'
    Sign-PackageFile $installer
    Copy-Item -LiteralPath $tool -Destination 'client/artifacts/installer/DLPsimple-InstallerTool-win-x64.exe' -Force
    Sign-PackageFile 'client/artifacts/installer/DLPsimple-InstallerTool-win-x64.exe'
    $msi = 'client/artifacts/installer/DLPsimple-Agent-win-x64.msi'
    if (!$env:DLP_WIX) { throw 'Не задан каталог WiX (DLP_WIX).' }
    ./scripts/release/build-msi.ps1 -PublishDir client/artifacts/win-x64 -Output $msi -Version $version -WixDir $env:DLP_WIX
    if ($LASTEXITCODE -ne 0) { throw 'Сборка MSI завершилась ошибкой.' }
    Sign-PackageFile $msi
    if ($TestOnly) { Write-Output 'Test Authenticode: running signed install, update and uninstall.' }
    ./scripts/release/test-installer.ps1 $installer -ExpectedSigner $thumbprint
    if ($LASTEXITCODE -ne 0) { throw 'Проверка EXE завершилась ошибкой.' }
    ./scripts/release/test-msi.ps1 $msi -ExpectedSigner $thumbprint
    ./scripts/release/test-installer-tool.ps1 client/artifacts/installer/DLPsimple-InstallerTool-win-x64.exe -ExpectedSigner $thumbprint
}
finally {
    $cleanupFailed = $false
    foreach ($storeName in $addedTrust) {
        Write-Output "Test Authenticode: removing the test certificate from LocalMachine/$storeName."
        $store = [System.Security.Cryptography.X509Certificates.X509Store]::new($storeName, 'LocalMachine')
        try {
            $store.Open('ReadWrite')
            $store.Remove($publicTestLeaf)
            if ($store.Certificates.Find('FindByThumbprint', $publicTestLeaf.Thumbprint, $false).Count -ne 0) {
                $cleanupFailed = $true
            }
        }
        catch {
            $cleanupFailed = $true
        }
        finally {
            $store.Dispose()
        }
    }
    if ($publicTestLeaf) { $publicTestLeaf.Dispose() }
    foreach ($certificate in $certificates) {
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -DeleteKey -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $pfx -Force -ErrorAction SilentlyContinue
    if ($cleanupFailed) { throw 'Точный тестовый сертификат не удалось удалить из хранилища runner.' }
}
