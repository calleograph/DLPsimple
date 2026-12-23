#!/usr/bin/env python3
"""Install the Windows client on remote computers over SMB and Task Scheduler."""

import hashlib
import io
import json
import os
import re
import secrets
import socket
import sys
import time
import urllib.parse

try:
    from impacket.nmb import NetBIOSError
    from impacket.smbconnection import SMBConnection, SessionError
    from impacket.dcerpc.v5 import transport, tsch
    from impacket.dcerpc.v5.dtypes import NULL
    from impacket.dcerpc.v5.rpcrt import RPC_C_AUTHN_LEVEL_PKT_PRIVACY
except ImportError:
    print("Установите пакет python3-impacket на хост.", file=sys.stderr, flush=True)
    sys.exit(1)

SMB_TIMEOUT = 20
RESULT_TIMEOUT = 600
RESULT_INTERVAL = 5
STATUS_OBJECT_NAME_NOT_FOUND = 0xC0000034
STATUS_OBJECT_PATH_NOT_FOUND = 0xC000003A
STATUS_OBJECT_NAME_COLLISION = 0xC0000035
STATUS_SHARING_VIOLATION = 0xC0000043
AUTH_ERROR_CODES = {
    0xC0000022,  # STATUS_ACCESS_DENIED
    0xC000006D,  # STATUS_LOGON_FAILURE
    0xC0000064,  # STATUS_NO_SUCH_USER
    0xC000006A,  # STATUS_WRONG_PASSWORD
    0xC0000071,  # STATUS_PASSWORD_EXPIRED
    0xC0000072,  # STATUS_ACCOUNT_DISABLED
    0xC0000234,  # STATUS_ACCOUNT_LOCKED_OUT
}
REASON_UNREACHABLE = "недоступен SMB"
REASON_AUTH = "отказ авторизации — проверьте учётную запись и права администратора"
REASON_TIMEOUT = "таймаут ожидания результата"
SUCCESS_INSTALL_MESSAGE = "агент установлен, задача DLPsimple Agent Update зарегистрирована (2 действия), код регистрации выдан"
SUCCESS_UNINSTALL_MESSAGE = "агент удалён"


class TargetError(Exception):
    pass


def fail(message):
    print(message, file=sys.stderr, flush=True)
    return 1


def sha256_file(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def dns_suffixes(origin):
    suffixes = []
    try:
        with open("/etc/resolv.conf", encoding="utf-8", errors="replace") as stream:
            for line in stream:
                fields = line.split()
                if len(fields) >= 2 and fields[0] in ("search", "domain"):
                    for value in fields[1:]:
                        value = value.strip(".")
                        if value and value not in suffixes:
                            suffixes.append(value)
    except OSError:
        pass
    if origin:
        try:
            host = urllib.parse.urlsplit(origin).hostname or ""
        except ValueError:
            host = ""
        if host and not re.fullmatch(r"\d{1,3}(?:\.\d{1,3}){3}", host) and "." in host:
            parts = host.split(".")
            for index in range(1, len(parts) - 1):
                suffix = ".".join(parts[index:])
                if suffix not in suffixes:
                    suffixes.append(suffix)
    return suffixes


def resolve_endpoint(host, suffixes):
    if re.fullmatch(r"\d{1,3}(?:\.\d{1,3}){3}", host):
        return host
    candidates = [host]
    if "." not in host:
        candidates.extend(host + "." + suffix for suffix in suffixes)
    for candidate in candidates:
        try:
            addresses = socket.getaddrinfo(candidate, 445, type=socket.SOCK_STREAM)
            if addresses:
                return addresses[0][4][0]
        except (socket.gaierror, OSError):
            continue
    return host


def load_payload(path, mode):
    try:
        with open(path, encoding="utf-8") as stream:
            data = json.load(stream)
    except (OSError, ValueError):
        raise SystemExit(fail("Не удалось прочитать файл параметров установки."))
    if not isinstance(data, dict):
        raise SystemExit(fail("Некорректный файл параметров установки."))
    targets = data.get("targets")
    username = data.get("username")
    password = data.get("password")
    if (not isinstance(targets, list) or not targets or
            not all(isinstance(item, str) and item for item in targets) or
            not isinstance(username, str) or not username or
            not isinstance(password, str) or not password):
        raise SystemExit(fail("Некорректный файл параметров установки."))
    if len(set(target.lower() for target in targets)) != len(targets):
        raise SystemExit(fail("Целевые компьютеры в задании повторяются."))
    if "\\" in username:
        domain, user = username.split("\\", 1)
        if domain == ".":
            domain = ""
        elif not domain:
            raise SystemExit(fail("Некорректная учётная запись установки."))
    elif "@" in username:
        user, domain = username.split("@", 1)
    else:
        domain, user = "", username
    if not user:
        raise SystemExit(fail("Некорректная учётная запись установки."))
    result = {"targets": targets, "username": user, "domain": domain, "password": password}
    if mode == "uninstall":
        server_origin = data.get("serverOrigin")
        if isinstance(server_origin, str) and server_origin:
            result["origin"] = server_origin
        return result
    package = data.get("packageName")
    origin = data.get("serverOrigin")
    tokens = data.get("tokens")
    if (not isinstance(package, str) or not package or
            not isinstance(origin, str) or not origin or
            not isinstance(tokens, list) or not all(isinstance(item, str) for item in tokens)):
        raise SystemExit(fail("Некорректный файл параметров установки."))
    mapping = {}
    for item in tokens:
        host, separator, value = item.partition("=")
        if not separator or not host or not re.fullmatch(r"[0-9a-f]{64}", value):
            raise SystemExit(fail("Некорректный код регистрации в параметрах установки."))
        mapping[host.lower()] = value
    for target in targets:
        if target.lower() not in mapping:
            raise SystemExit(fail("Не выдан код регистрации для компьютера " + target + "."))
    origin = origin.rstrip("/")
    parsed = urllib.parse.urlsplit(origin)
    port_valid = True
    try:
        port = parsed.port
        if port is not None and not 1 <= port <= 65535:
            port_valid = False
    except ValueError:
        port_valid = False
    netloc_ok = re.fullmatch(
        r"(?:[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?|\[[0-9A-Fa-f:]+\])(?::[0-9]{1,5})?", parsed.netloc)
    if (parsed.scheme != "https" or not parsed.netloc or parsed.username is not None or
            parsed.password is not None or parsed.path not in ("", "/") or
            parsed.query or parsed.fragment or any(ch.isspace() for ch in origin) or
            not port_valid or not netloc_ok):
        raise SystemExit(fail("Некорректный основной адрес сервера в параметрах установки."))
    result.update({"package": package, "origin": origin + "/", "tokens": mapping})
    return result

def verify_package(package_path, catalog_path, package_name):
    try:
        with open(catalog_path, encoding="utf-8") as stream:
            catalog = json.load(stream)
    except (OSError, ValueError):
        raise SystemExit(fail("Локальный каталог пакетов Windows недоступен."))
    if not isinstance(catalog, list):
        raise SystemExit(fail("Локальный каталог пакетов Windows повреждён."))
    entry = next((item for item in catalog
                  if isinstance(item, dict) and package_name in (item.get("name"), item.get("msiName"))), None)
    if entry is None:
        raise SystemExit(fail("Выбранный пакет отсутствует в локальном каталоге."))
    expected = entry.get("msiSha256") if package_name == entry.get("msiName") else entry.get("sha256")
    if not isinstance(expected, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", expected):
        raise SystemExit(fail("В каталоге отсутствует корректная контрольная сумма пакета."))
    try:
        actual = sha256_file(package_path)
    except OSError:
        raise SystemExit(fail("Не удалось прочитать файл пакета установки."))
    if not secrets.compare_digest(actual, expected.lower()):
        raise SystemExit(fail("Контрольная сумма пакета не совпадает с локальным каталогом."))


def powershell_script(job_prefix, mode, package_filename, server_origin=""):
    template = r"""
$ErrorActionPreference = 'Stop'
$mode = '@@MODE@@'
$work = 'C:\Windows\Temp\dlp-@@ID@@'
$result = Join-Path $work 'result.txt'
$installer = Join-Path $work '@@PACKAGE@@'
$clientSource = Join-Path $work 'client.json'
$tokenSource = Join-Path $work 'enroll.token'
$programData = Join-Path $env:ProgramData 'DLPsimple'
$clientConfig = Join-Path $programData 'client.json'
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
    & icacls.exe $work /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' /grant:r '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Result ('ERROR:icacls work ' + $LASTEXITCODE)
        exit 1
    }
    if ($mode -eq 'install') {
        if (!(Test-Path -LiteralPath $programData -PathType Container)) {
            New-Item -ItemType Directory -Path $programData -Force | Out-Null
        }
        $clientText = [IO.File]::ReadAllText($clientSource, [Text.Encoding]::UTF8)
        Set-Content -LiteralPath $clientConfig -Value $clientText -Encoding UTF8 -NoNewline -Force
        & icacls.exe $programData /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' /grant:r '*S-1-5-32-544:(OI)(CI)F' /grant:r '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Result ('ERROR:icacls ' + $LASTEXITCODE)
            exit 1
        }
        & icacls.exe $clientConfig /inheritance:r /grant:r '*S-1-5-18:F' /grant:r '*S-1-5-32-544:F' /grant:r '*S-1-5-32-545:R' | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Result ('ERROR:icacls ' + $LASTEXITCODE)
            exit 1
        }
        if ($installer.EndsWith('.msi', [StringComparison]::OrdinalIgnoreCase)) {
            $msiArgs = '/i "' + $installer + '" /qn /norestart SERVER_URL="@@ORIGIN@@"'
            $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $msiArgs -Wait -PassThru
            $code = $process.ExitCode
            if ($code -notin @(0, 1641, 3010)) {
                Write-Result ('INSTALLER_EXIT:' + $code)
                exit 1
            }
        }
        else {
            $process = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT','/NORESTART','/SUPPRESSMSGBOXES' -Wait -PassThru
            $code = $process.ExitCode
            if ($code -ne 0) {
                Write-Result ('INSTALLER_EXIT:' + $code)
                exit 1
            }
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
        $tokenText = [IO.File]::ReadAllText($tokenSource, [Text.Encoding]::ASCII).Trim()
        $profiles = Get-CimInstance Win32_UserProfile | Where-Object {
            -not $_.Special -and $_.LocalPath -and (Test-Path -LiteralPath $_.LocalPath -PathType Container)
        }
        if (-not $profiles) {
            Write-Result 'ERROR:no-user-profile'
            exit 1
        }
        foreach ($profile in $profiles) {
            try {
                $sid = New-Object System.Security.Principal.SecurityIdentifier($profile.SID)
                $tokenDir = Join-Path $profile.LocalPath 'AppData\Local\DLPsimple'
                New-Item -ItemType Directory -Path $tokenDir -Force | Out-Null
                $tokenFile = Join-Path $tokenDir 'enroll.token'
                Set-Content -LiteralPath $tokenFile -Value $tokenText -Encoding Ascii -NoNewline -Force
                $acl = New-Object System.Security.AccessControl.FileSecurity
                $acl.SetOwner($sid)
                $acl.SetAccessRuleProtection($true, $false)
                foreach ($identity in @($sid, [System.Security.Principal.SecurityIdentifier]'S-1-5-18', [System.Security.Principal.SecurityIdentifier]'S-1-5-32-544')) {
                    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($identity, 'FullControl', 'Allow')))
                }
                Set-Acl -LiteralPath $tokenFile -AclObject $acl
            }
            catch {
                $message = $_.Exception.Message
                if ($message) { $message = ($message -replace '[\r\n]+', ' ') }
                Write-Result ('ERROR:token-profile ' + $message)
                exit 1
            }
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
        $uninstallArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
        $tamperFile = Join-Path $programData 'tamper.token'
        if (Test-Path -LiteralPath $tamperFile -PathType Leaf) {
            $tamper = [IO.File]::ReadAllText($tamperFile, [Text.Encoding]::ASCII).Trim()
            if ($tamper -match '^[A-Za-z0-9_.-]{1,128}$') { $uninstallArgs += ('/TOKEN=' + $tamper) }
        }
        $process = Start-Process -FilePath $uninstaller.FullName -ArgumentList $uninstallArgs -Wait -PassThru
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
}
catch {
    $message = $_.Exception.Message
    if ($message) { $message = ($message -replace '[\r\n]+', ' ') }
    try { Write-Result ('ERROR:' + $message) } catch {}
    exit 1
}
finally {
    foreach ($file in @($installer, $clientSource, $tokenSource)) {
        try { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue } catch {}
    }
}
"""
    return (template.replace("@@ID@@", job_prefix).replace("@@MODE@@", mode)
            .replace("@@PACKAGE@@", package_filename).replace("@@ORIGIN@@", server_origin.replace("'", "''")))

def task_xml(script_path):
    template = """<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>2015-07-15T20:35:13.2757294</StartBoundary>
      <Enabled>true</Enabled>
      <ScheduleByDay>
        <DaysInterval>1</DaysInterval>
      </ScheduleByDay>
    </CalendarTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>true</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>true</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>powershell.exe</Command>
      <Arguments>-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "@@SCRIPT@@"</Arguments>
    </Exec>
  </Actions>
</Task>
"""
    return template.replace("@@SCRIPT@@", script_path)


def put_bytes(smb, remote_path, data):
    smb.putFile("ADMIN$", remote_path, io.BytesIO(data).read)


def put_file(smb, remote_path, local_path):
    with open(local_path, "rb") as stream:
        smb.putFile("ADMIN$", remote_path, stream.read)


def run_task(smb, target, script_path):
    task_path = "\\DLPsimpleInstall-" + target["id8"] + "-" + secrets.token_hex(4)
    xml = task_xml(script_path)
    dce = None
    registered = False
    try:
        rpctransport = transport.DCERPCTransportFactory(r"ncacn_np:%s[\pipe\atsvc]" % target["host"])
        rpctransport.set_smb_connection(smb)
        dce = rpctransport.get_dce_rpc()
        dce.set_credentials(*rpctransport.get_credentials())
        dce.connect()
        dce.set_auth_level(RPC_C_AUTHN_LEVEL_PKT_PRIVACY)
        dce.bind(tsch.MSRPC_UUID_TSCHS)
        tsch.hSchRpcRegisterTask(dce, task_path, xml, tsch.TASK_CREATE, NULL, tsch.TASK_LOGON_SERVICE_ACCOUNT)
        registered = True
        tsch.hSchRpcRun(dce, task_path)
        deadline = time.monotonic() + 20
        started = False
        while time.monotonic() < deadline:
            try:
                response = tsch.hSchRpcGetLastRunInfo(dce, task_path)
                if response["pLastRuntime"]["wYear"] != 0:
                    started = True
                    break
            except Exception:
                pass
            time.sleep(1)
        if not started:
            raise TargetError("планировщик заданий не запустил установку")
    except TargetError:
        raise
    except SessionError as error:
        if error.getErrorCode() in AUTH_ERROR_CODES:
            raise TargetError(REASON_AUTH)
        raise TargetError("не удалось запустить установку через планировщик")
    except (socket.timeout, TimeoutError, OSError, NetBIOSError):
        raise TargetError(REASON_UNREACHABLE)
    except Exception:
        raise TargetError("не удалось запустить установку через планировщик")
    finally:
        if registered and dce is not None:
            try:
                tsch.hSchRpcDelete(dce, task_path)
            except Exception:
                pass
        if dce is not None:
            try:
                dce.disconnect()
            except Exception:
                pass


def wait_result(smb, result_path):
    deadline = time.monotonic() + RESULT_TIMEOUT
    while time.monotonic() < deadline:
        try:
            chunks = []
            smb.getFile("ADMIN$", result_path, chunks.append)
            text = b"".join(chunks).decode("utf-8-sig", errors="replace").strip()
            first = text.splitlines()[0].strip() if text else ""
            if first == "OK" or first.startswith("INSTALLER_EXIT:") or first.startswith("UNINSTALLER_EXIT:") or first.startswith("ERROR:"):
                if (first.startswith(("INSTALLER_EXIT:", "UNINSTALLER_EXIT:")) and
                        not re.fullmatch(r"(?:UN)?INSTALLER_EXIT:-?\d+", first)):
                    pass
                else:
                    return first
        except SessionError as error:
            code = error.getErrorCode()
            if code not in (STATUS_OBJECT_NAME_NOT_FOUND, STATUS_OBJECT_PATH_NOT_FOUND,
                            STATUS_SHARING_VIOLATION):
                raise TargetError(REASON_UNREACHABLE)
        except (socket.timeout, TimeoutError, OSError, NetBIOSError):
            raise TargetError(REASON_UNREACHABLE)
        except Exception:
            raise TargetError(REASON_UNREACHABLE)
        time.sleep(RESULT_INTERVAL)
    raise TargetError(REASON_TIMEOUT)


def parse_result(first, mode):
    if first == "OK":
        return True, SUCCESS_UNINSTALL_MESSAGE if mode == "uninstall" else SUCCESS_INSTALL_MESSAGE
    if first.startswith("INSTALLER_EXIT:"):
        code = first.split(":", 1)[1].strip()
        return False, "код установщика " + code
    if first.startswith("UNINSTALLER_EXIT:"):
        code = first.split(":", 1)[1].strip()
        return False, "код удаления " + code
    if first == "ERROR:not-installed":
        return False, "агент не установлен"
    if first == "ERROR:install-incomplete":
        return False, "установка завершилась, но файлы агента не найдены"
    if first == "ERROR:service-missing":
        return False, "служба DLPsimpleDeviceControl не зарегистрирована"
    if first == "ERROR:service-remains":
        return False, "после удаления осталась служба DLPsimpleDeviceControl"
    if first == "ERROR:auto-update-task":
        return False, "задача DLPsimple Agent Update не зарегистрирована с двумя действиями"
    if first == "ERROR:legacy-auto-update-task":
        return False, "осталась устаревшая задача DLPsimple Auto Update"
    if first.startswith("ERROR:task-remains:"):
        return False, "после удаления осталась задача автообновления"
    if first.startswith("ERROR:"):
        detail = re.sub(r"[\x00-\x1f]+", " ", first[6:]).strip()[:200]
        if detail.startswith("icacls"):
            return False, "не удалось задать права на файл регистрации"
        if detail:
            return False, "ошибка на целевом компьютере: " + detail
        return False, "ошибка на целевом компьютере"
    return False, "неизвестный ответ установки"


def cleanup_remote(smb, work_rel):
    for attempt in range(4):
        entries = []
        try:
            entries = smb.listPath("ADMIN$", work_rel + "\\*")
        except Exception:
            pass
        remaining = False
        for entry in entries:
            try:
                name = entry.get_longname()
                if name in (".", ".."):
                    continue
                if entry.is_directory():
                    remaining = True
                    continue
                smb.deleteFile("ADMIN$", work_rel + "\\" + name)
            except Exception:
                remaining = True
        try:
            smb.deleteDirectory("ADMIN$", work_rel)
            return
        except Exception:
            time.sleep(0.5 + attempt * 0.5)
        if not remaining and attempt >= 1:
            try:
                smb.deleteDirectory("ADMIN$", work_rel)
                return
            except Exception:
                pass
    try:
        smb.deleteDirectory("ADMIN$", work_rel)
    except Exception:
        pass


def execute_one(host, token, context, script):
    smb = None
    work_rel = "Temp\\dlp-" + context["id8"]
    work_abs = work_rel + "\\"
    work_win = "C:\\Windows\\Temp\\dlp-" + context["id8"]
    try:
        try:
            smb = SMBConnection(host, host, sess_port=445, timeout=SMB_TIMEOUT)
            smb.login(context["username"], context["password"], context["domain"])
            smb.connectTree("ADMIN$")
        except SessionError as error:
            if error.getErrorCode() in AUTH_ERROR_CODES:
                return False, REASON_AUTH
            return False, REASON_UNREACHABLE
        except (socket.timeout, TimeoutError, OSError, NetBIOSError):
            return False, REASON_UNREACHABLE
        except Exception:
            return False, REASON_UNREACHABLE

        try:
            smb.createDirectory("ADMIN$", work_rel)
        except SessionError as error:
            if error.getErrorCode() != STATUS_OBJECT_NAME_COLLISION:
                if error.getErrorCode() in AUTH_ERROR_CODES:
                    return False, REASON_AUTH
                return False, "не удалось подготовить каталог установки на целевом компьютере"
        except Exception:
            return False, "не удалось подготовить каталог установки на целевом компьютере"

        try:
            smb.deleteFile("ADMIN$", work_abs + "result.txt")
        except Exception:
            pass
        try:
            put_bytes(smb, work_abs + "action.ps1", script.encode("utf-8-sig"))
            if context["mode"] == "install":
                put_file(smb, work_abs + context["package_filename"], context["package_path"])
                put_bytes(smb, work_abs + "client.json", context["client_json"])
                put_bytes(smb, work_abs + "enroll.token", token.encode("ascii"))
        except SessionError as error:
            if error.getErrorCode() in AUTH_ERROR_CODES:
                return False, REASON_AUTH
            return False, "не удалось скопировать файлы установки"
        except Exception:
            return False, "не удалось скопировать файлы установки"

        task_context = {"id8": context["id8"], "host": host}
        run_task(smb, task_context, work_win + "\\action.ps1")

        first = wait_result(smb, work_abs + "result.txt")
        return parse_result(first, context["mode"])
    except TargetError as error:
        return False, str(error)
    finally:
        if smb is not None:
            try:
                time.sleep(0.5)
                cleanup_remote(smb, work_rel)
            except Exception:
                pass
            try:
                smb.close()
            except Exception:
                pass


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ("install", "uninstall"):
        return fail("Использование: remote-install.py install|uninstall ФАЙЛ_ПАРАМЕТРОВ [ПАКЕТ КАТАЛОГ]")
    mode, payload_path = sys.argv[1], sys.argv[2]
    if (mode == "install" and len(sys.argv) != 5) or (mode == "uninstall" and len(sys.argv) != 3):
        return fail("Неверное число аргументов обработчика установки.")
    package_path = sys.argv[3] if mode == "install" else None
    catalog_path = sys.argv[4] if mode == "install" else None
    print("DLP_STAGE:installing", flush=True)
    try:
        payload = load_payload(payload_path, mode)
    except SystemExit as error:
        return int(error.code) if isinstance(error.code, int) else 1
    if mode == "install":
        try:
            verify_package(package_path, catalog_path, payload["package"])
        except SystemExit as error:
            return int(error.code) if isinstance(error.code, int) else 1
    basename = os.path.basename(payload_path)
    match = re.fullmatch(r"([0-9a-f]{8})(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|([0-9a-f]{8})", basename)
    id8 = (match.group(1) or match.group(2)) if match else secrets.token_hex(4)
    context = {
        "id8": id8,
        "mode": mode,
        "username": payload["username"],
        "domain": payload["domain"],
        "password": payload["password"],
    }
    if mode == "install":
        context.update({
            "package_path": package_path,
            "package_filename": os.path.basename(package_path),
            "client_json": json.dumps({
                "serverUrl": payload["origin"],
                "managedUi": True,
                "hidden": False,
            }, ensure_ascii=False).encode("utf-8"),
        })
    server_origin = payload["origin"].rstrip("/") if mode == "install" else ""
    script = powershell_script(id8, mode, context.get("package_filename", ""), server_origin)
    completed = 0
    success_message = SUCCESS_UNINSTALL_MESSAGE if mode == "uninstall" else SUCCESS_INSTALL_MESSAGE
    suffixes = dns_suffixes(payload.get("origin"))
    job_deadline = time.monotonic() + 3600
    for target in payload["targets"]:
        if time.monotonic() >= job_deadline:
            print(f"TARGET {target}: ошибка — превышен общий лимит времени задания (60 минут)", flush=True)
            continue
        token = payload["tokens"][target.lower()] if mode == "install" else None
        endpoint = resolve_endpoint(target, suffixes)
        try:
            ok, message = execute_one(endpoint, token, context, script)
        except Exception:
            ok, message = False, "внутренняя ошибка обработчика"
        if ok:
            completed += 1
            print(f"TARGET {target}: {success_message}", flush=True)
        else:
            print(f"TARGET {target}: ошибка — {message}", flush=True)
    total = len(payload["targets"])
    verb = "удалено" if mode == "uninstall" else "установлено"
    print(f"Компьютеров обработано: {total}, {verb}: {completed}", flush=True)
    return 0 if completed == total else 1

if __name__ == "__main__":
    sys.exit(main())
