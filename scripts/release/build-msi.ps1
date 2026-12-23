param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$WixDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Некорректная версия MSI.' }
$publish = (Resolve-Path -LiteralPath $PublishDir).Path
$outputPath = [IO.Path]::GetFullPath($Output)
$outputDir = Split-Path -Parent $outputPath
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
$candle = Join-Path $WixDir 'candle.exe'
$light = Join-Path $WixDir 'light.exe'
if (!(Test-Path -LiteralPath $candle) -or !(Test-Path -LiteralPath $light)) {
    throw 'В каталоге WiX не найдены candle.exe и light.exe.'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$installer = Join-Path $repo 'client/installer'
$script:dirCounter = 0
$script:fileCounter = 0
$root = @{ Id = 'INSTALLFOLDER'; Name = 'DLPsimple'; Children = @{}; Files = [Collections.Generic.List[object]]::new() }
function New-DirectoryNode([string]$Name) {
    $script:dirCounter++
    return @{ Id = ('D{0:D4}' -f $script:dirCounter); Name = $Name; Children = @{}; Files = [Collections.Generic.List[object]]::new() }
}
function Add-FileNode($Node, [string]$Source, [string]$FileId) {
    $script:fileCounter++
    $Node.Files.Add([pscustomobject]@{
        Path = (Resolve-Path -LiteralPath $Source).Path
        FileId = $FileId
        ComponentId = ('C{0:D4}' -f $script:fileCounter)
    })
}
foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse | Sort-Object FullName) {
    $relative = $file.FullName.Substring($publish.Length).TrimStart('\', '/') -split '[\\/]'
    $node = $root
    for ($i = 0; $i -lt $relative.Count - 1; $i++) {
        $segment = $relative[$i]
        if (!$node.Children.ContainsKey($segment)) { $node.Children[$segment] = New-DirectoryNode $segment }
        $node = $node.Children[$segment]
    }
    $fileNumber = $script:fileCounter + 1
    Add-FileNode $node $file.FullName ('F{0:D4}' -f $fileNumber)
}
Add-FileNode $root (Join-Path $repo 'scripts/windows/AutoUpdateClient.ps1') 'AutoUpdateClientScript'
Add-FileNode $root (Join-Path $repo 'scripts/windows/DeviceControlService.ps1') 'DeviceControlServiceScript'
Add-FileNode $root (Join-Path $repo 'scripts/windows/ConfigureAgentProtection.ps1') 'ConfigureAgentProtectionScript'
Add-FileNode $root (Join-Path $repo 'scripts/windows/VerifyUninstallToken.ps1') 'VerifyUninstallTokenScript'
Add-FileNode $root (Join-Path $installer 'client.example.json') 'ClientExampleConfig'
Add-FileNode $root (Join-Path $installer 'msi/MsiActions.ps1') 'MsiActionsScript'
Add-FileNode $root (Join-Path $installer 'msi/MsiActions.cmd') 'MsiActionsCmd'

function Write-FileComponents($Node, [int]$Indent, [Text.StringBuilder]$Builder) {
    $pad = ' ' * $Indent
    foreach ($file in ($Node.Files | Sort-Object FileId)) {
        $escaped = [Security.SecurityElement]::Escape($file.Path)
        [void]$Builder.AppendLine("$pad<Component Id=`"$($file.ComponentId)`" Guid=`"*`" Win64=`"yes`">")
        [void]$Builder.AppendLine("$pad  <File Id=`"$($file.FileId)`" Source=`"$escaped`" KeyPath=`"yes`" />")
        [void]$Builder.AppendLine("$pad</Component>")
    }
    foreach ($name in ($Node.Children.Keys | Sort-Object)) {
        $child = $Node.Children[$name]
        $safeName = [Security.SecurityElement]::Escape($name)
        [void]$Builder.AppendLine("$pad<Directory Id=`"$($child.Id)`" Name=`"$safeName`">")
        Write-FileComponents $child ($Indent + 2) $Builder
        [void]$Builder.AppendLine("$pad</Directory>")
    }
}

$wxs = [Text.StringBuilder]::new()
[void]$wxs.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$wxs.AppendLine('<Wix xmlns="http://schemas.microsoft.com/wix/2006/wi">')
[void]$wxs.AppendLine('  <Product Id="*" Name="DLPsimple" Language="1049" Codepage="1251" Version="$(var.Version)" Manufacturer="DLPsimple" UpgradeCode="F45B4E2B-6B73-4E61-A5F7-D25C8B6F3A11">')
[void]$wxs.AppendLine('    <Package InstallerVersion="500" Compressed="yes" InstallScope="perMachine" Platform="x64" Description="DLPsimple Windows Agent" />')
[void]$wxs.AppendLine('    <MajorUpgrade DowngradeErrorMessage="Установлена более новая версия DLPsimple." Schedule="afterInstallValidate" AllowSameVersionUpgrades="yes" />')
[void]$wxs.AppendLine('    <MediaTemplate EmbedCab="yes" />')
[void]$wxs.AppendLine('    <Property Id="SERVER_URL" Secure="yes" />')
[void]$wxs.AppendLine('    <Property Id="CLIENT_JSON" Secure="yes" />')
[void]$wxs.AppendLine('    <Property Id="STEALTH" Secure="yes" />')
[void]$wxs.AppendLine('    <Property Id="TAMPER" Secure="yes" />')
[void]$wxs.AppendLine('    <Property Id="WINDOWS_BUILD">')
[void]$wxs.AppendLine('      <RegistrySearch Id="WinCurrentBuildSearch" Type="raw" Root="HKLM" Key="SOFTWARE\Microsoft\Windows NT\CurrentVersion" Name="CurrentBuildNumber" Win64="yes" />')
[void]$wxs.AppendLine('    </Property>')
[void]$wxs.AppendLine('    <Condition Message="Требуется 64-разрядная Windows 10 версии 1809 или новее, Windows 11 или Windows Server 2019/2022/2025 (сборка 17763 и выше). Windows XP, Vista, 7, 8, 8.1 и Server 2012/2016 этим пакетом не поддерживаются.">VersionNT64 AND WINDOWS_BUILD &gt;= 17763</Condition>')
[void]$wxs.AppendLine('    <Directory Id="TARGETDIR" Name="SourceDir">')
[void]$wxs.AppendLine('      <Directory Id="ProgramFiles64Folder">')
[void]$wxs.AppendLine('        <Directory Id="INSTALLFOLDER" Name="DLPsimple">')
Write-FileComponents $root 10 $wxs
[void]$wxs.AppendLine('          <Component Id="RegistryRun" Guid="*" Win64="yes">')
[void]$wxs.AppendLine('            <RegistryKey Root="HKLM" Key="SOFTWARE\Microsoft\Windows\CurrentVersion\Run">')
[void]$wxs.AppendLine('              <RegistryValue Name="DLPsimple" Type="string" Value="&quot;[INSTALLFOLDER]DLPsimple.Client.exe&quot;" KeyPath="yes" />')
[void]$wxs.AppendLine('            </RegistryKey>')
[void]$wxs.AppendLine('          </Component>')
[void]$wxs.AppendLine('        </Directory>')
[void]$wxs.AppendLine('      </Directory>')
[void]$wxs.AppendLine('    </Directory>')
[void]$wxs.AppendLine('    <Feature Id="Main" Title="DLPsimple" Level="1">')
function Write-ComponentRefs($Node, [Text.StringBuilder]$Builder) {
    foreach ($file in ($Node.Files | Sort-Object FileId)) {
        [void]$Builder.AppendLine("      <ComponentRef Id=`"$($file.ComponentId)`" />")
    }
    foreach ($name in ($Node.Children.Keys | Sort-Object)) { Write-ComponentRefs $Node.Children[$name] $Builder }
}
Write-ComponentRefs $root $wxs
[void]$wxs.AppendLine('      <ComponentRef Id="RegistryRun" />')
[void]$wxs.AppendLine('    </Feature>')
[void]$wxs.AppendLine('    <CustomAction Id="StopAgentsForUpgrade" Directory="INSTALLFOLDER" Execute="immediate" Return="ignore" ExeCommand="&quot;[System64Folder]cmd.exe&quot; /c &quot;sc.exe stop DLPsimpleDeviceControl &amp; ping -n 3 127.0.0.1 &gt;nul &amp; taskkill.exe /F /IM DLPsimple.Client.exe &amp; ping -n 2 127.0.0.1 &gt;nul&quot;" />')
[void]$wxs.AppendLine('    <CustomAction Id="StopDeviceControl" Directory="INSTALLFOLDER" Execute="deferred" Impersonate="no" Return="ignore" ExeCommand="&quot;[System64Folder]cmd.exe&quot; /c &quot;&quot;[INSTALLFOLDER]MsiActions.cmd&quot; -Mode stop&quot;" />')
[void]$wxs.AppendLine('    <CustomAction Id="ConfigureAgent" Directory="INSTALLFOLDER" Execute="deferred" Impersonate="no" Return="check" ExeCommand="&quot;[System64Folder]cmd.exe&quot; /c &quot;&quot;[INSTALLFOLDER]MsiActions.cmd&quot; -Mode install -ServerUrl &quot;[SERVER_URL]&quot; -ClientJson &quot;[CLIENT_JSON]&quot; -Stealth &quot;[STEALTH]&quot; -Tamper &quot;[TAMPER]&quot;&quot;" />')
[void]$wxs.AppendLine('    <CustomAction Id="RemoveAutoUpdate" Directory="INSTALLFOLDER" Execute="deferred" Impersonate="no" Return="ignore" ExeCommand="&quot;[System64Folder]cmd.exe&quot; /c &quot;&quot;[INSTALLFOLDER]MsiActions.cmd&quot; -Mode uninstall&quot;" />')
[void]$wxs.AppendLine('    <InstallExecuteSequence>')
[void]$wxs.AppendLine('      <Custom Action="StopAgentsForUpgrade" Before="RemoveExistingProducts"><![CDATA[WIX_UPGRADE_DETECTED]]></Custom>')
[void]$wxs.AppendLine('      <Custom Action="StopDeviceControl" Before="InstallFiles"><![CDATA[NOT REMOVE]]></Custom>')
[void]$wxs.AppendLine('      <Custom Action="ConfigureAgent" After="InstallFiles"><![CDATA[NOT REMOVE]]></Custom>')
[void]$wxs.AppendLine('      <Custom Action="RemoveAutoUpdate" Before="RemoveFiles"><![CDATA[REMOVE="ALL"]]></Custom>')
[void]$wxs.AppendLine('    </InstallExecuteSequence>')
[void]$wxs.AppendLine('  </Product>')
[void]$wxs.AppendLine('</Wix>')

$work = Join-Path ([IO.Path]::GetTempPath()) ('dlpsimple-msi-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $wxsPath = Join-Path $work 'product.wxs'
    $wixobj = Join-Path $work 'product.wixobj'
    [IO.File]::WriteAllText($wxsPath, $wxs.ToString(), [Text.UTF8Encoding]::new($false))
    & $candle -arch x64 "-dVersion=$Version" -out $wixobj $wxsPath
    if ($LASTEXITCODE -ne 0) { throw "candle.exe завершился с кодом $LASTEXITCODE." }
    & $light -out $outputPath $wixobj
    if ($LASTEXITCODE -ne 0) { throw "light.exe завершился с кодом $LASTEXITCODE." }
    Write-Output $outputPath
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
