param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Work,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Origin,
    [Parameter(Mandatory)][string]$Distro,
    [string]$CandidateVersion
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The verification uses the interactive profile of a disposable runner.'
}
$api = "$Origin/api/v1"
$session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
$headers = @{ 'X-DLP-Request' = '1' }
$candidate = ![string]::IsNullOrWhiteSpace($CandidateVersion)
$expectedVersion = if ($candidate) { $CandidateVersion } else { '0.4.0' }
$allowedQueue = 'DLPverify Native Queue'
$excludedQueue = 'DLPverify Excluded Queue'
$fileScope = Join-Path $env:RUNNER_TEMP 'dlp-native-files'
$account = [Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $account.User
$profile = Join-Path $env:LOCALAPPDATA 'DLPsimple'
$queue = Join-Path $profile 'queue'
$exe = Join-Path $env:ProgramFiles 'DLPsimple/DLPsimple.Client.exe'
$config = Join-Path $env:ProgramData 'DLPsimple/client.json'
$groupName = 'DLPVerify' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$auditBackup = Join-Path $Work 'original-audit.csv'
$stageQueue = Join-Path $Work 'preserved-queue'
$since = [DateTime]::UtcNow
$installed = $null
$group = $null

function Call-Api([string]$Method, [string]$Path, $Body) {
    $request = @{
        Uri = "$api$Path"; Method = $Method; Headers = $headers; WebSession = $session; TimeoutSec = 20
    }
    if ($null -ne $Body) {
        $request.ContentType = 'application/json; charset=utf-8'
        $request.Body = $Body | ConvertTo-Json -Depth 10 -Compress
    }
    $result = Invoke-RestMethod @request
    $result
}

function Wait-For([string]$Description, [scriptblock]$Check, [int]$Seconds = 120) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $result = & $Check
        if ($result) { return $result }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $until)
    throw "Timeout waiting for $Description."
}

function Linux-Docker {
    & wsl.exe --distribution $Distro --user root -- docker @args | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Linux Docker command failed.' }
}

function Read-LocalGroupEvent([int]$Id) {
    Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = $Id; StartTime = $since.ToLocalTime() } -ErrorAction SilentlyContinue |
        ForEach-Object {
            $entry = $_
            $xml = [xml]$entry.ToXml()
            $data = @{}
            foreach ($item in $xml.Event.EventData.Data) { $data[$item.Name] = $item.'#text' }
            if ($data.TargetSid -eq $group.SID.Value -and $data.MemberSid -eq $sid.Value -and
                $data.SubjectUserSid -eq $sid.Value) {
                [ordered]@{
                    id = $Id; recordId = $entry.RecordId.ToString(); created = $entry.TimeCreated.ToUniversalTime().ToString('o')
                    groupSid = $data.TargetSid; memberSid = $data.MemberSid; actorSid = $data.SubjectUserSid
                    logonId = $data.SubjectLogonId
                }
            }
        } | Select-Object -First 1
}

function Find-ServerEvent($Native, [string]$DeviceId) {
    $found = @(Call-Api GET "/events?subjectDeviceId=$DeviceId&category=administration&limit=200" |
        Where-Object { $_.context.recordId -eq $Native.recordId -and $_.source -eq 'windows-security' })
    if ($found.Count -gt 1) { throw "Duplicate server event for Security record $($Native.recordId)." }
    if ($found.Count -eq 1) {
        $event = $found[0]
        if ($event.context.eventId -ne $Native.id.ToString() -or $event.context.groupSid -ne $Native.groupSid -or
            $event.context.memberSid -ne $Native.memberSid -or $event.account -ne $Native.actorSid -or
            $event.session -ne $Native.logonId -or $event.result -ne 'success' -or
            $event.subjectDeviceId -ne $DeviceId -or $event.eventHostname -ne $env:COMPUTERNAME -or
            [math]::Abs(([datetime]$event.occurredAt - [datetime]$Native.created).TotalMilliseconds) -gt 1) {
            throw 'The server event did not preserve the evidence in the native Windows record.'
        }
        return $event
    }
}

function Write-EnrollmentToken([string]$Token) {
    $pending = Join-Path $profile 'verify-enroll.tmp'
    $file = [IO.File]::Create($pending)
    $file.Dispose()
    $permissions = [Security.AccessControl.FileSecurity]::new()
    $permissions.SetOwner($sid)
    $permissions.SetAccessRuleProtection($true, $false)
    $permissions.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $sid, [Security.AccessControl.FileSystemRights]::FullControl, [Security.AccessControl.AccessControlType]::Allow))
    Set-Acl -LiteralPath $pending -AclObject $permissions
    [IO.File]::WriteAllText($pending, $Token)
    Move-Item -LiteralPath $pending -Destination (Join-Path $profile 'enroll.token')
}

function Read-WorkstationInBrowser([string]$DeviceId, [string]$FileReadAction = '', [string]$FileWriteAction = '') {
    $driverFile = Join-Path $env:EDGEWEBDRIVER 'msedgedriver.exe'
    $driver = Start-Process -FilePath $driverFile -ArgumentList '--port=19515' -PassThru
    $driverBase = 'http://127.0.0.1:19515'
    $browser = $driverBase
    try {
        function Browser-Post([string]$Path, $Body) {
            $request = @{
                Method = 'Post'; Uri = "$browser$Path"; ContentType = 'application/json; charset=utf-8'
                Body = ($Body | ConvertTo-Json -Depth 10 -Compress); TimeoutSec = 20
            }
            Invoke-RestMethod @request
        }
        $null = Wait-For 'local Edge WebDriver' {
            try { (Invoke-RestMethod "$driverBase/status" -TimeoutSec 3).value.ready }
            catch { $false }
        } 30
        $browserSession = Browser-Post '/session' @{
            capabilities = @{ alwaysMatch = @{ browserName = 'MicrosoftEdge'; 'ms:edgeOptions' = @{
                args = @('--headless=new', '--window-size=1440,1080', '--disable-features=msEdgeSidebarV2')
            } } }
        }
        $browser = "$driverBase/session/$($browserSession.value.sessionId)"
        $null = Browser-Post '/url' @{ url = $Origin }
        foreach ($cookie in $session.Cookies.GetCookies([uri]$Origin)) {
            $null = Browser-Post '/cookie' @{ cookie = @{
                name = $cookie.Name; value = $cookie.Value; path = $cookie.Path; secure = $cookie.Secure; httpOnly = $cookie.HttpOnly
            } }
        }
        $null = Browser-Post '/url' @{ url = "$Origin/#events?subjectDeviceId=$DeviceId" }
        # A browser can handle a hash-only navigation without reloading the authenticated application.
        $null = Browser-Post '/refresh' @{}
        $verifyBrowserScript = @'
const text = document.body.innerText;
const coverage = [...document.querySelectorAll('details')].find((item) => item.querySelector('summary')?.innerText.includes('Покрытие источников'));
if (coverage) coverage.open = true;
const actions = [...document.querySelectorAll('tbody strong')].map((item) => item.innerText);
return text.includes('Добавление участника группы') && text.includes('Удаление участника группы') &&
    coverage?.innerText.includes('Администрирование Windows Security') &&
    [...arguments].filter(Boolean).every((action) => actions.includes(action));
'@
        $null = Wait-For 'all expected native operations rendered in the workstation card' {
            (Browser-Post '/execute/sync' @{ script = $verifyBrowserScript; args = @($FileReadAction, $FileWriteAction) }).value
        } 45
        $screen = (Invoke-RestMethod "$browser/screenshot" -TimeoutSec 15).value
        $screenName = if ($FileReadAction) { 'direct-windows-linux-file-workstation.png' } else { 'direct-windows-linux-workstation.png' }
        [IO.File]::WriteAllBytes((Join-Path $Output $screenName), [Convert]::FromBase64String($screen))
        Write-Host 'Native operations and coverage rendered in the workstation card'
    }
    finally {
        if ($browser -ne $driverBase) {
            try { $null = Invoke-RestMethod -Method Delete -Uri $browser -TimeoutSec 10 } catch { }
        }
        Stop-Process -Id $driver.Id -ErrorAction SilentlyContinue
    }
}

function Read-InstalledClientActivity([string]$DeviceId) {
    $started = [DateTime]::UtcNow
    $fixture = Join-Path $PSScriptRoot '../../client/tests/ActivityWindows/DLPsimple.Client.ActivityWindows.csproj'
    # The fixture activates Notepad; the evidence is read only from the installed agent's Linux timeline.
    & dotnet run --project $fixture -c Release -- --drive-notepad | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'The visible Windows test scenario did not complete.' }
    $wtsId = (Get-Process -Id $PID).SessionId.ToString()
    Wait-For 'native Notepad and WTS interval delivered directly by the installed agent' {
        $focus = Call-Api GET "/events?subjectDeviceId=$DeviceId&category=application&limit=200" | Where-Object {
            $_.source -eq 'windows-session' -and $_.action -eq 'foreground-observed' -and
            $_.context.application -eq 'notepad.exe' -and [int]$_.context.durationMs -ge 12000 -and
            $_.account -eq $sid.Value -and $_.session -eq $wtsId -and [datetime]$_.occurredAt -ge $started
        } | Select-Object -First 1
        $observation = Call-Api GET "/events?subjectDeviceId=$DeviceId&category=session&limit=200" | Where-Object {
            $_.source -eq 'windows-session' -and $_.action -eq 'session-observed' -and [int]$_.context.durationMs -ge 12000 -and
            $_.account -eq $sid.Value -and $_.session -eq $wtsId -and [datetime]$_.occurredAt -ge $started
        } | Select-Object -First 1
        if ($focus -and $observation) { return @{ focus = $focus; session = $observation } }
    }
}

function Read-NativeWorkstationSources([string]$DeviceId) {
    $print = & powershell.exe -NoProfile -File (Join-Path $PSScriptRoot 'direct-windows-print.ps1') -AllowedPrinter $allowedQueue -ExcludedPrinter $excludedQueue
    if ($LASTEXITCODE -ne 0) { throw 'The Windows printer fixture did not produce both primary records.' }
    $nativePrints = @($print | Where-Object { $_ -match '^\{' } | ForEach-Object { $_ | ConvertFrom-Json })
    if ($nativePrints.Count -ne 2) { throw 'Two real PrintService 307 events are required.' }
    $included = $nativePrints | Where-Object printer -eq $allowedQueue
    $excluded = $nativePrints | Where-Object printer -eq $excludedQueue
    $printEvent = Wait-For 'allowed PrintService 307 in the real Linux timeline' {
        $items = @(Call-Api GET "/events?subjectDeviceId=$DeviceId&category=print&origin=windows-print&limit=100")
        if ($items | Where-Object { $_.context.recordId -eq $excluded.recordId }) {
            throw 'The agent reported a print queue excluded by the policy.'
        }
        $items | Where-Object { $_.context.recordId -eq $included.recordId } | Select-Object -First 1
    }
    $printKeys = $printEvent.context.PSObject.Properties.Name
    if ($printEvent.source -ne 'windows-print' -or $printEvent.action -ne 'print-job-completed' -or
        $printEvent.result -ne 'reported' -or $printEvent.account -ne $included.actorSid -or $null -ne $printEvent.session -or
        $printEvent.context.eventId -ne '307' -or $printEvent.context.printer -ne $included.printer -or
        $printEvent.context.printJobId -ne $included.printJobId -or $printEvent.context.pages -ne $included.pages -or
        @($printKeys | Where-Object { $_ -notin 'eventId','recordId','printJobId','printer','pages' }).Count -ne 0 -or
        [math]::Abs(([datetime]$printEvent.occurredAt - [datetime]$included.created).TotalMilliseconds) -gt 1) {
        throw 'DLPsimple did not preserve the approved projection from the original print job.'
    }

    @{ windows = $included; linux = $printEvent; excludedRecordId = $excluded.recordId } |
        ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $Output 'direct-print-source.json') -Encoding UTF8
    Write-Host "Verified native PrintService 307 $($included.recordId), preserved job $($included.printJobId) and pages $($included.pages)."

    $fileSince = [datetime](& (Join-Path $PSScriptRoot 'windows-file-audit-fixture.ps1') -Directory $fileScope -Phase exercise)
    $filePair = Wait-For 'native file read and write in the approved Windows scope' {
        $inScope = @(Call-Api GET "/events?subjectDeviceId=$DeviceId&category=file&limit=100" | Where-Object {
            $_.source -eq 'windows-file-audit' -and
            $_.context.scopeId -eq 'fixture' -and $_.context.relativePath -eq 'audit-proof.txt'
        })
        $read = $inScope | Where-Object action -EQ 'file-read' | Select-Object -First 1
        $write = $inScope | Where-Object { $_.action -in 'file-written','file-read-written' } | Select-Object -First 1
        if ($read -and $write) { @{ read = $read; write = $write } }
    }
    $primaryFiles = @(Get-WinEvent -FilterHashtable @{ LogName='Security'; Id=4663; StartTime=$fileSince.ToLocalTime() })
    $expectedPath = Join-Path $fileScope 'audit-proof.txt'
    $fileProof = @{}
    foreach ($operation in 'read', 'write') {
        $fileEvent = $filePair[$operation]
        $primaryFile = $primaryFiles | Where-Object { $_.RecordId.ToString() -eq $fileEvent.context.recordId } | Select-Object -First 1
        if (!$primaryFile) { throw "The case $operation event could not be matched to Windows Security 4663." }
        $primaryFields = @{}
        foreach ($dataField in ([xml]$primaryFile.ToXml()).Event.EventData.Data) {
            $primaryFields[$dataField.Name] = $dataField.'#text'
        }
        $actualPath = $primaryFields.ObjectName
        $matchesPath = $actualPath -eq $expectedPath -or
            ($actualPath -match '^\\Device\\HarddiskVolume[0-9]+\\' -and
             $actualPath.EndsWith($expectedPath.Substring(2), [StringComparison]::OrdinalIgnoreCase))
        $originalAccess = '0x{0:x}' -f ([Convert]::ToUInt32($primaryFields.AccessMask.Substring(2), 16) -band 7)
        if (!$matchesPath -or $fileEvent.account -ne $sid.Value -or $primaryFields.SubjectUserSid -ne $sid.Value -or
            $fileEvent.session -ne $primaryFields.SubjectLogonId -or $fileEvent.context.accessMask -ne $originalAccess -or
            [math]::Abs(([datetime]$fileEvent.occurredAt - $primaryFile.TimeCreated.ToUniversalTime()).TotalMilliseconds) -gt 1) {
            throw "The case $operation event could not be matched to Windows Security 4663."
        }
        $fileProof[$operation] = @{ windowsRecordId = $primaryFile.RecordId.ToString(); linux = $fileEvent }
    }
    $fileItems = @(Call-Api GET "/events?subjectDeviceId=$DeviceId&category=file&limit=100")
    if ($fileItems | Where-Object { $_.context.relativePath -eq 'outside-proof.txt' }) {
        throw 'The agent reported a file outside the approved scope.'
    }

    # The hosted VM cannot provide a physical insertion when it has no USB storage hardware.
    $usbDisks = @(Get-Disk | Where-Object BusType -eq USB).Count
    $null = Wait-For 'a PrintService heartbeat after both native jobs' {
        $health = Call-Api GET "/events/coverage/$DeviceId"
        $health.sources | Where-Object { $_.source -eq 'windows-print' -and $_.status -in 'ready','bookmark-recovered' -and
            $_.heartbeatAt -and [datetime]$_.heartbeatAt -gt [datetime]$excluded.created } | Select-Object -First 1
    }
    if (Call-Api GET "/events?subjectDeviceId=$DeviceId&category=print&origin=windows-print&limit=100" |
        Where-Object { $_.context.recordId -eq $excluded.recordId }) {
        throw 'An excluded print job was reported after the source processed both native records.'
    }
    Write-Host "Verified native PrintService $($included.recordId), scoped Security read $($fileProof.read.windowsRecordId) and write $($fileProof.write.windowsRecordId); USB storage disks present: $usbDisks."
    @{
        print = @{ windows = $included; linux = $printEvent; excludedRecordId = $excluded.recordId }
        file = $fileProof.write
        fileRead = $fileProof.read
        usbDisksPresent = $usbDisks
    }
}

function Read-NativePowerShell([string]$DeviceId) {
    $powershellRecord = & (Join-Path $PSScriptRoot 'windows-powershell-module-fixture.ps1') -Group $groupName
    $powershellEvent = Wait-For 'native allowlisted 4103 cmdlet invocation in the real Linux timeline' {
        Call-Api GET "/events?subjectDeviceId=$DeviceId&category=powershell&limit=100" | Where-Object {
            $_.source -eq 'windows-powershell' -and $_.action -eq 'administrative-cmdlet-observed' -and
            $_.context.recordId -eq $powershellRecord.recordId
        } | Select-Object -First 1
    }
    if ($powershellEvent.result -ne 'observed' -or $powershellEvent.account -ne $powershellRecord.actorSid -or
        $powershellEvent.context.runspaceId -ne $powershellRecord.runspaceId -or
        $powershellEvent.context.commandName -ne $powershellRecord.commandName -or
        [math]::Abs(([datetime]$powershellEvent.occurredAt - [datetime]$powershellRecord.created).TotalMilliseconds) -gt 1) {
        throw 'DLPsimple did not preserve the approved projection from the original PowerShell invocation.'
    }
    if (($powershellEvent.context | ConvertTo-Json -Compress).Contains('DLPsyntheticAdministrativeDescription060') -or
        @($powershellEvent.context.PSObject.Properties.Name | Where-Object { $_ -notin 'eventId','recordId','runspaceId','commandName' }).Count -ne 0) {
        throw 'The event included information outside the approved PowerShell projection.'
    }
    @{ windows = $powershellRecord; linux = $powershellEvent }
}

function Export-DirectCase([string]$CaseId, [string]$Directory, [string[]]$ExpectedEvents, [string[]]$ExpectedPdf) {
    $pdf = Join-Path $Directory 'direct-windows-linux-report.pdf'
    $csv = Join-Path $Directory 'direct-windows-linux-events.csv'
    $null = Invoke-WebRequest "$api/cases/$CaseId/report?format=pdf&preset=management" -WebSession $session -Headers $headers -OutFile $pdf -TimeoutSec 50
    $null = Invoke-WebRequest "$api/cases/$CaseId/report?format=csv" -WebSession $session -Headers $headers -OutFile $csv -TimeoutSec 30
    $exported = @(Import-Csv -LiteralPath $csv)
    if ($exported.Count -ne $ExpectedEvents.Length -or @($ExpectedEvents | Where-Object { $exported.Идентификатор -notcontains $_ }).Count -ne 0) {
        throw 'The case export did not contain all verified records.'
    }
    $linuxPdf = (& wsl.exe --distribution $Distro --user root -- wslpath -au $pdf.Replace('\', '/')).Trim()
    Linux-Docker cp $linuxPdf 'dlpdirect-web-1:/tmp/direct-acceptance.pdf'
    $pdfLines = & wsl.exe --distribution $Distro --user root -- docker exec dlpdirect-web-1 pdftotext /tmp/direct-acceptance.pdf -
    $pdfText = $pdfLines -join [Environment]::NewLine
    if ($LASTEXITCODE -ne 0 -or @($ExpectedPdf | Where-Object { !$pdfText.Contains($_) }).Count -ne 0) {
        throw 'The generated management PDF did not contain all expected native evidence.'
    }
}

if ((Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath $profile) -or (Test-Path -LiteralPath $config)) {
    throw 'The runner already has DLPsimple state.'
}
$null = New-Item -ItemType Directory -Force $profile, $stageQueue
try {
    & auditpol.exe '/backup' "/file:$auditBackup" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Could not back up Windows audit configuration.' }
    foreach ($category in '{0CCE9237-69AE-11D9-BED3-505054503030}', '{0CCE922B-69AE-11D9-BED3-505054503030}', '{0CCE922C-69AE-11D9-BED3-505054503030}') {
        & auditpol.exe '/set' "/subcategory:$category" '/success:enable' | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Could not enable native auditing.' }
    }

    $password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    $owner = Call-Api POST '/setup' @{
        token = (Get-Content -Raw -LiteralPath (Join-Path $Work 'bootstrap')).Trim()
        organization = 'Disposable Windows and Linux test'; username = 'direct-verifier'; password = $password
    }
    $totp = $owner.totpSecret | python -c "import runpy,sys; print(runpy.run_path('tests/server-smoke.py')['code'](sys.stdin.read().strip()))"
    if ($LASTEXITCODE -ne 0 -or $totp -notmatch '^[0-9]{6}$') { throw 'Could not calculate the test TOTP.' }
    $null = Call-Api POST '/login' @{ username = $owner.username; password = $password; code = $totp }
    if ($candidate -and (Call-Api GET '/overview').commit -ne $env:GITHUB_SHA) {
        throw 'The tested Linux server does not match the candidate commit.'
    }
    $policyInput = @{
        enabled = $true; categories = @('administration', 'process', 'session', 'application')
        applications = @('cmd.exe', 'notepad.exe', 'mmc.exe')
        description = 'Direct enrollment and native Windows workstation acceptance'
    }
    if ($candidate) {
        & auditpol.exe '/set' '/subcategory:{0CCE921D-69AE-11D9-BED3-505054503030}' '/success:enable' '/failure:enable' | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'The fixture could not enable native Audit File System.' }
        & (Join-Path $PSScriptRoot 'windows-file-audit-fixture.ps1') -Directory $fileScope -Phase configure
        $policyInput.categories += @('print','file','usb')
        $policyInput.printers = @($allowedQueue)
        $policyInput.fileScopes = @("fixture|$fileScope")
    }
    if ($candidate) { $policyInput.categories += 'powershell' }
    $policy = Call-Api POST '/policies' $policyInput
    $token = (Call-Api POST '/enrollment-tokens' @{ minutes = 15 }).token

    $install = Start-Process -FilePath $Installer -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-') -PassThru -Wait
    if ($install.ExitCode -ne 0 -or !(Test-Path -LiteralPath $exe)) { throw 'The signed installer failed.' }
    if (!$candidate) {
        $signature = Get-AuthenticodeSignature -FilePath $exe
        $expectedSigner = (Get-AuthenticodeSignature -FilePath $Installer).SignerCertificate.Thumbprint
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $expectedSigner) {
            throw 'Unexpected signer on the installed binary.'
        }
    }
    if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -notlike "$expectedVersion*" -or
        (Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' DLPsimple) -ne ('"' + $exe + '"')) {
        throw 'Installed binary or normal Windows autostart is inconsistent with the package under test.'
    }
    @{ serverUrl = $Origin; managedUi = $true } | ConvertTo-Json | Set-Content -LiteralPath $config -Encoding UTF8
    Write-EnrollmentToken $token
    $installed = Start-Process -FilePath $exe -PassThru
    $device = Wait-For 'enrollment, applied policy and native source heartbeat' {
        Call-Api GET '/devices' | Where-Object { $_.hostname -eq $env:COMPUTERNAME -and $_.version -eq $expectedVersion -and
            $_.policyVersion -eq $policy.version -and $_.sourceStatus.'windows-security' -in 'ready', 'bookmark-recovered' } |
            Select-Object -First 1
    }
    if (Test-Path -LiteralPath (Join-Path $profile 'enroll.token')) { throw 'The enrollment token was not consumed.' }
    Write-Host "Installed Windows v$($device.version) registered with real Linux server and policy v$($device.policyVersion)"

    $group = New-LocalGroup -Name $groupName
    Add-LocalGroupMember -Group $groupName -Member $account.Name
    $added = Wait-For 'native Windows Security 4732' { Read-LocalGroupEvent 4732 }
    $online = Wait-For 'direct Windows Security 4732 arrival on Linux' { Find-ServerEvent $added $device.id }
    Write-Host "Verified native Windows Security record $($added.recordId) (4732) in Linux storage"

    $workstation = Call-Api GET "/events/workstations/$($device.id)"
    if ($workstation.inventory.hostname -ne $env:COMPUTERNAME) { throw 'Windows event is not linked to its workstation card.' }
    $coverage = Call-Api GET "/events/coverage/$($device.id)"
    if (!($coverage.sources | Where-Object { $_.source -eq 'windows-administration' -and $_.count -gt 0 })) {
        throw 'The workstation source coverage did not report the delivered native event.'
    }

    Linux-Docker stop dlpdirect-proxy-1
    $unavailable = $false
    try { $null = Invoke-RestMethod "$Origin/healthz" -TimeoutSec 5 -MaximumRetryCount 0 }
    catch { $unavailable = $true }
    if (!$unavailable) { throw 'The HTTPS endpoint is still available during the failure scenario.' }
    Remove-LocalGroupMember -Group $groupName -Member $account.Name
    $removed = Wait-For 'native Windows Security 4733 while the server is unavailable' { Read-LocalGroupEvent 4733 }
    $buffered = @(Wait-For 'durable encrypted queue while Linux HTTPS is unavailable' {
        @(Get-ChildItem -LiteralPath $queue -File -Filter '*.event') | Where-Object {
            $_.Name -match '^([0-9]{19})-[0-9a-f]{32}\.event$' -and
                [math]::Abs(([long]$Matches[1] - ([datetime]$removed.created).Ticks) / 10000) -lt 2
        }
    })
    Copy-Item -LiteralPath $buffered.FullName -Destination $stageQueue
    if ($null -ne (Get-Process -Id $installed.Id -ErrorAction SilentlyContinue)) {
        Stop-Process -Id $installed.Id -Force
        $installed.WaitForExit()
    }
    $installed = Start-Process -FilePath $exe -PassThru
    if (!(Get-ChildItem -LiteralPath $queue -File -Filter '*.event')) { throw 'Offline records disappeared on agent restart.' }
    Linux-Docker restart dlpdirect-web-1
    Linux-Docker start dlpdirect-proxy-1
    $null = Wait-For 'restarted Linux HTTPS endpoint' {
        try { (Invoke-RestMethod "$Origin/healthz" -TimeoutSec 4).status -eq 'ok' } catch { $false }
    }
    $offline = Wait-For 'direct delivery of persisted Windows Security 4733' { Find-ServerEvent $removed $device.id }
    if (!($buffered.Name -match ("-" + $offline.id.Replace('-', '') + '\.event$'))) {
        throw 'The recovered server event has a different identity from the durable queue.'
    }
    Write-Host "Verified record $($removed.recordId) after Linux server outage and Windows process restart"

    $queuedName = $buffered.Name | Where-Object { $_ -match ("-" + $offline.id.Replace('-', '') + '\.event$') } | Select-Object -First 1
    $bufferedFile = Join-Path $queue $queuedName
    $null = Wait-For 'client acknowledgment of the recovered event' { !(Test-Path -LiteralPath $bufferedFile) }
    Stop-Process -Id $installed.Id -Force
    $installed.WaitForExit()
    # Restoring the exact DPAPI-protected queue bytes reproduces an interrupted local acknowledgement.
    Copy-Item -LiteralPath (Join-Path $stageQueue $queuedName) -Destination $bufferedFile
    $installed = Start-Process -FilePath $exe -PassThru
    $null = Wait-For 'client retry acknowledgment' { !(Test-Path -LiteralPath $bufferedFile) }
    $repeated = Find-ServerEvent $removed $device.id
    if ($null -eq $repeated -or $repeated.id -ne $offline.id -or $repeated.receivedAt -ne $offline.receivedAt) {
        throw 'The repeat changed the original server evidence.'
    }

    $case = Call-Api POST '/cases' @{
        title = 'Прямая доставка аудита Windows на Linux'; description = "Изолированный стенд DLPsimple $expectedVersion."
        basis = 'Синтетическое изменение локальной группы в одноразовой Windows VM'; severity = 'low'
        from = $since.ToString('o'); to = [DateTime]::UtcNow.AddMinutes(6).ToString('o')
    }
    foreach ($event in $online, $offline) {
        $null = Call-Api POST "/cases/$($case.id)/events" @{ eventId = $event.id }
    }
    $findings = 'Windows зафиксировал добавление и удаление тестового участника. Сервер получил обе записи по HTTPS. Запись об удалении пережила остановку HTTPS, перезапуск процесса Windows и восстановление Linux-сервера. Искусственное восстановление защищённой очереди прошло без дубля.'
    $limitations = 'Испытан Windows Server 2025 и отдельное ядро Linux WSL2. Отдельная проверка перезагрузки Windows требует доступа к машине после загрузки.'
    $null = Call-Api PATCH "/cases/$($case.id)" @{
        status = 'review'; findings = $findings; limitations = $limitations
    }
    $baseline = Join-Path $Output 'baseline'
    $null = New-Item -ItemType Directory -Force $baseline
    Export-DirectCase $case.id $baseline @($online.id, $offline.id) @($added.recordId, $removed.recordId)
    $evidence = @{
        release = "v$expectedVersion"; candidate = $candidate; testCommit = $env:GITHUB_SHA
        windowsVersion = [Environment]::OSVersion.VersionString
        linuxKernel = (wsl.exe --distribution $Distro --user root -- uname -r).Trim()
        workstationId = $device.id; policyVersion = $policy.version; caseId = $case.id
        online = @{ windows = $added; linux = $online }
        offline = @{ windows = $removed; linux = $offline; replayPreservedReceivedAt = $true }
    }
    $evidence | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $baseline 'direct-windows-linux-evidence.json') -Encoding UTF8
    Write-Host "Verified actual Linux investigation, report PDF and CSV, and native Windows records $($added.recordId) and $($removed.recordId)"
    Read-WorkstationInBrowser $device.id

    if ($candidate) {
        $sources = Read-NativeWorkstationSources $device.id
        foreach ($event in $sources.print.linux, $sources.file.linux, $sources.fileRead.linux) {
            $null = Call-Api POST "/cases/$($case.id)/events" @{ eventId = $event.id }
        }
        $null = Call-Api PATCH "/cases/$($case.id)" @{
            status = 'review'
            findings = "$findings Спулер Windows и файловый аудит подтвердили отдельные события печати, чтения и записи файла."
            limitations = "$limitations Печать выполнена в локальную программную очередь. Физических USB-накопителей обнаружено: $($sources.usbDisksPresent)."
        }
        $recordIds = @($online.id, $offline.id, $sources.print.linux.id, $sources.file.linux.id, $sources.fileRead.linux.id)
        $pdfContents = @($added.recordId, $removed.recordId, $allowedQueue, $sources.file.windowsRecordId,
            $sources.fileRead.windowsRecordId, 'scopeId', 'printer', 'События нескольких источников на одном компьютере')
        Export-DirectCase $case.id $Output $recordIds $pdfContents
        $evidence.workstationSources = $sources
        $evidence | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $Output 'direct-windows-linux-evidence.json') -Encoding UTF8
        Write-Host 'The management PDF includes directly delivered print and file records and common workstation correlation.'
        $sources.powershell = Read-NativePowerShell $device.id
        $null = Call-Api POST "/cases/$($case.id)/events" @{ eventId = $sources.powershell.linux.id }
        Export-DirectCase $case.id $Output ($recordIds + $sources.powershell.linux.id) ($pdfContents + $sources.powershell.windows.commandName)
        $evidence | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $Output 'direct-windows-linux-evidence.json') -Encoding UTF8
        Write-Host "Verified Windows PowerShell 4103 $($sources.powershell.windows.recordId) in the case and management PDF."
        Read-WorkstationInBrowser $device.id $sources.fileRead.linux.actionLabel $sources.file.linux.actionLabel

        return
    }

    $activity = Read-InstalledClientActivity $device.id
    foreach ($event in $activity.focus, $activity.session) {
        $null = Call-Api POST "/cases/$($case.id)/events" @{ eventId = $event.id }
    }
    $null = Call-Api PATCH "/cases/$($case.id)" @{
        status = 'review'
        findings = "$findings Установленный агент также передал измеренный фокус Notepad и интервал сеанса."
        limitations = $limitations
    }
    Export-DirectCase $case.id $Output @($online.id, $offline.id, $activity.focus.id, $activity.session.id) @($added.recordId, $removed.recordId, 'notepad.exe')
    $evidence.activity = $activity
    $evidence | ConvertTo-Json -Depth 16 | Set-Content -LiteralPath (Join-Path $Output 'direct-windows-linux-evidence.json') -Encoding UTF8
    Write-Host 'Notepad focus and Windows session intervals delivered by the installed client are present in the report.'
}
finally {
    if ($null -ne $installed) { Stop-Process -Id $installed.Id -ErrorAction SilentlyContinue }
    if ($null -ne $group) { Remove-LocalGroup -Name $groupName -ErrorAction SilentlyContinue }
    if (Test-Path -LiteralPath $auditBackup) {
        & auditpol.exe '/restore' "/file:$auditBackup" | Out-Host
    }
    foreach ($secretFile in @((Join-Path $Work 'bootstrap'), (Join-Path $profile 'enroll.token'), (Join-Path $profile 'enroll.pending'))) {
        Remove-Item -LiteralPath $secretFile -ErrorAction SilentlyContinue
    }
}
