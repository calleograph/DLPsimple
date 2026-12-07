#!/usr/bin/env python3
"""Check account lifecycle and LDAPS via a fresh synthetic HTTPS instance."""
import argparse
import pathlib
import runpy
import tempfile

common = runpy.run_path(str(pathlib.Path(__file__).with_name("server-smoke.py")))
Api = common["Api"]
code = common["code"]
expect = common["expect"]


def smoke(config):
    with tempfile.TemporaryDirectory(prefix="dlpsimple-directory-api-") as directory:
        call = Api(config, directory).call
        expect(call("GET", "/session")["setupRequired"], "clean fixture required")
        password = "Synthetic Console Password 2026"
        owner = call("POST", "/setup", data={
            "token": pathlib.Path(config.bootstrap).read_text().strip(),
            "organization": "Synthetic directory and roles",
            "username": "trial-owner",
            "password": password,
        })
        call("POST", "/login", actor="owner", data={
            "username": owner["username"], "password": password, "code": code(owner["totpSecret"]),
        })
        for role in ("admin", "analyst"):
            user = call("POST", "/users", actor="owner", data={
                "username": f"trial-{role}", "role": role, "password": password,
            })
            call("POST", "/login", actor=role, data={
                "username": user["username"], "password": password, "code": code(user["totpSecret"]),
            })

        rights = {
            "/users": {"owner"},
            "/audit": {"owner"},
            "/integrations": {"owner", "admin"},
            "/settings": {"owner", "admin"},
            "/events": {"owner", "analyst"},
            "/cases": {"owner", "analyst"},
        }
        for endpoint, allowed in rights.items():
            call("GET", endpoint, status=401)
            for role in ("owner", "admin", "analyst"):
                call("GET", endpoint, actor=role, status=200 if role in allowed else 403)

        users = {item["role"]: item["id"] for item in call("GET", "/users", actor="owner")}
        for role in ("admin", "analyst"):
            call("PATCH", f'/users/{users["analyst"]}', actor=role, status=403, data={"role": "admin"})
        call("PATCH", f'/users/{users["owner"]}', actor="owner", status=404, data={"active": False})
        call("POST", f'/users/{users["owner"]}/disable', actor="owner", status=404)
        call("PATCH", f'/users/{users["admin"]}', actor="owner", status=400, data={})
        call("PATCH", f'/users/{users["admin"]}', actor="owner", status=400, data={"role": "owner"})
        call("PATCH", f'/users/{users["admin"]}', actor="owner", status=204, data={"active": True, "role": "admin"})
        call("GET", "/integrations", actor="admin")

        directory_bind = {
            "kind": "ldaps", "endpoint": "ldaps://directory-trusted.test",
            "username": "cn=dlp-bind,dc=example,dc=test", "password": " Synthetic Directory Bind 2026 ",
            "scope": "ou=allowed,dc=example,dc=test",
        }
        call("POST", "/integrations", actor="owner", status=400,
             data=directory_bind | {"name": "Empty scope", "scope": ""})
        call("POST", "/integrations", actor="owner", status=400,
             data=directory_bind | {"name": "Plain LDAP", "endpoint": "ldap://directory-trusted.test"})

        cases = [
            ("Bind with surrounding spaces and allowed base", {}, "ok", "complete"),
            ("Wrong password", {"password": directory_bind["password"].strip()}, "error", "bind"),
            ("Missing Base DN", {"scope": "ou=missing,dc=example,dc=test"}, "error", "search"),
            ("Hidden Base DN", {"scope": "ou=hidden,dc=example,dc=test"}, "error", "search"),
            ("Hostname mismatch", {"endpoint": "ldaps://wrong-name.test"}, "error", "bind"),
            ("Unknown certificate authority", {"endpoint": "ldaps://directory-untrusted.test"}, "error", "bind"),
        ]
        for title, override, status, stage in cases:
            result = call("POST", "/integrations", actor="owner", data=directory_bind | override | {"name": title})
            route = f'/integrations/{result["id"]}/test'
            call("POST", route, status=401)
            call("POST", route, actor="analyst", status=403)
            checked = call("POST", route, actor="admin")
            expect((checked["status"], checked["stage"]) == (status, stage),
                   f"{title}: unexpected status/stage {checked['status']}/{checked['stage']}. {checked['message']}")
            item = next(i for i in call("GET", "/integrations", actor="admin") if i["id"] == result["id"])
            expect(all(item[key] == checked[key] for key in ("status", "stage", "message")), "diagnostic erased on refresh")
            expect(item["testedAt"] and "password" not in item and "username" not in item, "integration secrets exposed")
        call("POST", "/login", status=401, data={
            "username": "dlp-bind", "password": directory_bind["password"], "code": "000000",
        })

        original_cookies = {role: (pathlib.Path(directory) / f"{role}.cookies").read_bytes()
                            for role in ("admin", "analyst")}

        def replay_old_cookie(role, route):
            replay = f"{role}-retained"
            (pathlib.Path(directory) / f"{replay}.cookies").write_bytes(original_cookies[role])
            call("GET", route, actor=replay, status=401)

        call("POST", f'/users/{users["admin"]}/disable', actor="owner", status=204)
        replay_old_cookie("admin", "/integrations")
        call("PATCH", f'/users/{users["admin"]}', actor="owner", status=204, data={"active": True})
        replay_old_cookie("admin", "/integrations")
        for role in ("admin", "analyst"):
            call("PATCH", f'/users/{users["analyst"]}', actor="owner", status=204, data={"role": role})
            replay_old_cookie("analyst", "/events")
        audit = call("GET", "/audit", actor="owner")
        expect(any(row["action"] == "update_user" and row["target"] == "trial-analyst" for row in audit),
               "account changes missing from audit")
        print("DLPsimple: LDAPS trust, hostname, bind, Base DN, persisted diagnostics and local role/session matrix passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--ca", required=True)
    parser.add_argument("--bootstrap", required=True)
    parser.add_argument("--connect-to")
    smoke(parser.parse_args())
