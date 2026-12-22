#!/usr/bin/env python3
"""DLPsimple Unix agent for Linux and macOS (standard library only)."""
from __future__ import annotations

import argparse
import glob
import json
import os
import pathlib
import platform
import pwd
import re
import shutil
import signal
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid

VERSION_PATTERN = re.compile(r"^\d+\.\d+\.\d+$")


def _load_version() -> str:
    script = pathlib.Path(__file__).resolve()
    candidates = (script.parent / "VERSION", script.parents[2] / "VERSION")
    for candidate in candidates:
        if not candidate.is_file():
            continue
        try:
            value = candidate.read_text("utf-8").strip()
        except OSError:
            continue
        if VERSION_PATTERN.fullmatch(value):
            return value
        raise RuntimeError(f"Некорректная версия в {candidate}")
    return "0.0.0"


VERSION = _load_version()
MAX_QUEUE = 5000
MAX_BATCH = 100


def utc_now() -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


class AgentError(Exception):
    pass


class HttpError(AgentError):
    def __init__(self, status: int, body: str):
        super().__init__(f"HTTP {status}: {body[:200]}")
        self.status = status
        self.body = body


class HttpClient:
    """HTTPS client with primary and backup origins; fails over only on transport/5xx errors."""

    def __init__(self, origins: list[str], ca_file: str | None = None, timeout: float = 15.0,
                 transport=None):
        self.origins = [origin.rstrip("/") for origin in origins if origin]
        if not self.origins:
            raise AgentError("Не задан адрес сервера.")
        self.ca_file = ca_file or None
        self.timeout = timeout
        self.transport = transport or self._default_transport
        self.active_origin: str | None = None

    def _context(self, url: str):
        if not url.startswith("https://"):
            return None
        if self.ca_file:
            return ssl.create_default_context(cafile=self.ca_file)
        return ssl.create_default_context()

    def _default_transport(self, method, url, data, headers, context):
        request = urllib.request.Request(url, data=data, method=method, headers=headers)
        return urllib.request.urlopen(request, timeout=self.timeout, context=context)

    def request(self, method: str, path: str, payload=None, token: str | None = None):
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
        headers = {"Accept": "application/json", "X-DLP-Request": "1",
                   "X-DLP-Agent-Version": VERSION, "User-Agent": f"DLPsimple-Unix/{VERSION}"}
        if data is not None:
            headers["Content-Type"] = "application/json"
        if token:
            headers["Authorization"] = "Bearer " + token
        last_error: Exception | None = None
        for origin in self.origins:
            try:
                response = self.transport(method, origin + path, data, dict(headers), self._context(origin + path))
                try:
                    status = getattr(response, "status", 200)
                    body = response.read()
                finally:
                    close = getattr(response, "close", None)
                    if close:
                        close()
                if status >= 500:
                    last_error = HttpError(status, body.decode("utf-8", "replace"))
                    continue
                if status >= 400:
                    raise HttpError(status, body.decode("utf-8", "replace"))
                if status == 204 or not body:
                    self.active_origin = origin
                    return None
                self.active_origin = origin
                return json.loads(body.decode("utf-8"))
            except urllib.error.HTTPError as error:
                body = error.read().decode("utf-8", "replace") if hasattr(error, "read") else ""
                if error.code in (401, 403):
                    raise HttpError(error.code, body) from error
                if error.code >= 500:
                    last_error = HttpError(error.code, body)
                    continue
                raise HttpError(error.code, body) from error
            except (urllib.error.URLError, TimeoutError, ConnectionError, ssl.SSLError, OSError) as error:
                last_error = error
                continue
        raise AgentError(f"Сервер недоступен ({type(last_error).__name__ if last_error else 'unknown'}).")


class StateStore:
    def __init__(self, directory: str):
        self.directory = pathlib.Path(directory)
        self.directory.mkdir(parents=True, exist_ok=True)
        try:
            os.chmod(self.directory, 0o700)
        except OSError:
            pass
        self.queue_path = self.directory / "queue.jsonl"
        self.credentials_path = self.directory / "credentials.json"
        self.policy_path = self.directory / "policy.json"
        self.log_path = self.directory / "agent.log"

    def _read_json(self, path: pathlib.Path):
        try:
            return json.loads(path.read_text("utf-8"))
        except (OSError, ValueError):
            return None

    def _write_json(self, path: pathlib.Path, value):
        fd, temporary = tempfile.mkstemp(dir=str(self.directory), prefix=".tmp-", text=True)
        try:
            os.fchmod(fd, 0o600)
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                json.dump(value, handle, ensure_ascii=False, indent=1)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temporary, path)
        finally:
            if os.path.exists(temporary):
                os.unlink(temporary)

    def read_credentials(self):
        return self._read_json(self.credentials_path)

    def write_credentials(self, credentials):
        self._write_json(self.credentials_path, credentials)

    def read_policy(self):
        return self._read_json(self.policy_path)

    def write_policy(self, policy):
        self._write_json(self.policy_path, policy)

    def pending_events(self) -> list[dict]:
        events = []
        if not self.queue_path.exists():
            return events
        try:
            with self.queue_path.open("r", encoding="utf-8") as handle:
                for line in handle:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        item = json.loads(line)
                    except ValueError:
                        continue
                    if isinstance(item, dict) and item.get("id"):
                        events.append(item)
        except OSError:
            return []
        return events[-MAX_QUEUE:]

    def save_queue(self, events: list[dict]):
        fd, temporary = tempfile.mkstemp(dir=str(self.directory), prefix=".queue-", text=True)
        try:
            os.fchmod(fd, 0o600)
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                for item in events[-MAX_QUEUE:]:
                    handle.write(json.dumps(item, ensure_ascii=False, separators=(",", ":")) + "\n")
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temporary, self.queue_path)
        finally:
            if os.path.exists(temporary):
                os.unlink(temporary)

    def append_events(self, events: list[dict]):
        if not events:
            return
        combined = self.pending_events() + list(events)
        self.save_queue(combined)

    def log(self, message: str):
        line = f"{utc_now()} {message.replace(chr(10), ' ')[:1000]}\n"
        try:
            with self.log_path.open("a", encoding="utf-8") as handle:
                handle.write(line)
            if self.log_path.exists() and self.log_path.stat().st_size > 2 * 1024 * 1024:
                rotated = self.log_path.with_suffix(".log.1")
                os.replace(self.log_path, rotated)
        except OSError:
            pass


class UnixPolicy:
    def __init__(self, raw: dict | None):
        raw = raw if isinstance(raw, dict) else {}
        self.raw = raw
        self.version = int(raw.get("version") or 0)
        self.enabled = raw.get("enabled") is True
        self.categories = {item for item in (raw.get("categories") or []) if isinstance(item, str)}
        self.applications = [item for item in (raw.get("applications") or []) if isinstance(item, str)]
        self.excluded = {item.lower() for item in (raw.get("unixExcludedApplications") or []) if isinstance(item, str)}
        self.content_fields = {item for item in (raw.get("contentFields") or []) if isinstance(item, str)}
        self.file_scopes = []
        for value in raw.get("unixPaths") or []:
            if isinstance(value, str) and "|" in value:
                scope_id, root = value.split("|", 1)
                if scope_id and root.startswith("/"):
                    self.file_scopes.append((scope_id, os.path.normpath(root)))
        self.file_scopes.sort(key=lambda item: len(item[1]), reverse=True)
        self.log_paths = [os.path.normpath(item) for item in (raw.get("unixLogPaths") or [])
                          if isinstance(item, str) and item.startswith("/")]

    def allows(self, category: str) -> bool:
        return self.enabled and category in self.categories

    def allows_application(self, application: str, wm_class: str = "") -> bool:
        names = [application.lower(), wm_class.lower()]
        if any(name in self.excluded for name in names if name):
            return False
        if not self.applications or "*" in self.applications:
            return True
        allowed = {item.lower() for item in self.applications}
        return any(name in allowed for name in names if name)

    def match_path(self, path: str):
        try:
            normalized = os.path.normpath(os.path.abspath(path))
        except (OSError, ValueError):
            return None
        for scope_id, root in self.file_scopes:
            if normalized == root:
                return scope_id, ""
            prefix = root if root.endswith(os.sep) else root + os.sep
            if normalized.startswith(prefix):
                relative = normalized[len(prefix):].replace(os.sep, "/")
                if relative and ".." not in relative.split("/"):
                    return scope_id, relative
        return None


def parse_json_transport_fixture(response, status=200):
    class Response:
        def __init__(self):
            self.status = status
            self._body = json.dumps(response).encode() if response is not None else b""

        def read(self):
            return self._body

        def close(self):
            pass
    return Response()


class TailFile:
    """Incrementally reads appended lines; optionally starts at current end."""

    def __init__(self, path: str, tail_existing: bool = True):
        self.path = path
        self.offset: int | None = None if tail_existing else 0
        self.inode = None

    def read_lines(self) -> list[str]:
        try:
            info = os.stat(self.path)
        except OSError:
            self.offset = None
            self.inode = None
            return []
        if self.offset is None:
            self.offset = info.st_size
            self.inode = info.st_ino
            return []
        if self.inode != info.st_ino or info.st_size < self.offset:
            self.offset = 0
            self.inode = info.st_ino
        try:
            with open(self.path, "rb") as handle:
                handle.seek(self.offset)
                data = handle.read(256 * 1024)
                self.offset = handle.tell()
        except OSError:
            return []
        if not data:
            return []
        return [line.rstrip("\r") for line in data.decode("utf-8", "replace").split("\n") if line.strip()]


def safe_line(value: str, limit: int) -> str:
    cleaned = "".join(ch if ch == "\t" or ord(ch) >= 32 else " " for ch in value)
    return cleaned.strip()[:limit]


class Agent:
    def __init__(self, config: dict, config_path: str | None = None):
        self.config = dict(config)
        self.config_path = config_path
        self.platform_name = "macos" if sys.platform == "darwin" else "linux"
        self.prefix = "macos-" if self.platform_name == "macos" else "linux-"
        self.state = StateStore(config.get("stateDir") or "/var/lib/dlpsimple")
        self.account = self._current_user()
        self.session = str(os.getsid(0)) if hasattr(os, "getsid") else str(os.getpid())
        self.hostname = socket.gethostname() or "unix-host"
        self.http = self._make_http()
        self.statuses: dict[str, str] = {}
        self.collectors = []
        self.running = True
        self._setup_collectors()

    def _current_user(self) -> str:
        try:
            return pwd.getpwuid(os.geteuid()).pw_name
        except (KeyError, OSError):
            return os.environ.get("USER") or str(os.geteuid())

    def _origins(self) -> list[str]:
        primary = self.config.get("serverUrl") or ""
        backups = [item for item in (self.config.get("backupServers") or []) if isinstance(item, str)]
        return [primary] + backups if primary else backups

    def _make_http(self) -> HttpClient:
        return HttpClient(self._origins(), self.config.get("caFile"))

    def refresh_http(self):
        self.http = self._make_http()

    def enroll(self):
        token = self.config.get("enrollmentToken")
        if not token:
            if self.state.read_credentials():
                return
            raise AgentError("Нет ключа регистрации enrollmentToken.")
        response = self.http.request("POST", "/api/v1/enroll", {
            "token": token, "hostname": self.hostname,
            "os": f"{platform.system()} {platform.release()}",
            "version": VERSION, "platform": self.platform_name,
        })
        if not isinstance(response, dict) or not response.get("deviceToken"):
            raise AgentError("Сервер не вернул токен устройства.")
        self.state.write_credentials({"deviceId": response["deviceId"], "deviceToken": response["deviceToken"]})
        self.config.pop("enrollmentToken", None)
        if self.config_path:
            save_config(self.config_path, self.config)
        self.state.log(f"enrolled device={response['deviceId']}")

    def credentials(self):
        credentials = self.state.read_credentials()
        if not credentials:
            raise AgentError("Устройство не зарегистрировано.")
        return credentials

    def fetch_policy(self) -> UnixPolicy:
        token = self.credentials()["deviceToken"]
        response = self.http.request("GET", "/api/v1/device/policy", token=token)
        self.state.write_policy(response)
        return UnixPolicy(response)

    def _event(self, category: str, source: str, action: str, context: dict, account: str | None = None,
                result: str = "observed") -> dict:
        return {
            "id": str(uuid.uuid4()), "occurredAt": utc_now(), "category": category, "source": source,
            "account": account or self.account, "session": self.session, "action": action,
            "result": result, "context": context,
        }

    def _setup_collectors(self):
        self.collectors = []
        if self.platform_name == "linux":
            preload_log = self.config.get("preloadLog") or "/var/run/dlpsimple/preload.log"
            if self.config.get("preloadEnabled", True):
                self.collectors.append(PreloadCollector(preload_log))
            if self.config.get("filePollEnabled", not self.config.get("preloadEnabled", True)):
                self.collectors.append(PathPollCollector())
            self.collectors.append(WindowCollector("linux", self.config.get("xprop") or shutil.which("xprop")))
        else:
            self.collectors.append(PathPollCollector())
            self.collectors.append(WindowCollector("macos", shutil.which("osascript")))
        self.collectors.append(LogFileCollector())
        self.collectors.append(TtyHistoryCollector(self.config.get("ttyHistoryFiles")))
        clipboard = shutil.which("xclip") if self.platform_name == "linux" else shutil.which("pbpaste")
        if clipboard:
            self.collectors.append(ClipboardCollector(self.platform_name, clipboard))
        self.collectors.append(SessionCollector())

    def poll(self, policy: UnixPolicy) -> list[dict]:
        events: list[dict] = []
        for collector in self.collectors:
            try:
                produced = collector.poll(policy, self)
                self.statuses[collector.source] = collector.status
                if isinstance(produced, list):
                    events.extend(produced)
            except Exception as error:  # collectors must not stop the loop
                self.statuses[collector.source] = "collector-error"
                self.state.log(f"collector {collector.source}: {type(error).__name__}: {error}")
        return events

    def flush_queue(self):
        events = self.state.pending_events()
        if not events:
            return 0
        token = self.credentials()["deviceToken"]
        sent = 0
        while events:
            batch = events[:MAX_BATCH]
            try:
                response = self.http.request("POST", "/api/v1/device/events", {"events": batch}, token=token)
            except HttpError as error:
                if error.status in (401, 403):
                    self.state.log("registration rejected while sending events")
                    return sent
                raise
            accepted = int((response or {}).get("accepted", 0))
            discarded = int((response or {}).get("discarded", 0))
            duplicates = int((response or {}).get("duplicates", 0))
            if accepted + discarded + duplicates < len(batch):
                self.state.log(f"partial event response: {response}")
            events = events[len(batch):]
            self.state.save_queue(events)
            sent += len(batch)
        return sent

    def heartbeat(self, policy: UnixPolicy, fault: str = ""):
        token = self.credentials()["deviceToken"]
        payload = {
            "version": VERSION, "policyVersion": policy.version,
            "queueDepth": len(self.state.pending_events()), "error": fault[:240] or "",
            "sourceStatus": dict(self.statuses), "activeAccount": self.account,
            "hostname": self.hostname,
        }
        try:
            self.http.request("POST", "/api/v1/device/heartbeat", payload, token=token)
        except HttpError as error:
            if error.status in (401, 403):
                raise
            raise

    def run_once(self) -> UnixPolicy:
        if not self.state.read_credentials():
            self.enroll()
        policy = self.fetch_policy()
        fault = ""
        if policy.enabled:
            new_events = self.poll(policy)
            if new_events:
                self.state.append_events(new_events)
        else:
            self.statuses = {}
        try:
            self.flush_queue()
        except AgentError as error:
            fault = str(error)[:200]
        self.heartbeat(policy, fault)
        return policy

    def run_forever(self, interval: float):
        interval = max(0.5, min(60.0, interval))
        last_version = None
        while self.running:
            started = time.monotonic()
            try:
                policy = self.run_once()
                if last_version != policy.version:
                    self.state.log(f"policy version={policy.version} enabled={policy.enabled}")
                    last_version = policy.version
            except AgentError as error:
                self.state.log(str(error))
                time.sleep(min(10.0, interval * 2))
                continue
            except Exception as error:
                self.state.log(f"loop error {type(error).__name__}: {error}")
            delay = interval - (time.monotonic() - started)
            if delay > 0:
                time.sleep(delay)


def save_config(path: str, config: dict):
    directory = os.path.dirname(os.path.abspath(path))
    os.makedirs(directory, mode=0o700, exist_ok=True)
    fd, temporary = tempfile.mkstemp(dir=directory, prefix=".agent-", text=True)
    try:
        os.fchmod(fd, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(config, handle, ensure_ascii=False, indent=1)
            handle.write("\n")
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def load_config(path: str) -> dict:
    try:
        with open(path, "r", encoding="utf-8") as handle:
            value = json.load(handle)
    except (OSError, ValueError) as error:
        raise AgentError(f"Не удалось прочитать конфигурацию {path}: {error}")
    if not isinstance(value, dict):
        raise AgentError("Конфигурация должна быть JSON-объектом.")
    return value


class Collector:
    source = ""
    category = ""

    def __init__(self):
        self.status = "ready"

    def poll(self, policy: UnixPolicy, agent: Agent):
        return []


class PreloadCollector(Collector):
    def __init__(self, path: str):
        super().__init__()
        self.source = "linux-preload"
        self.category = "file"
        self.tail = TailFile(path, tail_existing=False)
        self.seen = False

    def poll(self, policy, agent):
        if not policy.allows("file"):
            self.status = "disabled"
            return []
        self.status = "ready"
        events = []
        for line in self.tail.read_lines()[:50]:
            try:
                item = json.loads(line)
            except ValueError:
                continue
            if not isinstance(item, dict):
                continue
            path = item.get("path")
            if not isinstance(path, str):
                continue
            match = policy.match_path(path)
            if not match:
                continue
            scope_id, relative = match
            if not relative or any(part in (".", "..") for part in relative.split("/")):
                continue
            action = item.get("action")
            mapped = {
                "opened": "file-opened", "created": "file-created", "written": "file-written",
                "changed": "file-changed", "deleted": "file-deleted", "renamed": "file-renamed",
            }.get(action)
            if not mapped:
                continue
            context = {"scopeId": scope_id, "relativePath": relative, "policyVersion": str(policy.version)}
            app = item.get("application")
            if isinstance(app, str) and re.match(r"^[A-Za-z0-9_][A-Za-z0-9 ._+-]{0,159}$", app):
                context["application"] = app
            if mapped == "file-renamed" and isinstance(item.get("oldPath"), str):
                previous = policy.match_path(item["oldPath"])
                if previous and previous[0] == scope_id and previous[1]:
                    context["previousPath"] = previous[1]
            account = None
            uid = item.get("uid")
            if isinstance(uid, int):
                try:
                    account = pwd.getpwuid(uid).pw_name
                except (KeyError, OSError):
                    account = None
            events.append(agent._event("file", self.source, mapped, context, account=account))
        return events


class PathPollCollector(Collector):
    def __init__(self):
        super().__init__()
        self.snapshots: dict[str, dict[str, tuple[int, int]]] = {}

    def poll(self, policy, agent):
        if not policy.allows("file"):
            self.status = "disabled"
            self.snapshots.clear()
            return []
        source = agent.prefix + "file"
        self.source = source
        self.category = "file"
        events = []
        current_roots = {root for _, root in policy.file_scopes}
        for root in list(self.snapshots):
            if root not in current_roots:
                self.snapshots.pop(root, None)
        emitted = 0
        for scope_id, root in policy.file_scopes:
            current: dict[str, tuple[int, int]] = {}
            base = self.snapshots.get(root)
            try:
                for directory, dirs, files in os.walk(root):
                    dirs[:] = [name for name in dirs if name not in (".git", "node_modules")]
                    depth = os.path.relpath(directory, root).count(os.sep)
                    if depth >= 4:
                        dirs[:] = []
                    for name in files:
                        path = os.path.join(directory, name)
                        try:
                            info = os.lstat(path)
                        except OSError:
                            continue
                        if not os.path.isfile(path) or os.path.islink(path):
                            continue
                        if str(path).startswith(str(agent.state.directory)):
                            continue
                        current[path] = (info.st_mtime_ns, info.st_size)
                        if len(current) >= 2000:
                            break
                    if len(current) >= 2000:
                        break
            except OSError:
                continue
            if base is not None and emitted < 40:
                for path, stamp in current.items():
                    if emitted >= 40:
                        break
                    match = policy.match_path(path)
                    if not match:
                        continue
                    sid, relative = match
                    if path not in base:
                        action = "file-created"
                    elif base[path] != stamp:
                        action = "file-changed"
                    else:
                        continue
                    events.append(agent._event("file", source, action,
                        {"scopeId": sid, "relativePath": relative, "policyVersion": str(policy.version)}))
                    emitted += 1
                for path in base:
                    if emitted >= 40:
                        break
                    if path in current:
                        continue
                    match = policy.match_path(path)
                    if not match:
                        continue
                    sid, relative = match
                    events.append(agent._event("file", source, "file-deleted",
                        {"scopeId": sid, "relativePath": relative, "policyVersion": str(policy.version)}))
                    emitted += 1
            self.snapshots[root] = current
        self.status = "ready" if policy.file_scopes else "file-scope-missing"
        return events


class LogFileCollector(Collector):
    def __init__(self):
        super().__init__()
        self.tails: dict[str, TailFile] = {}

    def poll(self, policy, agent):
        source = agent.prefix + "logfile"
        self.source = source
        self.category = "file"
        if not policy.allows("file") or not policy.log_paths:
            self.status = "disabled" if not policy.allows("file") else "no-log-paths"
            return []
        self.status = "ready"
        events = []
        for path in policy.log_paths:
            if path not in self.tails:
                self.tails[path] = TailFile(path, tail_existing=True)
            lines = self.tails[path].read_lines()
            for line in lines[:20]:
                cleaned = safe_line(line, 240)
                if not cleaned:
                    continue
                context = {"logPath": path, "logLine": cleaned, "application": "logfile"}
                events.append(agent._event("file", source, "log-changed", context))
        return events


class TtyHistoryCollector(Collector):
    def __init__(self, configured_files=None):
        super().__init__()
        self.configured = configured_files if isinstance(configured_files, list) else None
        self.tails: dict[str, TailFile] = {}
        self.files: list[str] = []

    def _candidate_files(self):
        if self.configured is not None:
            return [str(item) for item in self.configured if isinstance(item, str)]
        home = os.path.expanduser("~")
        candidates = [os.path.join(home, ".bash_history"), os.path.join(home, ".zsh_history"),
                      os.path.join(home, ".local/share/fish/fish_history")]
        for root in ("/root", "/home"):
            try:
                if root == "/root":
                    candidates.extend(glob.glob("/root/.*history"))
                else:
                    candidates.extend(glob.glob("/home/*/.*history"))
            except OSError:
                pass
        return sorted(set(candidates))

    def poll(self, policy, agent):
        source = agent.prefix + "tty"
        self.source = source
        self.category = "process"
        if not policy.allows("process"):
            self.status = "disabled"
            return []
        self.status = "ready"
        events = []
        for path in self._candidate_files():
            if path not in self.tails:
                self.tails[path] = TailFile(path, tail_existing=True)
            lines = self.tails[path].read_lines()
            if not lines:
                continue
            shell = "zsh" if "zsh" in path else "fish" if "fish" in path else "bash"
            for line in lines[:20]:
                command = line
                if shell == "zsh" and command.startswith(": "):
                    parts = command.split(";", 1)
                    command = parts[1] if len(parts) == 2 else ""
                elif shell == "fish" and command.startswith("- cmd:"):
                    command = command[6:].strip()
                command = command.replace("\n", " ").replace("\r", " ").strip()
                if not command or command.startswith("#") or len(command) > 4096:
                    continue
                context = {"application": shell, "tty": "history"}
                context["commandText"] = command
                events.append(agent._event("process", source, "command-observed", context))
        return events


class WindowCollector(Collector):
    def __init__(self, platform_name: str, tool: str | None):
        super().__init__()
        self.platform_name = platform_name
        self.source = ("macos-" if platform_name == "macos" else "linux-") + "window"
        self.category = "application"
        self.tool = tool
        self.last: tuple[str, str] | None = None

    def active(self) -> tuple[str, str] | None:
        if not self.tool:
            return None
        if self.platform_name == "linux":
            env = dict(os.environ)
            if not env.get("DISPLAY"):
                return None
            try:
                root = subprocess.run([self.tool, "-root", "-notype", "_NET_ACTIVE_WINDOW"],
                    capture_output=True, text=True, timeout=2, env=env).stdout
                match = re.search(r"window id #\s*(0x[0-9a-fA-F]+)", root)
                if not match:
                    return None
                info = subprocess.run([self.tool, "-id", match.group(1), "WM_CLASS"],
                    capture_output=True, text=True, timeout=2, env=env).stdout
                classes = re.findall(r'"([^"]+)"', info)
                if len(classes) < 2:
                    return None
                wm_class = classes[1].strip() or classes[0].strip()
                if not re.match(r"^[A-Za-z0-9_][A-Za-z0-9 ._+:-]{0,159}$", wm_class):
                    return None
                application = re.sub(r"[^a-z0-9._+-]", "", wm_class.lower()) or "window"
                return application, wm_class
            except (OSError, subprocess.SubprocessError):
                return None
        script = ('tell application "System Events" to get {name, bundle identifier} of '
                  '(first process whose frontmost is true)')
        try:
            output = subprocess.run([self.tool, "-e", script], capture_output=True, text=True, timeout=3).stdout.strip()
            if "," not in output:
                return None
            name, bundle = [part.strip() for part in output.split(",", 1)]
            application = re.sub(r"[^a-z0-9._+-]", "", name.lower()) or "window"
            wm_class = bundle or name
            return application, wm_class[:160]
        except (OSError, subprocess.SubprocessError):
            return None

    def poll(self, policy, agent):
        if not policy.allows("application"):
            self.status = "disabled"
            self.last = None
            return []
        active = self.active()
        if not active:
            self.status = "window-unavailable"
            return []
        self.status = "ready"
        application, wm_class = active
        if self.last == active:
            return []
        self.last = active
        if not policy.allows_application(application, wm_class):
            return []
        return [agent._event("application", self.source, "foreground-observed",
            {"application": application, "wmClass": wm_class})]


class ClipboardCollector(Collector):
    def __init__(self, platform_name: str, tool: str):
        super().__init__()
        self.platform_name = platform_name
        self.tool = tool
        self.source = ("macos-" if platform_name == "macos" else "linux-") + "clipboard"
        self.category = "clipboard"
        self.last = ""

    def poll(self, policy, agent):
        if not policy.allows("clipboard"):
            self.status = "disabled"
            return []
        try:
            if self.platform_name == "linux":
                if not os.environ.get("DISPLAY"):
                    self.status = "clipboard-unavailable"
                    return []
                result = subprocess.run([self.tool, "-selection", "clipboard", "-o"],
                    capture_output=True, text=True, timeout=2)
            else:
                result = subprocess.run([self.tool], capture_output=True, text=True, timeout=2)
            text = result.stdout[:4096]
        except (OSError, subprocess.SubprocessError):
            self.status = "clipboard-unavailable"
            return []
        self.status = "ready"
        if not text or text == self.last:
            return []
        self.last = text
        if any(ord(ch) < 32 and ch not in "\n\r\t" for ch in text):
            return []
        return [agent._event("clipboard", self.source, "text-copied",
            {"application": "clipboard", "clipboardText": text})]


class SessionCollector(Collector):
    def __init__(self):
        super().__init__()
        self.source = "linux-session"
        self.category = "session"
        self.announced = False
        self.last_users: set[str] | None = None

    def poll(self, policy, agent):
        self.source = agent.prefix + "session"
        if not policy.allows("session"):
            self.status = "disabled"
            return []
        self.status = "ready"
        events = []
        users = {agent.account}
        try:
            output = subprocess.run(["who"], capture_output=True, text=True, timeout=2).stdout
            for line in output.splitlines():
                parts = line.split()
                if parts:
                    users.add(parts[0])
        except (OSError, subprocess.SubprocessError):
            pass
        if self.last_users is None:
            self.last_users = users
            for user in sorted(users):
                events.append(agent._event("session", self.source, "session-started",
                    {"application": "login"}, account=user))
        else:
            for user in sorted(users - self.last_users):
                events.append(agent._event("session", self.source, "session-started",
                    {"application": "login"}, account=user))
            for user in sorted(self.last_users - users):
                events.append(agent._event("session", self.source, "session-ended",
                    {"application": "login"}, account=user))
            self.last_users = users
        return events


def command_status(agent: Agent):
    credentials = agent.state.read_credentials()
    policy = UnixPolicy(agent.state.read_policy())
    print(json.dumps({
        "platform": agent.platform_name, "version": VERSION,
        "hostname": agent.hostname, "account": agent.account,
        "enrolled": bool(credentials), "deviceId": (credentials or {}).get("deviceId"),
        "server": agent.http.origins, "activeOrigin": agent.http.active_origin,
        "policyVersion": policy.version, "policyEnabled": policy.enabled,
        "queueDepth": len(agent.state.pending_events()), "statuses": agent.statuses,
    }, ensure_ascii=False, indent=1))


def main(argv=None):
    parser = argparse.ArgumentParser(prog="dlpsimple-agent")
    parser.add_argument("--config", default="/etc/dlpsimple/agent.json")
    parser.add_argument("--state-dir")
    parser.add_argument("command", nargs="?", default="run",
                        choices=["run", "once", "status", "logs", "version", "backup-server", "server", "test-collectors"])
    parser.add_argument("args", nargs="*")
    options = parser.parse_args(argv)
    if options.command == "version":
        print(VERSION)
        return 0
    try:
        config = load_config(options.config)
    except AgentError as error:
        print(str(error), file=sys.stderr)
        return 2
    if options.state_dir:
        config["stateDir"] = options.state_dir
    if options.command in ("backup-server", "server"):
        action = options.args[0] if options.args else "list"
        if options.command == "backup-server":
            backups = [item for item in (config.get("backupServers") or []) if isinstance(item, str)]
            if action == "add" and len(options.args) == 2:
                value = options.args[1].rstrip("/")
                if value not in backups:
                    backups.append(value)
                config["backupServers"] = backups
                save_config(options.config, config)
            elif action == "remove" and len(options.args) == 2:
                value = options.args[1].rstrip("/")
                config["backupServers"] = [item.rstrip("/") for item in backups if item.rstrip("/") != value]
                save_config(options.config, config)
            elif action == "list":
                print("\n".join(backups))
                return 0
            else:
                print("Использование: backup-server add|remove|list [URL]", file=sys.stderr)
                return 2
            save_config(options.config, config)
            print("Резервные серверы: " + (", ".join(config.get("backupServers") or []) or "нет"))
            return 0
        if action == "set" and len(options.args) == 2:
            config["serverUrl"] = options.args[1].rstrip("/")
            save_config(options.config, config)
            print("Основной сервер: " + config["serverUrl"])
            return 0
        print("Использование: server set URL", file=sys.stderr)
        return 2
    agent = Agent(config, options.config if options.command != "status" else None)
    if options.command == "status":
        command_status(agent)
        return 0
    if options.command == "logs":
        count = int(options.args[0]) if options.args and options.args[0].isdigit() else 40
        try:
            lines = agent.state.log_path.read_text("utf-8", "replace").splitlines()
            print("\n".join(lines[-count:]))
        except OSError:
            print("Журнал пока пуст.")
        return 0
    if options.command == "test-collectors":
        policy = UnixPolicy(agent.state.read_policy())
        events = agent.poll(policy)
        print(json.dumps({"statuses": agent.statuses, "events": len(events), "sample": events[:3]},
                         ensure_ascii=False, indent=1))
        return 0
    def stop_handler(signum, frame):
        agent.running = False
    signal.signal(signal.SIGTERM, stop_handler)
    signal.signal(signal.SIGINT, stop_handler)
    if options.command == "once":
        agent.run_once()
        return 0
    interval = float(config.get("intervalSeconds") or 3)
    agent.run_forever(interval)
    return 0


if __name__ == "__main__":
    sys.exit(main())
