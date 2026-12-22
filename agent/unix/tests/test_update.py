#!/usr/bin/env python3
import base64
import hashlib
import importlib.util
import io
import json
import os
import pathlib
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import unittest

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
UPDATE_PATH = REPO_ROOT / "agent" / "linux" / "dlpsimple_update.py"
spec = importlib.util.spec_from_file_location("dlpsimple_update", UPDATE_PATH)
update_mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(update_mod)


class FakeResponse:
    def __init__(self, body=b"", status=200, chunks=None, fail_read=False):
        if isinstance(body, str):
            body = body.encode("utf-8")
        self.status = status
        self._body = body
        self._chunks = list(chunks) if chunks is not None else None
        self.fail_read = fail_read
        self.closed = False

    def read(self, size=-1):
        if self.fail_read:
            raise OSError("read failed")
        if self._chunks is not None:
            if not self._chunks:
                return b""
            chunk = self._chunks.pop(0)
            if size is not None and 0 <= size < len(chunk):
                self._chunks.insert(0, chunk[size:])
                return chunk[:size]
            return chunk
        data = self._body
        self._body = b""
        return data

    def close(self):
        self.closed = True


def completed(command, code=0, stdout="", stderr=""):
    return subprocess.CompletedProcess(command, code, stdout, stderr)


def repo_package_files(version="9.9.9", agent_text=None, version_text=None):
    agent_bytes = (REPO_ROOT / "agent" / "unix" / "dlpsimple_agent.py").read_bytes()
    if agent_text is not None:
        agent_bytes = agent_text.encode("utf-8")
    version_bytes = (version + "\n").encode() if version_text is None else version_text.encode("utf-8")
    prefix = "dlpsimple-agent/"
    return {
        prefix + "VERSION": version_bytes,
        prefix + "dlpsimple_agent.py": agent_bytes,
        prefix + "dlpsimple_update.py": (REPO_ROOT / "agent" / "linux" / "dlpsimple_update.py").read_bytes(),
        prefix + "preload.c": (REPO_ROOT / "agent" / "linux" / "preload.c").read_bytes(),
        prefix + "agent-install.sh": (REPO_ROOT / "agent" / "linux" / "agent-install.sh").read_bytes(),
        prefix + "systemd/dlpsimple-agent.service": (
            REPO_ROOT / "agent" / "linux" / "systemd" / "dlpsimple-agent.service").read_bytes(),
        prefix + "systemd/dlpsimple-agent-update.service": (
            REPO_ROOT / "agent" / "linux" / "systemd" / "dlpsimple-agent-update.service").read_bytes(),
        prefix + "systemd/dlpsimple-agent-update.timer": (
            REPO_ROOT / "agent" / "linux" / "systemd" / "dlpsimple-agent-update.timer").read_bytes(),
    }


def write_tar(path, files=None, extras=None, directories=()):
    files = files if files is not None else repo_package_files()
    with tarfile.open(path, "w:gz") as archive:
        for name in directories:
            info = tarfile.TarInfo(name)
            info.type = tarfile.DIRTYPE
            info.mode = 0o755
            archive.addfile(info)
        for name, data in files.items():
            info = tarfile.TarInfo(name)
            info.size = len(data)
            info.mode = 0o644
            archive.addfile(info, io.BytesIO(data))
        for extra in extras or []:
            name, kind, data, linkname = extra
            info = tarfile.TarInfo(name)
            info.mode = 0o644
            if kind == "file":
                info.size = len(data)
                archive.addfile(info, io.BytesIO(data))
            else:
                info.type = kind
                if linkname:
                    info.linkname = linkname
                if kind == tarfile.SYMTYPE:
                    info.mode = 0o777
                if data:
                    info.size = len(data)
                    archive.addfile(info, io.BytesIO(data))
                else:
                    archive.addfile(info)


def create_package_dir(path, version="9.9.9", agent_text=None, version_text=None):
    root = pathlib.Path(path)
    if root.exists():
        shutil.rmtree(root)
    files = repo_package_files(version, agent_text=agent_text, version_text=version_text)
    for name, data in files.items():
        relative = name[len("dlpsimple-agent/"):]
        target = root / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
    return root


def write_directory_tar(path, package_dir):
    with tarfile.open(path, "w:gz") as archive:
        archive.add(str(package_dir), arcname="dlpsimple-agent")


class PlanTests(unittest.TestCase):
    def valid_plan(self, **extra):
        version = extra.get("version", "9.9.9")
        plan = {
            "version": version,
            "sha256": "a" * 64,
            "size": 1024,
            "downloadUrl": f"/api/v1/device/update/package?version={version}",
            "signature": base64.b64encode(b"s" * 256).decode("ascii"),
        }
        plan.update(extra)
        return plan

    def test_204_and_old_or_equal_version_no_update(self):
        self.assertIsNone(update_mod.parse_plan(None, "1.0.0"))
        self.assertIsNone(update_mod.parse_plan(self.valid_plan(version="0.9.9"), "1.0.0"))
        self.assertIsNone(update_mod.parse_plan(self.valid_plan(version="1.0.0"), "1.0.0"))

    def test_valid_plan_is_normalized(self):
        plan = self.valid_plan(sha256="A" * 64)
        parsed = update_mod.parse_plan(plan, "1.0.0")
        self.assertEqual(parsed["version"], "9.9.9")
        self.assertEqual(parsed["sha256"], "a" * 64)
        self.assertEqual(parsed["size"], 1024)
        self.assertEqual(parsed["downloadUrl"], "/api/v1/device/update/package?version=9.9.9")
        self.assertEqual(parsed["signatureBytes"], b"s" * 256)

    def test_rejects_invalid_fields(self):
        cases = [
            {"version": "1.2"}, {"version": "1.2.3.4"}, {"version": 123},
            {"sha256": "g" * 64}, {"sha256": "a" * 63}, {"sha256": None},
            {"size": 0}, {"size": update_mod.MAX_PACKAGE_BYTES + 1},
            {"size": True}, {"size": "1024"},
            {"downloadUrl": "https://evil.example/api/v1/device/update/package?version=9.9.9"},
            {"downloadUrl": "/api/v1/device/update/other?version=9.9.9"},
            {"downloadUrl": "/api/v1/device/update/package?version=1.0.0"},
            {"downloadUrl": "/api/v1/device/update/package?version=9.9.9&x=1"},
            {"downloadUrl": "/api/v1/device/update/package?version=9.9.9#frag"},
            {"downloadUrl": "//evil/api/v1/device/update/package?version=9.9.9"},
            {"signature": ""}, {"signature": "***"}, {"signature": None},
            {"signature": base64.b64encode(b"s" * 10).decode("ascii")},
            {"signature": base64.b64encode(b"s" * 2048).decode("ascii")},
        ]
        for override in cases:
            with self.subTest(override=override):
                with self.assertRaises(update_mod.UpdateError):
                    update_mod.parse_plan(self.valid_plan(**override), "1.0.0")
        for raw in ([], "bad", {"version": "9.9.9"}):
            with self.subTest(raw=raw):
                with self.assertRaises(update_mod.UpdateError):
                    update_mod.parse_plan(raw, "1.0.0")


class DownloadTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = pathlib.Path(self.temp.name)
        self.data = b"package-bytes-" * 100
        self.plan = {
            "version": "9.9.9",
            "sha256": hashlib.sha256(self.data).hexdigest(),
            "size": len(self.data),
            "downloadUrl": "/api/v1/device/update/package?version=9.9.9",
            "signature": base64.b64encode(b"s" * 256).decode("ascii"),
            "signatureBytes": b"s" * 256,
        }

    def client(self, transport):
        return update_mod.SafeHttpClient(["https://srv.example"], transport=transport)

    def test_download_streams_checks_hash_and_headers(self):
        seen = []

        def transport(method, url, data, headers, context):
            seen.append((method, url, headers))
            chunks = [self.data[i:i + 137] for i in range(0, len(self.data), 137)]
            return FakeResponse(chunks=chunks)

        staging = self.base / "staging"
        path = update_mod.download_package(self.client(transport), self.plan, staging, "device-token")
        self.assertEqual(path.read_bytes(), self.data)
        self.assertEqual(stat.S_IMODE(path.stat().st_mode), 0o600)
        self.assertEqual(seen[0][0], "GET")
        self.assertEqual(seen[0][1], "https://srv.example/api/v1/device/update/package?version=9.9.9")
        self.assertEqual(seen[0][2]["Authorization"], "Bearer device-token")
        self.assertEqual(seen[0][2]["X-DLP-Agent-Version"], update_mod.agent_mod.VERSION)

    def test_download_rejects_size_hash_interrupt_limit_and_timeout(self):
        def run(chunks=None, fail=False, plan=None, max_bytes=64 * 1024, clock=None):
            def transport(method, url, data, headers, context):
                return FakeResponse(chunks=chunks, fail_read=fail, body=self.data)
            staging = self.base / ("stage-" + str(len(list(self.base.iterdir()))))
            kwargs = {"clock": clock} if clock is not None else {}
            return update_mod.download_package(
                self.client(transport), plan or self.plan, staging, "token",
                max_bytes=max_bytes, **kwargs)

        with self.assertRaises(update_mod.UpdateError):
            run(chunks=[self.data[:-1]])
        with self.assertRaises(update_mod.UpdateError):
            wrong = dict(self.plan, sha256="0" * 64)
            run(chunks=[self.data], plan=wrong)
        with self.assertRaises(update_mod.UpdateError):
            run(fail=True)
        with self.assertRaises(update_mod.UpdateError):
            run(chunks=[self.data], max_bytes=10)
        ticks = iter([0.0, 1000.0])
        with self.assertRaises(update_mod.UpdateError):
            run(chunks=[self.data], clock=lambda: next(ticks))
        for directory in self.base.iterdir():
            if directory.is_dir():
                self.assertFalse((directory / "package.tar.gz").exists())
                self.assertFalse((directory / "package.tar.gz.part").exists())

    def test_https_only_and_redirects_rejected(self):
        called = []

        def transport(method, url, data, headers, context):
            called.append(url)
            return FakeResponse(status=302)

        with self.assertRaises((update_mod.AgentError, update_mod.UpdateError)):
            update_mod.SafeHttpClient(["http://srv.example"], transport=transport).request(
                "GET", "/api/v1/device/update", token="t")
        self.assertEqual(called, [])
        with self.assertRaises(update_mod.AgentError):
            self.client(transport).request("GET", "/api/v1/device/update", token="t")
        with self.assertRaises(update_mod.UpdateError):
            update_mod.download_package(self.client(transport), self.plan, self.base / "staging", "t")


class SignatureTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.openssl = shutil.which("openssl")
        if not cls.openssl:
            raise unittest.SkipTest("openssl not installed")
        cls.tmp = tempfile.TemporaryDirectory()
        cls.dir = pathlib.Path(cls.tmp.name)
        cls.key = cls.dir / "key.pem"
        cls.public = cls.dir / "public.pem"
        subprocess.run([cls.openssl, "genpkey", "-algorithm", "RSA",
                        "-pkeyopt", "rsa_keygen_bits:2048", "-out", str(cls.key)],
                       check=True, capture_output=True)
        subprocess.run([cls.openssl, "pkey", "-in", str(cls.key), "-pubout",
                        "-out", str(cls.public)], check=True, capture_output=True)
        cls.other_key = cls.dir / "other.pem"
        cls.other_public = cls.dir / "other-public.pem"
        subprocess.run([cls.openssl, "genpkey", "-algorithm", "RSA",
                        "-pkeyopt", "rsa_keygen_bits:2048", "-out", str(cls.other_key)],
                       check=True, capture_output=True)
        subprocess.run([cls.openssl, "pkey", "-in", str(cls.other_key), "-pubout",
                        "-out", str(cls.other_public)], check=True, capture_output=True)
        cls.package = cls.dir / "package.tar.gz"
        cls.package.write_bytes(b"signed package bytes")
        cls.signature_file = cls.dir / "signature.bin"
        subprocess.run([cls.openssl, "dgst", "-sha256", "-sign", str(cls.key),
                        "-out", str(cls.signature_file), str(cls.package)],
                       check=True, capture_output=True)
        cls.signature = base64.b64encode(cls.signature_file.read_bytes()).decode("ascii")

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_valid_signature_is_verified(self):
        self.assertTrue(update_mod.verify_signature(
            self.package, self.signature, self.public, openssl=self.openssl))

    def test_wrong_key_tampering_and_missing_tools(self):
        with self.assertRaises(update_mod.UpdateError):
            update_mod.verify_signature(self.package, self.signature, self.other_public,
                                        openssl=self.openssl)
        tampered = self.dir / "tampered.tar.gz"
        tampered.write_bytes(b"other bytes")
        with self.assertRaises(update_mod.UpdateError):
            update_mod.verify_signature(tampered, self.signature, self.public,
                                        openssl=self.openssl)
        with self.assertRaises(update_mod.UpdateError):
            update_mod.verify_signature(self.package, self.signature,
                                        self.dir / "missing.pem", openssl=self.openssl)
        with self.assertRaises(update_mod.UpdateError):
            update_mod.verify_signature(self.package, self.signature, self.public,
                                        openssl="/nonexistent/openssl")
        with self.assertRaises(update_mod.UpdateError):
            update_mod.verify_signature(self.package, "***", self.public, openssl=self.openssl)


class SafeExtractTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = pathlib.Path(self.temp.name)

    def extract(self, files=None, extras=None, directories=(), target="9.9.9"):
        archive = self.base / "package.tar.gz"
        write_tar(archive, files=files, extras=extras, directories=directories)
        destination = self.base / "out"
        if destination.exists():
            shutil.rmtree(destination)
        return update_mod.safe_extract(archive, destination, target)

    def test_valid_package_extracts(self):
        root = self.extract(directories=("dlpsimple-agent", "dlpsimple-agent/systemd"))
        self.assertEqual((root / "VERSION").read_text("utf-8").strip(), "9.9.9")
        self.assertTrue((root / "systemd" / "dlpsimple-agent.service").is_file())
        self.assertTrue((root / "dlpsimple_agent.py").is_file())

    def test_paths_traversal_and_absolute_rejected(self):
        bad_names = [
            "../evil", "dlpsimple-agent/../../evil", "/etc/evil",
            "./dlpsimple-agent/VERSION", "dlpsimple-agent//VERSION",
            "dlpsimple-agent/../evil", "dlpsimple-agent/./VERSION", "other/VERSION",
        ]
        for name in bad_names:
            with self.subTest(name=name):
                with self.assertRaises(update_mod.UpdateError):
                    self.extract(extras=[(name, "file", b"x", "")])

    def test_symlinks_hardlinks_and_special_files_rejected(self):
        kinds = [
            (tarfile.SYMTYPE, "/etc/passwd"),
            (tarfile.LNKTYPE, "dlpsimple-agent/VERSION"),
            (tarfile.CHRTYPE, ""),
            (tarfile.BLKTYPE, ""),
            (tarfile.FIFOTYPE, ""),
        ]
        for kind, linkname in kinds:
            with self.subTest(kind=kind):
                with self.assertRaises(update_mod.UpdateError):
                    self.extract(extras=[("dlpsimple-agent/dlpsimple_agent.py", kind, b"", linkname)])

    def test_extra_missing_duplicate_and_size_limits(self):
        with self.assertRaises(update_mod.UpdateError):
            self.extract(extras=[("dlpsimple-agent/extra.sh", "file", b"x", "")])
        files = repo_package_files()
        missing = dict(files)
        del missing["dlpsimple-agent/preload.c"]
        with self.assertRaises(update_mod.UpdateError):
            self.extract(files=missing)
        archive = self.base / "dup.tar.gz"
        write_tar(archive, files=files,
                  extras=[("dlpsimple-agent/VERSION", "file", b"9.9.9\n", "")])
        with self.assertRaises(update_mod.UpdateError):
            update_mod.safe_extract(archive, self.base / "dup-out", "9.9.9")
        with self.assertRaises(update_mod.UpdateError):
            self.extract(files=dict(files, **{"dlpsimple-agent/VERSION": b"1" * (update_mod.MAX_EXTRACTED_BYTES + 1)}))
        directories = tuple("dlpsimple-agent" for _ in range(update_mod.MAX_TAR_MEMBERS + 1))
        with self.assertRaises(update_mod.UpdateError):
            self.extract(directories=directories)

    def test_version_mismatch_and_agent_version_mismatch(self):
        with self.assertRaises(update_mod.UpdateError):
            self.extract(files=repo_package_files(version_text="9.9.8\n"), target="9.9.9")
        fake_agent = "#!/usr/bin/env python3\nprint('9.9.8')\n"
        with self.assertRaises(update_mod.UpdateError):
            self.extract(files=repo_package_files(agent_text=fake_agent), target="9.9.9")


class ApplyTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = pathlib.Path(self.temp.name)

    def make_layout(self, preload_changed=False, base=None):
        base = pathlib.Path(base) if base is not None else self.base
        root = base / "root"
        opt = root / "opt" / "dlpsimple"
        opt.mkdir(parents=True)
        (opt / "VERSION").write_text("0.1.0\n", encoding="utf-8")
        (opt / "dlpsimple_agent.py").write_bytes(
            (REPO_ROOT / "agent" / "unix" / "dlpsimple_agent.py").read_bytes())
        (opt / "dlpsimple_update.py").write_bytes(UPDATE_PATH.read_bytes())
        new_preload = (REPO_ROOT / "agent" / "linux" / "preload.c").read_bytes()
        (opt / "preload.c").write_bytes(b"/* old preload */\n" if preload_changed else new_preload)
        preload_dir = root / "usr" / "local" / "lib" / "dlpsimple"
        preload_dir.mkdir(parents=True)
        preload_lib = preload_dir / "libdlp_preload.so"
        preload_lib.write_bytes(b"old-so")
        systemd = root / "etc" / "systemd" / "system"
        systemd.mkdir(parents=True)
        for name in update_mod.UNIT_NAMES:
            (systemd / name).write_text(f"old {name}\n", encoding="utf-8")
        state = root / "var" / "lib" / "dlpsimple"
        state.mkdir(parents=True, mode=0o700)
        os.chmod(state, 0o700)
        (state / "credentials.json").write_text(
            json.dumps({"deviceId": "d1", "deviceToken": "secret"}), encoding="utf-8")
        os.chmod(state / "credentials.json", 0o600)
        (state / "policy.json").write_text('{"version": 1}', encoding="utf-8")
        (state / "queue.jsonl").write_text("", encoding="utf-8")
        return root, opt, systemd, state, preload_lib

    def make_package(self, version="9.9.9", agent_text=None, version_text=None, base=None):
        base = pathlib.Path(base) if base is not None else self.base
        return create_package_dir(base / "package" / "dlpsimple-agent", version,
                                  agent_text=agent_text, version_text=version_text)

    def runner(self, active="active", active_rc=0):
        calls = []

        def run(command, **kwargs):
            calls.append(list(command))
            args = list(command)[1:]
            if args and args[0] == "is-active":
                return completed(command, active_rc, active + "\n", "")
            return completed(command, 0, "", "")

        return calls, run

    def test_apply_success_replaces_opt_units_version_and_keeps_state(self):
        root, opt, systemd, state, preload_lib = self.make_layout()
        package = self.make_package()
        calls, runner = self.runner()
        update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                systemctl="fake-systemctl", compiler="/nonexistent/cc", runner=runner)
        self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "9.9.9")
        self.assertTrue((opt / "dlpsimple_update.py").is_file())
        self.assertEqual((opt / "preload.c").read_bytes(),
                         (REPO_ROOT / "agent" / "linux" / "preload.c").read_bytes())
        self.assertFalse((root / "opt" / "dlpsimple.old").exists())
        for name in update_mod.UNIT_NAMES:
            self.assertEqual((systemd / name).read_bytes(),
                             (REPO_ROOT / "agent" / "linux" / "systemd" / name).read_bytes())
        self.assertEqual(preload_lib.read_bytes(), b"old-so")
        self.assertEqual((state / "credentials.json").read_text("utf-8"),
                         json.dumps({"deviceId": "d1", "deviceToken": "secret"}))
        args_list = [call[1:] for call in calls]
        self.assertIn(["stop", "dlpsimple-agent.service"], args_list)
        self.assertIn(["daemon-reload"], args_list)
        self.assertIn(["start", "dlpsimple-agent.service"], args_list)
        self.assertIn(["is-active", "dlpsimple-agent.service"], args_list)
        log_text = (state / "agent-update.log").read_text("utf-8")
        self.assertIn("9.9.9", log_text)
        self.assertIn("выполнено", log_text)

    def test_apply_is_idempotent_on_repeat(self):
        root, opt, systemd, state, _ = self.make_layout()
        package = self.make_package()
        _, runner = self.runner()
        update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                systemctl="fake", compiler="/nonexistent/cc", runner=runner)
        update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                systemctl="fake", compiler="/nonexistent/cc", runner=runner)
        self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "9.9.9")
        self.assertFalse((root / "opt" / "dlpsimple.old").exists())

    def test_rollback_on_service_inactive_restores_opt_units_and_service(self):
        root, opt, systemd, state, preload_lib = self.make_layout()
        old_units = {name: (systemd / name).read_bytes() for name in update_mod.UNIT_NAMES}
        package = self.make_package()
        calls, runner = self.runner(active="failed", active_rc=3)
        with self.assertRaises(update_mod.UpdateError):
            update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                    systemctl="fake", compiler="/nonexistent/cc", runner=runner)
        self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "0.1.0")
        self.assertFalse((root / "opt" / "dlpsimple.old").exists())
        for name, data in old_units.items():
            self.assertEqual((systemd / name).read_bytes(), data)
        self.assertEqual(preload_lib.read_bytes(), b"old-so")
        self.assertFalse((root / "opt" / (".dlpsimple-new-" + str(os.getpid()))).exists())
        starts = [call for call in calls if call[1:3] == ["start", "dlpsimple-agent.service"]]
        self.assertGreaterEqual(len(starts), 2)
        log_text = (state / "agent-update.log").read_text("utf-8")
        self.assertIn("ошибка обновления", log_text)
        self.assertIn("откат", log_text)

    def test_rollback_on_installed_version_mismatch(self):
        root, opt, systemd, state, _ = self.make_layout()
        package = self.make_package(
            version_text="9.9.9\n",
            agent_text="#!/usr/bin/env python3\nprint('9.9.8')\n",
        )
        _, runner = self.runner()
        with self.assertRaises(update_mod.UpdateError):
            update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                    systemctl="fake", compiler="/nonexistent/cc", runner=runner)
        self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "0.1.0")
        for name in update_mod.UNIT_NAMES:
            self.assertTrue((systemd / name).read_text("utf-8").startswith("old "))

    def test_preload_updated_when_cc_available_and_kept_without_cc(self):
        compiler = shutil.which("cc")
        if compiler:
            base = self.base / "with-cc"
            base.mkdir()
            root, opt, systemd, state, preload_lib = self.make_layout(preload_changed=True, base=base)
            package = self.make_package(base=base)
            _, runner = self.runner()
            update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                    systemctl="fake", compiler=compiler, runner=runner)
            self.assertTrue(preload_lib.read_bytes().startswith(b"\x7fELF"))

        base2 = self.base / "without-cc"
        base2.mkdir()
        root, opt, systemd, state, preload_lib = self.make_layout(preload_changed=True, base=base2)
        package = self.make_package(base=base2)
        _, runner = self.runner()
        update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                systemctl="fake", compiler="/nonexistent/cc", runner=runner)
        self.assertEqual(preload_lib.read_bytes(), b"old-so")
        self.assertIn("cc", (state / "agent-update.log").read_text("utf-8"))

    def test_rollback_restores_previous_preload_library(self):
        compiler = shutil.which("cc")
        if not compiler:
            self.skipTest("cc not installed")
        root, opt, systemd, state, preload_lib = self.make_layout(preload_changed=True)
        package = self.make_package()
        _, runner = self.runner(active="failed", active_rc=3)
        with self.assertRaises(update_mod.UpdateError):
            update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                    systemctl="fake", compiler=compiler, runner=runner)
        self.assertEqual(preload_lib.read_bytes(), b"old-so")

    def test_busy_lock_raises_without_changes(self):
        root, opt, systemd, state, _ = self.make_layout()
        package = self.make_package()
        lock_path = state / "update.lock"
        import fcntl
        fd = os.open(str(lock_path), os.O_CREAT | os.O_RDWR, 0o600)
        self.addCleanup(os.close, fd)
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        with self.assertRaises(update_mod.UpdateBusy):
            update_mod.apply_update(package, "9.9.9", root=root, state_dir=state,
                                    systemctl="fake", compiler="/nonexistent/cc",
                                    runner=self.runner()[1])
        self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "0.1.0")

    def test_log_is_limited_and_rotated(self):
        with tempfile.TemporaryDirectory() as directory:
            state = pathlib.Path(directory)
            log = state / "agent-update.log"
            log.write_bytes(b"x" * (update_mod.UPDATE_LOG_LIMIT - 10))
            update_mod.write_update_log(state, "token secret-token here", secret_values=("secret-token",))
            self.assertLessEqual(log.stat().st_size, update_mod.UPDATE_LOG_LIMIT)
            self.assertTrue((state / "agent-update.log.1").exists())
            self.assertNotIn("secret-token", log.read_text("utf-8"))


class FullUpdateTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.openssl = shutil.which("openssl")
        if not cls.openssl:
            raise unittest.SkipTest("openssl not installed")
        cls.key_tmp = tempfile.TemporaryDirectory()
        cls.key_dir = pathlib.Path(cls.key_tmp.name)
        cls.key = cls.key_dir / "key.pem"
        cls.public = cls.key_dir / "public.pem"
        cls.other_key = cls.key_dir / "other.pem"
        cls.other_public = cls.key_dir / "other-public.pem"
        for key, public in ((cls.key, cls.public), (cls.other_key, cls.other_public)):
            subprocess.run([cls.openssl, "genpkey", "-algorithm", "RSA",
                            "-pkeyopt", "rsa_keygen_bits:2048", "-out", str(key)],
                           check=True, capture_output=True)
            subprocess.run([cls.openssl, "pkey", "-in", str(key), "-pubout",
                            "-out", str(public)], check=True, capture_output=True)
        cls.ca_key = cls.key_dir / "ca-key.pem"
        cls.ca_pem = cls.key_dir / "ca.pem"
        subprocess.run([cls.openssl, "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                        "-keyout", str(cls.ca_key), "-out", str(cls.ca_pem),
                        "-days", "1", "-subj", "/CN=test-ca"],
                       check=True, capture_output=True)

    @classmethod
    def tearDownClass(cls):
        cls.key_tmp.cleanup()

    def sign(self, package_path, key=None):
        sig_path = pathlib.Path(self.key_tmp.name) / "sig.bin"
        subprocess.run([self.openssl, "dgst", "-sha256", "-sign", str(key or self.key),
                        "-out", str(sig_path), str(package_path)],
                       check=True, capture_output=True)
        return base64.b64encode(sig_path.read_bytes()).decode("ascii")

    def make_project(self, base, version="9.9.9"):
        root = base / "root"
        opt = root / "opt" / "dlpsimple"
        opt.mkdir(parents=True)
        (opt / "VERSION").write_text("0.1.0\n", encoding="utf-8")
        (opt / "preload.c").write_bytes((REPO_ROOT / "agent" / "linux" / "preload.c").read_bytes())
        systemd = root / "etc" / "systemd" / "system"
        systemd.mkdir(parents=True)
        for name in update_mod.UNIT_NAMES:
            (systemd / name).write_text(f"old {name}\n", encoding="utf-8")
        etc = root / "etc" / "dlpsimple"
        etc.mkdir(parents=True)
        config = {
            "serverUrl": "https://srv.example",
            "backupServers": ["https://backup.example"],
            "stateDir": "/var/lib/dlpsimple",
            "caFile": "/etc/dlpsimple/ca.pem",
            "intervalSeconds": 3,
            "preloadEnabled": True,
            "filePollEnabled": False,
            "backupExtra": "keep",
        }
        config_path = etc / "agent.json"
        config_path.write_text(json.dumps(config, indent=1), encoding="utf-8")
        os.chmod(config_path, 0o600)
        (etc / "ca.pem").write_bytes(self.ca_pem.read_bytes())
        (etc / "release-public.pem").write_bytes(self.public.read_bytes())
        state = root / "var" / "lib" / "dlpsimple"
        state.mkdir(parents=True, mode=0o700)
        os.chmod(state, 0o700)
        (state / "credentials.json").write_text(
            json.dumps({"deviceId": "d1", "deviceToken": "secret-device-token"}),
            encoding="utf-8")
        os.chmod(state / "credentials.json", 0o600)
        (state / "policy.json").write_text('{"version": 7}', encoding="utf-8")
        (state / "queue.jsonl").write_text("", encoding="utf-8")
        package_dir = create_package_dir(base / "src" / "dlpsimple-agent", version)
        package_path = base / "DLPsimple-Agent-linux-x64.tar.gz"
        write_directory_tar(package_path, package_dir)
        package_bytes = package_path.read_bytes()
        plan = {
            "version": version,
            "sha256": hashlib.sha256(package_bytes).hexdigest(),
            "size": len(package_bytes),
            "downloadUrl": f"/api/v1/device/update/package?version={version}",
            "signature": self.sign(package_path),
        }
        return (root, opt, systemd, state, etc, config_path, package_path, package_bytes, plan)

    def runner(self):
        def run(command, **kwargs):
            args = list(command)[1:]
            if args and args[0] == "is-active":
                return completed(command, 0, "active\n", "")
            return completed(command, 0, "", "")
        return run

    def make_transport(self, plan, package_bytes, requests=None, plan_status=200):
        def transport(method, url, data, headers, context):
            if requests is not None:
                requests.append((method, url, dict(headers)))
            if url == "https://srv.example/api/v1/device/update":
                if plan_status == 204:
                    return FakeResponse(b"", status=204)
                return FakeResponse(json.dumps(plan).encode("utf-8"), status=200)
            if url == "https://srv.example" + plan["downloadUrl"]:
                chunks = [package_bytes[i:i + 8192] for i in range(0, len(package_bytes), 8192)]
                return FakeResponse(chunks=chunks)
            raise AssertionError(url)
        return transport

    def test_full_update_preserves_config_state_ca_and_verifies_signature(self):
        with tempfile.TemporaryDirectory() as directory:
            root, opt, systemd, state, etc, config_path, _, package_bytes, plan = \
                self.make_project(pathlib.Path(directory))
            config_before = config_path.read_bytes()
            ca_before = (etc / "ca.pem").read_bytes()
            cred_before = (state / "credentials.json").read_bytes()
            cred_mode = stat.S_IMODE((state / "credentials.json").stat().st_mode)
            policy_before = (state / "policy.json").read_bytes()
            queue_before = (state / "queue.jsonl").read_bytes()
            requests = []
            transport = self.make_transport(plan, package_bytes, requests)
            code = update_mod.run_update(
                config_path, root=root, systemctl="fake", compiler="/nonexistent/cc",
                runner=self.runner(), transport=transport, current_version="0.38.0")
            self.assertEqual(code, 0)
            self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "9.9.9")
            self.assertEqual(config_path.read_bytes(), config_before)
            self.assertEqual((etc / "ca.pem").read_bytes(), ca_before)
            self.assertEqual((state / "credentials.json").read_bytes(), cred_before)
            self.assertEqual(stat.S_IMODE((state / "credentials.json").stat().st_mode), cred_mode)
            self.assertEqual((state / "policy.json").read_bytes(), policy_before)
            self.assertEqual((state / "queue.jsonl").read_bytes(), queue_before)
            self.assertFalse((state / "update").exists())
            self.assertFalse((root / "opt" / "dlpsimple.old").exists())
            self.assertTrue((state / "agent-update.log").is_file())
            log_text = (state / "agent-update.log").read_text("utf-8")
            self.assertNotIn("secret-device-token", log_text)
            self.assertTrue(requests)
            plan_request = [item for item in requests if item[1].endswith("/api/v1/device/update")][0]
            self.assertEqual(plan_request[2]["Authorization"], "Bearer secret-device-token")
            self.assertEqual(plan_request[2]["X-DLP-Agent-Version"], update_mod.agent_mod.VERSION)
            download_request = [item for item in requests if "/update/package" in item[1]][0]
            self.assertEqual(download_request[2]["Authorization"], "Bearer secret-device-token")

    def test_full_update_wrong_key_fails_cleanly_before_changes(self):
        with tempfile.TemporaryDirectory() as directory:
            base = pathlib.Path(directory)
            root, opt, systemd, state, etc, config_path, package_path, package_bytes, plan = \
                self.make_project(base)
            plan["signature"] = self.sign(package_path, key=self.other_key)
            config_before = config_path.read_bytes()
            transport = self.make_transport(plan, package_bytes)
            code = update_mod.run_update(
                config_path, root=root, systemctl="fake", compiler="/nonexistent/cc",
                runner=self.runner(), transport=transport, current_version="0.38.0")
            self.assertEqual(code, 1)
            self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "0.1.0")
            self.assertEqual(config_path.read_bytes(), config_before)
            self.assertFalse((state / "update").exists())

    def test_no_update_on_204_non_linux_and_missing_token(self):
        with tempfile.TemporaryDirectory() as directory:
            root, opt, systemd, state, etc, config_path, _, _, plan = \
                self.make_project(pathlib.Path(directory))
            transport = self.make_transport(plan, b"", plan_status=204)
            code = update_mod.run_update(
                config_path, root=root, systemctl="fake", compiler="/nonexistent/cc",
                runner=self.runner(), transport=transport, current_version="0.38.0")
            self.assertEqual(code, 0)
            self.assertEqual((opt / "VERSION").read_text("utf-8").strip(), "0.1.0")
            self.assertFalse((state / "update.lock").exists())
            self.assertFalse((state / "agent-update.log").exists())

        with tempfile.TemporaryDirectory() as directory:
            root, opt, systemd, state, etc, config_path, _, _, _ = \
                self.make_project(pathlib.Path(directory))
            shutil.rmtree(state)
            transport = lambda *args, **kwargs: self.fail("network must not be called")
            code = update_mod.run_update(
                config_path, root=root, systemctl="fake", transport=transport,
                current_version="0.38.0")
            self.assertEqual(code, 0)
            self.assertFalse(state.exists())

        with tempfile.TemporaryDirectory() as directory:
            missing = pathlib.Path(directory) / "missing.json"
            code = update_mod.run_update(missing, is_linux=False)
            self.assertEqual(code, 0)

    def test_http_origin_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root, opt, systemd, state, etc, config_path, _, _, plan = \
                self.make_project(pathlib.Path(directory))
            config = json.loads(config_path.read_text("utf-8"))
            config["serverUrl"] = "http://srv.example"
            config_path.write_text(json.dumps(config), encoding="utf-8")
            called = []
            transport = lambda *args, **kwargs: called.append(True) or self.fail("no request")
            with self.assertRaises((update_mod.UpdateError, update_mod.AgentError)):
                update_mod.run_update(
                    config_path, root=root, systemctl="fake", transport=transport,
                    current_version="0.38.0")
            self.assertEqual(called, [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
