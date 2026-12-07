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


def params(path, **values):
    return path + "?" + urllib.parse.urlencode(values)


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


def verify_timeline(call, device_id, device_key, item, portal_event, now):
    invitation = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
    call("POST", "/enroll", data=dict(token=invitation, hostname="trial-unobserved", os="Windows test", version="0.1.0"))
    call("GET", "/devices", actor="analyst", status=403)
    call("GET", "/events/subjects?q=trial", actor="admin", status=403)
    call("GET", "/events/subjects?q=x", actor="analyst", status=400)
    call("GET", "/events/subjects?q=trial&from=2020-01-01&to=2025-01-01", actor="analyst", status=400)
    expect(call("GET", params("/events/subjects", q="%_"), actor="analyst") == {"devices": [], "accounts": []},
           "subject wildcard characters are literal")
    past = call("GET", params("/events/subjects", q="trial", to=(now - dt.timedelta(seconds=1)).isoformat()),
                actor="analyst")
    expect(past == {"devices": [], "accounts": []}, "subject search respects the time window")
    subjects = call("GET", "/events/subjects?q=TRIAL", actor="analyst")
    expect([entry["deviceId"] for entry in subjects["devices"]] == [device_id], "devices require observed events")
    expect(set(subjects["devices"][0]) == {"deviceId", "hostname", "sourceKind", "lastSeenAt"},
           "subject lookup excludes fleet management data")
    expect([entry["account"] for entry in subjects["accounts"]] == [item["account"]], "lookup includes observed accounts")

    windows_events = [
        dict(item, id=str(uuid.uuid4()), category="administration", source="windows-security",
             action="group-member-added", account="trial-profile-backup", context={"eventId": "4732"}),
        dict(item, id=str(uuid.uuid4()), category="powershell", source="windows-powershell",
             action="script-block-processed", account=item["account"].upper(), context={"eventId": "4104"}),
        dict(item, id=str(uuid.uuid4()), category="powershell", source="powershell-7",
             action="script-block-processed", context={"eventId": "4104"}),
    ]
    pushed = call("POST", "/device/events", key=device_key, data={"events": windows_events})
    expect(pushed["accepted"] == len(windows_events), "synthetic Windows event sources")
    deduplicated = call("GET", "/events/subjects?q=trial-profile", actor="analyst")["accounts"]
    expect(sorted(row["account"].lower() for row in deduplicated) == ["trial-profile", "trial-profile-backup"],
           "account lookup preserves distinct observed identities while folding case")
    bounded = [dict(item, id=str(uuid.uuid4()), account=f"bounded-fixture-{index:02}") for index in range(52)]
    expect(call("POST", "/device/events", key=device_key, data={"events": bounded})["accepted"] == len(bounded),
           "synthetic subject limit fixtures")
    expect(len(call("GET", "/events/subjects?q=bounded-fixture&limit=100", actor="analyst")["accounts"]) == 50,
           "account lookup upper bound")
    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["browser", "powershell"],
        applications=[], group="timeline-collectors", description="Synthetic registered sources"))
    for kind, name, category, source, metadata in (
            ("browser", "Synthetic browser", "browser", "managed-browser", {"domain": "support.example.test"}),
            ("wef", "Synthetic WEF collector", "powershell", "windows-powershell", {"originHost": "original.example.test"})):
        registered = call("POST", "/sources", actor="owner", data={"name": name, "kind": kind})
        call("PATCH", "/devices/" + registered["deviceId"] + "/group", actor="owner", status=204,
             data={"group": "timeline-collectors"})
        observation = dict(item, id=str(uuid.uuid4()), category=category, source=source, account=None, context=metadata)
        accepted = call("POST", "/device/events", key=registered["deviceToken"], data={"events": [observation]})
        expect(accepted["accepted"] == 1, f"synthetic {kind} event accepted")
        filtered = call("GET", params("/events", origin=kind), actor="analyst")
        expect(len(filtered) == 1 and filtered[0]["id"] == observation["id"] and filtered[0]["origin"] == kind and
               filtered[0]["context"] == metadata, f"{kind} uses the registered origin and preserves allowed metadata")
        if kind == "wef":
            lookup = call("GET", "/events/subjects?q=Synthetic+WEF", actor="analyst")
            expect(len(lookup["devices"]) == 1 and lookup["devices"][0]["sourceKind"] == "wef" and
                   lookup["devices"][0]["hostname"] == name, "registered WEF source identified as a collector")

    matching = call("GET", params("/events", account=item["account"].upper()), actor="analyst")
    expect({row["id"] for row in matching} == {item["id"], portal_event["id"], *(e["id"] for e in windows_events[1:])},
           "exact case-insensitive account across sources")
    expect(all("materials" not in row for row in matching), "general timeline hides case material metadata")
    expect(call("GET", "/events?account=trial-prof", actor="analyst") == [], "partial account is only a lookup")
    security = call("GET", "/events?origin=windows-security", actor="analyst")
    expect([row["id"] for row in security] == [windows_events[0]["id"]], "Windows Security origin uses event source")
    powershell = params("/events", deviceId=device_id, category="powershell", origin="powershell", limit=1)
    first = call("GET", powershell, actor="analyst")
    second = call("GET", powershell + "&before=" + first[0]["id"], actor="analyst")
    expect([first[0]["id"], second[0]["id"]] == sorted(e["id"] for e in windows_events[1:]) and
           first[0]["occurredAt"] == second[0]["occurredAt"], "cursor sorts UUIDs at the same event time")
    expect(call("GET", powershell + "&before=" + second[0]["id"], actor="analyst") == [], "cursor exhaustion")
    call("GET", powershell + "&before=" + portal_event["id"], actor="analyst", status=404)
    call("GET", "/events?origin=invalid-origin", actor="analyst", status=400)
    call("GET", "/events?material=png", actor="analyst", status=400)
    call("GET", "/events/activity?material=png", actor="analyst", status=400)
    totals = call("GET", params("/events/activity", deviceId=device_id, origin="powershell", q="block-processed"),
                  actor="analyst")
    expect(len(totals) == 1 and totals[0]["category"] == "powershell" and totals[0]["count"] == 2,
           "activity uses the same device, origin and text search")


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
            categories=["session", "application", "powershell", "administration"],
            applications=["synthetic.exe"], contact="support@example.test",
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
        portal_event = dict(item, id=str(uuid.uuid4()), occurredAt=(now + dt.timedelta(milliseconds=1)).isoformat(),
                            category="corporate", source="synthetic-corporate",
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
        verify_timeline(call, device["deviceId"], key, item, portal_event, now)

        case = call("POST", "/cases", actor="owner", status=201,
                    data=dict(title="Синтетическое расследование", description="Проверка хронологии",
                              basis="Synthetic test", severity="medium",
                              **{"from": (now - dt.timedelta(minutes=1)).isoformat(),
                                 "to": (now + dt.timedelta(seconds=1)).isoformat()}))
        path = "/cases/" + case["id"]
        case_timeline = params("/events", caseId=case["id"], material="png", limit=1)
        call("GET", path, actor="admin", status=403)
        call("GET", path, actor="analyst", status=404)
        call("GET", case_timeline, actor="analyst", status=404)
        call("GET", params("/events/activity", caseId=case["id"], material="png"), actor="analyst", status=404)
        call("POST", path + "/events", actor="owner", status=204, data={"eventId": event_id})
        call("POST", path + "/events", actor="owner", status=204, data={"eventId": portal_event["id"]})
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
        unlinked = call("POST", path + "/materials", actor="owner", status=201, upload=(document, ""))
        call("GET", material_path, actor="analyst", status=404)
        call("POST", path + "/members", actor="owner", status=204, data={"username": analyst["username"]})
        accessible = call("GET", path, actor="analyst")
        expect(len(accessible["events"]) == 2 and len(accessible["materials"]) == 3, "case links")
        screenshots = call("GET", case_timeline, actor="analyst")
        expect([row["id"] for row in screenshots] == [event_id], "PNG filter runs before the timeline limit")
        expect([{key: row[key] for key in ("id", "contentType", "filename")} for row in screenshots[0]["materials"]] ==
               [{"id": material["id"], "contentType": "image/png", "filename": file.name}], "only linked PNG metadata")
        expect(call("GET", material_path, actor="analyst", binary=True) == image, "member can open timeline image")
        scoped = call("GET", params("/events", caseId=case["id"], origin="windows"), actor="analyst")
        expect(len(scoped) == 1 and scoped[0]["id"] == event_id, "case subject slice contains linked events only")
        expect({row["id"] for row in scoped[0]["materials"]} == {material["id"], added["id"]} and
               unlinked["id"] not in {row["id"] for row in scoped[0]["materials"]}, "unlinked case material excluded")
        totals = call("GET", params("/events/activity", caseId=case["id"], material="png", origin="windows",
                                    category="application", q="foreground"), actor="analyst")
        expect(len(totals) == 1 and totals[0]["count"] == 1, "activity uses the same case, origin and material filters")
        other_case = call("POST", "/cases", actor="owner", status=201,
                          data=dict(title="Other synthetic investigation", description="Separate membership",
                                    basis="Synthetic test", severity="low"))
        other_path = "/cases/" + other_case["id"]
        call("POST", other_path + "/events", actor="owner", status=204, data={"eventId": event_id})
        other_material = call("POST", other_path + "/materials", actor="owner", status=201, upload=(document, event_id))
        call("GET", other_path + "/materials/" + other_material["id"], actor="analyst", status=404)
        follow_up = call("GET", params("/events", caseId=case["id"], material="text"), actor="analyst")
        expect([row["id"] for row in follow_up[0]["materials"]] == [added["id"]], "one case cannot expose another's materials")
        report = path + "/report?format="
        comma = call("GET", report + "csv", actor="analyst", binary=True).decode("utf-8-sig")
        expect(len(list(csv.reader(io.StringIO(comma)))) == 3, "CSV includes linked events")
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
        call("GET", case_timeline, actor="analyst", status=404)
        call("POST", "/devices/" + device["deviceId"] + "/revoke", actor="admin", status=204)
        call("GET", "/device/policy", key=key, status=401)
        call("GET", "/windows-deployment/assignment", key=next_key["token"], status=401)
        audit = call("GET", "/audit", actor="owner")
        expect({"view_material", "export_case", "revoke_device", "search_timeline_subjects"} <= {row["action"] for row in audit},
               "administrative and evidence audit")
        phrase = "Synthetic configuration archive passphrase"
        config = call("POST", "/configuration/export", actor="owner", data={"passphrase": phrase}, binary=True)
        expect(config.startswith(b"DLPcfg1") and b"Synthetic trials" not in config, "encrypted configuration")
        restore = dict(passphrase=phrase, content=base64.b64encode(config).decode())
        call("POST", "/configuration/import", actor="owner", status=400,
             data=dict(restore, passphrase="Synthetic incorrect passphrase"))
        restored = call("POST", "/configuration/import", actor="owner", data=restore)
        expect(restored["organization"] == "Synthetic trials" and restored["policies"] == 3, "portable configuration")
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
        print("DLPsimple API: setup/MFA, registration, policy, subject lookup, timeline paging, case materials, OCR and exports passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True, help="HTTPS origin of a new synthetic instance")
    parser.add_argument("--ca", required=True, help="PEM certificate for the fixture")
    parser.add_argument("--bootstrap", required=True, help="Read bootstrap token from this file")
    parser.add_argument("--connect-to", help="curl host:port:connect-host:connect-port override")
    smoke(parser.parse_args())
