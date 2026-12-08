#!/usr/bin/env python3
"""Import approved Talk posts or execute a preset Nextcloud DAV search."""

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
import xml.etree.ElementTree as ET


TALK = "nextcloud-talk"
SEARCH = "nextcloud-files-search"
ACCOUNT = re.compile(r"[a-zA-Z0-9._@-]{1,64}\Z")
CODE = re.compile(r"[a-z][a-z0-9-]{0,47}\Z")
REQUEST_ID = re.compile(r"[a-zA-Z0-9_-]{8,64}\Z")
MAX_ID = 2 ** 53 - 1
TALK_PAGE = 50
SEARCH_LIMIT = 20
DAV = "{DAV:}"
OC = "{http://owncloud.org/ns}"


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def read(path, limit, encoding="utf-8"):
    with path.open(encoding=encoding) as stream:
        content = stream.read(limit + 1)
    if len(content) > limit:
        raise ValueError("Размер настроек превышает допустимый предел.")
    return content


def api(origin, ca, credential):
    url = urllib.parse.urlsplit(origin)
    if (url.scheme != "https" or not url.hostname or url.username is not None or url.password is not None
            or url.path not in ("", "/") or url.query or url.fragment):
        raise ValueError("Требуется HTTPS origin без пути и параметров.")
    base = f"https://{url.netloc}"
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=ca)),
        NoRedirect())

    def request(path, body=None, *, status=200, ocs=False, search=False, allow_empty=False):
        headers = {"Accept": "application/xml" if search else "application/json", "Authorization": credential}
        if ocs:
            headers["OCS-APIRequest"] = "true"
        if search:
            headers["Content-Type"] = "application/xml; charset=utf-8"
        elif body is not None:
            headers["Content-Type"] = "application/json"
            body = json.dumps(body).encode()
        try:
            query = urllib.request.Request(base + path, data=body, headers=headers, method="SEARCH" if search else None)
            with opener.open(query, timeout=20) as response:
                if response.status != status:
                    raise ValueError(f"Неожиданный статус источника HTTP {response.status}.")
                raw, details = response.read(2 * 1024 * 1024 + 1), response.headers
        except urllib.error.HTTPError as error:
            if allow_empty and error.code == 304:
                return None, error.headers
            raise
        if len(raw) > 2 * 1024 * 1024:
            raise ValueError("Ответ источника превышает допустимый объём.")
        if search:
            return raw, details
        result = json.loads(raw) if raw else None
        if ocs:
            if result["ocs"]["meta"]["status"] != "ok":
                raise ValueError("Служебное API Nextcloud отказало в операции.")
            result = result["ocs"]["data"]
        return result, details

    return request


def operation(source, device, key, time, actor, action, fields):
    digest = bytearray(hashlib.sha256(f"{source}:{device}:{key}".encode("ascii")).digest()[:16])
    digest[6] = (digest[6] & 15) | 128
    digest[8] = (digest[8] & 63) | 128
    return {"id": str(uuid.UUID(bytes=bytes(digest))), "occurredAt": time.isoformat(),
            "category": "corporate", "source": source, "account": f"nextcloud:{actor}",
            "action": action, "result": "success", "context": {"operationId": str(key), **fields}}


def native_id(value):
    return type(value) is int and 0 < value <= MAX_ID


def approved_text(value):
    return isinstance(value, str) and 1 <= len(value) <= 160 and value == value.strip() and value.isprintable()


def talk_event(row, config, room_id, token, approved):
    actor = row.get("actorId")
    if (row.get("token") != token or row.get("messageType") != "comment" or row.get("systemMessage") != ""
            or row.get("actorType") != "users" or not isinstance(actor, str) or not ACCOUNT.fullmatch(actor)
            or not native_id(row.get("id")) or not native_id(row.get("timestamp"))):
        return None
    try:
        time = dt.datetime.fromtimestamp(row["timestamp"], dt.timezone.utc)
    except (OSError, OverflowError, ValueError):
        return None
    fields = {"objectId": str(room_id), "appLabel": config.room_label}
    message = row.get("message")
    if (isinstance(message, str) and message in approved and row.get("messageParameters") in ([], {})
            and not row.get("lastEditTimestamp")):
        fields["messageText"] = message
    return operation(TALK, config.source_id, row["id"], time, actor, "message-posted", fields)


def talk(config, nextcloud, policy, submit):
    token = read(config.room_token_file, 1024, "ascii").strip()
    if not re.fullmatch(r"[a-z0-9]{4,32}", token) or not CODE.fullmatch(config.room_label):
        raise ValueError("Укажите токен и служебную метку согласованной комнаты.")
    room, _ = nextcloud(f"/ocs/v2.php/apps/spreed/api/v4/room/{token}?format=json", ocs=True)
    if (room.get("token") != token or room.get("type") != 2 or room.get("listable") != 0
            or room.get("objectType") != "" or room.get("participantType") not in (1, 2, 3)
            or not native_id(room.get("id"))):
        raise ValueError("Источник разрешён только для закрытой группы Talk с локальным участием.")

    allowed = []
    if config.approved_messages is not None and "messageText" in policy["contentFields"]:
        allowed = json.loads(read(config.approved_messages, 16_384))
        if not isinstance(allowed, list) or len(allowed) > 50 or not all(approved_text(value) for value in allowed):
            raise ValueError("Нужен JSON-массив заранее утверждённых коротких фраз.")
    approved = frozenset(allowed)
    cursor = config.since
    totals = {"accepted": 0, "duplicates": 0, "unsupported": 0, "withApprovedText": 0}
    for _ in range(config.pages):
        query = urllib.parse.urlencode({"lookIntoFuture": 1, "timeout": 1, "lastKnownMessageId": cursor,
            "limit": TALK_PAGE, "setReadMarker": 0, "markNotificationsAsRead": 0, "noStatusUpdate": 1, "format": "json"})
        rows, headers = nextcloud(f"/ocs/v2.php/apps/spreed/api/v1/chat/{token}?{query}", ocs=True, allow_empty=True)
        if rows is None or rows == []:
            break
        last = int(headers.get("X-Chat-Last-Given", "0"))
        if (not isinstance(rows, list) or len(rows) > TALK_PAGE or not native_id(last) or last <= cursor
                or not all(isinstance(row, dict) and native_id(row.get("id")) and cursor < row["id"] <= last
                           and row.get("token") == token for row in rows)):
            raise ValueError("Курсор либо область ответа Talk не подтверждены.")
        events = [entry for row in rows if (entry := talk_event(row, config, room["id"], token, approved)) is not None]
        if events:
            result = submit(events)
            totals["accepted"] += result["accepted"]
            totals["duplicates"] += result["duplicates"]
            totals["withApprovedText"] += sum("messageText" in entry["context"] for entry in events)
        totals["unsupported"] += len(rows) - len(events)
        cursor = last
    return {**totals, "nextCursor": cursor}


def query_body(account, folder, prefix):
    tree = ET.Element(DAV + "searchrequest")
    query = ET.SubElement(tree, DAV + "basicsearch")
    prop = ET.SubElement(ET.SubElement(query, DAV + "select"), DAV + "prop")
    ET.SubElement(prop, OC + "fileid")
    scope = ET.SubElement(ET.SubElement(query, DAV + "from"), DAV + "scope")
    ET.SubElement(scope, DAV + "href").text = "/files/" + account + folder
    ET.SubElement(scope, DAV + "depth").text = "1"
    select = ET.SubElement(ET.SubElement(query, DAV + "where"), DAV + "like")
    ET.SubElement(ET.SubElement(select, DAV + "prop"), DAV + "displayname")
    ET.SubElement(select, DAV + "literal").text = prefix + "%"
    ET.SubElement(ET.SubElement(query, DAV + "limit"), DAV + "nresults").text = str(SEARCH_LIMIT)
    return ET.tostring(tree, encoding="utf-8", xml_declaration=True)


def search_ids(raw):
    xml = raw.decode("utf-8-sig")
    if "\x00" in xml or "<!DOCTYPE" in xml or "<!ENTITY" in xml:
        raise ValueError("Nextcloud вернул неподдерживаемый XML.")
    root = ET.fromstring(xml)
    if root.tag != DAV + "multistatus":
        raise ValueError("Не получен окончательный DAV-результат поиска.")
    results = []
    for item in root.findall(DAV + "response"):
        ids = [row.findtext(f"{DAV}prop/{OC}fileid") for row in item.findall(DAV + "propstat")
               if row.findtext(DAV + "status", "").split()[1:2] == ["200"]]
        if len(ids) != 1 or not ids[0] or not re.fullmatch(r"[1-9][0-9]{0,15}", ids[0]) or int(ids[0]) > MAX_ID:
            raise ValueError("Ответ поиска содержит недостоверный идентификатор объекта.")
        results.append(ids[0])
    if len(results) > SEARCH_LIMIT or len(results) != len(set(results)):
        raise ValueError("Нарушена подтверждённая область результата поиска.")
    return results


def search(config, nextcloud, policy, submit):
    presets = json.loads(read(config.presets, 16_384))
    selected = presets[config.preset]
    folder, scope, prefix = selected["folder"], selected["scope"], selected["prefix"]
    if (not CODE.fullmatch(config.preset) or not CODE.fullmatch(scope) or not isinstance(folder, str)
            or not folder.startswith("/") or len(folder) > 200 or not folder.isprintable() or "\\" in folder
            or any(part in ("", ".", "..") for part in folder.split("/")[1:]) or not approved_text(prefix)
            or any(char in "%_*?\\" for char in prefix)):
        raise ValueError("Проверьте согласованные папку, безопасный префикс и коды поискового пресета.")
    identity, _ = nextcloud("/ocs/v2.php/cloud/user?format=json", ocs=True)
    if identity.get("id") != config.account:
        raise ValueError("Nextcloud подтвердил другую учётную запись запроса.")
    raw, headers = nextcloud("/remote.php/dav/", query_body(config.account, folder, prefix), status=207, search=True)
    request_id = headers.get("X-Request-ID", "")
    if not REQUEST_ID.fullmatch(request_id):
        raise ValueError("Ответ Nextcloud не содержит идентификатор исполненного запроса.")
    ids = search_ids(raw)
    fields = {"objectId": scope, "actionId": config.preset, "resultCount": str(len(ids))}
    if "searchQuery" in policy["contentFields"]:
        fields["searchQuery"] = prefix
    event = operation(SEARCH, config.source_id, request_id, dt.datetime.now(dt.timezone.utc),
                      config.account, "search-executed", fields)
    submit([event])
    return {"requestId": request_id, "resultCount": len(ids), "resultIds": ids, "eventId": event["id"]}


def run(config):
    source = TALK if config.operation == "talk" else SEARCH
    token = read(config.dlp_key_file, 1024, "ascii").strip()
    password = read(config.nextcloud_password_file, 1024, "ascii").strip()
    if (not ACCOUNT.fullmatch(config.account) or not re.fullmatch(r"[a-fA-F0-9]{64}", token)
            or not re.fullmatch(r"[!-~]{1,256}", password) or not config.source_id.int):
        raise ValueError("Проверьте учётную запись, пароли приложений и регистрацию DLPsimple.")
    dlp = api(config.dlp_origin, config.dlp_ca, f"Bearer {token}")
    basic = base64.b64encode(f"{config.account}:{password}".encode("ascii")).decode("ascii")
    nextcloud = api(config.nextcloud_origin, config.nextcloud_ca, f"Basic {basic}")
    policy, _ = dlp("/api/v1/device/policy")

    def heartbeat(state):
        dlp("/api/v1/device/heartbeat", {"version": source + "-v1", "policyVersion": policy["version"],
             "queueDepth": 0, "sourceStatus": {"corporate": state, source: state}}, status=204)

    def submit(events):
        answer, _ = dlp("/api/v1/device/events", {"events": events})
        if answer["discarded"] or answer["accepted"] + answer["duplicates"] != len(events):
            raise ValueError("DLPsimple отклонил событие. Проверьте согласованную политику и регистрацию.")
        return answer

    if not policy["enabled"] or "corporate" not in policy["categories"]:
        heartbeat("disabled")
        raise ValueError("Политика DLPsimple не разрешает корпоративные события.")
    try:
        result = (talk if source == TALK else search)(config, nextcloud, policy, submit)
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError):
        heartbeat("source-unavailable")
        raise
    heartbeat("ready")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--nextcloud-origin", required=True)
    parser.add_argument("--nextcloud-ca")
    parser.add_argument("--nextcloud-password-file", type=pathlib.Path, required=True)
    parser.add_argument("--account", required=True)
    parser.add_argument("--dlp-origin", required=True)
    parser.add_argument("--dlp-ca")
    parser.add_argument("--dlp-key-file", type=pathlib.Path, required=True)
    parser.add_argument("--source-id", required=True, type=uuid.UUID)
    sub = parser.add_subparsers(dest="operation", required=True)
    chat = sub.add_parser("talk")
    chat.add_argument("--room-token-file", type=pathlib.Path, required=True)
    chat.add_argument("--room-label", required=True)
    chat.add_argument("--approved-messages", type=pathlib.Path)
    chat.add_argument("--since", type=int, required=True)
    chat.add_argument("--pages", type=int, default=20)
    files = sub.add_parser("search")
    files.add_argument("--presets", type=pathlib.Path, required=True)
    files.add_argument("--preset", required=True)
    args = parser.parse_args()
    if args.operation == "talk" and (not 0 <= args.since <= MAX_ID or not 1 <= args.pages <= 20):
        parser.error("Область чтения Talk должна быть ограничена допустимым курсором и числом страниц.")
    try:
        print(json.dumps(run(args)))
    except urllib.error.HTTPError as error:
        print(f"Операция прервана после ответа HTTP {error.code}.", file=sys.stderr)
        return 1
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError) as error:
        print(f"Выполнение прервано ({type(error).__name__}). Проверьте настройки и журнал состояния источника.",
              file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
