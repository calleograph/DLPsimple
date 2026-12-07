#!/usr/bin/env python3
"""Exercise the API on a newly installed, isolated synthetic instance."""
import argparse
import base64
import csv
import datetime as dt
import hashlib
import hmac
import io
import json
import mimetypes
import pathlib
import struct
import subprocess
import tempfile
import time
import urllib.parse
import uuid
import zipfile
import zlib


def expect(condition, message):
    if not condition:
        raise AssertionError(message)


def code(seed):
    key = base64.b32decode(seed + "=" * (-len(seed) % 8))
    digest = hmac.digest(key, (int(time.time()) // 30).to_bytes(8, "big"), "sha1")
    offset = digest[-1] & 15
    value = (int.from_bytes(digest[offset:offset + 4], "big") & 0x7FFFFFFF) % 1_000_000
    return f"{value:06d}"


def png():
    def chunk(name, body):
        return struct.pack(">I", len(body)) + name + body + struct.pack(">I", zlib.crc32(name + body))
    width, height = 320, 160
    pixels = (b"\x00" + b"\xff" * width) * height
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 0, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b""))


class Api:
    def __init__(self, config, temporary):
        self.config = config
        self.temp = pathlib.Path(temporary)

    def call(self, method, path, *, status=200, data=None, actor=None, key=None, upload=None,
             binary=False, csrf=True):
        cfg = self.config
        command = ["curl", "--silent", "--show-error", "--max-time", "75", "--noproxy", "*",
                   "--request", method, "--write-out", "\n%{http_code}", "--cacert", cfg.ca]
        if cfg.connect_to:
            command += ["--connect-to", cfg.connect_to]
        if csrf:
            command += ["--header", "X-DLP-Request: 1"]
        if actor:
            jar = self.temp / (actor + ".cookies")
            command += ["--cookie", str(jar), "--cookie-jar", str(jar)]
        if key:
            command += ["--header", f"Authorization: Bearer {key}"]
        if data is not None:
            command += ["--header", "Content-Type: application/json", "--data-binary", "@-"]
        if upload:
            file, linked = upload
            media = mimetypes.guess_type(file)[0] or "application/octet-stream"
            command += ["--form", f"file=@{file};type={media}", "--form", f"eventId={linked}"]
        target = cfg.origin.rstrip("/") + (path if path == "/healthz" else "/api/v1" + path)
        command.append(target)
        request = json.dumps(data).encode() if data is not None else None
        raw = subprocess.run(command, input=request, capture_output=True, check=True).stdout
        body, _, code_line = raw.rpartition(b"\n")
        expect(code_line == str(status).encode(), f"{method} {path}: HTTP {code_line!r}, expected {status}")
        if binary or not body:
            return body
        return json.loads(body)


def smoke(config):
    with tempfile.TemporaryDirectory(prefix="dlpsimple-api-test-") as directory:
        api = Api(config, directory)
        call = api.call
        expect(call("GET", "/healthz")["status"] == "ok", "healthz")
        expect(call("GET", "/session")["setupRequired"], "clean fixture required")
        password = "Synthetic smoke password 2026"
        setup = dict(token=pathlib.Path(config.bootstrap).read_text().strip(),
                     organization="Synthetic trials", username="trial-owner", password=password)
        call("POST", "/setup", status=403, data=setup, csrf=False)
        owner = call("POST", "/setup", data=setup)
        call("POST", "/setup", status=409, data=setup)
        owner_login = dict(username=owner["username"], password=password, code=code(owner["totpSecret"]))
        call("POST", "/login", data=owner_login, actor="owner")
        call("POST", "/login", data=owner_login, status=401)
        analyst = call("POST", "/users", actor="owner", data=dict(username="other-analyst",
                                                                password=password, role="analyst"))
        admin = call("POST", "/users", actor="owner", data=dict(username="technical-admin",
                                                            password=password, role="admin"))
        for user, actor in [(analyst, "analyst"), (admin, "admin")]:
            call("POST", "/login", actor=actor, data=dict(username=user["username"], password=password,
                                                         code=code(user["totpSecret"])))

        old_policy = call("GET", "/policies", actor="owner")[0]
        policy = call("POST", "/policies", actor="owner", data=dict(enabled=True,
            categories=["session", "application"], applications=["synthetic.exe"], contact="support@example.test",
            description="Synthetic audit on allowlisted applications"))
        assert policy["version"] > old_policy["version"]

        invitation = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
        enrollment = dict(token=invitation, hostname="trial-client", os="Windows test", version="0.1.0")
        device = call("POST", "/enroll", data=enrollment)
        call("POST", "/enroll", data=enrollment, status=401)
        call("GET", "/fleet/devices", actor="analyst", status=403)
        page = call("GET", "/fleet/devices?status=pending&size=1", actor="admin")
        expect(page["total"] == 1 and page["items"][0]["lastSeen"] is None, "enrollment is not a heartbeat")
        call("PATCH", "/fleet/devices/group", actor="admin", status=409,
             data=dict(ids=[device["deviceId"], str(uuid.uuid4())], group="Fleet Test"))
        expect(call("GET", "/fleet/devices?group=", actor="admin")["total"] == 1, "bulk assignment is atomic")
        call("PATCH", "/fleet/devices/group", actor="admin", data=dict(ids=[device["deviceId"]], group="Fleet Test"))
        filtered = call("GET", "/fleet/devices?q=TRIAL&group=Fleet%20Test&version=0.1.0&page=1&size=1", actor="admin")
        expect(filtered["total"] == 1 and filtered["items"][0]["group"] == "Fleet Test", "fleet filters")
        call("GET", "/windows-deployment/assignment", status=401)
        key_response = call("POST", "/fleet/windows-rollouts/key", actor="admin", data={"deviceId": device["deviceId"]})
        call("GET", "/windows-deployment/assignment", key=key_response["token"], status=204)
        next_key = call("POST", "/fleet/windows-rollouts/key", actor="admin", data={"deviceId": device["deviceId"]})
        expect(next_key["token"] != key_response["token"], "group key rotation")
        call("GET", "/windows-deployment/assignment", key=key_response["token"], status=401)
        call("POST", "/fleet/windows-rollouts", actor="admin", status=400,
             data={"group": "Fleet Test", "packageName": "unapproved.exe"})
        key = device["deviceToken"]
        current_policy = call("GET", "/device/policy", key=key)
        expect(current_policy["version"] == policy["version"], "policy delivered")
        call("POST", "/device/heartbeat", key=key, status=204,
             data=dict(version="0.1.0", policyVersion=policy["version"], queueDepth=1,
                       error="", sourceStatus={"session": "healthy"}))
        counts = call("GET", "/fleet/versions", actor="admin")
        expect(counts[0]["online"] == 1 and counts[0]["pending"] == 0, "heartbeat confirmed version")
        audit = call("GET", "/audit?action=rotate_windows_deployment_key&q=" + device["deviceId"] + "&limit=1", actor="owner")
        expect(len(audit) == 1 and audit[0]["target"] == device["deviceId"], "audit filters")
        previous = call("GET", f"/audit?action=rotate_windows_deployment_key&before={audit[0]['id']}&limit=1", actor="owner")
        expect(len(previous) == 1 and previous[0]["id"] < audit[0]["id"], "audit cursor")
        now = dt.datetime.now(dt.timezone.utc)
        event_id = str(uuid.uuid4())
        item = dict(id=event_id, occurredAt=now.isoformat(), category="application", source="synthetic-source",
                    account="trial-profile", session="test-session", action="foreground", result="observed",
                    context={"application": "synthetic.exe", "seconds": "5", "unapprovedField": "omit-me"})
        batch = {"events": [item, dict(item, id=str(uuid.uuid4()), context={"application": "out-of-policy.exe"})]}
        first = call("POST", "/device/events", key=key, data=batch)
        expect(first == {"accepted": 1, "discarded": 1, "duplicates": 0}, "allowed app plus denied app")
        repeated = call("POST", "/device/events", key=key, data=batch)
        expect(repeated["duplicates"] == 1, "idempotent event")
        query = urllib.parse.urlencode({"deviceId": device["deviceId"], "account": "trial-profile"})
        events = call("GET", "/events?" + query, actor="owner")
        expect(len(events) == 1 and events[0]["id"] == event_id, "filtered timeline")
        expect("unapprovedField" not in events[0]["context"], "allowlisted context")
        call("GET", "/events", actor="admin", status=403)

        source = call("POST", "/sources", actor="owner", data={"name": "Synthetic portal", "kind": "corporate"})
        source_id = source["deviceId"]
        call("PATCH", "/devices/" + source_id + "/group", actor="owner", status=204,
             data={"group": "test-sources"})
        group_policy = call("POST", "/policies", actor="owner", data=dict(
            enabled=True, categories=["corporate"], applications=[], contact="", group="test-sources",
            contentFields=["searchQuery"], description="Approved synthetic searches"))
        expect(call("GET", "/device/policy", key=source["deviceToken"])["version"] == group_policy["version"],
               "scoped policy delivered")
        rule = call("POST", "/rules", actor="admin", data=dict(label="Synthetic rule", category="corporate",
            field="searchQuery", mode="dictionary", pattern="different word\nsupport", severity="medium",
            conditions=[{"field": "result", "mode": "equals", "pattern": "ok"}]))
        portal_event = dict(item, id=str(uuid.uuid4()), category="corporate", source="synthetic-corporate",
                            action="search-executed", result="ok",
                            context={"searchQuery": "support portal", "commandText": "excluded by policy"})
        accepted = call("POST", "/device/events", key=source["deviceToken"], data={"events": [portal_event]})
        expect(accepted["accepted"] == 1, "approved source event")
        result = call("GET", "/events?deviceId=" + source_id, actor="analyst")
        expect(result[0]["context"] == {"searchQuery": "support portal"}, "approved corporate content only")
        triggered = call("GET", "/incidents", actor="analyst")
        expect(any(row["ruleId"] == rule["id"] and row["eventId"] == portal_event["id"] for row in triggered),
               "content rule created incident")
        call("POST", "/rules/" + rule["id"] + "/disable", actor="admin", status=204)
        case = call("POST", "/cases", actor="owner", status=201,
                    data=dict(title="Синтетическое расследование", description="Проверка хронологии",
                              basis="Synthetic test", severity="medium",
                              **{"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": now.isoformat()}))
        path = "/cases/" + case["id"]
        call("GET", path, actor="admin", status=403)
        call("GET", path, actor="analyst", status=404)
        call("POST", path + "/events", actor="owner", status=204, data={"eventId": event_id})
        call("POST", path + "/comments", actor="owner", data={"text": "Тестовый факт", "kind": "fact"})
        call("PATCH", path, actor="owner", status=204, data={"status": "review", "findings": "Вывод на проверке"})
        image = png()
        file = pathlib.Path(directory) / "fixture.png"
        file.write_bytes(image)
        material = call("POST", path + "/materials", actor="owner", status=201, upload=(file, event_id))
        expect(material["sha256"] == hashlib.sha256(image).hexdigest(), "material digest")
        material_path = path + "/materials/" + material["id"]
        expect(call("GET", material_path, actor="owner", binary=True) == image, "material integrity")
        document = pathlib.Path(directory) / "evidence.txt"
        text = "Синтетический текст для поиска".encode()
        document.write_bytes(text)
        added = call("POST", path + "/materials", actor="owner", status=201, upload=(document, event_id))
        expect(added["ocrText"] == text.decode(), "UTF-8 document extraction")
        call("GET", material_path, actor="analyst", status=404)
        call("POST", path + "/members", actor="owner", status=204, data={"username": analyst["username"]})
        accessible = call("GET", path, actor="analyst")
        expect(len(accessible["events"]) == 1 and len(accessible["materials"]) == 2, "case links")
        report = path + "/report?format="
        comma = call("GET", report + "csv", actor="analyst", binary=True).decode("utf-8-sig")
        expect(len(list(csv.reader(io.StringIO(comma)))) == 2, "CSV includes event")
        with zipfile.ZipFile(io.BytesIO(call("GET", report + "xlsx", actor="analyst", binary=True))) as sheet:
            expect("xl/worksheets/events.xml" in sheet.namelist(), "XLSX structure")
        with zipfile.ZipFile(io.BytesIO(call("GET", report + "zip", actor="analyst", binary=True))) as bundle:
            manifest = json.loads(bundle.read("manifest.json"))
            for entry in manifest["entries"]:
                expect(hashlib.sha256(bundle.read(entry["path"])).hexdigest() == entry["sha256"], "manifest integrity")
        pdf = call("GET", report + "pdf", actor="analyst", binary=True)
        expect(pdf.startswith(b"%PDF-"), "PDF structure")
        generated = pathlib.Path(directory) / "report.pdf"
        generated.write_bytes(pdf)
        parsed = call("POST", path + "/materials", actor="owner", status=201, upload=(generated, event_id))
        expect("DLPsimple" in parsed["ocrText"], "local PDF text extraction")
        call("DELETE", path + "/members/" + analyst["username"], actor="owner", status=204)
        call("GET", path, actor="analyst", status=404)
        call("POST", "/devices/" + device["deviceId"] + "/revoke", actor="admin", status=204)
        call("GET", "/device/policy", key=key, status=401)
        call("GET", "/windows-deployment/assignment", key=next_key["token"], status=401)
        audit = call("GET", "/audit", actor="owner")
        expect({"view_material", "export_case", "revoke_device"} <= {row["action"] for row in audit},
               "administrative and evidence audit")
        phrase = "Synthetic configuration archive passphrase"
        config = call("POST", "/configuration/export", actor="owner", data={"passphrase": phrase}, binary=True)
        expect(config.startswith(b"DLPcfg1") and b"Synthetic trials" not in config, "encrypted configuration")
        restore = dict(passphrase=phrase, content=base64.b64encode(config).decode())
        call("POST", "/configuration/import", actor="owner", status=400,
             data=dict(restore, passphrase="Synthetic incorrect passphrase"))
        restored = call("POST", "/configuration/import", actor="owner", data=restore)
        expect(restored["organization"] == "Synthetic trials" and restored["policies"] == 2, "portable configuration")
        group = "Inventory Trial"
        token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group})["token"]
        inventory_device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="inventory-client"))
        inventory_key = inventory_device["deviceToken"]
        snapshot = dict(snapshotId=str(uuid.uuid4()), collectedAt=dt.datetime.now(dt.timezone.utc).isoformat(),
                        items=[dict(name="Synthetic Editor", publisher="Synthetic Publisher", version="1.2.3")])
        call("POST", "/device/software-inventory", key=inventory_key, data=snapshot, status=403)
        call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["software-inventory"],
             group=group, applications=[], description="Explicit synthetic inventory policy"))
        expect(call("POST", "/device/software-inventory", key=inventory_key, data=snapshot)["accepted"], "opt-in inventory")
        expect(call("POST", "/device/software-inventory", key=inventory_key, data=snapshot)["duplicate"], "inventory retry")
        call("GET", "/fleet/software", actor="analyst", status=403)
        inventory = call("GET", "/fleet/software?q=editor&group=Inventory%20Trial", actor="admin")
        expect(inventory["total"] == 1 and inventory["items"][0]["devices"] == 1, "software inventory filters")
        print("DLPsimple API: setup/MFA, registration, policy, authorized timeline, case isolation, OCR and exports passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True, help="HTTPS origin of a new synthetic instance")
    parser.add_argument("--ca", required=True, help="PEM certificate for the fixture")
    parser.add_argument("--bootstrap", required=True, help="Read bootstrap token from this file")
    parser.add_argument("--connect-to", help="curl host:port:connect-host:connect-port override")
    smoke(parser.parse_args())
