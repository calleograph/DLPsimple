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
    if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $fixtureHash) {
        throw 'Удаление изменило административную конфигурацию.'
    }
    Write-Output 'Установка, обновление, сохранение конфигурации и удаление проверены.'
}
finally {
    Remove-Item -LiteralPath $configDir -Recurse -Force
}
