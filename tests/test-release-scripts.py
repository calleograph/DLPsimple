#!/usr/bin/env python3
"""Offline unit tests for release, helper and remote-install scripts. No Docker, root or network needed."""
import ast
import json
import os
import re
import shlex
import subprocess
import sys
import tempfile
import time
import unittest
import urllib.parse
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def load_remote_functions():
    tree = ast.parse((ROOT / "scripts/remote-install.py").read_text(encoding="utf-8"))
    namespace = {
        "re": re, "json": json, "time": time,
        "urllib": type("UrlLib", (), {"parse": urllib.parse}),
        "fail": lambda message: message,
    }
    wanted = {"load_payload", "powershell_script"}
    for node in tree.body:
        if isinstance(node, ast.FunctionDef) and node.name in wanted:
            exec(compile(ast.Module(body=[node], type_ignores=[]), "<remote-install>", "exec"), namespace)
    return namespace["load_payload"], namespace["powershell_script"]


def sync_helper_code():
    source = (ROOT / "scripts/apply-release.sh").read_text(encoding="utf-8")
    match = re.search(r"python3 - <<'PY'\n(import os\nimport re\nimport shlex\nimport subprocess.*?)\nPY\n",
                      source, re.S)
    assert match, "sync_maintenance_script python block not found"
    return match.group(1)


class RemoteInstallPayload(unittest.TestCase):
    def test_origin_allowlist_and_template_safety(self):
        load_payload, powershell_script = load_remote_functions()
        token = "a" * 64
        base = {"targets": ["PC-1"], "username": "admin", "password": "synthetic-secret",
                "packageName": "pkg.msi", "tokens": [f"PC-1={token}"]}
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "payload.json"
            for origin in ("https://dlp.example.test", "https://dlp.example.test:8443",
                           "https://192.0.2.10", "https://[2001:db8::1]:443"):
                path.write_text(json.dumps(dict(base, serverOrigin=origin)), encoding="utf-8")
                self.assertTrue(load_payload(str(path), "install")["origin"].startswith("https://"))
            bad = [
                "https://a'b.example", "https://a$b.example", "https://a`b.example",
                'https://a"b.example', "https://a;b.example", "https://a&b.example",
                "https://user:pw@host.example", "https://host.example/path",
                "https://host.example:99999", "https://host.example:0", "https://host.example:-2",
                "http://host.example", "https://host.example?x=1", "https://host.example\\evil",
            ]
            for origin in bad:
                path.write_text(json.dumps(dict(base, serverOrigin=origin)), encoding="utf-8")
                with self.assertRaises(SystemExit, msg=f"unsafe origin accepted: {origin}"):
                    load_payload(str(path), "install")

        script = powershell_script("12345678", "install", "pkg.msi", "https://dlp.example.test:8443")
        self.assertIn('SERVER_URL="https://dlp.example.test:8443"', script)
        self.assertIn("icacls.exe $work", script)
        self.assertIn("*S-1-5-18:(OI)(CI)F", script)


class MaintenanceScriptSync(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.td = Path(self.tmp.name)
        self.bin_dir = self.td / "bin"
        self.bin_dir.mkdir()
        self.dropins = self.td / "dropins"
        self.dropins.mkdir()
        self.state = self.td / "state"
        self.state.mkdir()
        self.frag = self.td / "base.service"
        self.d10 = self.dropins / "10-runtime.conf"
        self.frag.write_text("[Service]\nExecStart=/opt/dlpsimple/v0.9.1/scripts/operations.sh /s\n", encoding="utf-8")
        target_dir = self.td / "release-bundles/v0.40.1/scripts"
        target_dir.mkdir(parents=True)
        self.target = target_dir / "operations.sh"
        self.target.write_text("#!/bin/sh\n", encoding="utf-8")
        self.target.chmod(0o755)
        self.out = self.dropins / "30-dlp-release-script.conf"
        self.systemctl_stub()

    def tearDown(self):
        self.tmp.cleanup()

    def systemctl_stub(self):
        stub = self.bin_dir / "systemctl"
        stub.write_text("""#!/usr/bin/env python3
import json, os, shlex, sys
from pathlib import Path
args = sys.argv[1:]
if args[0] == 'daemon-reload':
    sys.exit(0)
if args[0] == 'show':
    if os.environ.get('FAKE_FORCE_PATH'):
        p = os.environ['FAKE_FORCE_PATH']
        print('{ path=' + p + ' ; argv[]=' + p + ' arg ; }')
        sys.exit(0)
    vals = []
    for p in json.loads(os.environ['FAKE_UNIT_PATHS']):
        if not Path(p).is_file():
            continue
        for raw in Path(p).read_text().splitlines():
            if raw.startswith('ExecStart='):
                v = raw[len('ExecStart='):].strip()
                if not v:
                    vals = []
                else:
                    vals.append(v)
    eff = vals[-1] if vals else ''
    first = shlex.split(eff)[0] if eff else ''
    print('{ path=' + first + ' ; argv[]=' + eff + ' ; }')
""", encoding="utf-8")
        stub.chmod(0o755)

    def run_sync(self, extra_env=None):
        paths = [str(self.frag), str(self.d10), str(self.out)]
        env = dict(os.environ,
                   PATH=str(self.bin_dir) + os.pathsep + os.environ.get("PATH", ""),
                   DLP_UNIT_FILES=f"{self.frag} {self.d10}",
                   DLP_TARGET_SCRIPT=str(self.target),
                   DLP_EXPECTED_STATE=str(self.state),
                   DLP_DROPIN_DIR=str(self.dropins),
                   FAKE_UNIT_PATHS=json.dumps(paths))
        if extra_env:
            env.update(extra_env)
        return subprocess.run([sys.executable, "-c", sync_helper_code()], env=env,
                              capture_output=True, text=True, timeout=20)

    def test_switches_and_preserves_args(self):
        self.d10.write_text(
            f"[Service]\nExecStart=\nExecStart=/opt/dlpsimple/v0.39.0/scripts/operations.sh "
            f"{self.state} '/dir with space' pass 'key \"q\"'\n", encoding="utf-8")
        result = self.run_sync()
        self.assertEqual(result.returncode, 0, result.stderr)
        lines = [l for l in self.out.read_text().splitlines()
                 if l.startswith("ExecStart=") and len(l) > 11]
        parsed = shlex.split(lines[-1][len("ExecStart="):])
        self.assertEqual(parsed, [str(self.target), str(self.state), "/dir with space", "pass", 'key "q"'])
        self.assertEqual(self.out.stat().st_mode & 0o777, 0o644)

    def test_leaves_other_instance_and_operator_file(self):
        self.d10.write_text(
            f"[Service]\nExecStart=\nExecStart=/opt/dlpsimple/v0.39.0/scripts/operations.sh /other/state /b p\n",
            encoding="utf-8")
        result = self.run_sync()
        self.assertEqual(result.returncode, 0)
        self.assertFalse(self.out.exists())

        self.d10.write_text(
            f"[Service]\nExecStart=\nExecStart=/opt/dlpsimple/v0.39.0/scripts/operations.sh {self.state} /b p\n",
            encoding="utf-8")
        self.out.write_text("[Service]\nExecStart=/operator/custom\n", encoding="utf-8")
        result = self.run_sync()
        self.assertEqual(result.returncode, 0)
        self.assertEqual(self.out.read_text(), "[Service]\nExecStart=/operator/custom\n")

    def test_higher_dropin_override_rolls_back_managed_dropin(self):
        self.d10.write_text(
            f"[Service]\nExecStart=\nExecStart=/opt/dlpsimple/v0.39.0/scripts/operations.sh {self.state} /b p\n",
            encoding="utf-8")
        result = self.run_sync({"FAKE_FORCE_PATH": "/opt/dlpsimple/v0.39.0/scripts/operations.sh"})
        self.assertEqual(result.returncode, 0)
        self.assertFalse(self.out.exists())
        self.assertIn("не переключён", result.stderr)


class ShellSyntaxAndPrune(unittest.TestCase):
    def test_bash_syntax_and_prune_protection(self):
        scripts = ["apply-release.sh", "install-release.sh", "remote-install.sh",
                   "download-client-release.sh", "operations.sh", "deployment-common.sh"]
        for name in scripts:
            subprocess.run(["bash", "-n", str(ROOT / "scripts" / name)], check=True, timeout=15)

        install_src = (ROOT / "scripts/install-release.sh").read_text(encoding="utf-8")
        start = install_src.index("prune_stale_bundles() {")
        end = install_src.index("\n}\n", start) + 3
        func = install_src[start:end]
        with tempfile.TemporaryDirectory() as td:
            install_dir = Path(td)
            tags = ("v0.40.0", "v0.39.0", "v0.38.0", "v0.37.0")
            for tag in tags:
                (install_dir / tag / "scripts").mkdir(parents=True)
            base_time = 1000000
            for index, tag in enumerate(tags):
                ts = base_time - index * 100
                for p in (install_dir / tag, install_dir / tag / "scripts"):
                    os.utime(p, (ts, ts))
            # keep=2 keeps newest two; target v0.38.0 is also protected from pruning while v0.37.0 is pruned.
            script = (f"install_dir={shlex.quote(str(install_dir))}\n"
                      "tag=v0.38.0\nDLP_KEEP_RELEASE_BUNDLES=2\n" + func + "\nprune_stale_bundles\n")
            subprocess.run(["bash", "-euc", script], check=True, timeout=15)
            self.assertTrue((install_dir / "v0.40.0").is_dir())
            self.assertTrue((install_dir / "v0.38.0").is_dir(), "target bundle must be protected from prune")
            self.assertFalse((install_dir / "v0.37.0").exists(), "stale bundle should be pruned")


class InstallReleaseOfflineStaging(unittest.TestCase):
    def test_full_stage_only_image_load_and_bundle_only(self):
        import hashlib
        import io
        import tarfile
        with tempfile.TemporaryDirectory() as td:
            td = Path(td)
            bin_dir = td / "bin"
            bin_dir.mkdir()
            tag = "v0.40.1"
            version = "0.40.1"
            image_repo = f"ghcr.io/calleograph/dlpsimple-server:{version}"
            cfg_digest = "b" * 64
            marker = td / "image-loaded.flag"
            docker_stub = bin_dir / "docker"
            docker_stub.write_text(f"""#!/usr/bin/env bash
set -e
if [[ "$1" == info ]]; then echo linux/x86_64; exit 0; fi
if [[ "$1" == compose ]]; then exit 0; fi
if [[ "$1" == image && "$2" == inspect ]]; then
  target="${{@: -1}}"
  if [[ "$target" != *dlpsimple-server* ]] || [[ -f {marker} ]]; then
    if [[ "$3" == --format || "$3" == -f ]]; then
      echo "sha256:{cfg_digest} linux/amd64"
    else
      echo "[]"
    fi
    exit 0
  fi
  exit 1
fi
if [[ "$1" == image && "$2" == load ]]; then
  [[ -f "${{@: -1}}" ]] || {{ echo "image archive missing" >&2; exit 1; }}
  touch {marker}
  exit 0
fi
exit 1
""", encoding="utf-8")
            docker_stub.chmod(0o755)

            src_bundle = td / "bundle-src"
            (src_bundle / "scripts").mkdir(parents=True)
            (src_bundle / "VERSION").write_text(version + "\n", encoding="utf-8")
            (src_bundle / "install.sh").write_text("#!/bin/sh\n", encoding="utf-8")
            (src_bundle / "scripts/operations.sh").write_text("#!/bin/bash\n", encoding="utf-8")
            (src_bundle / "scripts/operations.sh").chmod(0o755)

            assets = td / "assets"
            assets.mkdir()
            with tarfile.open(assets / f"dlpsimple-server-linux-{tag}.tar.gz", "w:gz") as tf:
                for item in ("VERSION", "install.sh", "scripts"):
                    tf.add(src_bundle / item, arcname=item)
            manifest = {"version": version, "image": f"ghcr.io/calleograph/dlpsimple-server@sha256:{'a' * 64}",
                        "schema": 52, "minimumServer": "0.39.0"}
            (assets / "server-release.json").write_text(json.dumps(manifest), encoding="utf-8")
            key, pub = td / "key.pem", td / "pub.pem"
            subprocess.run(["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
                            "-out", str(key)], check=True, capture_output=True, timeout=30)
            subprocess.run(["openssl", "pkey", "-in", str(key), "-pubout", "-out", str(pub)],
                           check=True, capture_output=True, timeout=15)
            subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(key), "-out",
                            str(assets / "server-release.json.sig"), str(assets / "server-release.json")],
                           check=True, timeout=15)
            with tarfile.open(assets / "server-image.tar.gz", "w:gz") as tf:
                meta = json.dumps([{"Config": f"blobs/sha256/{cfg_digest}.json",
                                    "RepoTags": [image_repo]}]).encode()
                info = tarfile.TarInfo("manifest.json")
                info.size = len(meta)
                tf.addfile(info, io.BytesIO(meta))
            names = [f"dlpsimple-server-linux-{tag}.tar.gz", "server-release.json", "server-release.json.sig",
                     "server-image.tar.gz"]
            (assets / "SHA256SUMS").write_text("".join(
                f"{hashlib.sha256((assets / n).read_bytes()).hexdigest()}  {n}\n" for n in names), encoding="utf-8")
            subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(key), "-out",
                            str(assets / "SHA256SUMS.sig"), str(assets / "SHA256SUMS")], check=True, timeout=15)

            install_dir = td / "bundles"
            install_dir.mkdir(mode=0o700)
            env = dict(os.environ, PATH=str(bin_dir) + os.pathsep + os.environ.get("PATH", ""))
            script = str(ROOT / "scripts/install-release.sh")
            r_full = subprocess.run([script, tag, "--verify-key", str(pub), "--install-dir", str(install_dir),
                                     "--assets-dir", str(assets), "--stage-only"],
                                    env=env, capture_output=True, text=True, timeout=60)
            self.assertEqual(r_full.returncode, 0, r_full.stderr)
            self.assertTrue(marker.exists(), "full stage-only must load server image from staged destination")
            self.assertTrue((install_dir / tag / ".release/server-image.tar.gz").is_file())

            # Bundle-only into a separate dir never needs server-image.tar.gz and touches no image.
            install_dir2 = td / "bundles2"
            install_dir2.mkdir(mode=0o700)
            assets2 = td / "assets-no-image"
            assets2.mkdir()
            for n in names[:3] + ["SHA256SUMS"]:
                if n != "server-image.tar.gz":
                    (assets2 / n).write_bytes((assets / n).read_bytes())
            # Rebuild SHA256SUMS without image hash for bundle-only subset test
            names_no_img = names[:3]
            (assets2 / "SHA256SUMS").write_text("".join(
                f"{hashlib.sha256((assets2 / n).read_bytes()).hexdigest()}  {n}\n" for n in names_no_img), encoding="utf-8")
            subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(key), "-out",
                            str(assets2 / "SHA256SUMS.sig"), str(assets2 / "SHA256SUMS")], check=True, timeout=15)
            marker.unlink()
            r_bo = subprocess.run([script, tag, "--verify-key", str(pub), "--install-dir", str(install_dir2),
                                   "--assets-dir", str(assets2), "--bundle-only"],
                                  env=env, capture_output=True, text=True, timeout=60)
            self.assertEqual(r_bo.returncode, 0, r_bo.stderr)
            self.assertFalse(marker.exists(), "bundle-only must not load image")
            self.assertTrue((install_dir2 / tag / "scripts/operations.sh").is_file())
            self.assertFalse((install_dir2 / tag / ".release/server-image.tar.gz").exists())


class HealthBodyAndCaddyHost(unittest.TestCase):
    def test_health_body_requires_status_ok_json(self):
        src = (ROOT / "scripts/deployment-common.sh").read_text(encoding="utf-8")
        start = src.index("health_body_ok() {")
        end = src.index("\n}\n", start) + 3
        func = src[start:end]
        for body in ('{"status":"ok"}', '  {"status":"ok", "extra": 1}\n'):
            subprocess.run(["bash", "-euc", func + "\nhealth_body_ok"], input=body,
                           text=True, check=True, timeout=15)
        for body in ("", "   ", "{}", '{"status":"error"}', "OK", "<html></html>"):
            r = subprocess.run(["bash", "-c", func + "\nhealth_body_ok"], input=body,
                               text=True, capture_output=True, timeout=15)
            self.assertNotEqual(r.returncode, 0, f"must reject body: {body!r}")

    def test_wait_https_offline_checks_instance_and_saved_origin(self):
        with tempfile.TemporaryDirectory() as td:
            state = Path(td)
            driver = f"""
source "{ROOT / 'scripts/deployment-common.sh'}"
DLP_STATE_DIR={shlex.quote(str(state))}
DLP_BIND_IP=0.0.0.0
DLP_BIND_PORT=443
DLP_HOST=192.0.2.10
DLP_PUBLIC_PORT=443
DLP_PUBLIC_ORIGIN=https://192.0.2.10
CURL_LOG={shlex.quote(str(state / 'curl.log'))}
SAVED_ORIGIN=''
postgres_command() {{
    printf '%s\\n' "$SAVED_ORIGIN"
}}
curl() {{
    printf '%s\\n' "$*" >> "$CURL_LOG"
    printf '{{"status":"ok"}}'
}}
"""
            # Case A: saved public_origin differs from instance.env -> both URLs checked.
            r = subprocess.run(["bash", "-euc", driver + "\nSAVED_ORIGIN='https://dlp.example.test'\nwait_https"],
                               capture_output=True, text=True, timeout=30)
            self.assertEqual(r.returncode, 0, r.stderr)
            lines = (state / "curl.log").read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(lines), 2, lines)
            self.assertIn("--connect-to 192.0.2.10:443:127.0.0.1:443 https://192.0.2.10/healthz", lines[0])
            self.assertIn("https://dlp.example.test/healthz", lines[1])
            self.assertNotIn("--connect-to", lines[1])

            # Case B: equal origins -> only instance check runs once.
            (state / "curl.log").unlink()
            r = subprocess.run(["bash", "-euc", driver + "\nSAVED_ORIGIN='https://192.0.2.10/'\nwait_https"],
                               capture_output=True, text=True, timeout=30)
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertEqual(len((state / "curl.log").read_text(encoding="utf-8").splitlines()), 1)

            # Case C: dangerous / malformed saved origin rejected before any curl call.
            for bad in ("https://user@host.test", "https://host.test/path", "https://host.test?x=1",
                        "http://host.test", "https://host.test:port"):
                (state / "curl.log").unlink(missing_ok=True)
                r = subprocess.run(["bash", "-euc", driver + f"\nSAVED_ORIGIN={shlex.quote(bad)}\nwait_https"],
                                   capture_output=True, text=True, timeout=30)
                self.assertNotEqual(r.returncode, 0, f"must reject: {bad}")
                self.assertFalse((state / "curl.log").exists(), f"curl must not run for: {bad}")

            # Case D: IPv6 origin with port accepted.
            r = subprocess.run(["bash", "-euc", driver + "\nSAVED_ORIGIN='https://[2001:db8::1]:8443'\nwait_https"],
                               capture_output=True, text=True, timeout=30)
            self.assertEqual(r.returncode, 0, r.stderr)

    def test_apply_release_local_assets_partial_bundle_only_stage(self):
        src = (ROOT / "scripts/apply-release.sh").read_text(encoding="utf-8")
        start = src.index('        bundle_dir="$DLP_STATE_DIR/release-bundles"')
        end = src.index('        base="https://github.com/', start)
        block = src[start:end]
        rel_files = ["SHA256SUMS", "SHA256SUMS.sig", "server-release.json", "server-release.json.sig",
                     "dlpsimple-server-linux-v0.40.3.tar.gz", "server-image.tar.gz"]

        with tempfile.TemporaryDirectory() as td:
            state = Path(td)

            def run_block(staged_only=False, create=True, omit_image=False, symlink_image=False, symlink_bundle=False):
                import shutil
                shutil.rmtree(state / "release-bundles", ignore_errors=True)
                rel = state / "release-bundles/v0.40.3/.release"
                if create:
                    rel.mkdir(parents=True)
                    for name in rel_files:
                        if omit_image and name == "server-image.tar.gz":
                            continue
                        p = rel / name
                        p.write_text("x\n", encoding="utf-8")
                        if symlink_image and name == "server-image.tar.gz":
                            p.unlink()
                            target = state / "real-image.tar.gz"
                            target.write_text("img", encoding="utf-8")
                            p.symlink_to(target)
                    if symlink_bundle:
                        lb = state / "release-bundles/v0.40.3"
                        lb.rename(state / "real-bundle")
                        lb.symlink_to(state / "real-bundle", target_is_directory=True)
                args = ["state", "update", "v0.40.3", "id", "arch", "pass", "key"] + (["--staged-only"] if staged_only else [])
                harness = ("set -euo pipefail\n"
                           "fail() { printf '%s\\n' \"$*\" >&2; exit 1; }\n"
                           f"DLP_STATE_DIR={shlex.quote(str(state))} requested_version=0.40.3\n"
                           "set -- " + " ".join(shlex.quote(a) for a in args) + "\n"
                           + block + "\nprintf 'ASSETS:%s\\n' \"${asset_args[*]}\"\n")
                return subprocess.run(["bash", "-c", harness], capture_output=True, text=True, timeout=15)

            # Complete --stage-only set: use local --assets-dir.
            r = run_block()
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn(f"ASSETS:--assets-dir {state}/release-bundles/v0.40.3/.release", r.stdout)

            # Partial --bundle-only pre-stage (no server-image.tar.gz): do NOT force --assets-dir, allow full merge.
            r = run_block(omit_image=True)
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("ASSETS:\n", r.stdout)

            # Symlinked server-image.tar.gz never trusted via --assets-dir.
            r = run_block(symlink_image=True)
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("ASSETS:\n", r.stdout)

            # Scheduled (--staged-only) with partial or missing bundle must refuse before network.
            self.assertNotEqual(run_block(staged_only=True, omit_image=True).returncode, 0)
            self.assertNotEqual(run_block(staged_only=True, create=False).returncode, 0)

            # Symlink bundle directory itself is rejected in all modes.
            self.assertNotEqual(run_block(symlink_bundle=True).returncode, 0)

    def test_caddyfile_accepts_forwarded_host_and_keeps_default_sni(self):
        caddy = (ROOT / "deploy/Caddyfile").read_text(encoding="utf-8")
        self.assertIn("default_sni {$DLP_HOST}", caddy)
        self.assertIn("https://:8443 {", caddy)
        self.assertNotIn("https://{$DLP_HOST}:8443 {", caddy)


class ApplyReleaseDelegation(unittest.TestCase):
    def test_operations_runs_verified_target_apply_release(self):
        src = (ROOT / "scripts/operations.sh").read_text(encoding="utf-8")
        start = src.index("run_apply_release() {")
        end = src.index("\n}\n", start) + 3
        func = src[start:end]

        with tempfile.TemporaryDirectory() as td:
            td = Path(td)
            state = td / "state"
            bundle_root = state / "release-bundles"
            target_meta = bundle_root / "v0.40.2/.release"
            target_meta.mkdir(parents=True)
            os.chmod(bundle_root, 0o700)

            repo_root = td / "old-bundle"
            (repo_root / "scripts").mkdir(parents=True)
            log_calls = td / "install-calls.log"
            install_stub = repo_root / "scripts/install-release.sh"
            install_stub.write_text(f'#!/usr/bin/env bash\nprintf \'%s\\n\' "$*" >> "{log_calls}"\n',
                                    encoding="utf-8")
            install_stub.chmod(0o755)

            old_script = repo_root / "scripts/apply-release.sh"
            old_script.write_text('#!/usr/bin/env bash\nprintf "OLD:%s\\n" "$*"\n', encoding="utf-8")
            old_script.chmod(0o755)

            new_script = bundle_root / "v0.40.2/scripts/apply-release.sh"
            new_script.parent.mkdir(parents=True, exist_ok=True)
            new_script.write_text('#!/usr/bin/env bash\nprintf "NEW:%s\\n" "$*"\n', encoding="utf-8")
            new_script.chmod(0o755)

            key = td / "release.pem"
            key.write_text("public-key-placeholder\n", encoding="utf-8")

            meta_files = ["dlpsimple-server-linux-v0.40.2.tar.gz", "SHA256SUMS", "SHA256SUMS.sig",
                          "server-release.json", "server-release.json.sig"]
            for name in meta_files:
                (target_meta / name).write_text("x\n", encoding="utf-8")

            def run_case(operation="update", release_id="v0.40.2", scheduled="no", extra_args=("--staged-only",)):
                env_prefix = (
                    f"operation={shlex.quote(operation)} release_id={shlex.quote(release_id)} "
                    f"scheduled={shlex.quote(scheduled)} verification_key={shlex.quote(str(key))} "
                    f"DLP_STATE_DIR={shlex.quote(str(state))} repo_root={shlex.quote(str(repo_root))}\n"
                )
                args = " ".join(shlex.quote(a) for a in (
                    str(state), operation, release_id, "id-1", "archive.gpg", "pass.txt", str(key), *extra_args
                ))
                return subprocess.run(["bash", "-euc", func + "\n" + env_prefix + f"run_apply_release {args}"],
                                      capture_output=True, text=True, timeout=20)

            # Scheduled update with staged local .release: offline --assets-dir, target apply-release.sh.
            r = run_case(scheduled="yes")
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn(f"NEW:{state} update v0.40.2 id-1 archive.gpg pass.txt {key} --staged-only", r.stdout)
            self.assertIn("OLD:", run_case(operation="rollback").stdout)
            calls = log_calls.read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(calls), 1)
            self.assertIn("--bundle-only", calls[0])
            self.assertIn(f"--assets-dir {target_meta}", calls[0])

            # Scheduled update without local bundle tarball refuses before running apply-release.
            log_calls.write_text("", encoding="utf-8")
            (target_meta / "dlpsimple-server-linux-v0.40.2.tar.gz").unlink()
            r = run_case(scheduled="yes")
            self.assertNotEqual(r.returncode, 0)
            self.assertNotIn("NEW:", r.stdout)
            self.assertFalse(log_calls.read_text(encoding="utf-8").strip(), "must not fetch during scheduled window")

            # Immediate update without local tarball stages scripts from network (no --assets-dir), then runs target.
            r = run_case(scheduled="no")
            self.assertEqual(r.returncode, 0, r.stderr)
            self.assertIn("NEW:", r.stdout)
            call = log_calls.read_text(encoding="utf-8").strip()
            self.assertIn("--bundle-only", call)
            self.assertNotIn("--assets-dir", call)

            # Traversal / shell metacharacters in release id rejected before any path use.
            log_calls.write_text("", encoding="utf-8")
            r = run_case(release_id="../../etc", scheduled="no")
            self.assertNotEqual(r.returncode, 0)
            self.assertFalse(log_calls.read_text(encoding="utf-8").strip())


if __name__ == "__main__":
    unittest.main(verbosity=2)
