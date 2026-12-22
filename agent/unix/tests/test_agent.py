#!/usr/bin/env python3
import importlib.util
import json
import os
import pathlib
import stat
import subprocess
import sys
import tempfile
import unittest
import urllib.error

AGENT_PATH = pathlib.Path(__file__).resolve().parents[1] / "dlpsimple_agent.py"
spec = importlib.util.spec_from_file_location("dlpsimple_agent", AGENT_PATH)
agent_mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(agent_mod)
HttpClient = agent_mod.HttpClient
HttpError = agent_mod.HttpError
UnixPolicy = agent_mod.UnixPolicy
StateStore = agent_mod.StateStore
TailFile = agent_mod.TailFile
Agent = agent_mod.Agent
PreloadCollector = agent_mod.PreloadCollector
PathPollCollector = agent_mod.PathPollCollector
LogFileCollector = agent_mod.LogFileCollector
TtyHistoryCollector = agent_mod.TtyHistoryCollector
WindowCollector = agent_mod.WindowCollector


class Response:
    def __init__(self, body, status=200):
        self.status = status
        self._body = json.dumps(body).encode() if body is not None else b""

    def read(self):
        return self._body

    def close(self):
        pass


class PolicyTests(unittest.TestCase):
    def policy(self, **extra):
        raw = {
            "version": 43, "enabled": True,
            "categories": ["file", "application", "process", "clipboard", "session"],
            "applications": ["*"], "contentFields": ["commandText"],
            "unixPaths": ["docs|/tmp/dlp-docs", "deep|/tmp/dlp-docs/sub"],
            "unixLogPaths": ["/var/log/app.log"],
            "unixExcludedApplications": ["keepass", "SecretApp"],
        }
        raw.update(extra)
        return UnixPolicy(raw)

    def test_scope_matching_prefers_longest_root(self):
        policy = self.policy()
        self.assertEqual(policy.match_path("/tmp/dlp-docs/a.txt"), ("docs", "a.txt"))
        self.assertEqual(policy.match_path("/tmp/dlp-docs/sub/b.txt"), ("deep", "b.txt"))
        self.assertIsNone(policy.match_path("/tmp/dlp-docs-other/a.txt"))
        self.assertIsNone(policy.match_path("/etc/passwd"))
        self.assertEqual(policy.match_path("/tmp/dlp-docs/sub/../secret"), ("docs", "secret"))
        self.assertEqual(policy.match_path("/tmp/dlp-docs/./a.txt"), ("docs", "a.txt"))
        self.assertIsNone(policy.match_path("/tmp/dlp-docs/../escape"))

    def test_policy_channels_and_exclusions(self):
        policy = self.policy()
        self.assertTrue(policy.allows("file"))
        self.assertFalse(policy.allows("network"))
        self.assertTrue(policy.allows_application("firefox", "Navigator.Firefox"))
        self.assertFalse(policy.allows_application("keepass", "KeePass"))
        self.assertFalse(policy.allows_application("secretapp", "SecretApp"))
        strict = self.policy(applications=["xterm", "Firefox"])
        self.assertTrue(strict.allows_application("firefox"))
        self.assertTrue(strict.allows_application("xterm"))
        self.assertFalse(strict.allows_application("gedit"))
        disabled = self.policy(enabled=False)
        self.assertFalse(disabled.allows("file"))


class HttpClientTests(unittest.TestCase):
    def test_backup_failover_and_active_origin(self):
        calls = []

        def transport(method, url, data, headers, context):
            calls.append(url)
            if url.startswith("https://primary.example/"):
                raise urllib.error.URLError("offline")
            if url.startswith("https://backup.example/"):
                return Response({"ok": True})
            raise AssertionError(url)

        client = HttpClient(["https://primary.example", "https://backup.example/"],
                            ca_file=None, transport=transport)
        self.assertEqual(client.request("GET", "/api/v1/device/policy"), {"ok": True})
        self.assertEqual(client.active_origin, "https://backup.example")
        self.assertEqual(calls, ["https://primary.example/api/v1/device/policy",
                                 "https://backup.example/api/v1/device/policy"])

    def test_auth_error_does_not_failover(self):
        calls = []

        def transport(method, url, data, headers, context):
            calls.append(url)
            return Response({"detail": "rejected"}, status=403)

        client = HttpClient(["https://primary.example", "https://backup.example"], transport=transport)
        with self.assertRaises(HttpError) as raised:
            client.request("GET", "/api/v1/device/policy", token="bad")
        self.assertEqual(raised.exception.status, 403)
        self.assertEqual(len(calls), 1)

    def test_server_error_fails_over(self):
        def transport(method, url, data, headers, context):
            if "primary" in url:
                return Response({"detail": "restarting"}, status=503)
            return Response({"version": 43})

        client = HttpClient(["https://primary.example", "https://backup.example"], transport=transport)
        self.assertEqual(client.request("GET", "/api/v1/device/policy")["version"], 43)

    def test_request_payload_and_bearer_header(self):
        seen = {}

        def transport(method, url, data, headers, context):
            seen.update(method=method, url=url, data=data, headers=headers)
            return Response(None, status=204)

        client = HttpClient(["https://srv.example"], transport=transport)
        self.assertIsNone(client.request("POST", "/api/v1/device/heartbeat",
                                         {"version": "0.24.0"}, token="secret-token"))
        self.assertEqual(seen["method"], "POST")
        self.assertEqual(seen["headers"]["Authorization"], "Bearer secret-token")
        self.assertEqual(seen["headers"]["X-DLP-Agent-Version"], agent_mod.VERSION)
        self.assertEqual(json.loads(seen["data"].decode()), {"version": "0.24.0"})


class StateTests(unittest.TestCase):
    def test_queue_roundtrip_and_corrupt_line(self):
        with tempfile.TemporaryDirectory() as directory:
            store = StateStore(directory)
            events = [{"id": f"id-{i}", "action": "x"} for i in range(3)]
            store.append_events(events)
            self.assertEqual([item["id"] for item in store.pending_events()], ["id-0", "id-1", "id-2"])
            with open(store.queue_path, "a", encoding="utf-8") as handle:
                handle.write("not-json\n")
            self.assertEqual(len(store.pending_events()), 3)
            remove_queue = store.pending_events()[1:]
            store.save_queue(remove_queue)
            self.assertEqual(len(store.pending_events()), 2)
            mode = stat.S_IMODE(os.stat(store.queue_path).st_mode)
            self.assertEqual(mode, 0o600)

    def test_tail_file_incremental_and_rotation(self):
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "sample.log")
            pathlib.Path(path).write_text("old\n", encoding="utf-8")
            tail = TailFile(path, tail_existing=True)
            self.assertEqual(tail.read_lines(), [])
            with open(path, "a", encoding="utf-8") as handle:
                handle.write("line-1\nline-2\n")
            self.assertEqual(tail.read_lines(), ["line-1", "line-2"])
            pathlib.Path(path).write_text("new\n", encoding="utf-8")
            self.assertEqual(tail.read_lines(), ["new"])


class CollectorTests(unittest.TestCase):
    def make_agent(self, directory, **config):
        base = {"serverUrl": "https://srv.example", "stateDir": directory,
                "preloadEnabled": False, "filePollEnabled": True}
        base.update(config)
        return Agent(base)

    def test_path_poll_created_changed_deleted(self):
        with tempfile.TemporaryDirectory() as directory:
            root = os.path.join(directory, "scope")
            os.makedirs(root)
            collector = PathPollCollector()
            agent = self.make_agent(os.path.join(directory, "state"))
            policy = UnixPolicy({"version": 2, "enabled": True, "categories": ["file"],
                                 "unixPaths": [f"docs|{root}"]})
            self.assertEqual(collector.poll(policy, agent), [])
            target = os.path.join(root, "a.txt")
            pathlib.Path(target).write_text("one", encoding="utf-8")
            events = collector.poll(policy, agent)
            self.assertEqual([(event["action"], event["context"]["relativePath"]) for event in events],
                             [("file-created", "a.txt")])
            pathlib.Path(target).write_text("two-longer", encoding="utf-8")
            events = collector.poll(policy, agent)
            self.assertEqual([event["action"] for event in events], ["file-changed"])
            os.unlink(target)
            events = collector.poll(policy, agent)
            self.assertEqual([event["action"] for event in events], ["file-deleted"])
            self.assertTrue(all(event["source"] == "linux-file" for event in events))

    def test_preload_collector_filters_scope_and_actions(self):
        with tempfile.TemporaryDirectory() as directory:
            root = os.path.join(directory, "scope")
            os.makedirs(root)
            log = os.path.join(directory, "preload.log")
            pathlib.Path(log).write_text("", encoding="utf-8")
            collector = PreloadCollector(log)
            agent = self.make_agent(os.path.join(directory, "state"))
            policy = UnixPolicy({"version": 5, "enabled": True, "categories": ["file"],
                                 "unixPaths": [f"docs|{root}"]})
            with open(log, "a", encoding="utf-8") as handle:
                handle.write(json.dumps({"action": "written", "path": os.path.join(root, "r.txt"),
                                         "application": "echo", "uid": os.geteuid()}) + "\n")
                handle.write(json.dumps({"action": "written", "path": "/etc/passwd", "application": "x"}) + "\n")
                handle.write("broken json\n")
                handle.write(json.dumps({"action": "deleted", "path": os.path.join(root, "gone.txt")}) + "\n")
            events = collector.poll(policy, agent)
            self.assertEqual([event["action"] for event in events], ["file-written", "file-deleted"])
            self.assertEqual(events[0]["source"], "linux-preload")
            self.assertEqual(events[0]["context"], {"scopeId": "docs", "relativePath": "r.txt",
                                                    "policyVersion": "5", "application": "echo"})

    def test_logfile_collector_sends_new_lines(self):
        with tempfile.TemporaryDirectory() as directory:
            log = os.path.join(directory, "app.log")
            pathlib.Path(log).write_text("old line\n", encoding="utf-8")
            collector = LogFileCollector()
            agent = self.make_agent(os.path.join(directory, "state"))
            policy = UnixPolicy({"version": 1, "enabled": True, "categories": ["file"],
                                 "unixLogPaths": [log]})
            self.assertEqual(collector.poll(policy, agent), [])
            with open(log, "a", encoding="utf-8") as handle:
                handle.write("synthetic line\n")
            events = collector.poll(policy, agent)
            self.assertEqual(len(events), 1)
            self.assertEqual(events[0]["action"], "log-changed")
            self.assertEqual(events[0]["context"]["logLine"], "synthetic line")
            self.assertEqual(events[0]["context"]["logPath"], log)
            self.assertEqual(events[0]["source"], "linux-logfile")

    def test_tty_history_collector_strips_zsh_timestamp(self):
        with tempfile.TemporaryDirectory() as directory:
            history = os.path.join(directory, "zsh_history")
            pathlib.Path(history).write_text("", encoding="utf-8")
            collector = TtyHistoryCollector([history])
            agent = self.make_agent(os.path.join(directory, "state"))
            policy = UnixPolicy({"version": 1, "enabled": True, "categories": ["process"],
                                 "contentFields": ["commandText"]})
            self.assertEqual(collector.poll(policy, agent), [])
            with open(history, "a", encoding="utf-8") as handle:
                handle.write(": 1700000000:0;echo synthetic-tty\n")
            events = collector.poll(policy, agent)
            self.assertEqual(len(events), 1)
            self.assertEqual(events[0]["action"], "command-observed")
            self.assertEqual(events[0]["context"]["application"], "zsh")
            self.assertEqual(events[0]["context"]["commandText"], "echo synthetic-tty")

    def test_window_collector_linux_and_macos_parsers(self):
        with tempfile.TemporaryDirectory() as directory:
            linux_tool = os.path.join(directory, "fake-xprop")
            pathlib.Path(linux_tool).write_text(
                "#!/bin/sh\n"
                "if [ \"$1\" = \"-root\" ]; then echo 'window id # 0x1a'; exit 0; fi\n"
                "echo 'WM_CLASS(STRING) = \"xterm\", \"XTerm\"'\n", encoding="utf-8")
            os.chmod(linux_tool, 0o755)
            mac_tool = os.path.join(directory, "fake-osascript")
            pathlib.Path(mac_tool).write_text("#!/bin/sh\necho 'Safari, com.apple.Safari'\n", encoding="utf-8")
            os.chmod(mac_tool, 0o755)
            agent = self.make_agent(os.path.join(directory, "state"))
            old_display = os.environ.get("DISPLAY")
            os.environ["DISPLAY"] = ":99"
            try:
                linux = WindowCollector("linux", linux_tool)
                policy = UnixPolicy({"version": 1, "enabled": True, "categories": ["application"],
                                     "applications": ["*"]})
                events = linux.poll(policy, agent)
                self.assertEqual(len(events), 1)
                self.assertEqual(events[0]["context"], {"application": "xterm", "wmClass": "XTerm"})
                self.assertEqual(linux.poll(policy, agent), [])
                excluded = UnixPolicy({"version": 1, "enabled": True, "categories": ["application"],
                                       "applications": ["*"], "unixExcludedApplications": ["XTerm"]})
                linux.last = None
                self.assertEqual(linux.poll(excluded, agent), [])
            finally:
                if old_display is None:
                    os.environ.pop("DISPLAY", None)
                else:
                    os.environ["DISPLAY"] = old_display
            mac = WindowCollector("macos", mac_tool)
            policy = UnixPolicy({"version": 1, "enabled": True, "categories": ["application"],
                                 "applications": ["safari"]})
            events = mac.poll(policy, agent)
            self.assertEqual(len(events), 1)
            self.assertEqual(events[0]["source"], "macos-window")
            self.assertEqual(events[0]["context"], {"application": "safari", "wmClass": "com.apple.Safari"})

    def test_session_collector_announces_current_user(self):
        with tempfile.TemporaryDirectory() as directory:
            collector = agent_mod.SessionCollector()
            agent = self.make_agent(os.path.join(directory, "state"))
            policy = UnixPolicy({"version": 1, "enabled": True, "categories": ["session"]})
            events = collector.poll(policy, agent)
            self.assertTrue(any(event["action"] == "session-started" for event in events))
            self.assertTrue(all(event["source"] == "linux-session" for event in events))


class AgentQueueTests(unittest.TestCase):
    def test_flush_queue_sends_batches_and_clears(self):
        with tempfile.TemporaryDirectory() as directory:
            agent = Agent({"serverUrl": "https://primary.example", "stateDir": directory,
                           "preloadEnabled": False, "filePollEnabled": False})
            agent.state.write_credentials({"deviceId": "device-1", "deviceToken": "token-1"})
            sent = []

            def transport(method, url, data, headers, context):
                payload = json.loads(data.decode())
                sent.append(payload)
                return Response({"accepted": len(payload["events"]), "discarded": 0, "duplicates": 0})

            agent.http = HttpClient(["https://primary.example", "https://backup.example"], transport=transport)
            events = [agent._event("file", "linux-preload", "file-created",
                                   {"scopeId": "docs", "relativePath": f"f{i}.txt"}) for i in range(120)]
            agent.state.append_events(events)
            count = agent.flush_queue()
            self.assertEqual(count, 120)
            self.assertEqual([len(batch["events"]) for batch in sent], [100, 20])
            self.assertEqual(agent.state.pending_events(), [])

    def test_heartbeat_uses_backup_after_primary_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            agent = Agent({"serverUrl": "https://primary.example", "backupServers": ["https://backup.example"],
                           "stateDir": directory, "preloadEnabled": False, "filePollEnabled": False})
            agent.state.write_credentials({"deviceId": "device-1", "deviceToken": "token-1"})
            hits = []

            def transport(method, url, data, headers, context):
                hits.append(url)
                if "primary" in url:
                    raise urllib.error.URLError("offline")
                return Response(None, status=204)

            agent.http = HttpClient(agent._origins(), transport=transport)
            agent.heartbeat(UnixPolicy({"version": 2, "enabled": True, "categories": []}))
            self.assertEqual(len(hits), 2)
            self.assertTrue(hits[1].startswith("https://backup.example/"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
