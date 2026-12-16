#!/usr/bin/env python3
"""Check account lifecycle and LDAPS via a fresh synthetic HTTPS instance."""
import argparse
import base64
import hmac
import pathlib
import runpy
import subprocess
import tempfile
import time
import urllib.parse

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
        began_login_checks = time.monotonic()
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
        ldap_ca = pathlib.Path(config.directory_ca).read_text()
        profile_ca = pathlib.Path(config.profile_ca).read_text()
        leaf = pathlib.Path(config.directory_leaf).read_text()
        for material in (leaf, ldap_ca + "\n-----BEGIN PRIVATE KEY-----\nZHVtbXk=\n-----END PRIVATE KEY-----"):
            call("POST", "/integrations", actor="admin", status=400,
                 data=directory_bind | {"name": "Invalid trust material", "caPem": material})

        def create_directory(name, endpoint, pem=None):
            payload = directory_bind | {"name": name, "endpoint": f"ldaps://{endpoint}"}
            if pem is not None:
                payload["caPem"] = pem
            key = call("POST", "/integrations", actor="admin", data=payload)["id"]
            return f"/integrations/{key}"

        def assert_connection(path, status):
            check = call("POST", path + "/test", actor="admin")
            expect(check["status"] == status, f"unexpected LDAPS trust outcome: {check}")

        system = create_directory("System CA", "directory-trusted.test")
        custom = create_directory("Profile CA", "directory-untrusted.test", profile_ca)
        wrong_name = create_directory("Profile CA wrong SAN", "wrong-name.test", ldap_ca)
        wrong_ca = create_directory("Profile CA overrides system", "directory-trusted.test", profile_ca)
        assert_connection(system, "ok")
        assert_connection(custom, "ok")
        assert_connection(wrong_name, "error")
        assert_connection(wrong_ca, "error")
        assert_connection(system, "ok")

        trust = custom + "/directory/trust"
        checks = call("GET", trust, actor="admin")
        certificate = checks["certificates"][0]
        expect(checks["mode"] == "custom" and len(certificate["sha256"]) == 64 and
               set(certificate) == {"subject", "sha256", "notAfter"}, "public trust metadata")
        call("GET", trust, actor="analyst", status=403)
        call("PATCH", trust, actor="analyst", status=403, data={"caPem": ""})
        call("PATCH", trust, actor="admin", data={"caPem": ldap_ca})
        listing = next(row for row in call("GET", "/integrations", actor="admin") if row["name"] == "Profile CA")
        expect(listing["status"] == "not_tested" and not listing["testedAt"] and "caPem" not in listing,
               "trust change invalidates test without exposing certificate bundle")
        assert_connection(custom, "error")
        call("PATCH", trust, actor="admin", data={"caPem": ""})
        expect(call("GET", trust, actor="admin") == {"mode": "system", "certificates": []}, "reset system trust")
        assert_connection(custom, "error")
        call("PATCH", trust, actor="owner", data={"caPem": profile_ca})
        assert_connection(custom, "ok")

        def search(kind, prefix, status=200, actor="admin"):
            args = urllib.parse.urlencode({"kind": kind, "q": prefix})
            return call("GET", custom + "/directory?" + args, actor=actor, status=status)

        search("users", "case", status=403, actor="analyst")
        search("users", "c", status=400)
        expect(search("users", "case*") == {"items": [], "truncated": False}, "LDAP filter literal wildcard")
        expect(search("users", "caseconf") == {"items": [], "truncated": False}, "configured Base DN boundary")
        found = search("users", "caseuser")
        expect(found["truncated"] and len(found["items"]) == 25 and
               all(item["login"].startswith("caseuser") and set(item) == {"name", "login", "dn"} for item in found["items"]),
               "bounded real-user search")
        groups = search("groups", "Case Review")
        expect(not groups["truncated"] and len(groups["items"]) == 1 and groups["items"][0]["name"] == "Case Reviewers",
               "real-group search")
        computers = search("computers", "casepc")
        expect(not computers["truncated"] and len(computers["items"]) == 1 and
               computers["items"][0]["name"] == "casepc01" and
               set(computers["items"][0]) == {"name", "login", "dn"}, "domain computer search")
        expect(search("computers", "caseconf") == {"items": [], "truncated": False},
               "computer search stays in configured Base DN")
        synchronization = custom + "/directory"
        blank = call("GET", synchronization + "/snapshot", actor="owner")
        expect(blank == {"synchronizedAt": None, "users": [], "groups": []}, "initial snapshot state")
        call("GET", synchronization + "/snapshot", actor="admin", status=403)
        call("POST", synchronization + "/sync", actor="admin", status=403)
        first = call("POST", synchronization + "/sync", actor="owner")
        expect(first["synchronizedAt"] and len(first["users"]) == 30 and len(first["groups"]) == 2,
               "full real directory snapshot")
        expect(all(row["login"].startswith("caseuser") for row in first["users"]), "snapshot stays in scoped OU")
        reviewers = next(group for group in first["groups"] if group["name"] == "Case Reviewers")
        group_id = reviewers["id"]
        mapping = synchronization + f"/groups/{group_id}/role"
        call("PATCH", mapping, actor="admin", status=403, data={"role": "admin"})
        call("PATCH", mapping, actor="owner", status=400, data={"role": "owner"})
        call("PATCH", synchronization + f"/groups/{first['users'][0]['id']}/role",
             actor="owner", status=404, data={"role": "admin"})
        call("PATCH", mapping, actor="owner", status=204, data={"role": "analyst"})
        synced = call("POST", synchronization + "/sync", actor="owner")
        expect(any(group["id"] == group_id and group["role"] == "analyst" for group in synced["groups"]),
               "mapping preserved using the immutable group ID")
        call("PATCH", trust, actor="owner", data={"caPem": ldap_ca})
        call("POST", synchronization + "/sync", actor="owner", status=502)
        expect(call("GET", synchronization + "/snapshot", actor="owner") == synced,
               "failed connection keeps the successful snapshot")
        row = next(item for item in call("GET", "/integrations", actor="admin") if item["name"] == "Profile CA")
        expect(row["flowStatus"] == "error" and row["flowOperation"] == "directory_sync", "sync failure recorded separately")
        call("PATCH", mapping, actor="owner", status=204, data={"role": ""})
        saved = call("GET", synchronization + "/snapshot", actor="owner")
        expect(all(group["role"] is None for group in saved["groups"]), "explicit role removal")
        call("PATCH", trust, actor="owner", data={"caPem": profile_ca})
        call("PATCH", mapping, actor="owner", status=204, data={"role": "analyst"})
        record = next(person for person in first["users"] if person["login"] == "caseuser1")
        alias_input = {"username": "linked-account", "profileId": custom.split("/")[-1], "externalId": record["id"]}
        call("POST", "/users/directory", actor="admin", status=403, data=alias_input)
        call("POST", "/users/directory", actor="owner", status=409, data=alias_input | {"username": "trial-owner"})
        linked = call("POST", "/users/directory", actor="owner", data=alias_input)
        call("POST", "/users/directory", actor="owner", status=409, data=alias_input | {"username": "duplicate-alias"})
        call("DELETE", custom, actor="owner", status=409)
        call("PATCH", trust, actor="admin", status=403, data={"caPem": ""})
        alias = next(user for user in call("GET", "/users", actor="owner") if user["username"] == linked["username"])
        expect(alias["directory"], "alias identified as directory-authenticated")
        call("PATCH", f'/users/{alias["id"]}', actor="owner", status=400, data={"role": "admin"})

        current_step = int(time.time()) // 30
        key = base64.b32decode(linked["totpSecret"] + "=" * (-len(linked["totpSecret"]) % 8))

        def otp(step):
            digest = hmac.digest(key, step.to_bytes(8, "big"), "sha1")
            offset = digest[-1] & 15
            return f"{(int.from_bytes(digest[offset:offset+4], 'big') & 0x7FFFFFFF) % 1_000_000:06d}"

        def directory_login(status, step, secret="Synthetic Directory User 2026", otp_value=None):
            return call("POST", "/login", status=status, actor="linked", data={
                "username": linked["username"], "password": secret, "code": otp_value if otp_value is not None else otp(step),
            })

        def modify_directory(payload):
            subprocess.run(["docker", "exec", "-i", config.ldap_container, "ldapmodify",
                            "-H", "ldapi:///", "-D", "cn=admin,dc=example,dc=test",
                            "-w", "Synthetic Directory Admin 2026"], input=payload, text=True, capture_output=True, check=True)

        def change_members(group, number):
            modify_directory(f"dn: cn={group},ou=allowed,dc=example,dc=test\nchangetype: modify\nreplace: member\n"
                             f"member: cn=Case User {number},ou=allowed,dc=example,dc=test\n")

        directory_login(401, current_step - 1, secret="Synthetic Local Password 2026")
        valid_values = {otp(current_step + shift) for shift in (-1, 0, 1)}
        invalid = next(f"{code:06d}" for code in range(10) if f"{code:06d}" not in valid_values)
        directory_login(401, current_step - 1, otp_value=invalid)
        expect(directory_login(200, current_step - 1)["role"] == "analyst", "directory password and TOTP")
        call("GET", "/events", actor="linked")
        call("GET", "/integrations", actor="linked", status=403)
        change_members("Case Reviewers", 3)
        directory_login(401, current_step)
        # A second fixed-window budget is required for the remaining real login attempts.
        delay = began_login_checks + 62 - time.monotonic()
        if delay > 0:
            time.sleep(delay)
        current_step = int(time.time()) // 30
        call("POST", "/login", status=401, data={
            "username": "dlp-bind", "password": directory_bind["password"], "code": "000000",
        })
        change_members("Case Reviewers", 1)
        operators = next(group for group in first["groups"] if group["name"] == "Case Operators")
        operator_role = synchronization + f"/groups/{operators['id']}/role"
        call("PATCH", operator_role, actor="owner", status=204, data={"role": "admin"})
        call("GET", "/events", actor="linked", status=401)
        change_members("Case Operators", 1)
        directory_login(401, current_step)
        call("PATCH", mapping, actor="owner", status=204, data={"role": ""})
        expect(directory_login(200, current_step)["role"] == "admin", "live role applied after conflict is cleared")
        call("GET", "/integrations", actor="linked")
        call("GET", "/cases", actor="linked", status=403)
        call("POST", synchronization + "/sync", actor="owner")
        call("GET", "/integrations", actor="linked", status=401)
        modify_directory("dn: cn=Case User 1,ou=allowed,dc=example,dc=test\nchangetype: modify\ndelete: userPassword\n")
        directory_login(401, current_step + 1)
        modify_directory("dn: cn=Case User 1,ou=allowed,dc=example,dc=test\nchangetype: modify\n"
                         "add: userPassword\nuserPassword: Synthetic Directory User 2026\n")
        expect(directory_login(200, current_step + 1)["role"] == "admin", "linked user can sign in after successful sync")
        call("PATCH", trust, actor="owner", data={"caPem": ""})
        call("GET", "/integrations", actor="linked", status=401)
        call("GET", "/users", actor="owner")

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
        expect(any(row["action"] == "search_directory" and row["target"].endswith(":users") for row in audit),
               "directory searches must be audited without input terms or returned identities")
        print("DLPsimple: LDAPS trust, read/sync, mapping, linked TOTP login, live roles and session revocation passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--ca", required=True)
    parser.add_argument("--bootstrap", required=True)
    parser.add_argument("--connect-to")
    parser.add_argument("--directory-ca", required=True)
    parser.add_argument("--profile-ca", required=True)
    parser.add_argument("--directory-leaf", required=True)
    parser.add_argument("--ldap-container", required=True)
    smoke(parser.parse_args())
