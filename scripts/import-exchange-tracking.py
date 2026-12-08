#!/usr/bin/env python3
"""Send approved, projected Exchange Server tracking rows to DLPsimple."""

import argparse
import csv
import datetime as dt
import json
import pathlib
import re
import ssl
import urllib.error
import urllib.parse
import urllib.request
import uuid


FIELDS = {"Timestamp", "EventId", "NetworkMessageId", "InternalMessageId", "TrackingServer", "Scope"}
ACTIONS = {
    "RECEIVE": ("mail-received", "received"),
    "SEND": ("mail-transferred", "transferred"),
    "DELIVER": ("mail-delivered", "delivered"),
    "DEFER": ("mail-delivery-deferred", "deferred"),
    "FAIL": ("mail-delivery-failed", "failed"),
}
NAMESPACE = uuid.UUID("24a68047-5457-4e84-9d79-a030f8999d69")
MAX_ROWS = 20_000
MAX_FILE_BYTES = 16 * 1024 * 1024
HOST = re.compile(r"[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?", re.IGNORECASE | re.ASCII)
SCOPE = re.compile(r"[a-z0-9][a-z0-9._-]{0,47}")
OFFSET = re.compile(r"T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$")


def project(path, hostname, scope):
    if not HOST.fullmatch(hostname) or not SCOPE.fullmatch(scope):
        raise ValueError("Укажите точное имя Exchange Server и согласованный код области без адресов почты.")
    if not path.is_file() or path.stat().st_size > MAX_FILE_BYTES:
        raise ValueError("Размер файла проекции должен быть не более 16 МиБ.")
    events = []
    skipped = 0
    with path.open(encoding="utf-8-sig", newline="") as source:
        reader = csv.DictReader(source, strict=True)
        if reader.fieldnames is None or len(reader.fieldnames) != len(FIELDS) or set(reader.fieldnames) != FIELDS:
            raise ValueError("Для импорта нужен CSV с шестью утверждёнными полями проекции.")
        for index, row in enumerate(reader, 1):
            if index > MAX_ROWS:
                raise ValueError("Файл содержит более 20 000 записей. Сузьте период выгрузки.")
            if None in row or None in row.values() or row["Scope"] != scope or row["TrackingServer"].lower() != hostname.lower():
                raise ValueError(f"Строка {index} не соответствует указанным серверу, области или схеме.")
            kind = row["EventId"].upper()
            if kind not in ACTIONS:
                skipped += 1
                continue
            stamp = row["Timestamp"]
            internal_id = row["InternalMessageId"]
            try:
                correlation = uuid.UUID(row["NetworkMessageId"])
                if correlation.int == 0 or not re.fullmatch(r"[0-9]{1,20}", internal_id) or not OFFSET.search(stamp):
                    raise ValueError
                at = dt.datetime.fromisoformat(stamp.replace("Z", "+00:00")).astimezone(dt.timezone.utc).isoformat()
            except ValueError:
                raise ValueError(f"Строка {index} содержит неверное время или идентификатор корреляции.") from None
            action, result = ACTIONS[kind]
            event_key = "|".join((hostname.lower(), scope, kind, at, str(correlation), str(int(internal_id))))
            events.append({"id": str(uuid.uuid5(NAMESPACE, event_key)), "occurredAt": at, "category": "corporate",
                           "source": "exchange-tracking", "action": action, "result": result,
                           "context": {"eventId": kind, "objectId": str(correlation), "exchangeScope": scope}})
    return events, skipped


class RejectRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def send(config, events):
    origin = urllib.parse.urlsplit(config.origin)
    if (origin.scheme != "https" or not origin.hostname or origin.username is not None or origin.password is not None
            or origin.path not in ("", "/") or origin.query or origin.fragment):
        raise ValueError("Укажите HTTPS origin сервера DLPsimple без пути и параметров.")
    with config.key_file.open(encoding="ascii") as key_file:
        key = key_file.read(129).strip()
    if not re.fullmatch(r"[a-f0-9]{64}", key):
        raise ValueError("Файл не содержит действительный ключ источника.")
    context = ssl.create_default_context(cafile=config.ca)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=context),
                                         RejectRedirect())
    headers = {"Authorization": f"Bearer {key}", "Content-Type": "application/json"}

    def request(endpoint, body=None):
        url = urllib.parse.urlunsplit(("https", origin.netloc, "/api/v1/device/" + endpoint, "", ""))
        data = json.dumps(body).encode() if body is not None else None
        with opener.open(urllib.request.Request(url, data=data, headers=headers), timeout=30) as reply:
            return json.loads(reply.read(1024 * 1024))

    policy = request("policy")
    if not policy["enabled"] or "corporate" not in policy["categories"]:
        raise ValueError("Действующая политика источника должна разрешать события корпоративных систем.")
    totals = {"accepted": 0, "duplicates": 0, "discarded": 0}
    for start in range(0, len(events), 100):
        result = request("events", {"events": events[start:start + 100]})
        for name in totals:
            totals[name] += int(result[name])
    return totals


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True, help="HTTPS origin DLPsimple")
    parser.add_argument("--key-file", required=True, type=pathlib.Path, help="Файл ключа источника Exchange")
    parser.add_argument("--csv", required=True, type=pathlib.Path, help="Утверждённая проекция журнала")
    parser.add_argument("--tracking-server", required=True, help="Имя Exchange Server в проекции")
    parser.add_argument("--scope", required=True, help="Согласованный код области учёта")
    parser.add_argument("--ca", help="PEM корпоративного УЦ, если он отсутствует в системном хранилище")
    args = parser.parse_args()
    try:
        rows, skipped = project(args.csv, args.tracking_server, args.scope)
        totals = send(args, rows)
    except urllib.error.HTTPError as error:
        parser.exit(1, f"DLPsimple вернул HTTP {error.code}. Проверьте адрес, ключ, политику и доступность сервера.\n")
    except (OSError, UnicodeError, csv.Error, KeyError) as error:
        parser.exit(1, f"Не удалось прочитать проекцию или обменяться данными с DLPsimple ({type(error).__name__}).\n")
    except ValueError as error:
        parser.exit(1, f"{error}\n")
    print(json.dumps({**totals, "unsupported": skipped}))
    return int(totals["discarded"] > 0)


if __name__ == "__main__":
    raise SystemExit(main())
