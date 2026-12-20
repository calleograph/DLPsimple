using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DLPsimple.InstallerTool;

internal sealed record RemoteResult(bool Ok, string Message);

internal static class RemoteInstaller
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerCreateService = 0x0002;
    private const uint ServiceAllAccess = 0x000F01FF;
    private const uint ServiceDelete = 0x00010000;
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceDemandStart = 0x00000003;
    private const uint ServiceErrorNormal = 0x00000001;
    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);
    private const int ErrorSessionCredentialConflict = 1219;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public uint Scope;
        public uint Type;
        public uint DisplayType;
        public uint Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NetResource resource, string password, string username, uint flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, uint flags, bool force);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string username, string? domain, string password, int logonType,
        int logonProvider, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(IntPtr manager, string serviceName, string displayName,
        uint desiredAccess, uint serviceType, uint startType, uint errorControl, string binaryPathName,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    internal static RemoteResult Execute(string host, AgentPackage? package, string username, string password, bool uninstall,
        Action<string> status, Action<string> log, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "удалённая установка доступна только из Windows");
        var share = $@"\\{host}\ADMIN$";
        var connect = Connect(share, NetworkUser(host, username), password);
        if (connect != 0) return new(false, ConnectError(connect));
        try
        {
            var result = ExecuteCore(host, package, uninstall, status, log, cancellationToken, out var accessDenied);
            if (!accessDenied) return result;
            // Domain logons can authenticate SCM even if the remote SMB session is not reused for RPC.
            var (user, domain) = SplitUser(host, username);
            if (!LogonUserW(user, domain, password, 9, 0, out var rawToken)) return result;
            using var token = new SafeAccessTokenHandle(rawToken);
            RemoteResult fallback = result;
            try
            {
                WindowsIdentity.RunImpersonated(token, () =>
                {
                    fallback = ExecuteCore(host, package, uninstall, status, log, cancellationToken, out _);
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                fallback = new(false, Friendly(error));
            }
            return fallback;
        }
        finally
        {
            WNetCancelConnection2(share, 0, true);
        }
    }

    internal static string NetworkUser(string host, string username)
    {
        var user = username.Trim();
        if (user.StartsWith(@".\", StringComparison.Ordinal)) return $@"{host}\{user[2..]}";
        if (!user.Contains('\\') && !user.Contains('@')) return $@"{host}\{user}";
        return user;
    }

    private static int Connect(string share, string username, string password)
    {
        var resource = new NetResource { Type = 0x00000001, RemoteName = share };
        var result = WNetAddConnection2(ref resource, password, username, 0);
        if (result == ErrorSessionCredentialConflict)
        {
            WNetCancelConnection2(share, 0, true);
            result = WNetAddConnection2(ref resource, password, username, 0);
        }
        return result;
    }

    private static string ConnectError(int code) => code switch
    {
        5 => "отказ авторизации: нужны права локального администратора",
        53 or 67 or 1203 => "компьютер недоступен по сети или отключён SMB",
        86 => "неверный пароль учётной записи",
        1219 => "конфликт существующего подключения к этому компьютеру",
        1326 => "неверное имя пользователя или пароль",
        1909 => "учётная запись заблокирована",
        _ => new Win32Exception(code).Message
    };

    private static RemoteResult ExecuteCore(string host, AgentPackage? package, bool uninstall,
        Action<string> status, Action<string> log, CancellationToken cancellationToken, out bool accessDenied)
    {
        accessDenied = false;
        var share = $@"\\{host}\ADMIN$";
        var id = Guid.NewGuid().ToString("N")[..8];
        var workName = "dlp-" + id;
        var workUnc = $@"{share}\Temp\{workName}";
        var workWin = $@"C:\Windows\Temp\{workName}";
        var serviceName = "DLPsimpleDeploy-" + id;
        var manager = IntPtr.Zero;
        var service = IntPtr.Zero;
        var serviceCreated = false;
        try
        {
            status("Подключение к компьютеру…");
            Directory.CreateDirectory(workUnc);
            if (uninstall)
            {
                File.WriteAllText(Path.Combine(workUnc, "action.ps1"), UninstallScript(), Utf8Bom);
            }
            else
            {
                if (package is null) return new(false, "сначала выберите сформированный пакет агента");
                File.Copy(package.InstallerPath, Path.Combine(workUnc, "setup.exe"), overwrite: true);
                File.Copy(package.ConfigPath, Path.Combine(workUnc, "client.json"), overwrite: true);
                File.WriteAllText(Path.Combine(workUnc, "action.ps1"), InstallScript(), Utf8Bom);
            }
            File.WriteAllText(Path.Combine(workUnc, "action.cmd"),
                $"@echo off\r\nstart \"\" /b \"C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{workWin}\\action.ps1\"\r\n",
                Encoding.ASCII);
            manager = OpenSCManagerW($@"\\{host}", null, ScManagerConnect | ScManagerCreateService);
            if (manager == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                accessDenied = error == 5;
                return new(false, ScmError("нет доступа к службам компьютера", error));
            }
            var command = $@"C:\Windows\System32\cmd.exe /c {workWin}\action.cmd";
            service = CreateServiceW(manager, serviceName, serviceName, ServiceAllAccess, ServiceWin32OwnProcess,
                ServiceDemandStart, ServiceErrorNormal, command, null, IntPtr.Zero, null, null, null);
            if (service == IntPtr.Zero) return new(false, ScmError("не удалось создать службу запуска", Marshal.GetLastWin32Error()));
            serviceCreated = true;
            status("Запуск задания Windows…");
            if (!StartServiceW(service, 0, IntPtr.Zero))
            {
                var code = Marshal.GetLastWin32Error();
                if (code is not (1053 or 1067 or 1058 or 1056))
                    log($"служба запуска: код {code}: {new Win32Exception(code).Message}");
            }
            status(uninstall ? "Ожидание удаления агента…" : "Ожидание установки агента…");
            var resultPath = Path.Combine(workUnc, "result.txt");
            var deadline = DateTime.UtcNow.AddMinutes(uninstall ? 5 : 10);
            string? first = null;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(resultPath))
                {
                    try
                    {
                        var text = File.ReadAllText(resultPath).Trim();
                        if (text.Length > 0)
                        {
                            first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                            break;
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                Thread.Sleep(2000);
            }
            if (first is null) return new(false, "таймаут ожидания результата на компьютере");
            return ParseResult(first, uninstall);
        }
        catch (OperationCanceledException) { return new(false, "операция отменена"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new(false, Friendly(error));
        }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            if (serviceCreated && manager != IntPtr.Zero)
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var handle = OpenServiceW(manager, serviceName, ServiceDelete);
                    if (handle == IntPtr.Zero)
                    {
                        if (Marshal.GetLastWin32Error() == 1060) break;
                    }
                    else
                    {
                        var deleted = DeleteService(handle);
                        CloseServiceHandle(handle);
                        if (deleted || Marshal.GetLastWin32Error() == 1072) break;
                    }
                    Thread.Sleep(1000);
                }
            }
            if (manager != IntPtr.Zero) CloseServiceHandle(manager);
            try { if (Directory.Exists(workUnc)) Directory.Delete(workUnc, recursive: true); } catch (Exception) { }
        }
    }

    internal static (string User, string? Domain) SplitUser(string host, string username)
    {
        var value = username.Trim();
        if (value.Contains('\\'))
        {
            var index = value.IndexOf('\\');
            var domain = value[..index];
            var user = value[(index + 1)..];
            return (user, domain == "." ? host : domain);
        }
        if (value.Contains('@')) return (value, null);
        return (value, host);
    }

    private static string LogonError(int code) => code switch
    {
        1326 => "неверное имя пользователя или пароль",
        1331 => "учётная запись отключена",
        1909 => "учётная запись заблокирована",
        1327 => "ограничение учётной записи (пустой пароль или запрет входа)",
        _ => new Win32Exception(code).Message
    };

    private static string ScmError(string prefix, int code) => code switch
    {
        5 => prefix + ": отказ доступа — нужны права локального администратора",
        53 or 67 or 1203 or 1722 => prefix + ": компьютер недоступен по сети или служба RPC/SCM недоступна",
        1060 => prefix + ": служба не найдена",
        _ => $"{prefix} (код {code}): {new Win32Exception(code).Message}"
    };

    private static string Friendly(Exception error) => error switch
    {
        UnauthorizedAccessException => "нет доступа к ADMIN$ на компьютере",
        IOException => error.Message.Contains("network path", StringComparison.OrdinalIgnoreCase) ||
            error.Message.Contains("сетевой путь", StringComparison.OrdinalIgnoreCase)
            ? "компьютер недоступен по сети или отключён SMB" : "ошибка сети или файлов: " + error.Message,
        Win32Exception win32 => win32.Message,
        _ => error.Message
    };

    private static RemoteResult ParseResult(string first, bool uninstall)
    {
        if (first == "OK") return new(true, uninstall ? "агент удалён" : "агент установлен, задача DLPsimple Agent Update зарегистрирована (2 действия)");
        if (first.StartsWith("INSTALLER_EXIT:", StringComparison.Ordinal))
            return new(false, "код установщика " + first["INSTALLER_EXIT:".Length..].Trim());
        if (first.StartsWith("UNINSTALLER_EXIT:", StringComparison.Ordinal))
            return new(false, "код удаления " + first["UNINSTALLER_EXIT:".Length..].Trim());
        if (first == "ERROR:not-installed") return new(false, "агент не установлен");
        if (first == "ERROR:install-incomplete") return new(false, "установка завершилась, но файлы агента не найдены");
        if (first == "ERROR:service-missing") return new(false, "служба DLPsimpleDeviceControl не зарегистрирована");
        if (first == "ERROR:uninstall-incomplete") return new(false, "удаление не завершено: файлы агента остались");
        if (first == "ERROR:service-remains") return new(false, "после удаления осталась служба DLPsimpleDeviceControl");
        if (first == "ERROR:auto-update-task") return new(false, "задача DLPsimple Agent Update не зарегистрирована с двумя действиями");
        if (first == "ERROR:legacy-auto-update-task") return new(false, "осталась устаревшая задача DLPsimple Auto Update");
        if (first.StartsWith("ERROR:task-remains:", StringComparison.Ordinal)) return new(false, "после удаления осталась задача автообновления");
        if (first == "ERROR:package-missing") return new(false, "файлы пакета не найдены на компьютере");
        if (first.StartsWith("ERROR:", StringComparison.Ordinal))
        {
            var detail = first["ERROR:".Length..].Trim();
            if (detail.StartsWith("icacls", StringComparison.Ordinal)) return new(false, "не удалось задать права на файл регистрации");
            return new(false, detail.Length > 0 ? "ошибка на компьютере: " + detail : "ошибка на компьютере");
        }
        return new(false, "неизвестный ответ компьютера");
    }

    private static string InstallScript() => """
$ErrorActionPreference = 'Stop'
$work = Split-Path -Parent $MyInvocation.MyCommand.Path
$result = Join-Path $work 'result.txt'
function Write-Result([string]$text) {
    Set-Content -LiteralPath $result -Value $text -Encoding UTF8 -Force
}
function Restart-Clients {
    $client = 'C:\Program Files\DLPsimple\DLPsimple.Client.exe'
    if (!(Test-Path -LiteralPath $client -PathType Leaf)) { return }
    $owners = @{}
    foreach ($explorer in @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" -ErrorAction SilentlyContinue)) {
        try {
            $owner = Invoke-CimMethod -InputObject $explorer -MethodName GetOwner -ErrorAction SilentlyContinue
            if ($owner.User) {
                $key = if ($owner.Domain) { "$($owner.Domain)\$($owner.User)" } else { [string]$owner.User }
                $owners[$key] = $true
            }
        } catch { }
    }
    foreach ($user in $owners.Keys) {
        $name = 'DLPsimpleStart-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
        try {
            $action = New-ScheduledTaskAction -Execute $client
            $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
            Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Force | Out-Null
            Start-ScheduledTask -TaskName $name
            Start-Sleep -Seconds 2
        } catch { }
        finally { try { Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue } catch { } }
    }
}
try {
    $installer = Join-Path $work 'setup.exe'
    $clientSource = Join-Path $work 'client.json'
    if (!(Test-Path -LiteralPath $installer -PathType Leaf) -or !(Test-Path -LiteralPath $clientSource -PathType Leaf)) {
        Write-Result 'ERROR:package-missing'
        exit 1
    }
    $process = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT','/NORESTART','/SUPPRESSMSGBOXES' -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        Write-Result ('INSTALLER_EXIT:' + $process.ExitCode)
        exit 1
    }
    $task = Get-ScheduledTask -TaskName 'DLPsimple Agent Update' -ErrorAction SilentlyContinue
    $actions = @($task.Actions | ForEach-Object { [string]$_.Arguments })
    if (!$task -or $actions.Count -ne 2 -or $actions[0] -notmatch ' -Download$' -or $actions[1] -notmatch ' -Apply$') {
        Write-Result 'ERROR:auto-update-task'
        exit 1
    }
    & cmd.exe /d /c 'schtasks.exe /Query /TN "DLPsimple Auto Update" >nul 2>nul'
    if ($LASTEXITCODE -eq 0) {
        Write-Result 'ERROR:legacy-auto-update-task'
        exit 1
    }
    $programData = Join-Path $env:ProgramData 'DLPsimple'
    $clientConfig = Join-Path $programData 'client.json'
    if (!(Test-Path -LiteralPath $programData -PathType Container)) {
        New-Item -ItemType Directory -Path $programData -Force | Out-Null
    }
    Copy-Item -LiteralPath $clientSource -Destination $clientConfig -Force
    & icacls.exe $programData /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' /grant:r '*S-1-5-32-544:(OI)(CI)F' /grant:r '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
    & icacls.exe $clientConfig /inheritance:r /grant:r '*S-1-5-18:F' /grant:r '*S-1-5-32-544:F' /grant:r '*S-1-5-32-545:R' | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Result ('ERROR:icacls ' + $LASTEXITCODE)
        exit 1
    }
    if (!(Test-Path -LiteralPath 'C:\Program Files\DLPsimple\DLPsimple.Client.exe' -PathType Leaf)) {
        Write-Result 'ERROR:install-incomplete'
        exit 1
    }
    if (!(Get-Service -Name 'DLPsimpleDeviceControl' -ErrorAction SilentlyContinue)) {
        Write-Result 'ERROR:service-missing'
        exit 1
    }
    Restart-Clients
    Write-Result 'OK'
    exit 0
}
catch {
    $message = $_.Exception.Message
    if ($message) { $message = ($message -replace '[\r\n]+', ' ') }
    try { Write-Result ('ERROR:' + $message) } catch { }
    exit 1
}
""";

    private static string UninstallScript() => """
$ErrorActionPreference = 'Stop'
$work = Split-Path -Parent $MyInvocation.MyCommand.Path
$result = Join-Path $work 'result.txt'
function Write-Result([string]$text) {
    Set-Content -LiteralPath $result -Value $text -Encoding UTF8 -Force
}
try {
    $serviceName = 'DLPsimpleDeviceControl'
    $program = 'C:\Program Files\DLPsimple'
    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($service) {
        try { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue } catch { }
    }
    Get-Process DLPsimple.Client -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 1000
    $removed = $false
    $uninstaller = Get-ChildItem -LiteralPath $program -Filter 'unins*.exe' -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($uninstaller) {
        $process = Start-Process -FilePath $uninstaller.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru
        if ($process.ExitCode -notin @(0, 3010)) {
            Write-Result ('UNINSTALLER_EXIT:' + $process.ExitCode)
            exit 1
        }
        $removed = $true
    }
    $keys = @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
              'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*')
    $products = @(Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object {
        $_.PSObject.Properties['WindowsInstaller'] -and $_.WindowsInstaller -eq 1 -and
        $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -like 'DLPsimple*'
    })
    foreach ($product in $products) {
        $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/x', $product.PSChildName, '/qn', '/norestart') -Wait -PassThru
        if ($process.ExitCode -notin @(0, 1605, 3010)) {
            Write-Result ('UNINSTALLER_EXIT:' + $process.ExitCode)
            exit 1
        }
        $removed = $true
    }
    if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
        $removed = $true
        try { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue } catch { }
        & sc.exe delete $serviceName | Out-Null
        Start-Sleep -Milliseconds 500
    }
    if (Test-Path -LiteralPath $program) {
        $removed = $true
        Remove-Item -LiteralPath $program -Recurse -Force -ErrorAction SilentlyContinue
    }
    $runKey = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name DLPsimple -ErrorAction SilentlyContinue
    if ($null -ne $runKey) { $removed = $true }
    Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name DLPsimple -ErrorAction SilentlyContinue
    foreach ($task in @('DLPsimple Agent Update', 'DLPsimple Auto Update')) {
        if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) { $removed = $true }
        try { Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction Stop } catch { }
        & cmd.exe /d /c "schtasks.exe /Delete /TN `"$task`" /F >nul 2>nul"
        & cmd.exe /d /c "schtasks.exe /Query /TN `"$task`" >nul 2>nul"
        if ($LASTEXITCODE -eq 0) {
            Write-Result ('ERROR:task-remains:' + $task)
            exit 1
        }
    }
    if (-not $removed) {
        Write-Result 'ERROR:not-installed'
        exit 1
    }
    if (Test-Path -LiteralPath (Join-Path $program 'DLPsimple.Client.exe')) {
        Write-Result 'ERROR:uninstall-incomplete'
        exit 1
    }
    if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
        Write-Result 'ERROR:service-remains'
        exit 1
    }
    Write-Result 'OK'
    exit 0
}
catch {
    $message = $_.Exception.Message
    if ($message) { $message = ($message -replace '[\r\n]+', ' ') }
    try { Write-Result ('ERROR:' + $message) } catch { }
    exit 1
}
""";
}
