#!/usr/bin/env python3
"""Verify exact-group pilot rollout on a new local instance with one approved Windows package."""

import argparse
import datetime as dt
import hashlib
import pathlib
import runpy
import tempfile


helpers = runpy.run_path(str(pathlib.Path(__file__).with_name("server-smoke.py")))
Api, code, expect = (helpers[name] for name in ("Api", "code", "expect"))


def smoke(config):
    with tempfile.TemporaryDirectory(prefix="dlpsimple-pilot-test-") as directory:
        call = Api(config, directory).call
        expect(call("GET", "/session")["setupRequired"], "pilot smoke needs a new synthetic instance")
        password = "Synthetic pilot smoke password"
        owner = call("POST", "/setup", data=dict(token=pathlib.Path(config.bootstrap).read_text().strip(),
                     username="pilot-owner", password=password, organization="Synthetic Pilot"))
        call("POST", "/login", actor="owner", data=dict(username=owner["username"], password=password,
             code=code(owner["totpSecret"])))

        def enroll(name, group):
            token = call("POST", "/enrollment-tokens", actor="owner", data={"minutes": 5, "group": group})["token"]
            device = call("POST", "/enroll", data=dict(token=token, hostname=name, os="Windows test", version="0.0.1"))
            key = call("POST", "/fleet/windows-rollouts/key", actor="owner", data={"deviceId": device["deviceId"]})["token"]
            return device["deviceToken"], key

        pilot_a, install_a = enroll("pilot-a", "Pilot fixture")
        pilot_b, _ = enroll("pilot-b", "Pilot fixture")
        _, install_main = enroll("main-a", "Main fixture")
        _, install_child = enroll("child-a", "Child fixture")
        call("PUT", "/fleet/groups", actor="owner", status=204,
             data={"name": "Child fixture", "parent": "Pilot fixture"})
        packages = call("GET", "/client-releases", actor="owner")
        expect(len(packages) == 1, "import one approved Windows release into the disposable instance first")
        release = packages[0]
        pilot = call("POST", "/fleet/windows-rollouts/pilot", actor="owner", status=202,
                     data=dict(pilotGroup="Pilot fixture", mainGroup="Main fixture", packageName=release["name"]))
        approve = f"/fleet/windows-rollouts/{pilot['id']}/approve-main"
        assignment = "/windows-deployment/assignment"
        call("POST", approve, actor="owner", status=409, data={})
        plan = call("GET", assignment, key=install_a)
        expect(plan["version"] == release["version"] and plan["sha256"] == release["sha256"], "approved pilot package")
        package = plan["downloadUrl"].removeprefix("/api/v1")
        payload = call("GET", package, key=install_a, binary=True)
        expect(hashlib.sha256(payload).hexdigest() == release["sha256"], "pilot retrieves the actual imported package")
        call("GET", assignment, key=install_main, status=204)
        call("GET", assignment, key=install_child, status=204)
        call("GET", package, key=install_child, status=404)

        def heartbeat(key, version):
            call("POST", "/device/heartbeat", key=key, status=204,
                 data=dict(version=version, policyVersion=0, queueDepth=0, sourceStatus={}))

        heartbeat(pilot_a, release["version"])
        heartbeat(pilot_b, "0.0.1")
        call("POST", approve, actor="owner", status=409, data={})
        heartbeat(pilot_b, release["version"])
        call("GET", assignment, key=install_main, status=204)
        catalog = call("GET", "/fleet/windows-rollouts", actor="owner")["items"]
        expect(len(catalog) == 1 and catalog[0]["pilotReady"], "the complete pilot makes manual approval available")
        starts = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=1)).isoformat()
        main = call("POST", approve, actor="owner", status=202, data={"startsAt": starts})
        replay = call("POST", approve, actor="owner", status=202, data={"startsAt": starts})
        expect(main["id"] == replay["id"], "approval retry returns the original main job")
        catalog = call("GET", "/fleet/windows-rollouts", actor="owner")["items"]
        published = next(item for item in catalog if item["id"] == main["id"])
        expect(published["group"] == "Main fixture" and published["status"] == "scheduled", "approved main group is scheduled")
        call("GET", assignment, key=install_main, status=204)
        call("GET", assignment, key=install_child, status=204)
        print("DLPsimple: exact pilot groups, imported package, native version gate and explicit scheduled main approval passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--ca", required=True)
    parser.add_argument("--bootstrap", required=True)
    parser.add_argument("--connect-to")
    smoke(parser.parse_args())
