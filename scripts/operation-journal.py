#!/usr/bin/env python3
"""Handle the fixed maintenance job and journal formats."""

import base64
import binascii
import datetime as dt
import json
import os
import pathlib
import re
import stat
import sys


STAGES = {
    "verifying": ("Проверка подписанного релиза.", "Не удалось проверить подписанный релиз."),
    "backup": ("Архивирование базы, тома приложения и ключа. Для SMB и внешних томов нужны отдельные снимки.", "Не удалось создать резервную копию."),
    "restoring": ("Восстановление данных в новых томах.", "Не удалось восстановить данные в новых томах."),
    "starting": ("Проверка готовности нового образа.", "Новый образ не прошёл проверку готовности."),
    "publishing": ("Запуск HTTPS для новой версии.", "Проверка HTTPS для новой версии не прошла."),
    "rollback": ("Возврат к предыдущему образу и томам.", "Обновление прервалось до публикации."),
    "recovering": ("Проверка сохранённой конфигурации после прерывания.", "Предыдущее выполнение было прервано."),
    "importing": ("Загрузка и проверка пакета Windows из GitHub.", "Не удалось загрузить или проверить пакет Windows."),
    "installing": ("Удалённое действие на целевых компьютерах.", "Удалённая операция не завершилась на всех компьютерах."),
    "completed": ("Операция завершена.", ""),
    "cancelled": ("Запланированное обновление отменено.", ""),
    "validation": ("Проверка формата задания.", "Linux-обработчик отклонил некорректное задание."),
    "mounting": ("Подключение или отключение внешнего тома.", "Не удалось подключить или отключить внешний том."),
    "database": ("Обслуживание базы данных.", "Не удалось выполнить обслуживание базы данных."),
    "rotating": ("Ротация резервных копий.", "Не удалось выполнить ротацию резервных копий."),
    "verifying_backup": ("Проверка резервной копии.", "Резервная копия не прошла проверку."),
}
ID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
RELEASE = re.compile(r"v?[0-9]{1,9}(?:\.[0-9]{1,9}){2}")
PACKAGE = re.compile(r"DLPsimple-(?:Setup|Agent)-v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}-win-x64\.(?:exe|msi)")


def health(state, archives):
    """Aggregate only host counters. Never open an archive or publish names."""
    snapshot = {"cpuCount": os.cpu_count(), "load1": os.getloadavg()[0]}
    try:
        memory = {}
        for line in pathlib.Path("/proc/meminfo").read_text().splitlines():
            if line.startswith(("MemTotal:", "MemAvailable:")):
                key, value, _ = line.split()
                memory[key] = int(value) * 1024
        snapshot.update(memoryBytes=memory["MemTotal:"], availableBytes=memory["MemAvailable:"])
    except (OSError, ValueError, KeyError):
        pass
    try:
        count = size = newest = 0
        with os.scandir(archives) as entries:
            for entry in entries:
                if not re.fullmatch(r"dlpsimple-" + ID.pattern + r"\.gpg", entry.name):
                    continue
                info = entry.stat(follow_symlinks=False)
                if stat.S_ISREG(info.st_mode) and info.st_size > 0:
                    count += 1
                    size += info.st_size
                    newest = max(newest, info.st_mtime)
        snapshot.update(archives=count, archiveBytes=size,
                        newestAt=dt.datetime.fromtimestamp(newest, dt.timezone.utc).isoformat() if count else None,
                        sameFilesystem=os.stat(state).st_dev == os.stat(archives).st_dev)
    except (OSError, ValueError, OverflowError):
        pass
    return snapshot


def timestamp(value):
    date = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    if date.tzinfo is None:
        raise ValueError("A time offset is required")
    return date


def decode(encoded):
    raw = base64.b64decode(encoded, validate=True)
    if len(raw) > 4096:
        raise ValueError("Too many bytes")
    return json.loads(raw)


def select():
    server_only = os.environ.get("DLP_SERVER_MAINTENANCE_ONLY") == "1"
    now = dt.datetime.now(dt.timezone.utc)
    selected = None
    for line in sys.stdin:
        fields = line.rstrip("\n").split("\t")
        if len(fields) != 4 or not ID.fullmatch(fields[0]):
            continue
        job_id, disposition, request, previous = fields
        restored_start = "-"
        try:
            data = decode(request)
            if not isinstance(data, dict) or set(data) - {"id", "operation", "createdAt", "releaseId", "scheduledAt", "actor"}:
                raise ValueError("Unexpected job fields")
            operation = data["operation"]
            if server_only and operation not in {"backup", "update", "rollback", "verify_backup", "rotate_backups",
                    "database_maintenance", "mount_share", "unmount_share"}:
                continue
            if data["id"] != job_id or operation not in {"backup", "update", "rollback", "verify_backup", "rotate_backups",
                    "database_maintenance", "mount_share", "unmount_share", "import_client_package", "install_windows",
                    "uninstall_windows"}:
                raise ValueError("Unexpected job")
            created = timestamp(data["createdAt"])
            release = data.get("releaseId")
            scheduled = data.get("scheduledAt")
            if operation == "update":
                if not isinstance(release, str) or not RELEASE.fullmatch(release):
                    raise ValueError("Unexpected release tag")
            elif operation == "import_client_package":
                if not isinstance(release, str) or not RELEASE.fullmatch(release) or scheduled is not None:
                    raise ValueError("Unexpected release tag")
            elif operation == "install_windows":
                if not isinstance(release, str) or not PACKAGE.fullmatch(release) or scheduled is not None:
                    raise ValueError("Unexpected package name")
            elif operation in ("uninstall_windows", "verify_backup", "rotate_backups", "database_maintenance",
                                "mount_share", "unmount_share"):
                if release is not None or scheduled is not None:
                    raise ValueError("Unexpected package or schedule")
            elif release is not None or scheduled is not None:
                raise ValueError("Unexpected schedule or release tag")
            due = timestamp(scheduled) if scheduled is not None else created
            if disposition == "interrupted":
                restored_start = timestamp(decode(previous)["startedAt"]).isoformat()
                priority = 0
            elif disposition == "cancel" and scheduled is not None:
                priority = 1
            elif due <= now:
                priority = 2
                disposition = "new"
            else:
                continue
            job = (job_id, disposition, operation, release or "-", "yes" if scheduled is not None else "no", restored_start)
        except (AttributeError, KeyError, TypeError, ValueError, binascii.Error):
            job = (job_id, "invalid", "unknown", "-", "no", "-")
            priority = 3
            due = now
        item = ((priority, due, job_id), job)
        if selected is None or item[0] < selected[0]:
            selected = item
    if selected is not None:
        print(*selected[1])


def report():
    job_id, operation, status, started, backup, event_path, note = sys.argv[2:]
    events = pathlib.Path(event_path)
    log = []
    if events.exists():
        for line in events.read_text().splitlines()[-12:]:
            at, stage = line.split("\t")
            log.append(dict(at=at, stage=stage, message=STAGES[stage][0]))
    stage = log[-1]["stage"] if log else "validation"
    if operation in ("install_windows", "uninstall_windows") and status != "running":
        target_log = events.with_suffix(".log")
        if target_log.is_file():
            lines = [line.strip()[:300] for line in target_log.read_text(errors="replace").splitlines()
                     if line.startswith(("TARGET ", "Компьютеров обработано:"))]
            at = dt.datetime.now(dt.timezone.utc).isoformat()
            for line in lines[-60:]:
                log.append(dict(at=at, stage="installing", message=line))
    if operation in ("backup", "verify_backup", "rotate_backups", "database_maintenance", "mount_share",
                     "unmount_share") and status != "running":
        job_log = events.with_suffix(".log")
        if job_log.is_file():
            lines = [line.strip()[:300] for line in job_log.read_text(errors="replace").splitlines() if line.strip()]
            at = dt.datetime.now(dt.timezone.utc).isoformat()
            for line in lines[-12:]:
                log.append(dict(at=at, stage=stage, message=line))
    result = dict(id=job_id, operation=operation, status=status, startedAt=started,
                  stage=stage, log=log, message=note or STAGES[stage][0])
    if status != "running":
        result["finishedAt"] = dt.datetime.now(dt.timezone.utc).isoformat()
    if status == "failed":
        result["error"] = note or STAGES[stage][1]
    if backup:
        result["backupName"] = backup
    print(json.dumps(result, separators=(",", ":"), ensure_ascii=False))


def backups(archives):
    items = []
    try:
        with os.scandir(archives) as entries:
            for entry in entries:
                if not re.fullmatch(r"dlpsimple-" + ID.pattern + r"\.gpg", entry.name):
                    continue
                info = entry.stat(follow_symlinks=False)
                if not stat.S_ISREG(info.st_mode) or info.st_size <= 0:
                    continue
                items.append(dict(name=entry.name, size=info.st_size,
                                  modifiedAt=dt.datetime.fromtimestamp(info.st_mtime, dt.timezone.utc).isoformat()))
    except OSError:
        pass
    items.sort(key=lambda item: item["modifiedAt"], reverse=True)
    return {"ts": int(dt.datetime.now(dt.timezone.utc).timestamp()), "items": items[:50]}


def payload(operation, path):
    raw = pathlib.Path(path).read_bytes()
    if len(raw) > 65536:
        raise ValueError("Payload is too large")
    data = json.loads(raw)
    if not isinstance(data, dict):
        raise ValueError("Payload is not an object")
    if operation in ("backup", "rotate_backups"):
        keep = data.get("keep", 4)
        share = data.get("shareId")
        if type(keep) is not int or not 1 <= keep <= 365:
            raise ValueError("Invalid keep")
        if share is None:
            share = "-"
        elif not isinstance(share, str) or not ID.fullmatch(share):
            raise ValueError("Invalid share id")
        print(f"{keep}\t{share}")
    elif operation == "verify_backup":
        name = data.get("name") or "-"
        if name != "-" and (not isinstance(name, str) or not re.fullmatch(r"dlpsimple-" + ID.pattern + r"\.gpg", name)):
            raise ValueError("Invalid backup name")
        print(name)
    elif operation == "database_maintenance":
        action = data.get("action")
        if action not in ("analyze", "vacuum"):
            raise ValueError("Invalid database action")
        print(action)
    elif operation == "unmount_share":
        share = data.get("id")
        if not isinstance(share, str) or not ID.fullmatch(share):
            raise ValueError("Invalid share id")
        print(share)
    else:
        raise ValueError("Unexpected payload operation")


if __name__ == "__main__":
    if sys.argv[1] == "health":
        print(json.dumps(health(sys.argv[2], sys.argv[3]), separators=(",", ":")))
    elif sys.argv[1] == "backups":
        print(json.dumps(backups(sys.argv[2]), separators=(",", ":"), ensure_ascii=False))
    elif sys.argv[1] == "payload":
        payload(sys.argv[2], sys.argv[3])
    elif sys.argv[1] == "select":
        select()
    else:
        report()
