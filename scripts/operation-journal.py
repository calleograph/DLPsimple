#!/usr/bin/env python3
"""Handle the fixed maintenance job and journal formats."""

import base64
import binascii
import datetime as dt
import json
import os
import pathlib
import re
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
    "installing": ("Распространение пакета на целевые компьютеры.", "Удалённая установка не завершилась на всех компьютерах."),
    "completed": ("Операция завершена.", ""),
    "cancelled": ("Запланированное обновление отменено.", ""),
    "validation": ("Проверка формата задания.", "Linux-обработчик отклонил некорректное задание."),
}
ID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
RELEASE = re.compile(r"v?[0-9]{1,9}(?:\.[0-9]{1,9}){2}")
PACKAGE = re.compile(r"DLPsimple-Setup-v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}-win-x64\.exe")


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
            if not isinstance(data, dict) or set(data) - {"id", "operation", "createdAt", "releaseId", "scheduledAt"}:
                raise ValueError("Unexpected job fields")
            operation = data["operation"]
            if server_only and operation not in ("backup", "update", "rollback"):
                continue
            if data["id"] != job_id or operation not in {"backup", "update", "rollback",
                    "import_client_package", "install_windows"}:
                raise ValueError("Unexpected job")
            created = timestamp(data["createdAt"])
            release = data.get("releaseId")
            scheduled = data.get("scheduledAt")
            if operation == "update":
                if not isinstance(release, str) or not RELEASE.fullmatch(release):
                    raise ValueError("Unexpected release tag")
            elif operation == "import_client_package":
                if not isinstance(release, str) or not RELEASE.fullmatch("v" + release) or scheduled is not None:
                    raise ValueError("Unexpected release tag")
            elif operation == "install_windows":
                if not isinstance(release, str) or not PACKAGE.fullmatch(release) or scheduled is not None:
                    raise ValueError("Unexpected package name")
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
    result = dict(id=job_id, operation=operation, status=status, startedAt=started,
                  stage=stage, log=log, message=note or STAGES[stage][0])
    if status != "running":
        result["finishedAt"] = dt.datetime.now(dt.timezone.utc).isoformat()
    if status == "failed":
        result["error"] = note or STAGES[stage][1]
    if backup:
        result["backupName"] = backup
    print(json.dumps(result, separators=(",", ":"), ensure_ascii=False))


if __name__ == "__main__":
    if sys.argv[1] == "select":
        select()
    else:
        report()
