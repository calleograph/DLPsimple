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

function Invoke-MsiQuery([string]$Path, [string]$Query, [int]$ColumnCount) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.GetType().InvokeMember('OpenDatabase', [System.Reflection.BindingFlags]::InvokeMethod, $null, $installer, @($Path, 0))
    $view = $db.GetType().InvokeMember('OpenView', [System.Reflection.BindingFlags]::InvokeMethod, $null, $db, @($Query))
    $rows = @()
    try {
        $view.GetType().InvokeMember('Execute', [System.Reflection.BindingFlags]::InvokeMethod, $null, $view, @()) | Out-Null
        while ($true) {
            $record = $view.GetType().InvokeMember('Fetch', [System.Reflection.BindingFlags]::InvokeMethod, $null, $view, @())
            if ($null -eq $record) { break }
            $values = @()
            for ($index = 1; $index -le $ColumnCount; $index++) {
                $value = $record.GetType().InvokeMember('StringData', [System.Reflection.BindingFlags]::GetProperty, $null, $record, @($index))
                $values += [string]$value
            }
            $rows += ,$values
        }
    }
    finally {
        $view.GetType().InvokeMember('Close', [System.Reflection.BindingFlags]::InvokeMethod, $null, $view, @()) | Out-Null
    }
    return ,$rows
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
$launchRows = Invoke-MsiQuery $msiPath 'SELECT Condition, Description FROM LaunchCondition' 2
$osConditionFound = $false
foreach ($entry in $launchRows) {
    if ($entry.Count -ge 2 -and $entry[0] -match 'WINDOWS_BUILD' -and $entry[0] -match '17763' -and $entry[1].Length -gt 10) {
        $osConditionFound = $true
    }
}
if (!$osConditionFound) {
    throw 'MSI не содержит условие запуска для 64-разрядной Windows 10 1809 и новее.'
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
    if (!(Test-Path -LiteralPath (Join-Path $program 'ConfigureAgentProtection.ps1') -PathType Leaf)) {
        throw 'MSI не установил скрипт настройки защиты агента.'
    }
    if (!(Test-Path -LiteralPath (Join-Path $program 'VerifyUninstallToken.ps1') -PathType Leaf)) {
        throw 'MSI не установил скрипт проверки токена удаления.'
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
    if ([string]$task.Settings.MultipleInstances -ne 'IgnoreNew' -or -not $task.Settings.StartWhenAvailable -or
        [Xml.XmlConvert]::ToTimeSpan([string]$task.Settings.ExecutionTimeLimit).TotalMinutes -ne 60) {
        throw 'MSI зарегистрировал неверные параметры надёжности задачи автообновления.'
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
    $missingCfg = Join-Path $env:TEMP ('dlp-missing cfg ' + [guid]::NewGuid().ToString('N') + '.json')
    $code = Invoke-Msi "/i `"$msiPath`" /qn /norestart CLIENT_JSON=`"$missingCfg`" SERVER_URL=https://ignored.example.invalid"
    if ($code -eq 0) { throw 'MSI подменил отсутствующий CLIENT_JSON примером вместо ошибки.' }
    if (Test-Path -LiteralPath $config -PathType Leaf) { throw 'После отказа MSI по CLIENT_JSON остался client.json.' }

    $productRows = Invoke-MsiQuery $msiPath "SELECT Value FROM Property WHERE Property='ProductCode'" 1
    if ($productRows.Count -lt 1 -or [string]::IsNullOrWhiteSpace($productRows[0][0])) {
        throw 'ProductCode не найден в MSI.'
    }
    $msiProductCode = [string]$productRows[0][0]
    $kitDir = Join-Path $env:TEMP ('dlp-msi-kit-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $kitDir -Force | Out-Null
    $kitConfigPath = Join-Path $kitDir 'client.json'
    $kitExpectedOrigin = 'https://gpo-bundle.example.test:8443/'
    $keyBytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($keyBytes)
    $kitKey = ($keyBytes | ForEach-Object { $_.ToString('x2') }) -join ''
    $kitJson = '{"serverUrl":"https://gpo-bundle.example.test:8443","managedUi":true,"hidden":true,"unexpectedField":"x","enrollmentKey":"' + $kitKey + '"}'
    [IO.File]::WriteAllText($kitConfigPath, $kitJson, [Text.UTF8Encoding]::new($false))
    try {
        Remove-Item -LiteralPath $config -Force -ErrorAction SilentlyContinue
        $code = Invoke-Msi "/i `"$msiPath`" /qn /norestart CLIENT_JSON=`"$kitConfigPath`" STEALTH=1 TAMPER=1"
        if ($code -ne 0) { throw "Установка MSI с CLIENT_JSON, STEALTH и TAMPER завершилась кодом $code." }
        $installed = $true
        Assert-Signer $executable
        if (!(Test-Path -LiteralPath $config -PathType Leaf)) { throw 'MSI не создал client.json из CLIENT_JSON.' }
        $generated = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($generated.serverUrl -ne $kitExpectedOrigin -or $generated.managedUi -ne $true -or $generated.hidden -ne $true) {
            throw 'MSI создал некорректный client.json из CLIENT_JSON.'
        }
        if ($null -ne $generated.PSObject.Properties['unexpectedField']) {
            throw 'MSI сохранил лишнее поле из CLIENT_JSON.'
        }
        if ($generated.enrollmentKey -ne $kitKey) {
            throw 'MSI не сохранил enrollmentKey из CLIENT_JSON.'
        }
        if (!(Get-Acl -LiteralPath $config).AreAccessRulesProtected) {
            throw 'MSI не защитил ACL client.json после CLIENT_JSON.'
        }
        $tokenPath = Join-Path $configDir 'tamper.token'
        if (!(Test-Path -LiteralPath (Join-Path $configDir 'tamper.flag') -PathType Leaf)) {
            throw 'TAMPER=1 не создал tamper.flag.'
        }
        if (!(Test-Path -LiteralPath $tokenPath -PathType Leaf)) {
            throw 'TAMPER=1 не создал tamper.token.'
        }
        if ((Get-Content -LiteralPath $tokenPath -Raw -Encoding ASCII).Trim() -notmatch '^[0-9a-f]{48}$') {
            throw 'TAMPER=1 создал некорректный tamper.token.'
        }
        $tokenAcl = Get-Acl -LiteralPath $tokenPath
        if (!$tokenAcl.AreAccessRulesProtected) {
            throw 'tamper.token наследует разрешения каталога.'
        }
        $tokenSids = @()
        foreach ($rule in $tokenAcl.Access) {
            $identity = $rule.IdentityReference
            if ($identity -is [Security.Principal.SecurityIdentifier]) {
                $tokenSids += $identity.Value
            }
            else {
                try { $tokenSids += $identity.Translate([Security.Principal.SecurityIdentifier]).Value }
                catch { $tokenSids += [string]$identity.Value }
            }
        }
        foreach ($sid in $tokenSids) {
            if ($sid -notin @('S-1-5-18', 'S-1-5-32-544')) {
                throw "tamper.token имеет лишнее право доступа: $sid"
            }
        }
        if ($tokenSids.Count -lt 2) {
            throw 'tamper.token не имеет прав SYSTEM и Administrators.'
        }
        $service = Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue
        if (!$service -or $service.Status -ne 'Running' -or $service.DisplayName -ne 'Windows Device Management') {
            throw 'STEALTH=1 не создал скрытую службу управления USB.'
        }
        if (!(Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) {
            throw 'MSI с параметрами защиты не зарегистрировал задачу автообновления.'
        }
        if (!(Test-Path -LiteralPath (Join-Path $program 'ConfigureAgentProtection.ps1') -PathType Leaf) -or
            !(Test-Path -LiteralPath (Join-Path $program 'VerifyUninstallToken.ps1') -PathType Leaf)) {
            throw 'MSI не установил скрипты защиты и токена удаления.'
        }
        $configHash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
        $code = Invoke-Msi "/x $msiProductCode /qn /norestart"
        if ($code -ne 0) { throw "Удаление MSI по ProductCode завершилось кодом $code." }
        $installed = $false
        if (Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue) {
            throw 'После удаления защищённого MSI осталась служба управления USB.'
        }
        if (Get-Process -Name 'DLPsimple.Client' -ErrorAction SilentlyContinue) {
            throw 'После удаления защищённого MSI остался агент.'
        }
        if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
            throw 'После удаления защищённого MSI осталась задача автообновления.'
        }
        if (Test-Path -LiteralPath $executable) {
            throw 'После удаления защищённого MSI остался исполняемый файл.'
        }
        if ((Test-Path -LiteralPath $tokenPath) -or (Test-Path -LiteralPath (Join-Path $configDir 'tamper.flag'))) {
            throw 'После удаления защищённого MSI остались файлы tamper.'
        }
        if ((Test-Path -LiteralPath $config -PathType Leaf) -and
            (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $configHash) {
            throw 'Удаление защищённого MSI изменило конфигурацию.'
        }
    }
    finally {
        Remove-Item -LiteralPath $kitDir -Recurse -Force -ErrorAction SilentlyContinue
        if ($installed) {
            try { Invoke-Msi "/x $msiProductCode /qn /norestart" | Out-Null } catch { }
            $installed = $false
        }
    }
    Write-Output 'MSI: тихая установка, сохранение client.json, SERVER_URL, задача автообновления, CLIENT_JSON, STEALTH, TAMPER и удаление проверены.'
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
