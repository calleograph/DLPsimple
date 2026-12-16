param(
    [Parameter(Mandatory)][string]$Installer,
    [string]$ExpectedSigner,
    [switch]$VerifyTransport,
    [switch]$VerifyAudit,
    [switch]$VerifyAdministrationAudit
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$program = Join-Path $env:ProgramFiles 'DLPsimple'
$configDir = Join-Path $env:ProgramData 'DLPsimple'
$config = Join-Path $configDir 'client.json'
$startup = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$executable = Join-Path $program 'DLPsimple.Client.exe'
$arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART')
$installer = (Resolve-Path -LiteralPath $Installer).Path

function Assert-ExpectedSigner([string]$Path) {
    if (!$ExpectedSigner) { return }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $ExpectedSigner) {
        throw 'Исполняемый файл подписан непредусмотренным сертификатом или подпись недействительна.'
    }
}

Assert-ExpectedSigner $installer
if ((Test-Path -LiteralPath $program) -or (Test-Path -LiteralPath $configDir)) {
    throw 'Тесту установки требуется чистый Windows runner.'
}
$legacyConfig = '{ "serverUrl": "https://dlp-ci.example.invalid/" }'
$managedAcceptance = $VerifyTransport -or $VerifyAdministrationAudit
$fixtureHash = $null
if (!$managedAcceptance) {
    New-Item -ItemType Directory -Path $configDir | Out-Null
    $legacyConfig | Set-Content -LiteralPath $config -Encoding utf8
    $fixtureHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
}

try {
    foreach ($attempt in 1, 2) {
        $result = Start-Process -FilePath $installer -ArgumentList $arguments -Wait -PassThru
        if (($result.ExitCode -ne 0) -or !(Test-Path -LiteralPath $executable -PathType Leaf)) {
            throw "Установка Windows клиента завершилась ошибкой при попытке $attempt."
        }
        Assert-ExpectedSigner $executable
        if ($fixtureHash -and (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $fixtureHash) {
            throw 'Установка заменила конфигурацию администратора.'
        }
        $command = (Get-ItemProperty -LiteralPath $startup -Name DLPsimple).DLPsimple
        if ($command -ne ('"' + $executable + '"')) {
            throw 'Неверная запись штатного автозапуска.'
        }
        & schtasks.exe /Query /TN 'DLPsimple Auto Update' *> $null
        if ($LASTEXITCODE -ne 0) {
            throw 'Установщик не зарегистрировал задачу автообновления.'
        }
        if (!(Test-Path -LiteralPath (Join-Path $program 'DLPsimple\AutoUpdateClient.ps1') -PathType Leaf)) {
            throw 'Установщик не установил скрипт автообновления.'
        }
        if ($attempt -eq 1 -and ($managedAcceptance -or $VerifyAudit)) {
            $tests = Join-Path $PSScriptRoot '../../client/tests/DLPsimple.Client.Tests.csproj'
            $mode = if ($VerifyAdministrationAudit) { '--administrative-audit' }
                elseif ($VerifyAudit) { '--transport-audit' }
                else { '--transport' }
            dotnet run --project $tests -c Release -- $mode $executable
            if ($LASTEXITCODE -ne 0) { throw 'Проверка HTTPS установленного клиента завершилась ошибкой.' }
            if ($managedAcceptance) {
                $legacyConfig | Set-Content -LiteralPath $config -Encoding utf8
                $fixtureHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
            }
        }
    }

    $uninstaller = Get-ChildItem -LiteralPath $program -Filter 'unins*.exe' -File | Select-Object -First 1
    if ($null -eq $uninstaller) {
        throw 'Установщик не создал программу удаления.'
    }
    $result = Start-Process -FilePath $uninstaller.FullName -ArgumentList $arguments -Wait -PassThru
    if (($result.ExitCode -ne 0) -or (Test-Path -LiteralPath $executable)) {
        throw 'Удаление Windows клиента завершилось ошибкой.'
    }
    if ($null -ne (Get-ItemProperty -LiteralPath $startup -Name DLPsimple -ErrorAction SilentlyContinue)) {
        throw 'После удаления осталась запись автозапуска.'
    }
    & schtasks.exe /Query /TN 'DLPsimple Auto Update' *> $null
    if ($LASTEXITCODE -eq 0) {
        throw 'После удаления осталась задача автообновления.'
    }
    if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $fixtureHash) {
        throw 'Удаление изменило административную конфигурацию.'
    }

    $kit = Join-Path $env:TEMP ('dlp-kit-' + [guid]::NewGuid().ToString('N'))
    $kitConfig = '{"serverUrl":"https://dlp-kit.example.invalid/","managedUi":true,"hidden":false}'
    $kitToken = -join (1..64 | ForEach-Object { 'a' })
    New-Item -ItemType Directory -Path $kit | Out-Null
    try {
        Copy-Item -LiteralPath $installer -Destination (Join-Path $kit 'DLPsimple-Setup-win-x64.exe')
        [IO.File]::WriteAllText((Join-Path $kit 'client.json'), $kitConfig, [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $kit 'enroll.token'), $kitToken, [Text.Encoding]::ASCII)
        $result = Start-Process -FilePath (Join-Path $kit 'DLPsimple-Setup-win-x64.exe') -ArgumentList $arguments -Wait -PassThru
        if (($result.ExitCode -ne 0) -or ((Get-Content -LiteralPath $config -Raw).Trim() -ne $kitConfig)) {
            throw 'Установщик не применил client.json из комплекта.'
        }
        $tokenPath = Join-Path $env:LOCALAPPDATA 'DLPsimple\enroll.token'
        if (!(Test-Path -LiteralPath $tokenPath) -or ((Get-Content -LiteralPath $tokenPath -Raw) -ne $kitToken)) {
            throw 'Установщик не применил enroll.token из комплекта.'
        }
        $uninstaller = Get-ChildItem -LiteralPath $program -Filter 'unins*.exe' -File | Select-Object -First 1
        $result = Start-Process -FilePath $uninstaller.FullName -ArgumentList $arguments -Wait -PassThru
        if ($result.ExitCode -ne 0) { throw 'Удаление после комплекта завершилось ошибкой.' }
        Write-Output 'Комплект установки: client.json и enroll.token применены автоматически.'
    }
    finally {
        Remove-Item -LiteralPath $kit -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath (Join-Path $env:LOCALAPPDATA 'DLPsimple') -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Output 'Установка, обновление, сохранение конфигурации и удаление проверены.'
}
finally {
    Remove-Item -LiteralPath $configDir -Recurse -Force
}
