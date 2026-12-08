param(
    [Parameter(Mandatory)][string]$AllowedPrinter,
    [Parameter(Mandatory)][string]$ExcludedPrinter
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The PrintService fixture runs only on a disposable hosted runner.'
}
$service = Get-Service Spooler
if ($service.StartType -eq 'Disabled') { Set-Service Spooler -StartupType Manual }
Start-Service Spooler
$driver = 'Generic / Text Only'
Add-PrinterDriver -Name $driver
$channel = 'Microsoft-Windows-PrintService/Operational'
& wevtutil.exe sl $channel /e:true | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'PrintService channel could not be enabled.' }
$port = 'NUL:'
if (!(Get-PrinterPort -Name $port -ErrorAction SilentlyContinue)) { Add-PrinterPort -Name $port }
$actor = [Security.Principal.WindowsIdentity]::GetCurrent()
Add-Type -AssemblyName System.Drawing
try {
    foreach ($queueName in @($AllowedPrinter, $ExcludedPrinter)) {
        Add-Printer -Name $queueName -DriverName $driver -PortName $port
        $document = [System.Drawing.Printing.PrintDocument]::new()
        $document.DocumentName = 'Synthetic test title must stay on the workstation'
        $document.PrinterSettings.PrinterName = $queueName
        $document.PrintController = [System.Drawing.Printing.StandardPrintController]::new()
        $document.add_PrintPage({param($sender,$event) $event.Graphics.DrawString('Synthetic test document',
            [System.Drawing.SystemFonts]::DefaultFont,[System.Drawing.Brushes]::Black,10,10) })
        $since = Get-Date
        try { $document.Print() } finally { $document.Dispose() }
        $record = $null
        for ($poll=0; $poll -lt 30; $poll++) {
            $record = Get-WinEvent -FilterHashtable @{ LogName=$channel; Id=307; StartTime=$since } -ErrorAction SilentlyContinue |
                Where-Object { ([xml]$_.ToXml()).Event.UserData.DocumentPrinted.Param5 -eq $queueName } | Select-Object -First 1
            if ($record) { break }
            Start-Sleep -Seconds 1
        }
        if (!$record -or $record.UserId -ne $actor.User) { throw 'Native PrintService 307 or its profile SID was not found.' }
        $metadata = ([xml]$record.ToXml()).Event.UserData.DocumentPrinted
        [ordered]@{
            recordId = $record.RecordId.ToString(); created = $record.TimeCreated.ToUniversalTime().ToString('o')
            actorSid = $record.UserId.Value; printer = $metadata.Param5; printJobId = $metadata.Param1; pages = $metadata.Param8
        } | ConvertTo-Json -Compress
    }
}
finally {
    Remove-Printer -Name $AllowedPrinter -ErrorAction SilentlyContinue
    Remove-Printer -Name $ExcludedPrinter -ErrorAction SilentlyContinue
    $actor.Dispose()
}
