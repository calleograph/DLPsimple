#!/usr/bin/env python3
"""Exercise DLPsimple before-queue policy with two real Postfix nodes."""
import argparse
import email
import email.policy
import importlib.util
import json
import os
import re
import smtplib
import subprocess
import tempfile
import time
import uuid
from email.message import EmailMessage
from hashlib import sha256
from pathlib import Path

spec = importlib.util.spec_from_file_location("server_smoke", Path(__file__).with_name("server-smoke.py"))
test = importlib.util.module_from_spec(spec)
spec.loader.exec_module(test)


def mail(payload, media="text/plain", name="fixture.txt"):
    message = EmailMessage()
    message["From"] = "synthetic-sender@example.test"
    message["To"] = "synthetic-recipient@example.test"
    message["Subject"] = "synthetic-private-subject"
    message.set_content("ordinary body")
    maintype, subtype = media.split("/", 1)
    message.add_attachment(payload, maintype=maintype, subtype=subtype, filename=name)
    return message


def docker(*args, data=None):
    return subprocess.run(["docker", *args], input=data, capture_output=True, check=True).stdout


def prepare(config, work):
    call = test.Api(config, work).call
    assert call("GET", "/session")["setupRequired"], "use a disposable DLPsimple instance"
    password = "Synthetic Postfix lab password 7853"
    owner = call("POST", "/setup", data={"token": Path(config.bootstrap).read_text().strip(),
        "organization": "DLPsimple isolated Postfix Milter", "username": "evidence-owner", "password": password})
    call("POST", "/login", actor="owner", data=dict(username=owner["username"], password=password,
                                                     code=test.code(owner["totpSecret"])))
    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["file", "corporate"],
        applications=[], description="Approved isolated Postfix route"))
    milter = call("POST", "/sources", actor="owner", data=dict(kind="postfix-milter", name="Postfix attachment check"))
    delivery = call("POST", "/sources", actor="owner", data=dict(kind="corporate", name="Postfix delivery log"))
    call("POST", "/rules", actor="owner", data=dict(label="Synthetic employee identifier", field="documentText",
        mode="regex", pattern=r"EMP-SYN-[0-9]{6}", category="file", severity="high", effect="block"))
    Path(config.key_file).write_text(milter["deviceToken"] + "\n")
    os.chmod(config.key_file, 0o600)
    Path(config.delivery_key_file).write_text(delivery["deviceToken"] + "\n")
    os.chmod(config.delivery_key_file, 0o600)
    state = {"milter": milter, "delivery": delivery}
    Path(config.state).write_text(json.dumps(state, indent=2) + "\n")
    os.chmod(config.state, 0o600)
    identifier = str(uuid.uuid4())
    call("PUT", "/device/mail-attachments/" + identifier + "?route=corp-relay&queue=F059A546F83",
         key=delivery["deviceToken"], status=403, headers={"Content-Type": "text/plain"}, raw=b"unauthorized")
    print(json.dumps({"prepared": True, "milterDeviceId": milter["deviceId"], "deliveryDeviceId": delivery["deviceId"]}))


def verify(config, work):
    state = json.loads(Path(config.state).read_text())
    call = test.Api(config, work).call
    gateway = (config.gateway_host, config.gateway_port)
    allowed_payload = b"Unrestricted internal lesson\n"
    blocked_payload = b"Fixture record EMP-SYN-837201\n"

    def send(smtp, message):
        return smtp.sendmail(message["From"], [message["To"]], message.as_bytes())

    rejected_codes = []
    with smtplib.SMTP(*gateway, timeout=30) as smtp:
        assert send(smtp, mail(allowed_payload)) == {}
        for payload, media, name in ((blocked_payload, "text/plain", "blocked.txt"),
                                     (b"not a PDF", "application/pdf", "broken.pdf")):
            try:
                send(smtp, mail(payload, media, name))
                raise AssertionError("message was unexpectedly accepted")
            except smtplib.SMTPDataError as error:
                assert 500 <= error.smtp_code < 600, error
                rejected_codes.append(error.smtp_code)
    docker("stop", config.milter_container)
    try:
        try:
            with smtplib.SMTP(*gateway, timeout=30) as smtp:
                send(smtp, mail(b"Temporarily held lesson\n"))
            raise AssertionError("message was accepted without a scanner")
        except smtplib.SMTPResponseException as error:
            assert 400 <= error.smtp_code < 500, error
    finally:
        docker("start", config.milter_container)
    time.sleep(2)

    logs = docker("logs", "--timestamps", config.gateway_container).decode()
    sent = [line for line in logs.splitlines() if "status=sent" in line and "relay=mail-destination[" in line]
    assert len(sent) == 1, sent
    queue = sent[0].split("]: ", 1)[1].split(":", 1)[0]
    assert logs.count("NOQUEUE:") >= 3 and queue
    assert "451 4.7.1" in logs and rejected_codes == [550, 550], (rejected_codes, logs)
    cancelled = re.findall(r"([A-Z0-9]{4,32}): removed \(canceled\)", logs)
    assert len(cancelled) == 2, cancelled
    for identifier in cancelled:
        assert identifier + ": from=" not in logs and identifier + ": to=" not in logs, identifier
    assert logs.count("milter-reject: END-OF-MESSAGE") == 2, logs

    files = docker("exec", config.destination_container, "bash", "-lc",
                   "find /home/synthetic-recipient/Maildir/new -type f -print").decode().splitlines()
    assert len(files) == 1, files
    with tempfile.TemporaryDirectory(prefix="dlpsimple-postfix-message-", dir=work) as scratch:
        delivered_path = Path(scratch) / "message"
        docker("cp", f"{config.destination_container}:{files[0]}", delivered_path)
        delivered = delivered_path.read_bytes()
    email_message = email.message_from_bytes(delivered, policy=email.policy.SMTP)
    received = [part.get_payload(decode=True) for part in email_message.walk()
                if part.get_content_disposition() == "attachment"]
    assert received == [allowed_payload], received

    command = ["docker", "exec", "-i", config.milter_container, "python3", "-I",
               "/src/scripts/import-postfix-delivery.py", "--dlp-origin", "https://dlp.test:8443",
               "--dlp-ca", "/fixture/tls-ca.pem", "--dlp-key-file", "/fixture/delivery.key",
               "--source-id", state["delivery"]["deviceId"], "--emitter", "postfix-gateway",
               "--relay", "mail-destination:25", "--route", "corp-relay"]
    imported = json.loads(subprocess.run(command, input=logs.encode(), capture_output=True, check=True).stdout)
    assert imported["accepted"] == 1, imported

    events = call("GET", test.params("/events", deviceId=state["milter"]["deviceId"], category="file"), actor="owner")
    assert len(events) == 3, events
    assert all(event["source"] == "postfix-milter" for event in events), events
    by_result = {event["result"]: event for event in events}
    assert set(by_result) == {"allowed", "blocked", "unscannable"}, events
    allowed = by_result["allowed"]
    assert allowed["context"]["recordId"] == queue and allowed["context"]["sha256"] == sha256(allowed_payload).hexdigest()
    assert allowed["resultLabel"] == "Вложение разрешено" and allowed["actionLabel"] == "Проверка вложения Postfix"
    deliveries = call("GET", test.params("/events", deviceId=state["delivery"]["deviceId"], category="corporate"), actor="owner")
    assert len(deliveries) == 1 and deliveries[0]["context"]["operationId"] == queue, deliveries
    assert all("documentText" not in event["context"] for event in events)
    assert call("GET", "/events/coverage/" + state["milter"]["deviceId"], actor="owner")["sources"][0]["count"] == 3

    replay = call("PUT", "/device/mail-attachments/" + allowed["id"] + "?route=corp-relay&queue=" + queue,
                  key=state["milter"]["deviceToken"], status=200, headers={"Content-Type": "text/plain"}, raw=allowed_payload)
    assert replay["decision"] == "allowed" and replay["repeated"], replay
    call("POST", "/rules", actor="owner", data=dict(label="Changed policy fixture", field="documentText",
        mode="contains", pattern="future-marker", category="file", severity="low", effect="detect"))
    call("PUT", "/device/mail-attachments/" + allowed["id"] + "?route=corp-relay&queue=" + queue,
         key=state["milter"]["deviceToken"], status=409, headers={"Content-Type": "text/plain"}, raw=allowed_payload)
    case = call("POST", "/cases", actor="owner", status=201, data=dict(title="Postfix before-queue verification",
        description="Synthetic isolated route", basis="Approved test", severity="high"))
    path = "/cases/" + case["id"]
    for event in [*events, *deliveries]:
        call("POST", path + "/events", actor="owner", data={"eventId": event["id"]}, status=204)
    call("PATCH", path, actor="owner", status=204, data=dict(status="review",
        findings="Разрешённое вложение доставлено вторым узлом Postfix. Запрещённое и нечитаемое получили 5xx до очереди; при остановке Milter получен 4xx.",
        limitations="Проверен только выделенный маршрут SMTP с поддерживаемыми форматами вложений."))
    artifacts = Path(config.output)
    artifacts.mkdir(exist_ok=True)
    for fmt in ("pdf", "csv"):
        data = call("GET", path + "/report?format=" + fmt + ("&preset=management" if fmt == "pdf" else ""),
                    actor="owner", binary=True)
        if fmt == "pdf":
            assert data.startswith(b"%PDF-")
            text = docker("exec", "-i", config.dlp_container, "pdftotext", "-", "-", data=data)
            assert "Решения о передаче документов".encode() in text and "Вложение разрешено".encode() in text
        else:
            text = data
        assert queue.encode() in text and b"EMP-SYN-837201" not in text
        assert b"synthetic-sender@example.test" not in text and b"synthetic-private-subject" not in text
        assert b"Unrestricted internal lesson" not in text
        (artifacts / ("postfix-milter-report." + fmt)).write_bytes(data)
    evidence = {"postfix": "3.10.13", "queueId": queue, "allowedSha256": sha256(allowed_payload).hexdigest(),
                "deliveredAttachments": len(received), "mailDecisions": {key: value["id"] for key, value in by_result.items()},
                "deliveryEventId": deliveries[0]["id"], "caseId": case["id"], "import": imported}
    (artifacts / "postfix-milter-verification.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(evidence, ensure_ascii=False))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=("prepare", "verify"), required=True)
    parser.add_argument("--origin", default="https://dlp.test")
    parser.add_argument("--ca")
    parser.add_argument("--connect-to")
    parser.add_argument("--bootstrap")
    parser.add_argument("--state", required=True)
    parser.add_argument("--key-file", required=True)
    parser.add_argument("--delivery-key-file", required=True)
    parser.add_argument("--gateway-host", default="127.0.0.1")
    parser.add_argument("--gateway-port", type=int, default=2525)
    parser.add_argument("--gateway-container", default="dlpmilter-gateway")
    parser.add_argument("--destination-container", default="dlpmilter-destination")
    parser.add_argument("--milter-container", default="dlpmilter-scanner")
    parser.add_argument("--dlp-container", default="dlpmilter-final-web-1")
    parser.add_argument("--output", required=True)
    args = parser.parse_args()
    work = str(Path(args.state).parent)
    if args.phase == "prepare":
        prepare(args, work)
    else:
        verify(args, work)


if __name__ == "__main__":
    main()
