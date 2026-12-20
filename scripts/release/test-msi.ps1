param(
    [Parameter(Mandatory)][string]$Msi,
    [string]$ExpectedSigner = '',
    [string]$ExpectedVersion = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$msiPath = (Resolve-Path -LiteralPath $Msi).Path
$program = Join-Path $env:ProgramFiles 'DLPsimple'
$configDir = Join-Path $env:ProgramData 'DLPsimple'
$config = Join-Path $configDir 'client.json'
$executable = Join-Path $program 'DLPsimple.Client.exe'
$startup = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$taskName = 'DLPsimple Agent Update'

function Assert-Signer([string]$Path) {
    if (!$ExpectedSigner) { return }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $ExpectedSigner) {
        throw "MSI или установленный файл не подписан ожидаемым сертификатом: $Path"
    }
}

function Invoke-Msi([string]$Arguments) {
    $result = Start-Process -FilePath 'msiexec.exe' -ArgumentList $Arguments -Wait -PassThru
    return $result.ExitCode
}

function New-LegacyTask {
    $action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument '/c exit 0'
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName 'DLPsimple Auto Update' -Action $action -Principal $principal -Force | Out-Null
}

Assert-Signer $msiPath
if ((Test-Path -LiteralPath $program) -or (Test-Path -LiteralPath $configDir)) {
    throw 'Тесту MSI требуется чистый Windows runner.'
}

$existing = '{"serverUrl":"https://existing.example.invalid/","managedUi":false,"hidden":false}'
New-Item -ItemType Directory -Path $configDir -Force | Out-Null
[IO.File]::WriteAllText($config, $existing, [Text.UTF8Encoding]::new($false))
$existingHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
$installed = $false

try {
    New-LegacyTask
    $code = Invoke-Msi "/i `"$msiPath`" /qn /norestart"
    if ($code -ne 0) { throw "Тихая установка MSI завершилась кодом $code." }
    $installed = $true
    Assert-Signer $executable
    if (!(Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'MSI не установил агент.' }
    if ($ExpectedVersion) {
        $installedVersion = (Get-Item -LiteralPath $executable).VersionInfo.ProductVersion
        if ($installedVersion -ne $ExpectedVersion) { throw "Версия установленного файла $installedVersion вместо $ExpectedVersion." }
    }
    if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $existingHash) {
        throw 'MSI изменил существующую конфигурацию.'
    }
    if (!(Get-Acl -LiteralPath $configDir).AreAccessRulesProtected -or
        !(Get-Acl -LiteralPath $config).AreAccessRulesProtected) {
        throw 'MSI не защитил ACL каталога и файла конфигурации.'
    }
    if (!(Test-Path -LiteralPath (Join-Path $program 'AutoUpdateClient.ps1') -PathType Leaf)) {
        throw 'MSI не установил скрипт автообновления.'
    }
    if (!(Test-Path -LiteralPath (Join-Path $program 'MsiActions.ps1') -PathType Leaf)) {
        throw 'MSI не установил скрипт настройки.'
    }
    if (!(Test-Path -LiteralPath (Join-Path $program 'DeviceControlService.ps1') -PathType Leaf)) {
        throw 'MSI не установил скрипт службы управления USB.'
    }
    $deviceService = Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue
    if (!$deviceService -or $deviceService.Status -ne 'Running') {
        throw 'MSI не зарегистрировал и не запустил службу управления USB.'
    }
    if ((Get-ItemProperty -LiteralPath $startup -Name DLPsimple).DLPsimple -ne ('"' + $executable + '"')) {
        throw 'MSI не создал запись автозапуска.'
    }
    $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if (!$task -or [string]$task.Principal.LogonType -ne 'ServiceAccount' -or
        [string]$task.Principal.UserId -notmatch '^(SYSTEM|СИСТЕМА|NT AUTHORITY\\SYSTEM|S-1-5-18)$') {
        throw 'MSI не зарегистрировал задачу автообновления от SYSTEM.'
    }
    $actionArgs = @($task.Actions | ForEach-Object { [string]$_.Arguments })
    if ($actionArgs.Count -ne 2 -or $actionArgs[0] -notmatch ' -Download$' -or $actionArgs[1] -notmatch ' -Apply$') {
        throw 'MSI не зарегистрировал два действия автообновления.'
    }
    if (Get-ScheduledTask -TaskName 'DLPsimple Auto Update' -ErrorAction SilentlyContinue) {
        throw 'MSI не удалил устаревшую задачу автообновления.'
    }

    New-LegacyTask
    $code = Invoke-Msi "/x `"$msiPath`" /qn /norestart"
    if ($code -ne 0) { throw "Удаление MSI завершилось кодом $code." }
    $installed = $false
    if (Test-Path -LiteralPath $executable) { throw 'После удаления MSI остался исполняемый файл.' }
    if ($null -ne (Get-ItemProperty -LiteralPath $startup -Name DLPsimple -ErrorAction SilentlyContinue)) {
        throw 'После удаления MSI осталась запись автозапуска.'
    }
    if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
        throw 'После удаления MSI осталась задача автообновления.'
    }
    if (Get-ScheduledTask -TaskName 'DLPsimple Auto Update' -ErrorAction SilentlyContinue) {
        throw 'После удаления MSI осталась устаревшая задача автообновления.'
    }
    if (Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue) {
        throw 'После удаления MSI осталась служба управления USB.'
    }
    if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $existingHash) {
        throw 'Удаление MSI изменило конфигурацию.'
    }

    Remove-Item -LiteralPath $config -Force
    $code = Invoke-Msi "/i `"$msiPath`" /qn /norestart SERVER_URL=https://msi-test.example.invalid"
    if ($code -ne 0) { throw "Установка MSI со свойством SERVER_URL завершилась кодом $code." }
    $installed = $true
    if (!(Test-Path -LiteralPath $config -PathType Leaf)) { throw 'MSI не создал client.json из свойства SERVER_URL.' }
    $generated = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
    if ($generated.serverUrl -ne 'https://msi-test.example.invalid/' -or $generated.managedUi -ne $true -or
        $generated.hidden -ne $false) {
        throw 'MSI создал некорректный client.json.'
    }
    $code = Invoke-Msi "/x `"$msiPath`" /qn /norestart"
    if ($code -ne 0) { throw "Повторное удаление MSI завершилось кодом $code." }
    $installed = $false

    Remove-Item -LiteralPath $config -Force -ErrorAction SilentlyContinue
    $code = Invoke-Msi "/i `"$msiPath`" /qn /norestart SERVER_URL=http://insecure.example.invalid"
    if ($code -eq 0) { throw 'MSI принял HTTP-адрес вместо HTTPS.' }
    Write-Output 'MSI: тихая установка, сохранение client.json, SERVER_URL, задача автообновления и удаление проверены.'
}
finally {
    foreach ($name in @($taskName, 'DLPsimple Auto Update')) {
        if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) {
            try { Unregister-ScheduledTask -TaskName $name -Confirm:$false } catch { }
        }
    }
    if (Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue) {
        try { Stop-Service -Name 'DLPsimpleDeviceControl' -Force -ErrorAction SilentlyContinue } catch { }
        & sc.exe delete DLPsimpleDeviceControl | Out-Null
    }
    $running = Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue
    if ($running) { $running | Stop-Process -Force }
    if ($installed) {
        try { Invoke-Msi "/x `"$msiPath`" /qn /norestart" | Out-Null } catch { }
    }
    Remove-Item -LiteralPath $configDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $program -Recurse -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty -LiteralPath $startup -Name DLPsimple -ErrorAction SilentlyContinue
}
exit 0
