#Requires -Version 5.1
#Requires -RunAsAdministrator

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$ExpectedSignerThumbprint,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$ExpectedVersion,
    [switch]$Rollback
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$stage = 'preflight'
$work = $null
$installerExit = '-'
$exitCode = 1

function Get-ClientVersion([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return }
    $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if (!$info.FileVersion) { throw 'Missing executable file version.' }
    return [Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart)
}

try {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or ![Environment]::Is64BitProcess) {
        throw 'A Windows 64-bit PowerShell host is required.'
    }
    $target = [Version]::Parse($ExpectedVersion)
    $source = Get-Item -LiteralPath $InstallerPath
    if ($source -isnot [IO.FileInfo] -or $source.Extension -ne '.exe' -or
        ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        [IO.DriveInfo]::new($source.FullName).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'The installer must be staged as a regular file on a local fixed drive.'
    }
    $programFiles = [Environment]::GetFolderPath('ProgramFiles')
    $programData = [Environment]::GetFolderPath('CommonApplicationData')
    $client = Join-Path $programFiles 'DLPsimple\DLPsimple.Client.exe'
    $config = Join-Path $programData 'DLPsimple\client.json'

    $stage = 'select-version'
    $current = Get-ClientVersion $client
    if (($current -and $target -lt $current -and !$Rollback) -or
        ($Rollback -and (!$current -or $target -gt $current))) {
        throw 'The selected target does not match the requested operation.'
    }

    $stage = 'create-private-staging'
    $work = (New-Item -ItemType Directory -Path (Join-Path $programFiles ('DLPsimple-Setup-' + [Guid]::NewGuid().ToString('N')))).FullName
    # The verified copy is writable only by trusted machine administrators and SYSTEM.
    $stage = 'build-staging-acl'
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), [Security.AccessControl.FileSystemRights]::FullControl,
            $inherit, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
        $acl.AddAccessRule($rule)
    }
    $stage = 'apply-staging-acl'
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        [IO.Directory]::SetAccessControl($work, $acl)
    }
    else {
        Set-Acl -LiteralPath $work -AclObject $acl
    }
    $stage = 'copy-package'
    $package = Join-Path $work 'package.exe'
    Copy-Item -LiteralPath $source.FullName -Destination $package

    $stage = 'verify-sha256'
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $ExpectedSha256) {
        throw 'The package SHA-256 does not match.'
    }
    $stage = 'verify-signer'
    $signature = Get-AuthenticodeSignature -LiteralPath $package
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $ExpectedSignerThumbprint) {
        throw 'The Authenticode signature or signer does not match.'
    }

    $stage = 'verify-package-version'
    $setupInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($package)
    if (([string]$setupInfo.ProductName).Trim() -cne 'DLPsimple' -or
        ([string]$setupInfo.ProductVersion).Trim() -cne $target.ToString(3)) {
        throw 'The signed installer product or version does not match.'
    }

    $stage = 'snapshot-config'
    $before = if (Test-Path -LiteralPath $config) { (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash }

    $stage = 'run-installer'
    $arguments = @('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        '/RESTARTEXITCODE=3010', '/NOFORCECLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS')
    $installerExit = (Start-Process -FilePath $package -WorkingDirectory $work -ArgumentList $arguments -Wait -PassThru).ExitCode

    $stage = 'verify-config'
    $after = if (Test-Path -LiteralPath $config) { (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash }
    if ($before -and $before -ne $after) { throw 'The machine configuration changed.' }

    $stage = 'installer-result'
    if ($installerExit -notin 0, 3010) { throw 'The native installer reported an error.' }
    if (!$after) { throw 'The machine configuration is missing after setup.' }

    $stage = 'verify-version'
    $installed = Get-ClientVersion $client
    if ($installerExit -eq 3010) {
        Write-Output "DLPsimple status=restart-required target=$target installed=$installed installerExitCode=$installerExit"
        $exitCode = 3010
    }
    elseif ($installed -ne $target) {
        throw 'The installed client version does not match.'
    }
    else {
        Write-Output "DLPsimple status=installed target=$target installed=$installed installerExitCode=$installerExit"
        $exitCode = 0
    }
}
catch {
    $errorType = $_.Exception.GetBaseException().GetType().Name
    Write-Output "DLPsimple status=failed stage=$stage target=$ExpectedVersion installerExitCode=$installerExit error=$errorType"
}
finally {
    if ($work) {
        try {
            Remove-Item -LiteralPath $work -Recurse -Force
        }
        catch {
            Write-Output 'DLPsimple status=staging-cleanup-failed'
        }
    }
}

exit $exitCode
