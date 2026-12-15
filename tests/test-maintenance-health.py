"""Offline checks for the aggregate archive inventory. No deployment required."""
import json
import os
from pathlib import Path
import runpy
import tempfile
import unittest

health = runpy.run_path(str(Path(__file__).resolve().parents[1] / "scripts/operation-journal.py"))["health"]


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


if __name__ == "__main__":
    unittest.main()
