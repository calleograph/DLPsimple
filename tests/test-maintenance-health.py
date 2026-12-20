"""Offline checks for the aggregate archive inventory. No deployment required."""
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest

script = Path(__file__).resolve().parents[1] / "scripts/operation-journal.py"
health = runpy.run_path(str(script))["health"]


class MaintenanceHealth(unittest.TestCase):
    def test_inventory(self):
        with tempfile.TemporaryDirectory() as state:
            path = Path(state)
            archives = path / "archives"
            self.assertNotIn("archives", health(state, archives))
            archives.mkdir()
            self.assertEqual(health(state, archives)["archives"], 0)
            for i in range(5):
                file = archives / f"dlpsimple-00000000-0000-0000-0000-{i:012d}.gpg"
                if i == 2:
                    file.symlink_to(first)
                elif i == 3:
                    file.mkdir()
                else:
                    file.write_bytes(b"x" * i)
                    os.utime(file, (1700000000 + i, 1700000000 + i))
                if i == 1:
                    first = file
            (archives / "other.gpg").write_text("outside")
            (archives / (first.name + ".partial")).write_text("outside")
            result = health(state, archives)
            self.assertEqual(result["archives"], 2)
            self.assertEqual(result["archiveBytes"], 5)
            self.assertEqual(result["newestAt"], "2023-11-14T22:13:24+00:00")
            self.assertTrue(result["sameFilesystem"])
            for fragment in (state, ".gpg", "outside"):
                self.assertNotIn(fragment, json.dumps(result))


    def test_install_report_includes_target_results(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            job = "00000000-0000-0000-0000-000000000001"
            events = root / f"{job}.stages"
            events.write_text("2026-12-16T10:00:00Z\tinstalling\n2026-12-16T10:00:05Z\tcompleted\n")
            (root / f"{job}.log").write_text(
                "TARGET PC-01: агент установлен, задача DLPsimple Agent Update зарегистрирована (2 действия), код регистрации выдан\n"
                "TARGET PC-02: ошибка — отказ авторизации\n"
                "Компьютеров обработано: 2, установлено: 1\n")
            result = subprocess.run([sys.executable, str(script), "report", job, "install_windows",
                                     "failed", "2026-12-16T10:00:00Z", "", str(events), "test"],
                                    capture_output=True, text=True, check=True)
            report = json.loads(result.stdout)
            messages = [entry["message"] for entry in report["log"]]
            self.assertEqual(report["stage"], "completed")
            self.assertIn("TARGET PC-01: агент установлен, задача DLPsimple Agent Update зарегистрирована (2 действия), код регистрации выдан", messages)
            self.assertIn("TARGET PC-02: ошибка — отказ авторизации", messages)
            self.assertIn("Компьютеров обработано: 2, установлено: 1", messages)

    def test_actor_field_is_accepted_in_request(self):
        script_text = script.read_text()
        self.assertIn('"scheduledAt", "actor"', script_text)

    def test_uninstall_job_select_and_report(self):
        import base64
        job = "00000000-0000-0000-0000-000000000002"
        request = {"id": job, "operation": "uninstall_windows", "createdAt": "2026-12-16T10:00:00+00:00",
                   "releaseId": None, "scheduledAt": None, "actor": "admin"}
        encoded = base64.b64encode(json.dumps(request).encode()).decode()
        selected = subprocess.run([sys.executable, str(script), "select"],
                                  input=f"{job}\tnew\t{encoded}\t\n", capture_output=True, text=True, check=True)
        self.assertEqual(selected.stdout.split(), [job, "new", "uninstall_windows", "-", "no", "-"])
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            events = root / f"{job}.stages"
            events.write_text("2026-12-16T10:00:00Z\tinstalling\n2026-12-16T10:00:05Z\tcompleted\n")
            (root / f"{job}.log").write_text("TARGET PC-02: агент удалён\nКомпьютеров обработано: 1, удалено: 1\n")
            result = subprocess.run([sys.executable, str(script), "report", job, "uninstall_windows",
                                     "succeeded", "2026-12-16T10:00:00Z", "", str(events), ""],
                                    capture_output=True, text=True, check=True)
            report = json.loads(result.stdout)
            messages = [entry["message"] for entry in report["log"]]
            self.assertIn("TARGET PC-02: агент удалён", messages)
            self.assertIn("Компьютеров обработано: 1, удалено: 1", messages)


if __name__ == "__main__":
    unittest.main()
