#!/usr/bin/env python3
"""Regression checks for the approved projection of Nextcloud Activity."""

import importlib.util
import pathlib
import unittest
import uuid


path = pathlib.Path(__file__).resolve().parents[1] / "scripts" / "import-nextcloud-activity.py"
spec = importlib.util.spec_from_file_location("nextcloud_activity", path)
activity = importlib.util.module_from_spec(spec)
spec.loader.exec_module(activity)


class NextcloudActivity(unittest.TestCase):
    source = uuid.UUID("ba023a54-82c8-4d02-9d8e-1ad1bef8c059")
    row = {
        "activity_id": 150, "app": "files", "type": "file_changed", "user": "synthetic-operator",
        "object_type": "files", "object_id": 154, "object_name": "/SafetyEvidence/Private-filename.txt",
        "objects": {"154": "/SafetyEvidence/Private-filename.txt"},
        "subject_rich": ["You changed {file}", {"file": {"type": "file", "id": "154",
            "path": "SafetyEvidence/Private-filename.txt", "name": "Private-filename.txt"}}],
        "message": "Do not forward source text",
        "datetime": "2026-12-08T11:02:16+03:00",
    }

    def test_scoped_projection(self):
        value = activity.event(self.row, self.source, "/SafetyEvidence")
        self.assertEqual(value, {
            "id": activity.event_id(self.source, 150), "occurredAt": "2026-12-08T08:02:16+00:00",
            "category": "corporate", "source": "nextcloud-activity", "account": "nextcloud:synthetic-operator",
            "action": "file-changed", "result": "success", "context": {"operationId": "150", "objectId": "154"},
        })
        self.assertEqual(uuid.UUID(value["id"]).version, 8)
        self.assertNotEqual(value["id"], activity.event_id(self.source, 151))
        self.assertNotEqual(value["id"], activity.event_id(uuid.UUID(int=1), 150))

    def test_unscoped_or_ambiguous(self):
        for changes in ({"object_name": "/SafetyEvidenceOther/Private-filename.txt"},
                        {"object_name": "/SafetyEvidence/../Other.txt"},
                        {"objects": {"154": self.row["object_name"], "155": "/Elsewhere.txt"}},
                        {"object_id": 155}, {"user": ""}, {"activity_id": 2 ** 53},
                        {"datetime": "2026-12-08T08:02:16"}, {"type": "comments"}):
            with self.subTest(changes=changes):
                self.assertIsNone(activity.event({**self.row, **changes}, self.source, "/SafetyEvidence"))


if __name__ == "__main__":
    unittest.main()
