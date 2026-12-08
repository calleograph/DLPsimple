#!/usr/bin/env python3
"""Forward an approved Nextcloud Files Activity projection to DLPsimple."""

import argparse
import base64
import datetime as dt
import hashlib
import json
import pathlib
import re
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid


SOURCE = "nextcloud-activity"
ACTIONS = {"file_created": "file-created", "file_changed": "file-changed",
           "file_deleted": "file-deleted", "file_restored": "file-restored"}
ACCOUNT = re.compile(r"[a-zA-Z0-9._@-]{1,64}\Z")
MAX_ID = 2 ** 53 - 1
PAGE = 50


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def event_id(device, native):
    digest = bytearray(hashlib.sha256(f"{SOURCE}:{device}:{native}".encode("ascii")).digest()[:16])
    digest[6] = (digest[6] & 15) | 128
    digest[8] = (digest[8] & 63) | 128
    return str(uuid.UUID(bytes=bytes(digest)))


def native_id(value):
    return type(value) is int and 0 < value <= MAX_ID


def event(row, device, folder):
    action = ACTIONS.get(row.get("type"))
    native = row.get("activity_id")
    target = row.get("object_id")
    actor = row.get("user")
    path = row.get("object_name")
    if (row.get("app") != "files" or row.get("object_type") != "files" or not action
            or not native_id(native) or not native_id(target)
            or not isinstance(actor, str) or not ACCOUNT.fullmatch(actor)
            or not isinstance(path, str) or not path.startswith(folder + "/")
            or any(part in ("", ".", "..") for part in path.split("/")[1:])):
        return None

    objects = row.get("objects")
    if objects is not None and not (objects == {str(target): path} or objects == []):
        return None
    rich = row.get("subject_rich")
    if isinstance(rich, list) and len(rich) == 2:
        rich = rich[1]
    elif isinstance(rich, dict):
        rich = rich.get("1")
    files = [value for value in (rich or {}).values()
             if isinstance(value, dict) and value.get("type") == "file"] if isinstance(rich, dict) else []
    if (len(files) != 1 or str(files[0].get("id")) != str(target) or
            files[0].get("path") not in (path, path[1:])):
        return None

    try:
        stamp = dt.datetime.fromisoformat(row["datetime"].replace("Z", "+00:00"))
        if stamp.tzinfo is None:
            return None
    except (AttributeError, KeyError, TypeError, ValueError):
        return None
    return {"id": event_id(device, native), "occurredAt": stamp.astimezone(dt.timezone.utc).isoformat(),
            "category": "corporate", "source": SOURCE, "account": f"nextcloud:{actor}",
            "action": action, "result": "success",
            "context": {"operationId": str(native), "objectId": str(target)}}


def api(origin, ca, token):
    url = urllib.parse.urlsplit(origin)
    if (url.scheme != "https" or not url.hostname or url.username is not None or url.password is not None
            or url.path not in ("", "/") or url.query or url.fragment):
        raise ValueError("Укажите начало HTTPS-адреса без пути и параметров.")
    base = f"https://{url.netloc}"
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=ca)),
        NoRedirect())

    def request(path, body=None, ocs=False):
        headers = {"Accept": "application/json", "Authorization": token}
        if ocs:
            headers["OCS-APIRequest"] = "true"
        if body is not None:
            headers["Content-Type"] = "application/json"
        data = json.dumps(body).encode() if body is not None else None
        try:
            with opener.open(urllib.request.Request(base + path, data=data, headers=headers), timeout=30) as reply:
                content = reply.read(2 * 1024 * 1024 + 1)
                response_headers = reply.headers
        except urllib.error.HTTPError as error:
            if ocs and error.code == 304:
                return None, error.headers
            raise
        if len(content) > 2 * 1024 * 1024:
            raise ValueError("Слишком большой ответ API Nextcloud.")
        return (json.loads(content) if content else None), response_headers

    return request


def secret(path):
    with path.open(encoding="ascii") as stream:
        return stream.read(1025).strip()


def collect(config):
    credential = secret(config.dlp_key_file)
    password = secret(config.nextcloud_password_file)
    if not re.fullmatch(r"[a-fA-F0-9]{64}", credential) or not re.fullmatch(r"[!-~]{1,256}", password):
        raise ValueError("Проверьте файлы ключа DLPsimple и пароля приложения Nextcloud.")
    dlp = api(config.dlp_origin, config.dlp_ca, f"Bearer {credential}")
    basic = base64.b64encode(f"{config.account}:{password}".encode("ascii")).decode("ascii")
    nextcloud = api(config.nextcloud_origin, config.nextcloud_ca, f"Basic {basic}")
    policy, _ = dlp("/api/v1/device/policy")

    def heartbeat(state):
        dlp("/api/v1/device/heartbeat", {"version": "nextcloud-activity-v1", "policyVersion": policy["version"],
             "queueDepth": 0, "sourceStatus": {"corporate": state, SOURCE: state}})

    if not policy["enabled"] or "corporate" not in policy["categories"]:
        heartbeat("disabled")
        raise ValueError("Действующая политика DLPsimple должна разрешать события корпоративных систем.")

    cursor = config.since
    totals = {"accepted": 0, "duplicates": 0, "discarded": 0, "unsupported": 0}
    for _ in range(config.pages):
        path = "/ocs/v2.php/apps/activity/api/v2/activity?" + urllib.parse.urlencode(
            {"since": cursor, "limit": PAGE, "sort": "asc", "format": "json"})
        try:
            response, headers = nextcloud(path, ocs=True)
            if response is None:
                break
            wrapper = response["ocs"]
            rows = wrapper["data"]
            if (wrapper["meta"]["status"] != "ok" or not isinstance(rows, list) or len(rows) > PAGE
                    or not all(isinstance(row, dict) for row in rows)):
                raise ValueError("Получен неизвестный формат Activity API.")
            if not rows:
                break
            last = int(headers.get("X-Activity-Last-Given", "0"))
            if (not native_id(last) or last <= cursor
                    or any(not native_id(row.get("activity_id")) or not cursor < row["activity_id"] <= last for row in rows)):
                raise ValueError("Курсор Nextcloud не позволяет продолжить чтение без пропуска данных.")
            events = [entry for row in rows if (entry := event(row, config.source_id, config.folder)) is not None]
        except (OSError, KeyError, AttributeError, TypeError, ValueError):
            heartbeat("source-unavailable")
            raise ValueError("Не удалось получить подтверждённые операции из Activity API Nextcloud.") from None
        if events:
            result, _ = dlp("/api/v1/device/events", {"events": events})
            for name in ("accepted", "duplicates", "discarded"):
                totals[name] += int(result[name])
            if result["discarded"] or result["accepted"] + result["duplicates"] != len(events):
                heartbeat("policy-rejected-events")
                raise ValueError("DLPsimple отклонил записи. Не переносите курсор к следующей странице.")
        totals["unsupported"] += len(rows) - len(events)
        cursor = last
    heartbeat("ready")
    return {**totals, "nextCursor": cursor}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--nextcloud-origin", required=True)
    parser.add_argument("--nextcloud-ca")
    parser.add_argument("--nextcloud-password-file", type=pathlib.Path, required=True)
    parser.add_argument("--account", required=True)
    parser.add_argument("--folder", required=True, help="Согласованная папка, относительно файлов аккаунта, например /SharedAudit.")
    parser.add_argument("--dlp-origin", required=True)
    parser.add_argument("--dlp-ca")
    parser.add_argument("--dlp-key-file", type=pathlib.Path, required=True)
    parser.add_argument("--source-id", required=True, type=uuid.UUID)
    parser.add_argument("--since", type=int, default=0)
    parser.add_argument("--pages", type=int, default=20)
    config = parser.parse_args()
    if (not ACCOUNT.fullmatch(config.account) or not 0 <= config.since <= MAX_ID or not 1 <= config.pages <= 20
            or not config.source_id.int or not config.folder.startswith("/") or len(config.folder) > 200
            or any(part in ("", ".", "..") for part in config.folder.split("/")[1:])
            or "\\" in config.folder or any(ord(char) < 32 for char in config.folder)):
        parser.error("Проверьте регистрацию источника, аккаунт, папку и диапазон чтения.")
    try:
        print(json.dumps(collect(config)))
    except (OSError, ValueError, KeyError, TypeError) as error:
        print(f"Импорт Nextcloud прерван ({type(error).__name__}).", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
