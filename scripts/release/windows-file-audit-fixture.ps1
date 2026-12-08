param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidateSet('configure','exercise')][string]$Phase
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The fixture configures an isolated SACL on a disposable hosted runner.'
}
$scope = [IO.Path]::GetFullPath($Directory)
$temporary = [IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\') + '\'
if (!$scope.StartsWith($temporary, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The fixture scope must be a named subdirectory of RUNNER_TEMP.'
}
$outside = $scope + '-outside'
$actor = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $sid = $actor.User
    $file = Join-Path $scope 'audit-proof.txt'
    $denied = Join-Path $scope 'audit-denied.txt'
    if ($Phase -eq 'configure') {
        if ((Test-Path -LiteralPath $scope) -or (Test-Path -LiteralPath $outside)) {
            throw 'The synthetic scope already exists.'
        }
        foreach ($path in @($scope, $outside)) {
            $null = New-Item -ItemType Directory -Path $path
            $acl = Get-Acl -LiteralPath $path -Audit
            $rights = [Security.AccessControl.FileSystemRights]'ReadData, WriteData, AppendData'
            $inheritance = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
            $audit = [Security.AccessControl.FileSystemAuditRule]::new(
                $sid, $rights, $inheritance, [Security.AccessControl.PropagationFlags]::None,
                [Security.AccessControl.AuditFlags]'Success, Failure')
            $acl.AddAuditRule($audit)
            Set-Acl -LiteralPath $path -AclObject $acl
        }
        [IO.File]::WriteAllText($denied, 'Synthetic protected fixture')
        $acl = Get-Acl -LiteralPath $denied -Audit
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid, [Security.AccessControl.FileSystemRights]'WriteData, AppendData',
            [Security.AccessControl.AccessControlType]::Deny)
        $acl.AddAccessRule($rule)
        $denyAudit = [Security.AccessControl.FileSystemAuditRule]::new(
            $sid, [Security.AccessControl.FileSystemRights]::FullControl, [Security.AccessControl.AuditFlags]::Failure)
        $acl.AddAuditRule($denyAudit)
        Set-Acl -LiteralPath $denied -AclObject $acl
        return
    }

    $since = [DateTime]::UtcNow
    [IO.File]::WriteAllText($file, 'Synthetic corporate document for native file audit')
    if (![IO.File]::ReadAllText($file).StartsWith('Synthetic corporate document', [StringComparison]::Ordinal)) {
        throw 'The scoped test file could not be read.'
    }
    [IO.File]::WriteAllText((Join-Path $outside 'outside-proof.txt'), 'Synthetic adjacent scope')
    $blocked = $false
    try { [IO.File]::AppendAllText($denied, 'Denied synthetic change') }
    catch {
        if ($_.Exception.GetBaseException() -isnot [UnauthorizedAccessException]) { throw }
        $blocked = $true
    }
    if (!$blocked) { throw 'Windows unexpectedly accepted a write denied by the fixture ACL.' }
    $since.ToString('o')
} finally {
    $actor.Dispose()
}
