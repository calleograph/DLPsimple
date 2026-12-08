#!/usr/bin/env python3
"""Before-queue Postfix Milter for DLPsimple attachment policy."""

import argparse
import email
import email.policy
import hashlib
import json
import pathlib
import re
import socketserver
import ssl
import struct
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid

SUPPORTED = {"text/plain", "application/pdf",
             "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
             "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"}
MAX_MESSAGE = 12 * 1024 * 1024
MAX_PACKET = 1024 * 1024
QUEUE = re.compile(r"[a-zA-Z0-9]{4,32}\Z")
# Skip callbacks not used for MIME reconstruction: connect, HELO, MAIL, RCPT,
# EOH, unknown commands and DATA. Headers and body remain enabled.
PROTOCOL = 0x01 | 0x02 | 0x04 | 0x08 | 0x40 | 0x100 | 0x200


class Rejected(Exception):
    pass


class Unavailable(Exception):
    pass


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def attachments(message):
    for part in message.walk():
        if part.is_multipart():
            continue
        media = part.get_content_type().lower()
        if media not in SUPPORTED or (media == "text/plain" and part.get_content_disposition() != "attachment"):
            continue
        payload = part.get_payload(decode=True)
        if not payload or len(payload) > 8 * 1024 * 1024 or (media == "text/plain" and len(payload) > 128 * 1024):
            raise Rejected("550 5.7.1 Attachment cannot be scanned")
        yield media, payload


def scan(media, payload, operation, queue, config):
    query = urllib.parse.urlencode({"route": config.route, "queue": queue})
    request = urllib.request.Request(f"{config.dlp_origin}/api/v1/device/mail-attachments/{operation}?{query}",
        data=payload, headers={"Authorization": f"Bearer {config.key}", "Content-Type": media,
                               "Accept": "application/json"}, method="PUT")
    try:
        with config.opener.open(request, timeout=20) as response:
            body = response.read(65537)
            status = response.status
    except urllib.error.HTTPError as error:
        body = error.read(65537)
        status = error.code
    except (OSError, ValueError) as error:
        raise Unavailable from error
    if len(body) > 65536:
        raise Unavailable
    try:
        result = json.loads(body)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise Unavailable from error
    if not isinstance(result, dict) or result.get("operationId") != str(operation):
        raise Unavailable
    decision = result.get("decision")
    if status in (200, 201) and decision == "allowed":
        return
    if status == 403 and decision == "blocked":
        raise Rejected("550 5.7.1 Attachment rejected by DLP policy")
    if status == 422 and decision == "unscannable":
        raise Rejected("550 5.7.1 Attachment cannot be scanned")
    raise Unavailable


def evaluate(raw, queue, config):
    if not QUEUE.fullmatch(queue):
        raise Unavailable
    try:
        message = email.message_from_bytes(raw, policy=email.policy.SMTP)
        selected = list(attachments(message))
    except (email.errors.MessageError, ValueError) as error:
        raise Rejected("550 5.7.1 Message cannot be scanned") from error
    for media, payload in selected:
        operation = uuid.uuid5(config.source_id, f"{queue}:{hashlib.sha256(payload).hexdigest()}")
        scan(media, payload, operation, queue, config)
    return None


def packet(command, payload=b""):
    body = command + payload
    return struct.pack("!I", len(body)) + body


def reply(stream, data):
    stream.write(data)
    stream.flush()


def read_packet(stream):
    header = stream.read(4)
    if not header:
        return None
    if len(header) != 4:
        raise ValueError("short Milter packet")
    size = struct.unpack("!I", header)[0]
    if not 1 <= size <= MAX_PACKET:
        raise ValueError("invalid Milter packet size")
    body = stream.read(size)
    if len(body) != size:
        raise ValueError("truncated Milter packet")
    return body[:1], body[1:]


def serve(stream, config):
    headers = bytearray()
    body = bytearray()
    macros = {}
    oversized = False
    while request := read_packet(stream):
        command, payload = request
        if command == b"O":
            reply(stream,packet(b"O", struct.pack("!III", 6, 0, PROTOCOL)))
        elif command == b"D":
            fields = payload[1:].split(b"\0")
            if len(payload) >= 2 and len(fields) >= 2:
                macros[fields[0].decode("ascii", "replace")] = fields[1].decode("ascii", "replace")
        elif command == b"L":
            fields = payload.split(b"\0")
            if len(fields) != 3 or not fields[0] or len(headers) + len(payload) > 1024 * 1024:
                raise ValueError("invalid header")
            headers.extend(fields[0] + b": " + fields[1] + b"\r\n")
            reply(stream,packet(b"c"))
        elif command == b"B":
            if len(headers) + len(body) + len(payload) > MAX_MESSAGE:
                oversized = True
            elif not oversized:
                body.extend(payload)
            reply(stream,packet(b"c"))
        elif command in (b"E", b"A"):
            if command == b"E":
                if oversized:
                    response = packet(b"y", b"552 5.3.4 Message size exceeds fixed limit\0")
                else:
                    try:
                        evaluate(bytes(headers + b"\r\n" + body),
                                 macros.get("i", hashlib.sha256(headers + body).hexdigest()[:16]), config)
                        response = packet(b"a")
                    except Rejected as error:
                        response = packet(b"y", str(error).encode("ascii") + b"\0")
                    except (Unavailable, OSError, ValueError, email.errors.MessageError):
                        response = packet(b"y", b"451 4.7.1 Attachment scanning temporarily unavailable\0")
                reply(stream, response)
            headers.clear()
            body.clear()
            macros.clear()
            oversized = False
        elif command == b"Q":
            return
        else:
            reply(stream,packet(b"c"))


class MilterServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
    daemon_threads = True
    allow_reuse_address = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--listen", default="127.0.0.1:8899")
    parser.add_argument("--dlp-origin", required=True)
    parser.add_argument("--dlp-ca")
    parser.add_argument("--dlp-key-file", type=pathlib.Path, required=True)
    parser.add_argument("--source-id", required=True, type=uuid.UUID)
    parser.add_argument("--route", required=True)
    args = parser.parse_args()
    origin = urllib.parse.urlsplit(args.dlp_origin)
    host, separator, port = args.listen.rpartition(":")
    if (origin.scheme != "https" or not origin.hostname or origin.username is not None or origin.password is not None
            or origin.path not in ("", "/") or origin.query or origin.fragment or not separator
            or not re.fullmatch(r"[a-z][a-z0-9-]{0,47}", args.route) or not port.isdigit() or not 1 <= int(port) <= 65535):
        parser.error("Проверьте HTTPS origin, адрес прослушивания и метку маршрута.")
    key = args.dlp_key_file.read_text(encoding="ascii").strip()
    if not re.fullmatch(r"[a-fA-F0-9]{64}", key):
        parser.error("Проверьте ключ источника.")
    args.dlp_origin = origin.geturl().rstrip("/")
    args.key = key
    args.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}),
        urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=args.dlp_ca)), NoRedirect())
    with MilterServer((host, int(port)), lambda request, client, server: serve(request.makefile("rwb"), args)) as service:
        service.serve_forever()


if __name__ == "__main__":
    sys.exit(main())
