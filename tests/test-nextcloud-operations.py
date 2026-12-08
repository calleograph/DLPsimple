#!/usr/bin/env python3
"""Verify narrow Nextcloud Talk projections and DAV search results."""

import importlib.util
import pathlib
import types
import unittest
import uuid
import xml.etree.ElementTree as ET


path = pathlib.Path(__file__).resolve().parents[1] / "scripts" / "nextcloud-operations.py"
spec = importlib.util.spec_from_file_location("nextcloud_operations", path)
ops = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ops)


class NextcloudOperations(unittest.TestCase):
    source = uuid.UUID("da023a54-82c8-4d02-9d8e-1ad1bef8c059")
    config = types.SimpleNamespace(source_id=source, room_label="regulation-review")
    message = {"token": "synthetic-room", "messageType": "comment", "systemMessage": "", "actorType": "users",
               "actorId": "audit-operator", "id": 13, "timestamp": 1_796_730_655,
               "messageParameters": [], "message": "Учебный регламент проверен."}

    def test_exact_talk_text_only(self):
        project = lambda row, approved: ops.talk_event(row, self.config, 1, "synthetic-room", approved)
        default = project(self.message, frozenset())
        self.assertEqual(default["context"], {"operationId": "13", "objectId": "1", "appLabel": "regulation-review"})
        allowed = {self.message["message"]}
        approved = project(self.message, allowed)
        self.assertEqual(default["account"], "nextcloud:audit-operator")
        self.assertEqual(default["id"], approved["id"])
        self.assertEqual(uuid.UUID(default["id"]).version, 8)
        self.assertEqual(approved["context"]["messageText"], self.message["message"])
        for changes in ({"message": self.message["message"] + " "}, {"messageParameters": {"file": "x"}},
                        {"lastEditTimestamp": 1}):
            self.assertNotIn("messageText", project({**self.message, **changes}, allowed)["context"])
        for changes in ({"actorType": "guests"}, {"token": "different"}, {"messageType": "system"},
                        {"messageType": "comment_deleted"}):
            self.assertIsNone(project({**self.message, **changes}, allowed))

    def test_search_projection(self):
        query = ET.fromstring(ops.query_body("audit-operator", "/Approved", "Audit & Review"))
        self.assertEqual(query.findtext(".//{DAV:}literal"), "Audit & Review%")
        self.assertEqual(query.findtext(".//{DAV:}href"), "/files/audit-operator/Approved")
        self.assertEqual(query.findtext(".//{DAV:}nresults"), "20")
        result = b"""<d:multistatus xmlns:d="DAV:" xmlns:oc="http://owncloud.org/ns"><d:response>
                      <d:href>/must-not-be-exported</d:href><d:propstat><d:prop><oc:fileid>154</oc:fileid></d:prop>
                      <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>"""
        self.assertEqual(ops.search_ids(result), ["154"])
        self.assertEqual(ops.search_ids(b'<d:multistatus xmlns:d="DAV:"/>'), [])
        for malformed in (b"<!DOCTYPE test []>" + result, result.replace(b" 200 ", b" 403 "),
                          result.replace(b">154<", b">not-an-id<")):
            with self.assertRaises(ValueError):
                ops.search_ids(malformed)


if __name__ == "__main__":
    unittest.main()
