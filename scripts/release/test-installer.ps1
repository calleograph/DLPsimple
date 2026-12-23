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

function New-LegacyTask {
    $action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument '/c exit 0'
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName 'DLPsimple Auto Update' -Action $action -Principal $principal -Force | Out-Null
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
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $autoUpdateScript = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\windows\AutoUpdateClient.ps1'))
    $selfTestOut = Join-Path $env:TEMP ('dlp-au-selftest-' + [guid]::NewGuid().ToString('N') + '.out')
    $selfTestErr = Join-Path $env:TEMP ('dlp-au-selftest-' + [guid]::NewGuid().ToString('N') + '.err')
    try {
        $selfTestArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
            ('"' + $autoUpdateScript + '"'), '-SelfTest')
        $selfResult = Start-Process -FilePath $windowsPowerShell -ArgumentList $selfTestArgs -Wait -PassThru `
            -RedirectStandardOutput $selfTestOut -RedirectStandardError $selfTestErr
        $selfOutText = if (Test-Path -LiteralPath $selfTestOut) { Get-Content -LiteralPath $selfTestOut -Raw } else { '' }
        $selfErrText = if (Test-Path -LiteralPath $selfTestErr) { Get-Content -LiteralPath $selfTestErr -Raw } else { '' }
        if ($selfResult.ExitCode -ne 0 -or $selfOutText -notmatch 'SELFTEST OK') {
            throw "Самопроверка AutoUpdateClient.ps1 завершилась ошибкой: $selfOutText $selfErrText"
        }
    }
    finally {
        Remove-Item -LiteralPath $selfTestOut, $selfTestErr -Force -ErrorAction SilentlyContinue
    }
    foreach ($attempt in 1, 2) {
        New-LegacyTask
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
        & schtasks.exe /Query /TN 'DLPsimple Agent Update' *> $null
        if ($LASTEXITCODE -ne 0) {
            throw 'Установщик не зарегистрировал задачу автообновления.'
        }
        & schtasks.exe /Query /TN 'DLPsimple Auto Update' *> $null
        if ($LASTEXITCODE -eq 0) {
            throw 'Установщик не удалил устаревшую задачу автообновления.'
        }
        $autoUpdateTask = Get-ScheduledTask -TaskName 'DLPsimple Agent Update' -ErrorAction Stop
        $actionArgs = @($autoUpdateTask.Actions | ForEach-Object { [string]$_.Arguments })
        if ($actionArgs.Count -ne 2 -or
            $actionArgs[0] -notmatch ' -Download$' -or $actionArgs[1] -notmatch ' -Apply$') {
            throw 'Задача автообновления должна выполнять загрузку и установку отдельными действиями.'
        }
        if ([string]$autoUpdateTask.Settings.MultipleInstances -ne 'IgnoreNew' -or
            -not $autoUpdateTask.Settings.StartWhenAvailable -or
            [Xml.XmlConvert]::ToTimeSpan([string]$autoUpdateTask.Settings.ExecutionTimeLimit).TotalMinutes -ne 60) {
            throw 'Задача автообновления должна иметь StartWhenAvailable, IgnoreNew и лимит времени 60 минут.'
        }
        $autoUpdatePath = Join-Path $program 'AutoUpdateClient.ps1'
        if (!(Test-Path -LiteralPath $autoUpdatePath -PathType Leaf)) {
            throw 'Установщик не установил скрипт автообновления.'
        }
        $autoUpdateSource = Get-Content -LiteralPath $autoUpdatePath -Raw
        $stopServiceAt = $autoUpdateSource.IndexOf("Stop-Service -Name 'DLPsimpleDeviceControl'")
        $stopProcessAt = $autoUpdateSource.IndexOf('$processes | Stop-Process -Force')
        if ($stopServiceAt -lt 0 -or $stopProcessAt -lt 0 -or $stopServiceAt -gt $stopProcessAt) {
            throw 'Скрипт автообновления должен останавливать службу до завершения процессов.'
        }
        if (!(Test-Path -LiteralPath (Join-Path $program 'DeviceControlService.ps1') -PathType Leaf)) {
            throw 'Установщик не установил скрипт службы управления USB.'
        }
        $deviceService = Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue
        if (!$deviceService -or $deviceService.Status -ne 'Running') {
            throw 'Установщик не зарегистрировал и не запустил службу управления USB.'
        }
        $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $registrationScript = Join-Path $configDir 'make-registration.ps1'
        $registrationPath = Join-Path $configDir 'shared\registration'
        $fixtureCode = @'
Add-Type -AssemblyName System.Security
$shared = Join-Path $env:ProgramData 'DLPsimple\shared'
New-Item -ItemType Directory -Force -Path $shared | Out-Null
$json = '{"credentials":{"deviceId":"00000000-0000-0000-0000-000000000000","deviceToken":"' + ('a' * 64) + '"},"origin":"https://127.0.0.1:1/"}'
$bytes = [Security.Cryptography.ProtectedData]::Protect(
    [Text.Encoding]::UTF8.GetBytes($json),
    [Text.Encoding]::UTF8.GetBytes('DLPsimple.Client.MachineRegistration.v1'),
    [Security.Cryptography.DataProtectionScope]::LocalMachine)
[IO.File]::WriteAllBytes((Join-Path $shared 'registration'), $bytes)
'@
        try {
            Set-Content -LiteralPath $registrationScript -Value $fixtureCode -Encoding UTF8
            & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $registrationScript
            if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $registrationPath -PathType Leaf)) {
                throw 'Тест не смог подготовить временную машинную регистрацию.'
            }
            & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $program 'AutoUpdateClient.ps1')
            if ($LASTEXITCODE -ne 0) { throw 'Скрипт автообновления завершился ошибкой.' }
            $updateLog = Join-Path $configDir 'auto-update.log'
            if (!(Test-Path -LiteralPath $updateLog -PathType Leaf) -or
                ((Get-Content -LiteralPath $updateLog -Raw) -notmatch 'skipped-(unsigned-client|invalid-client-signature)|failed: (HttpRequestException|WebException|SocketException)')) {
                throw 'Скрипт автообновления не дошёл до проверки сборки или сервера.'
            }
        }
        finally {
            Remove-Item -LiteralPath $registrationPath -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath $registrationScript -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath (Join-Path $configDir 'auto-update.log') -Force -ErrorAction SilentlyContinue
        }
        if ($attempt -eq 1 -and ($managedAcceptance -or $VerifyAudit)) {
            Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue | Stop-Process -Force
            Start-Sleep -Milliseconds 500
            Remove-Item -LiteralPath (Join-Path $env:LOCALAPPDATA 'DLPsimple') -Recurse -Force -ErrorAction SilentlyContinue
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

    $verifyTokenScript = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\windows\VerifyUninstallToken.ps1'))
    $tamperFlagPath = Join-Path $configDir 'tamper.flag'
    $tamperTokenPath = Join-Path $configDir 'tamper.token'
    try {
        $tokenBytes = New-Object byte[] 24
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($tokenBytes)
        $expectedToken = ($tokenBytes | ForEach-Object { $_.ToString('x2') }) -join ''
        [IO.File]::WriteAllText($tamperTokenPath, $expectedToken, [Text.Encoding]::ASCII)
        & icacls.exe $tamperTokenPath '/inheritance:r' '/grant:r' '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Тест не смог защитить tamper.token.' }
        [IO.File]::WriteAllText($tamperFlagPath, '1', [Text.Encoding]::ASCII)
        function Invoke-VerifyUninstallToken([string]$TokenValue) {
            $verifyArgs = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
                ('"' + $verifyTokenScript + '"'), '-Token', ('"' + $TokenValue + '"'))
            $verifyProcess = Start-Process -FilePath $windowsPowerShell -ArgumentList $verifyArgs -Wait -PassThru
            return $verifyProcess.ExitCode
        }
        if ((Invoke-VerifyUninstallToken ('0' * 48)) -eq 0) {
            throw 'Проверка токена удаления приняла неверный токен.'
        }
        if ((Invoke-VerifyUninstallToken $expectedToken) -ne 0) {
            throw 'Проверка токена удаления отклонила верный токен.'
        }
        if ((Invoke-VerifyUninstallToken '') -ne 0) {
            throw 'Проверка токена удаления отклонила elevated-вызов без токена при наличии tamper.token.'
        }
    }
    finally {
        Remove-Item -LiteralPath $tamperFlagPath, $tamperTokenPath -Force -ErrorAction SilentlyContinue
    }
    if (!(Test-Path -LiteralPath (Join-Path $program 'AutoUpdateClient.ps1') -PathType Leaf)) {
        throw 'Установщик не установил скрипт автообновления.'
    }

    New-LegacyTask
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
    & schtasks.exe /Query /TN 'DLPsimple Agent Update' *> $null
    if ($LASTEXITCODE -eq 0) {
        throw 'После удаления осталась задача автообновления.'
    }
    & schtasks.exe /Query /TN 'DLPsimple Auto Update' *> $null
    if ($LASTEXITCODE -eq 0) {
        throw 'После удаления осталась устаревшая задача автообновления.'
    }
    if (Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue) {
        throw 'После удаления осталась служба управления USB.'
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
    try { Unregister-ScheduledTask -TaskName 'DLPsimple Auto Update' -Confirm:$false -ErrorAction SilentlyContinue } catch { }
    Remove-Item -LiteralPath $configDir -Recurse -Force
}
exit 0
