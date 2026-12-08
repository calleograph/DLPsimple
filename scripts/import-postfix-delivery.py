#!/usr/bin/env python3
"""Forward final outcomes from one approved Postfix route and emitter."""

import argparse
import datetime as dt
import hashlib
import ipaddress
import json
import pathlib
import re
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid


SOURCE = "postfix-delivery"
HOST = re.compile(r"[a-z0-9](?:[a-z0-9.-]{0,62}[a-z0-9])?\Z")
ALIAS = re.compile(r"[a-z][a-z0-9-]{0,47}\Z")
LOG = re.compile(
    r"(?P<stamp>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{9}Z) "
    r"[A-Z][a-z]{2} +\d{1,2} \d{2}:\d{2}:\d{2} (?P<host>[a-zA-Z0-9.-]+) "
    r"postfix/(?P<protocol>smtp|lmtp)\[\d+\]: (?P<queue>[a-zA-Z0-9]{4,32}): "
    r"to=<[^<>\r\n]{1,512}>(?:, orig_to=<[^<>\r\n]{1,512}>)?, "
    r"relay=(?P<relay>[a-zA-Z0-9.-]+)\[(?P<ip>[a-fA-F0-9:.]+)\]:(?P<port>[1-9][0-9]{0,4}), "
    r"delay=[0-9.]+, delays=[0-9./]+(?:, tls=[a-zA-Z0-9.!/-]+)?, "
    r"dsn=(?P<dsn>[25]\.[0-9]{1,3}\.[0-9]{1,3}), status=(?P<outcome>sent|bounced)(?: \([^\r\n]*\))?\Z"
)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def project(line, config):
    parts = LOG.fullmatch(line)
    if not parts or parts["host"] != config.emitter or f"{parts['relay']}:{parts['port']}" != config.relay:
        return None
    success = parts["outcome"] == "sent"
    if parts["dsn"][0] != ("2" if success else "5"):
        return None
    native = parts["stamp"]
    try:
        ipaddress.ip_address(parts["ip"])
        time = dt.datetime.fromisoformat(native[:26] + "+00:00")
    except ValueError:
        return None
    delivery = f"{SOURCE}:{config.source_id}:{native}:{parts['queue']}:{parts['protocol']}"
    digest = bytearray(hashlib.sha256(delivery.encode("ascii")).digest()[:16])
    digest[6] = (digest[6] & 15) | 128
    digest[8] = (digest[8] & 63) | 128
    return {"id": str(uuid.UUID(bytes=bytes(digest))), "occurredAt": time.isoformat(),
            "category": "corporate", "source": SOURCE,
            "action": "relay-accepted" if success else "relay-bounced",
            "result": "success" if success else "failure",
            "context": {"operationId": parts["queue"], "objectId": config.route, "protocol": parts["protocol"],
                        "eventId": parts["dsn"], "recordId": native}}


def collect(config):
    events = []
    skipped = 0
    for _ in range(10_000):
        line = sys.stdin.buffer.readline(4097)
        if not line:
            return events, skipped
        if len(line) > 4096:
            raise ValueError("Ограничьте объём нативной строки")
        try:
            event = project(line.decode("utf-8").rstrip("\r\n"), config)
        except UnicodeError:
            event = None
        if event is None:
            skipped += 1
        else:
            events.append(event)
    if sys.stdin.buffer.read(1):
        raise ValueError("Ограничьте интервал нативного журнала")
    return events, skipped


def send(config, events):
    origin = urllib.parse.urlsplit(config.dlp_origin)
    if (origin.scheme != "https" or not origin.hostname or origin.username is not None or origin.password is not None
            or origin.path not in ("", "/") or origin.query or origin.fragment):
        raise ValueError("Нужен HTTPS origin без пути и параметров")
    with config.dlp_key_file.open(encoding="ascii") as stream:
        key = stream.read(1025).strip()
    if not re.fullmatch(r"[a-fA-F0-9]{64}", key):
        raise ValueError("Проверьте ключ источника")
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=config.dlp_ca)),
        NoRedirect())

    def request(path, body=None):
        headers = {"Authorization": f"Bearer {key}", "Accept": "application/json"}
        if body is not None:
            headers["Content-Type"] = "application/json"
        request = urllib.request.Request(f"https://{origin.netloc}/api/v1/device/{path}", headers=headers,
                                         data=json.dumps(body).encode() if body is not None else None)
        with opener.open(request, timeout=20) as response:
            data = response.read(65_537)
        if len(data) > 65_536:
            raise ValueError("Недопустимый ответ DLPsimple")
        return json.loads(data) if data else None

    policy = request("policy")
    if not policy["enabled"] or "corporate" not in policy["categories"]:
        raise ValueError("Политика не разрешает корпоративные события")
    totals = {"accepted": 0, "duplicates": 0}
    for first in range(0, len(events), 100):
        batch = events[first:first + 100]
        result = request("events", {"events": batch})
        if result["discarded"] or result["accepted"] + result["duplicates"] != len(batch):
            raise ValueError("DLPsimple отклонил записи")
        for field in totals:
            totals[field] += result[field]
    request("heartbeat", {"version": SOURCE + "-v1", "policyVersion": policy["version"], "queueDepth": 0,
                           "sourceStatus": {"corporate": "ready", SOURCE: "ready"}})
    return totals


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dlp-origin", required=True)
    parser.add_argument("--dlp-ca")
    parser.add_argument("--dlp-key-file", type=pathlib.Path, required=True)
    parser.add_argument("--source-id", required=True, type=uuid.UUID)
    parser.add_argument("--emitter", required=True)
    parser.add_argument("--relay", required=True)
    parser.add_argument("--route", required=True)
    config = parser.parse_args()
    host, _, port = config.relay.partition(":")
    if (not config.source_id.int or not HOST.fullmatch(config.emitter) or not HOST.fullmatch(host)
            or not re.fullmatch(r"[1-9][0-9]{0,4}", port) or int(port) > 65_535 or not ALIAS.fullmatch(config.route)):
        parser.error("Проверьте назначение источника, имя шлюза, точный relay host:port и метку маршрута.")
    try:
        events, skipped = collect(config)
        totals = send(config, events)
        print(json.dumps({**totals, "unsupported": skipped}))
    except urllib.error.HTTPError as error:
        print(f"Импорт прерван после ответа HTTP {error.code}.", file=sys.stderr)
        return 1
    except (OSError, ValueError, KeyError, TypeError) as error:
        message = str(error) if type(error) is ValueError else type(error).__name__
        print(f"Импорт Postfix прерван. {message}.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
