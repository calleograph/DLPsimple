#!/usr/bin/env python3
"""Standalone self-updater for the DLPsimple Linux agent (standard library only)."""
from __future__ import annotations

import argparse
import base64
import binascii
import fcntl
import hashlib
import json
import os
import pathlib
import platform
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

HERE = pathlib.Path(__file__).resolve().parent
for _candidate in (HERE, HERE.parent / "unix"):
    if (_candidate / "dlpsimple_agent.py").is_file() and str(_candidate) not in sys.path:
        sys.path.insert(0, str(_candidate))

import dlpsimple_agent as agent_mod  # noqa: E402
from dlpsimple_agent import (  # noqa: E402
    AgentError,
    HttpClient,
    StateStore,
    load_config,
    utc_now,
)

VERSION_RE = re.compile(r"^\d+\.\d+\.\d+$")
SHA256_RE = re.compile(r"^[0-9a-fA-F]{64}$")
MAX_PACKAGE_BYTES = 64 * 1024 * 1024
MIN_SIGNATURE_BYTES = 64
MAX_SIGNATURE_BYTES = 1024
MAX_TAR_MEMBERS = 64
MAX_FILES = 32
MAX_EXTRACTED_BYTES = 64 * 1024 * 1024
DOWNLOAD_CHUNK = 64 * 1024
MAX_DOWNLOAD_SECONDS = 600
UPDATE_LOG_LIMIT = 256 * 1024
UPDATE_LOCK_NAME = "update.lock"
STAGING_DIR_NAME = "update"
UPDATE_LOG_NAME = "agent-update.log"
ROOT_DIR_NAME = "dlpsimple-agent"
DOWNLOAD_PATH = "/api/v1/device/update/package"

ALLOWED_FILES = frozenset({
    "VERSION",
    "dlpsimple_agent.py",
    "dlpsimple_update.py",
    "preload.c",
    "agent-install.sh",
    "systemd/dlpsimple-agent.service",
    "systemd/dlpsimple-agent-update.service",
    "systemd/dlpsimple-agent-update.timer",
})
ALLOWED_DIRS = frozenset({ROOT_DIR_NAME, ROOT_DIR_NAME + "/systemd"})
INSTALLED_FILES = (
    ("VERSION", 0o644),
    ("dlpsimple_agent.py", 0o644),
    ("dlpsimple_update.py", 0o644),
    ("preload.c", 0o644),
)
UNIT_NAMES = (
    "dlpsimple-agent.service",
    "dlpsimple-agent-update.service",
    "dlpsimple-agent-update.timer",
)


class UpdateError(Exception):
    pass


class UpdateBusy(UpdateError):
    pass


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise urllib.error.HTTPError(
            req.full_url, code, f"Перенаправление запрещено ({code})", headers, fp
        )


class SafeHttpClient(HttpClient):
    """HTTPS-only client that refuses redirects (used for update API and package download)."""

    def __init__(self, origins, ca_file=None, timeout=30.0, transport=None):
        base_transport = transport or self._safe_transport

        def checked_transport(method, url, data, headers, context):
            response = base_transport(method, url, data, headers, context)
            status = getattr(response, "status", 200)
            if 300 <= status < 400:
                close = getattr(response, "close", None)
                if close:
                    close()
                raise urllib.error.URLError("Перенаправления запрещены.")
            return response

        super().__init__(
            origins,
            ca_file=ca_file,
            timeout=timeout,
            transport=checked_transport,
        )

    def request(self, method, path, payload=None, token=None):
        if not all(origin.startswith("https://") for origin in self.origins):
            raise AgentError("Разрешён только HTTPS.")
        return super().request(method, path, payload=payload, token=token)

    def _safe_transport(self, method, url, data, headers, context):
        if not url.startswith("https://"):
            raise urllib.error.URLError("Разрешён только HTTPS.")
        opener = urllib.request.build_opener(
            _NoRedirect(), urllib.request.HTTPSHandler(context=context)
        )
        request = urllib.request.Request(url, data=data, method=method, headers=headers)
        return opener.open(request, timeout=self.timeout)


def _version_key(value: str) -> tuple[int, int, int]:
    if not isinstance(value, str) or not VERSION_RE.fullmatch(value):
        raise UpdateError(f"Некорректная версия: {value!r}")
    parts = value.split(".")
    return int(parts[0]), int(parts[1]), int(parts[2])


def _validate_download_url(value, version: str) -> str:
    if not isinstance(value, str) or not value or len(value) > 512:
        raise UpdateError("Некорректный адрес загрузки пакета.")
    parsed = urllib.parse.urlsplit(value)
    if parsed.scheme or parsed.netloc or parsed.fragment or parsed.username or parsed.password:
        raise UpdateError("Адрес загрузки должен быть относительным путём API.")
    if parsed.path != DOWNLOAD_PATH:
        raise UpdateError("Некорректный путь загрузки пакета.")
    if value != f"{DOWNLOAD_PATH}?version={version}":
        raise UpdateError("Адрес загрузки не соответствует версии пакета.")
    return value


def _validate_signature(value) -> bytes:
    if not isinstance(value, str) or not value or len(value) > 4096:
        raise UpdateError("Некорректная подпись пакета.")
    try:
        encoded = value.encode("ascii")
        decoded = base64.b64decode(encoded, validate=True)
    except (UnicodeEncodeError, binascii.Error, ValueError) as error:
        raise UpdateError("Подпись пакета не является корректным base64.") from error
    if not (MIN_SIGNATURE_BYTES <= len(decoded) <= MAX_SIGNATURE_BYTES):
        raise UpdateError("Неожиданная длина подписи пакета.")
    return decoded


def parse_plan(raw, current_version: str):
    """Validate an update plan. Returns normalized plan, or None when no update is needed."""
    _version_key(current_version)
    if raw is None:
        return None
    if not isinstance(raw, dict):
        raise UpdateError("Некорректный ответ сервера обновления.")
    version = raw.get("version")
    if not isinstance(version, str) or not VERSION_RE.fullmatch(version):
        raise UpdateError("Некорректная версия в плане обновления.")
    sha256 = raw.get("sha256")
    if not isinstance(sha256, str) or not SHA256_RE.fullmatch(sha256):
        raise UpdateError("Некорректная контрольная сумма в плане обновления.")
    size = raw.get("size")
    if isinstance(size, bool) or not isinstance(size, int) or not (1 <= size <= MAX_PACKAGE_BYTES):
        raise UpdateError("Некорректный размер пакета в плане обновления.")
    download_url = _validate_download_url(raw.get("downloadUrl"), version)
    signature = raw.get("signature")
    signature_bytes = _validate_signature(signature)
    if _version_key(version) <= _version_key(current_version):
        return None
    return {
        "version": version,
        "sha256": sha256.lower(),
        "size": size,
        "downloadUrl": download_url,
        "signature": signature,
        "signatureBytes": signature_bytes,
    }


def _resolve_executable(value) -> str | None:
    if not value:
        return None
    text = str(value)
    if os.path.sep in text:
        return text if os.path.isfile(text) and os.access(text, os.X_OK) else None
    return shutil.which(text)


def _download_attempt(client, plan, token, partial_path, max_bytes, max_seconds, clock):
    url = None
    headers = {
        "Accept": "application/octet-stream",
        "X-DLP-Request": "1",
        "X-DLP-Agent-Version": agent_mod.VERSION,
        "User-Agent": f"DLPsimple-Updater/{agent_mod.VERSION}",
        "Authorization": "Bearer " + token,
    }
    last_error = None
    for origin in client.origins:
        url = origin.rstrip("/") + plan["downloadUrl"]
        digest = hashlib.sha256()
        total = 0
        response = None
        try:
            if os.path.exists(partial_path):
                os.unlink(partial_path)
            response = client.transport("GET", url, None, dict(headers), client._context(url))
            status = getattr(response, "status", 200)
            if status >= 500:
                last_error = UpdateError(f"Сервер вернул HTTP {status}.")
                continue
            if status in (401, 403):
                raise UpdateError(f"Сервер отклонил загрузку: HTTP {status}.")
            if status != 200:
                raise UpdateError(f"Некорректный ответ загрузки: HTTP {status}.")
            deadline = clock() + max_seconds
            with open(partial_path, "wb") as handle:
                while True:
                    if clock() > deadline:
                        raise UpdateError("Превышено время загрузки пакета.")
                    chunk = response.read(DOWNLOAD_CHUNK)
                    if not chunk:
                        break
                    if not isinstance(chunk, (bytes, bytearray)):
                        raise UpdateError("Некорректные данные пакета.")
                    total += len(chunk)
                    if total > plan["size"] or total > max_bytes:
                        raise UpdateError("Размер пакета превышает заявленный.")
                    handle.write(chunk)
                    digest.update(chunk)
                handle.flush()
                os.fsync(handle.fileno())
            if total != plan["size"]:
                raise UpdateError("Размер загруженного пакета не совпадает с планом.")
            if digest.hexdigest() != plan["sha256"]:
                raise UpdateError("Контрольная сумма загруженного пакета не совпадает.")
            os.chmod(partial_path, 0o600)
            return partial_path
        except UpdateError:
            if os.path.exists(partial_path):
                try:
                    os.unlink(partial_path)
                except OSError:
                    pass
            raise
        except urllib.error.HTTPError as error:
            if error.code in (401, 403):
                raise UpdateError(f"Сервер отклонил загрузку: HTTP {error.code}.") from error
            if error.code >= 500:
                last_error = UpdateError(f"Сервер вернул HTTP {error.code}.")
                continue
            raise UpdateError(f"Некорректный ответ загрузки: HTTP {error.code}.") from error
        except (urllib.error.URLError, TimeoutError, ConnectionError, OSError) as error:
            last_error = error
            continue
        finally:
            if response is not None:
                close = getattr(response, "close", None)
                if close:
                    close()
    if isinstance(last_error, UpdateError):
        raise last_error
    raise UpdateError(
        f"Не удалось скачать пакет обновления ({type(last_error).__name__ if last_error else 'unknown'})."
    )


def download_package(client, plan, staging_dir, token, *, max_bytes=MAX_PACKAGE_BYTES,
                     max_seconds=MAX_DOWNLOAD_SECONDS, clock=time.monotonic) -> pathlib.Path:
    staging = pathlib.Path(staging_dir)
    staging.mkdir(parents=True, exist_ok=True, mode=0o700)
    try:
        os.chmod(staging, 0o700)
    except OSError:
        pass
    destination = staging / "package.tar.gz"
    partial = staging / "package.tar.gz.part"
    try:
        _download_attempt(client, plan, token, partial, max_bytes, max_seconds, clock)
        os.replace(partial, destination)
        return destination
    finally:
        if partial.exists():
            try:
                partial.unlink()
            except OSError:
                pass
        if not destination.exists() and partial.exists():
            try:
                partial.unlink()
            except OSError:
                pass


def verify_signature(package_path, signature, release_key_path, openssl="openssl") -> bool:
    key_path = pathlib.Path(release_key_path)
    if not key_path.is_file():
        raise UpdateError("Не найден публичный ключ подписи релиза.")
    openssl_exec = _resolve_executable(openssl)
    if not openssl_exec:
        raise UpdateError("Не найден openssl для проверки подписи.")
    signature_bytes = _validate_signature(signature) if isinstance(signature, str) else signature
    if not isinstance(signature_bytes, (bytes, bytearray)):
        raise UpdateError("Некорректная подпись пакета.")
    package = pathlib.Path(package_path)
    if not package.is_file():
        raise UpdateError("Пакет обновления не найден.")
    fd, signature_file = tempfile.mkstemp(dir=str(package.parent), prefix=".sig-", suffix=".bin")
    try:
        os.fchmod(fd, 0o600)
        with os.fdopen(fd, "wb") as handle:
            handle.write(bytes(signature_bytes))
            handle.flush()
        try:
            result = subprocess.run(
                [openssl_exec, "dgst", "-sha256", "-verify", str(key_path),
                 "-signature", signature_file, str(package)],
                capture_output=True, text=True, timeout=30,
            )
        except (OSError, subprocess.SubprocessError) as error:
            raise UpdateError(f"Не удалось выполнить проверку подписи: {type(error).__name__}.") from error
        if result.returncode != 0:
            raise UpdateError("Подпись пакета обновления не подтверждена.")
        return True
    finally:
        if os.path.exists(signature_file):
            try:
                os.unlink(signature_file)
            except OSError:
                pass


def _safe_member_path(name: str, is_dir: bool):
    if not isinstance(name, str) or not name or "\x00" in name or "\\" in name:
        raise UpdateError("Недопустимый путь в архиве обновления.")
    trimmed = name[:-1] if is_dir and name.endswith("/") else name
    if not trimmed or trimmed.startswith("/"):
        raise UpdateError("Абсолютный путь в архиве обновления запрещён.")
    segments = trimmed.split("/")
    if any(segment in ("", ".", "..") for segment in segments):
        raise UpdateError("Небезопасный путь в архиве обновления.")
    if segments[0] != ROOT_DIR_NAME:
        raise UpdateError("Архив обновления должен содержать один корневой каталог.")
    return "/".join(segments), segments


def safe_extract(package_path, destination, target_version: str) -> pathlib.Path:
    """Extract the agent package safely, validating manifest, VERSION and embedded agent version."""
    dest = pathlib.Path(destination)
    dest.mkdir(parents=True, exist_ok=True, mode=0o700)
    seen: set[str] = set()
    member_count = 0
    total_size = 0
    try:
        with tarfile.open(package_path, "r:gz") as archive:
            for member in archive:
                member_count += 1
                if member_count > MAX_TAR_MEMBERS:
                    raise UpdateError("Слишком много элементов в архиве обновления.")
                full_rel, segments = _safe_member_path(member.name, member.isdir())
                if member.isdir():
                    if full_rel not in ALLOWED_DIRS:
                        raise UpdateError(f"Лишний каталог в архиве обновления: {full_rel}")
                    continue
                if member.issym() or member.islnk():
                    raise UpdateError("Ссылки в архиве обновления запрещены.")
                if not member.isfile():
                    raise UpdateError("Специальные файлы в архиве обновления запрещены.")
                prefix = ROOT_DIR_NAME + "/"
                if not full_rel.startswith(prefix):
                    raise UpdateError("Недопустимый путь файла в архиве обновления.")
                rel = full_rel[len(prefix):]
                if rel not in ALLOWED_FILES:
                    raise UpdateError(f"Лишний файл в архиве обновления: {rel}")
                if rel in seen:
                    raise UpdateError("Дублирующийся файл в архиве обновления.")
                if len(seen) >= MAX_FILES:
                    raise UpdateError("Слишком много файлов в архиве обновления.")
                if member.size < 0 or total_size + member.size > MAX_EXTRACTED_BYTES:
                    raise UpdateError("Превышен допустимый размер распакованного архива.")
                source = archive.extractfile(member)
                if source is None:
                    raise UpdateError("Не удалось прочитать файл архива обновления.")
                target = dest.joinpath(*segments)
                target.parent.mkdir(parents=True, exist_ok=True)
                remaining = member.size
                with open(target, "wb") as handle:
                    while remaining > 0:
                        chunk = source.read(min(DOWNLOAD_CHUNK, remaining))
                        if not chunk:
                            raise UpdateError("Архив обновления повреждён.")
                        handle.write(chunk)
                        remaining -= len(chunk)
                os.chmod(target, 0o644)
                seen.add(rel)
                total_size += member.size
    except UpdateError:
        raise
    except (tarfile.TarError, OSError, EOFError) as error:
        raise UpdateError(f"Не удалось распаковать архив обновления: {type(error).__name__}.") from error
    missing = ALLOWED_FILES - seen
    if missing:
        raise UpdateError("В архиве обновления отсутствуют обязательные файлы.")
    root = dest / ROOT_DIR_NAME
    try:
        archive_version = (root / "VERSION").read_text("utf-8").strip()
    except OSError as error:
        raise UpdateError("Не удалось прочитать VERSION из пакета.") from error
    if archive_version != target_version:
        raise UpdateError("Версия пакета не совпадает с версией плана.")
    try:
        result = subprocess.run(
            [sys.executable or "/usr/bin/python3", str(root / "dlpsimple_agent.py"), "version"],
            capture_output=True, text=True, timeout=15, cwd=str(root),
        )
    except (OSError, subprocess.SubprocessError) as error:
        raise UpdateError("Не удалось проверить версию агента в пакете.") from error
    if result.returncode != 0 or result.stdout.strip() != target_version:
        raise UpdateError("Агент в пакете сообщает неожиданную версию.")
    return root


def write_update_log(state_dir, message: str, *, secret_values=(), limit=UPDATE_LOG_LIMIT):
    directory = pathlib.Path(state_dir)
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    text = str(message).replace("\r", " ").replace("\n", " ")
    text = re.sub(r"Bearer\s+[A-Za-z0-9._~+/=-]+", "Bearer ***", text)
    for secret in secret_values:
        if isinstance(secret, str) and secret:
            text = text.replace(secret, "***")
    line = f"{utc_now()} {text[:1000]}\n".encode("utf-8", "replace")
    path = directory / UPDATE_LOG_NAME
    try:
        if path.exists() and path.stat().st_size + len(line) > limit:
            rotated = path.with_name(path.name + ".1")
            try:
                os.replace(path, rotated)
            except OSError:
                with open(path, "wb"):
                    pass
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
        try:
            os.write(fd, line)
            os.fsync(fd)
        finally:
            os.close(fd)
        os.chmod(path, 0o600)
    except OSError:
        pass


def _atomic_write(path: pathlib.Path, data: bytes, mode: int):
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o755)
    fd, temporary = tempfile.mkstemp(dir=str(path.parent), prefix=f".{path.name}.", text=False)
    try:
        os.fchmod(fd, mode)
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            try:
                os.unlink(temporary)
            except OSError:
                pass


def _acquire_lock(state_dir):
    directory = pathlib.Path(state_dir)
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    path = directory / UPDATE_LOCK_NAME
    fd = os.open(str(path), os.O_CREAT | os.O_RDWR, 0o600)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except (BlockingIOError, OSError):
        os.close(fd)
        return None
    return fd


def _run_systemctl(systemctl, arguments, runner=None):
    command = [str(systemctl)] + list(arguments)
    try:
        if runner is not None:
            return runner(command, capture_output=True, text=True, timeout=30)
        return subprocess.run(command, capture_output=True, text=True, timeout=30)
    except (OSError, subprocess.SubprocessError) as error:
        raise UpdateError(f"Не удалось выполнить systemctl: {type(error).__name__}.") from error


def _unit_missing(result) -> bool:
    text = ((getattr(result, "stdout", "") or "") + " " + (getattr(result, "stderr", "") or "")).lower()
    return any(marker in text for marker in (
        "not loaded", "not found", "no such file", "does not exist", "not-found",
    ))


def _result_text(result) -> str:
    text = ((getattr(result, "stdout", "") or "") + " " + (getattr(result, "stderr", "") or "")).strip()
    return text.replace("\n", " ")[:200]


def _installed_version_matches(opt_dir, target_version: str) -> bool:
    script = pathlib.Path(opt_dir) / "dlpsimple_agent.py"
    if not script.is_file():
        return False
    try:
        result = subprocess.run(
            [sys.executable or "/usr/bin/python3", str(script), "version"],
            capture_output=True, text=True, timeout=15,
        )
    except (OSError, subprocess.SubprocessError):
        return False
    return result.returncode == 0 and result.stdout.strip() == target_version


def _apply_update_locked(package_dir, target_version, *, root, state_dir, systemctl,
                         compiler, runner, secret_values=()):
    root_path = pathlib.Path(root)
    package = pathlib.Path(package_dir)
    if not package.is_dir():
        raise UpdateError("Распакованный пакет обновления не найден.")
    for rel in ALLOWED_FILES:
        if not (package / rel).is_file() or (package / rel).is_symlink():
            raise UpdateError(f"В пакете обновления отсутствует файл: {rel}")
    try:
        package_version = (package / "VERSION").read_text("utf-8").strip()
    except OSError as error:
        raise UpdateError("Не удалось прочитать VERSION пакета.") from error
    if package_version != target_version:
        raise UpdateError("Версия пакета не совпадает с целевой.")

    opt_dir = root_path / "opt" / "dlpsimple"
    old_dir = root_path / "opt" / "dlpsimple.old"
    systemd_dir = root_path / "etc" / "systemd" / "system"
    preload_dir = root_path / "usr" / "local" / "lib" / "dlpsimple"
    preload_lib = preload_dir / "libdlp_preload.so"
    preload_backup = preload_lib.with_name(preload_lib.name + ".old")
    new_dir = opt_dir.parent / f".dlpsimple-new-{os.getpid()}"

    state_path = pathlib.Path(state_dir)

    # Recover an interrupted swap and drop stale temporary directories.
    if not opt_dir.exists() and old_dir.exists():
        opt_dir.parent.mkdir(parents=True, exist_ok=True)
        os.replace(old_dir, opt_dir)
    opt_dir.parent.mkdir(parents=True, exist_ok=True, mode=0o755)
    for stale in opt_dir.parent.glob(".dlpsimple-new-*"):
        if stale != new_dir:
            shutil.rmtree(stale, ignore_errors=True)
    if new_dir.exists():
        shutil.rmtree(new_dir, ignore_errors=True)

    preload_temp = None
    preload_changed = True
    try:
        old_preload = (opt_dir / "preload.c").read_bytes() if (opt_dir / "preload.c").is_file() else None
        new_preload = (package / "preload.c").read_bytes()
        preload_changed = old_preload != new_preload
        for rel, mode in INSTALLED_FILES:
            target = new_dir / rel
            target.parent.mkdir(parents=True, exist_ok=True, mode=0o755)
            _atomic_write(target, (package / rel).read_bytes(), mode)
        os.chmod(new_dir, 0o755)
    except Exception:
        shutil.rmtree(new_dir, ignore_errors=True)
        raise

    if preload_changed:
        compiler_exec = _resolve_executable(compiler)
        if compiler_exec:
            try:
                preload_dir.mkdir(parents=True, exist_ok=True, mode=0o755)
                for stale in preload_dir.glob(".libdlp_preload.so.tmp-*"):
                    try:
                        stale.unlink()
                    except OSError:
                        pass
                candidate = preload_dir / f".libdlp_preload.so.tmp-{os.getpid()}"
                if candidate.exists():
                    candidate.unlink()
                result = subprocess.run(
                    [compiler_exec, "-shared", "-fPIC", "-O2", "-o", str(candidate),
                     str(package / "preload.c"), "-ldl"],
                    capture_output=True, text=True, timeout=60,
                )
                if result.returncode == 0 and candidate.is_file():
                    os.chmod(candidate, 0o755)
                    preload_temp = candidate
                else:
                    if candidate.exists():
                        candidate.unlink()
                    write_update_log(state_path, "предупреждение: не удалось собрать preload; старая библиотека сохранена",
                                     secret_values=secret_values)
            except (OSError, subprocess.SubprocessError):
                write_update_log(state_path, "предупреждение: не удалось собрать preload; старая библиотека сохранена",
                                 secret_values=secret_values)
        else:
            write_update_log(state_path, "предупреждение: cc недоступен; preload.c обновлён, старая библиотека сохранена",
                             secret_values=secret_values)

    unit_backups = {}
    for name in UNIT_NAMES:
        path = systemd_dir / name
        if path.exists():
            unit_backups[name] = (path.read_bytes(), stat.S_IMODE(path.stat().st_mode))
        else:
            unit_backups[name] = None

    opt_swapped = False
    old_opt_saved = False
    preload_installed = False
    preload_backup_moved = False
    units_written = []
    service_stopped = False

    try:
        stop_result = _run_systemctl(systemctl, ["stop", "dlpsimple-agent.service"], runner)
        if stop_result.returncode != 0 and not _unit_missing(stop_result):
            raise UpdateError("Не удалось остановить службу агента: " + _result_text(stop_result))
        service_stopped = True

        if old_dir.exists():
            shutil.rmtree(old_dir)
        if opt_dir.exists():
            os.replace(opt_dir, old_dir)
            old_opt_saved = True
        os.replace(new_dir, opt_dir)
        opt_swapped = True

        if preload_temp is not None and preload_temp.exists():
            if preload_backup.exists():
                preload_backup.unlink()
            if preload_lib.exists():
                os.replace(preload_lib, preload_backup)
                preload_backup_moved = True
            os.replace(preload_temp, preload_lib)
            preload_temp = None
            preload_installed = True

        for name in UNIT_NAMES:
            content = (package / "systemd" / name).read_bytes()
            _atomic_write(systemd_dir / name, content, 0o644)
            units_written.append(name)

        result = _run_systemctl(systemctl, ["daemon-reload"], runner)
        if result.returncode != 0:
            raise UpdateError("systemctl daemon-reload завершился с ошибкой: " + _result_text(result))

        result = _run_systemctl(systemctl, ["start", "dlpsimple-agent.service"], runner)
        if result.returncode != 0:
            raise UpdateError("Не удалось запустить службу агента: " + _result_text(result))

        result = _run_systemctl(systemctl, ["is-active", "dlpsimple-agent.service"], runner)
        if result.returncode != 0 or (getattr(result, "stdout", "") or "").strip() != "active":
            raise UpdateError("Служба агента не активна после запуска.")

        if not _installed_version_matches(opt_dir, target_version):
            raise UpdateError("Установленный агент сообщает неожиданную версию.")

        shutil.rmtree(old_dir, ignore_errors=True)
        if preload_backup.exists():
            try:
                preload_backup.unlink()
            except OSError:
                pass
        shutil.rmtree(state_path / STAGING_DIR_NAME, ignore_errors=True)
        write_update_log(state_path, f"обновление до версии {target_version} выполнено",
                         secret_values=secret_values)
        return target_version
    except Exception as error:
        rollback_errors = []
        try:
            if preload_installed and preload_lib.exists():
                preload_lib.unlink()
            elif preload_temp is not None and preload_temp.exists():
                preload_temp.unlink()
            if preload_backup_moved and preload_backup.exists() and not preload_lib.exists():
                os.replace(preload_backup, preload_lib)
        except OSError as rollback_error:
            rollback_errors.append(str(rollback_error))

        try:
            if opt_swapped and old_opt_saved and old_dir.exists():
                if opt_dir.exists():
                    shutil.rmtree(opt_dir, ignore_errors=True)
                os.replace(old_dir, opt_dir)
            elif old_opt_saved and old_dir.exists() and not opt_dir.exists():
                os.replace(old_dir, opt_dir)
            if new_dir.exists():
                shutil.rmtree(new_dir, ignore_errors=True)
        except OSError as rollback_error:
            rollback_errors.append(str(rollback_error))

        try:
            for name in units_written:
                target = systemd_dir / name
                backup = unit_backups.get(name)
                if backup is None:
                    if target.exists():
                        target.unlink()
                else:
                    data, mode = backup
                    _atomic_write(target, data, mode)
            if units_written:
                _run_systemctl(systemctl, ["daemon-reload"], runner)
        except Exception as rollback_error:
            rollback_errors.append(str(rollback_error))

        if service_stopped or opt_swapped:
            try:
                _run_systemctl(systemctl, ["start", "dlpsimple-agent.service"], runner)
            except Exception as rollback_error:
                rollback_errors.append(str(rollback_error))

        if preload_backup.exists() and preload_lib.exists() and not preload_backup_moved:
            try:
                preload_backup.unlink()
            except OSError:
                pass
        shutil.rmtree(state_path / STAGING_DIR_NAME, ignore_errors=True)
        message = str(error).replace("\n", " ")[:500]
        if rollback_errors:
            message += "; откат с замечаниями: " + "; ".join(rollback_errors)[:300]
        write_update_log(state_path, f"ошибка обновления до {target_version}: {message}; откат выполнен",
                         secret_values=secret_values)
        raise UpdateError(str(error)) from error


def apply_update(package_dir, target_version: str, *, root="/", state_dir,
                 systemctl="systemctl", compiler="cc", runner=None, secret_values=()):
    lock_fd = _acquire_lock(state_dir)
    if lock_fd is None:
        raise UpdateBusy("Обновление уже выполняется.")
    try:
        return _apply_update_locked(
            package_dir, target_version, root=root, state_dir=state_dir,
            systemctl=systemctl, compiler=compiler, runner=runner,
            secret_values=secret_values,
        )
    finally:
        os.close(lock_fd)


def _resolve_under_root(root: pathlib.Path, value: str) -> pathlib.Path:
    path = pathlib.Path(value)
    if root == pathlib.Path("/"):
        return path
    try:
        path.relative_to(root)
        return path
    except ValueError:
        return root / str(path).lstrip("/")


def _read_device_token(state_dir: pathlib.Path) -> str | None:
    credentials_path = state_dir / "credentials.json"
    if not credentials_path.is_file():
        return None
    try:
        info = credentials_path.stat()
    except OSError:
        return None
    if stat.S_IMODE(info.st_mode) & 0o077:
        raise UpdateError("Некорректные права доступа credentials.json (ожидается 0600).")
    try:
        credentials = json.loads(credentials_path.read_text("utf-8"))
    except (OSError, ValueError):
        raise UpdateError("Не удалось прочитать credentials.json.")
    if not isinstance(credentials, dict):
        raise UpdateError("Некорректный формат credentials.json.")
    token = credentials.get("deviceToken")
    return token if isinstance(token, str) and token else None


def run_update(config_path, *, root="/", release_key=None, state_dir=None,
               systemctl="systemctl", compiler="cc", openssl="openssl",
               runner=None, transport=None, current_version=None,
               is_linux=None) -> int:
    root_path = pathlib.Path(root)
    if is_linux is None:
        is_linux = platform.system() == "Linux"
    if not is_linux:
        return 0

    config = load_config(str(config_path))
    if state_dir is not None:
        explicit_state = pathlib.Path(state_dir)
        state_path = explicit_state if explicit_state.is_absolute() else root_path / explicit_state
    else:
        configured_state_dir = config.get("stateDir") or "/var/lib/dlpsimple"
        state_path = _resolve_under_root(root_path, str(configured_state_dir))
    token = _read_device_token(state_path)
    if not token:
        return 0

    origins = []
    primary = config.get("serverUrl") or ""
    if isinstance(primary, str) and primary:
        origins.append(primary.rstrip("/"))
    backups = [item.rstrip("/") for item in (config.get("backupServers") or [])
               if isinstance(item, str) and item.strip()]
    origins.extend(backups)
    if not origins:
        raise UpdateError("Не задан адрес сервера.")
    if not all(origin.startswith("https://") for origin in origins):
        raise UpdateError("Допускаются только HTTPS-адреса сервера.")

    ca_file = config.get("caFile") or None
    if ca_file:
        ca_file = str(_resolve_under_root(root_path, ca_file))
    client = SafeHttpClient(origins, ca_file=ca_file, timeout=15, transport=transport)
    response = client.request("GET", "/api/v1/device/update", token=token)
    version = current_version or agent_mod.VERSION
    plan = parse_plan(response, version)
    if plan is None:
        return 0

    # Keep state directory permissions consistent with StateStore; do not touch queue/credentials.
    StateStore(str(state_path))

    if release_key is None:
        release_path = root_path / "etc" / "dlpsimple" / "release-public.pem"
    else:
        release_path = pathlib.Path(release_key)

    lock_fd = _acquire_lock(state_path)
    if lock_fd is None:
        return 0
    staging = state_path / STAGING_DIR_NAME
    try:
        shutil.rmtree(staging, ignore_errors=True)
        staging.mkdir(parents=True, exist_ok=True, mode=0o700)
        try:
            os.chmod(staging, 0o700)
        except OSError:
            pass
        download_client = SafeHttpClient(origins, ca_file=ca_file, timeout=30, transport=transport)
        package_path = download_package(download_client, plan, staging, token)
        verify_signature(package_path, plan["signatureBytes"], release_path, openssl=openssl)
        extracted_root = safe_extract(package_path, staging / "extracted", plan["version"])
        _apply_update_locked(
            extracted_root, plan["version"], root=root_path, state_dir=state_path,
            systemctl=systemctl, compiler=compiler, runner=runner,
            secret_values=(token,),
        )
        print(f"Агент обновлён до версии {plan['version']}.")
        return 0
    except UpdateBusy:
        return 0
    except (UpdateError, AgentError) as error:
        message = str(error).replace("\n", " ")[:500]
        write_update_log(state_path, f"ошибка обновления: {message}", secret_values=(token,))
        print(f"Ошибка обновления: {error}", file=sys.stderr)
        return 1
    finally:
        shutil.rmtree(staging, ignore_errors=True)
        os.close(lock_fd)


def main(argv=None):
    parser = argparse.ArgumentParser(prog="dlpsimple_update")
    parser.add_argument("--config", default="/etc/dlpsimple/agent.json")
    parser.add_argument("--release-key")
    parser.add_argument("--root", default="/")
    parser.add_argument("--systemctl", default="systemctl")
    parser.add_argument("--compiler", default="cc")
    parser.add_argument("--openssl", default="openssl")
    options = parser.parse_args(argv)

    root_path = pathlib.Path(options.root)
    config_path = pathlib.Path(options.config)
    if root_path != pathlib.Path("/"):
        if not config_path.is_absolute():
            config_path = root_path / config_path
        else:
            mapped = _resolve_under_root(root_path, str(config_path))
            if mapped.exists() or not config_path.exists():
                config_path = mapped
    release_key = options.release_key
    try:
        return run_update(
            config_path, root=root_path, release_key=release_key,
            systemctl=options.systemctl, compiler=options.compiler,
            openssl=options.openssl,
        )
    except (UpdateError, AgentError) as error:
        print(f"Ошибка обновления: {error}", file=sys.stderr)
        return 1
    except Exception as error:
        print(f"Ошибка обновления: {type(error).__name__}: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
