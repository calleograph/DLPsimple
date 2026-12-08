#!/usr/bin/env python3
"""Verify narrow parsing of confirmed Postfix delivery outcomes."""

import importlib.util
import json
import pathlib
import types
import unittest
import uuid


path = pathlib.Path(__file__).resolve().parents[1] / "scripts" / "import-postfix-delivery.py"
spec = importlib.util.spec_from_file_location("postfix_delivery", path)
postfix = importlib.util.module_from_spec(spec)
spec.loader.exec_module(postfix)


class PostfixDelivery(unittest.TestCase):
    emitter = "postfix-gateway"
    config = types.SimpleNamespace(emitter=emitter, relay="postfix-receiver.test:25", route="corp-relay",
                                   source_id=uuid.UUID("da023a54-82c8-4d02-9d8e-1ad1bef8c059"))
    row = ("2026-12-08T12:01:22.063475838Z Dec 08 12:01:22 postfix-gateway postfix/smtp[203]: "
           "F059A546F83: to=<synthetic@example.test>, relay=postfix-receiver.test[192.0.2.17]:25, "
           "delay=0.09, delays=0.03/0.01/0.03/0.02, dsn=2.0.0, status=sent (unapproved SMTP reply)")

    def test_metadata_only_and_replay(self):
        project = postfix.project(self.row, self.config)
        self.assertEqual(project["context"], {"operationId": "F059A546F83", "objectId": "corp-relay",
            "protocol": "smtp", "eventId": "2.0.0", "recordId": "2026-12-08T12:01:22.063475838Z"})
        self.assertEqual(project["action"], "relay-accepted")
        self.assertEqual(uuid.UUID(project["id"]).version, 8)
        self.assertEqual(project, postfix.project(self.row, self.config))
        for secret in ("synthetic@example.test", "postfix-receiver.test", "192.0.2.17", "unapproved SMTP reply"):
            self.assertNotIn(secret, json.dumps(project))
        failure = postfix.project(self.row.replace("2.0.0, status=sent", "5.1.1, status=bounced"), self.config)
        self.assertEqual((failure["action"], failure["result"]), ("relay-bounced", "failure"))

    def test_reject_out_of_scope_and_unconfirmed(self):
        for old, new in (("postfix-gateway", "unknown-gateway"), ("postfix-receiver.test", "unknown-relay.test"),
                         ("postfix/smtp[", "postfix/smtpd["), ("2.0.0", "5.1.1"), ("status=sent", "status=deferred"),
                         ("192.0.2.17", "not-a-peer"), ("to=<", "from=<"), (".063475838Z", "Z")):
            with self.subTest(value=old):
                self.assertIsNone(postfix.project(self.row.replace(old, new), self.config))


if __name__ == "__main__":
    unittest.main()
