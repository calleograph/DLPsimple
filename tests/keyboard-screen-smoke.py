#!/usr/bin/env python3
"""Verify managed keyboard, screen and browser evidence on a disposable instance."""
import argparse
import datetime as dt
import hashlib
import importlib.util
import json
import pathlib
import tempfile
import uuid

spec = importlib.util.spec_from_file_location("server_smoke", pathlib.Path(__file__).with_name("server-smoke.py"))
test = importlib.util.module_from_spec(spec)
spec.loader.exec_module(test)

ACCOUNT = "S-1-5-21-1-2-3-1000"


def smoke(config, scratch):
    call = test.Api(config, scratch).call
    assert call("GET", "/session")["setupRequired"], "use a disposable DLPsimple instance"
    password = "Synthetic keyboard lab password 7853"
    owner = call("POST", "/setup", data={"token": pathlib.Path(config.bootstrap).read_text().strip(),
        "organization": "DLPsimple isolated keyboard and screen", "username": "evidence-owner", "password": password})
    call("POST", "/login", actor="owner", data=dict(username=owner["username"], password=password,
                                                    code=test.code(owner["totpSecret"])))
    call("POST", "/policies", actor="owner", data=dict(enabled=True,
        categories=["keyboard", "screen", "browser", "screen-events"],
        applications=[], description="Managed corporate workstations",
        screenIntervalSeconds=120, screenEventDelaySeconds=15,
        screenJpegQuality=55, screenMaxSide=1280))
    call("POST", "/rules", actor="owner", data=dict(label="Synthetic typed marker", field="keyboardText",
        mode="contains", pattern="Synthetic approved phrase", category="keyboard", severity="high", effect="detect"))
    call("POST", "/rules", actor="owner", status=400, data=dict(label="Invalid trigger rule", field="pageUrl",
        mode="contains", pattern="synthetic", category="screen-events", severity="low", effect="detect"))
    token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5})["token"]
    workstation = call("POST", "/enroll", data=dict(token=token, hostname="keyboard-workstation",
                                                   os="Windows test", version="0.6.0"))
    key = workstation["deviceToken"]
    delivered = call("GET", "/device/policy", key=key)
    assert (delivered["screenIntervalSeconds"], delivered["screenEventDelaySeconds"],
            delivered["screenJpegQuality"], delivered["screenMaxSide"]) == (120, 15, 55, 1280)

    def event(category, source, action, result="observed", context=None):
        return dict(id=str(uuid.uuid4()), occurredAt=dt.datetime.now(dt.timezone.utc).isoformat(),
                    category=category, source=source, account=ACCOUNT, session="3", action=action,
                    result=result, context=context or {})

    typed = event("keyboard", "windows-keyboard", "keys-recorded",
                  context={"application": "notepad.exe", "keyboardText": "Synthetic approved phrase\nSecond approved line"})
    assert call("POST", "/device/events", key=key, data={"events": [typed]})["accepted"] == 1
    incidents = call("GET", "/incidents", actor="owner")
    assert any(row["eventId"] == typed["id"] for row in incidents), incidents
    forged_action = event("keyboard", "windows-keyboard", "keys-recorded", context={"application": "notepad.exe",
        "keyboardText": "Synthetic", "eventId": "9999"})
    assert call("POST", "/device/events", key=key, data={"events": [forged_action]})["discarded"] == 1
    control = event("keyboard", "windows-keyboard", "keys-recorded",
                    context={"application": "notepad.exe", "keyboardText": "bad\u0003input"})
    assert call("POST", "/device/events", key=key, data={"events": [control]})["discarded"] == 1

    screenshot_id = uuid.uuid4()
    fixtures = pathlib.Path(__file__).with_name("fixtures")
    jpeg = (fixtures / "tiny.jpg").read_bytes()
    other_jpeg = (fixtures / "tiny-other.jpg").read_bytes()
    call("POST", "/device/screenshots/" + str(screenshot_id), key=key, status=204,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=jpeg)
    call("POST", "/device/screenshots/" + str(screenshot_id), key=key, status=204,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=jpeg)
    call("POST", "/device/screenshots/" + str(screenshot_id), key=key, status=409,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=other_jpeg)
    call("POST", "/device/screenshots/" + str(uuid.uuid4()), key=key, status=400,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": "not-a-sid"}, raw=jpeg)
    shot = "/screenshots/" + str(screenshot_id)
    call("GET", shot, actor="owner", status=404)
    case = call("POST", "/cases", actor="owner", status=201, data=dict(title="Screen evidence",
        description="Synthetic capture", basis="Approved test", severity="low"))
    path = "/cases/" + case["id"]
    call("POST", path + "/events", actor="owner", status=204, data={"eventId": str(screenshot_id)})
    linked = test.params(shot, caseId=case["id"])
    password = "Synthetic reader password 7853"
    reader = call("POST", "/users", actor="owner", data={"username": "screen-reader", "password": password, "role": "analyst"})
    call("POST", "/login", actor="reader", data=dict(username="screen-reader", password=password,
                                                     code=test.code(reader["totpSecret"])))
    call("GET", linked, actor="reader", status=403)
    assert call("GET", linked, actor="owner", binary=True) == jpeg

    browser = call("POST", "/sources", actor="owner", data={"kind": "browser", "name": "Managed corporate browser"})
    page = event("browser", "managed-browser", "page-opened", "observed", {"pageUrl": "https://portal.example.test/documents/report"})
    request = event("browser", "managed-browser", "request-completed", "success",
                    {"requestUrl": "https://portal.example.test/api/report?token=synthetic-query", "requestStatus": "200",
                     "requestType": "xmlhttprequest", "requestMethod": "GET"})
    assert call("POST", "/device/events", key=browser["deviceToken"],
               data={"events": [page, request]})["accepted"] == 2

    events = call("GET", test.params("/events", deviceId=workstation["deviceId"]), actor="owner")
    keyboard_row = next(row for row in events if row["category"] == "keyboard")
    screen_row = next(row for row in events if row["category"] == "screen")
    assert keyboard_row["context"]["keyboardText"] == "Synthetic approved phrase\nSecond approved line"
    assert keyboard_row["actionLabel"] == "Введён текст в приложении Блокнот (notepad.exe)"
    assert screen_row["context"]["screenshotId"] == str(screenshot_id)
    assert screen_row["context"]["sha256"] == hashlib.sha256(jpeg).hexdigest()
    browser_events = call("GET", test.params("/events", deviceId=browser["deviceId"], category="browser"), actor="owner")
    assert len(browser_events) == 2
    assert next(row for row in browser_events if row["action"] == "request-completed")["context"] == request["context"]
    assert {row["action"] for row in browser_events} == {"page-opened", "request-completed"}

    tab_shot = uuid.uuid4()
    tab_url = "https://portal.example.test/documents/report?tab=1"
    tab_path = "/device/screenshots/" + str(tab_shot) + "?" + test.urllib.parse.urlencode({"pageUrl": tab_url})
    call("POST", tab_path, key=browser["deviceToken"], status=204,
         headers={"Content-Type": "image/jpeg"}, raw=jpeg)
    call("POST", tab_path, key=browser["deviceToken"], status=204,
         headers={"Content-Type": "image/jpeg"}, raw=jpeg)
    call("POST", "/device/screenshots/" + str(uuid.uuid4()) + "?pageUrl=javascript:alert(1)",
         key=browser["deviceToken"], status=400, headers={"Content-Type": "image/jpeg"}, raw=jpeg)
    call("POST", "/device/screenshots/" + str(uuid.uuid4()), key=key, status=400,
         headers={"Content-Type": "image/jpeg"}, raw=jpeg)
    browser_rows = call("GET", test.params("/events", deviceId=browser["deviceId"]), actor="owner")
    tab_row = next(row for row in browser_rows if row["action"] == "tab-captured")
    assert tab_row["source"] == "managed-browser"
    assert tab_row["actionLabel"] == "Снимок при смене вкладки"
    assert tab_row["context"]["pageUrl"] == tab_url
    assert tab_row["context"]["sha256"] == hashlib.sha256(jpeg).hexdigest()

    trigger_shots = []
    for trigger in ("screen-events", "screen-continuous"):
        call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=[trigger], applications=[],
            description="Screen trigger " + trigger))
        shot_id = str(uuid.uuid4())
        call("POST", "/device/screenshots/" + shot_id, key=key, status=204,
             headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=jpeg)
        trigger_shots.append(shot_id)

    screenshots_path = "/fleet/devices/" + workstation["deviceId"] + "/screenshots"
    call("GET", screenshots_path, actor="reader", status=403)
    listing = call("GET", screenshots_path + "?page=1&size=50", actor="owner")
    assert listing["total"] >= 3 and listing["inCases"] == 1 and listing["retentionDays"] == 14
    assert listing["totalBytes"] == sum(item["size"] for item in listing["items"])
    assert any(item["id"] == str(screenshot_id) and item["inCase"] for item in listing["items"])
    call("GET", screenshots_path + "/timeline", actor="reader", status=403)
    call("GET", "/fleet/devices/" + str(uuid.uuid4()) + "/screenshots/timeline", actor="owner", status=404)
    timeline = call("GET", screenshots_path + "/timeline?around=" + str(screenshot_id), actor="owner")
    assert timeline["truncated"] is False and len(timeline["items"]) >= 3
    times = [item["occurredAt"] for item in timeline["items"]]
    assert times == sorted(times), "timeline must be ordered by time ascending"
    assert any(item["id"] == str(screenshot_id) and item["account"] == ACCOUNT for item in timeline["items"])
    call("DELETE", screenshots_path + "/" + str(screenshot_id), actor="owner", status=409)
    deleted = call("DELETE", screenshots_path + "/" + trigger_shots[0], actor="owner")
    assert deleted == {"deleted": 1, "bytes": len(jpeg), "kept": 0}
    call("GET", screenshots_path + "/" + trigger_shots[0], actor="owner", status=404)
    call("POST", screenshots_path + "/delete", actor="reader", status=403, data={"all": True})
    call("POST", screenshots_path + "/delete", actor="owner", status=400, data={"all": True, "ids": [trigger_shots[1]]})
    call("POST", screenshots_path + "/delete", actor="owner", status=400,
         data={"before": "2999-01-01T00:00:00Z"})
    cleaned = call("POST", screenshots_path + "/delete", actor="owner", data={"all": True})
    assert cleaned["deleted"] == 1 and cleaned["kept"] == 1 and cleaned["bytes"] == len(jpeg)
    remaining = call("GET", screenshots_path, actor="owner")
    assert remaining["total"] == 1 and remaining["inCases"] == 1 and remaining["items"][0]["id"] == str(screenshot_id)
    assert call("GET", linked, actor="owner", binary=True) == jpeg
    call("DELETE", "/fleet/devices/" + workstation["deviceId"], actor="reader", status=403)

    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["screen"], applications=[],
        description="Screen rules active"))
    screen_rule = call("POST", "/rules", actor="owner", data=dict(label="Synthetic screen incident",
        field="action", mode="equals", pattern="screen-captured", category="screen", severity="low", effect="detect"))
    protected_shot = str(uuid.uuid4())
    call("POST", "/device/screenshots/" + protected_shot, key=key, status=204,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=jpeg)
    screen_incidents = call("GET", test.params("/incidents", eventId=protected_shot), actor="owner")
    screen_incident = next((row for row in screen_incidents if row["ruleId"] == screen_rule["id"]), None)
    assert screen_incident is not None, screen_incidents
    call("DELETE", screenshots_path + "/" + protected_shot, actor="owner", status=409)
    call("POST", f"/incidents/{screen_incident['id']}/status", actor="owner", status=204, data={"status": "resolved"})
    assert call("DELETE", screenshots_path + "/" + protected_shot, actor="owner") == {
        "deleted": 1, "bytes": len(jpeg), "kept": 0}
    call("POST", "/rules/" + screen_rule["id"] + "/disable", actor="owner", status=204)

    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["keyboard"], applications=[],
        description="Screen capture stopped"))
    call("POST", "/device/screenshots/" + str(uuid.uuid4()), key=key, status=403,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=jpeg)

    extra_token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5})["token"]
    extra = call("POST", "/enroll", data=dict(token=extra_token, hostname="removable-workstation",
                                               os="Windows test", version="0.11.0"))
    extra_shot = str(uuid.uuid4())
    call("POST", "/policies", actor="owner", data=dict(enabled=True, categories=["screen"], applications=[],
        description="Temporary screen policy"))
    call("POST", "/device/screenshots/" + extra_shot, key=extra["deviceToken"], status=204,
         headers={"Content-Type": "image/jpeg", "X-DLP-Account": ACCOUNT}, raw=jpeg)
    call("DELETE", "/fleet/devices/" + workstation["deviceId"], actor="owner", status=409)
    call("DELETE", "/fleet/devices/" + extra["deviceId"], actor="owner", status=204)
    call("GET", "/fleet/devices/" + extra["deviceId"], actor="owner", status=404)
    call("GET", "/fleet/devices/" + extra["deviceId"] + "/screenshots/" + extra_shot, actor="owner", status=404)
    print(json.dumps({"keyboardEventId": keyboard_row["id"], "screenshotEventId": screen_row["id"],
                      "browserDeviceId": browser["deviceId"]}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--ca", required=True)
    parser.add_argument("--bootstrap", required=True)
    parser.add_argument("--connect-to")
    with tempfile.TemporaryDirectory(prefix="dlpsimple-keyboard-screen-") as temporary:
        smoke(parser.parse_args(), temporary)
