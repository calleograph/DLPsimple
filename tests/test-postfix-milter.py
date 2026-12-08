#!/usr/bin/env python3
import importlib.util
import io
import json
import pathlib
import struct
import types
import unittest
import urllib.error
import uuid
from email.message import EmailMessage
from unittest.mock import patch

path = pathlib.Path(__file__).resolve().parents[1] / "scripts" / "postfix-milter.py"
spec = importlib.util.spec_from_file_location("postfix_milter", path)
milter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(milter)


def message(payload=b"fixture", media="application/pdf", filename="fixture.pdf"):
    mail = EmailMessage()
    mail["From"] = "synthetic-sender@example.test"
    mail["To"] = "synthetic-recipient@example.test"
    mail["Subject"] = "synthetic-private-subject"
    mail.set_content("ordinary body")
    maintype, subtype = media.split("/", 1)
    mail.add_attachment(payload, maintype=maintype, subtype=subtype, filename=filename)
    return mail.as_bytes(policy=milter.email.policy.SMTP)


def message_frames(payload, queue=None, end=b"E"):
    macros = milter.packet(b"D", b"Ei\0" + queue + b"\0") if queue else b""
    return (macros + milter.packet(b"L", b"Content-Type\0text/plain\0") +
            milter.packet(b"L", b"Content-Disposition\0attachment\0") +
            milter.packet(b"B", payload) + milter.packet(end))


class PostfixMilter(unittest.TestCase):
    config = types.SimpleNamespace(source_id=uuid.UUID("da023a54-82c8-4d02-9d8e-1ad1bef8c059"),
                                   route="corp-relay", queue=None)

    def test_only_document_attachments_are_selected(self):
        self.assertEqual(list(milter.attachments(milter.email.message_from_bytes(b"Subject: x\r\n\r\nbody\r\n"))), [])
        selected = list(milter.attachments(milter.email.message_from_bytes(message())))
        self.assertEqual([(media, payload) for media, payload in selected], [("application/pdf", b"fixture")])
        with patch.object(milter, "scan") as scan:
            self.assertIsNone(milter.evaluate(message(), "F059A546F83", self.config))
            media, payload, operation, queue, _ = scan.call_args.args
            self.assertEqual((media, payload, queue), ("application/pdf", b"fixture", "F059A546F83"))
            self.assertEqual(operation, uuid.uuid5(self.config.source_id,
                "F059A546F83:" + milter.hashlib.sha256(payload).hexdigest()))

    def session(self, wire, effect=None):
        frames = io.BytesIO(milter.packet(b"O", struct.pack("!III", 6, 0, 0)) + wire + milter.packet(b"Q"))
        output = io.BytesIO()
        stream = types.SimpleNamespace(read=frames.read, write=output.write, flush=output.flush)
        with patch.object(milter, "scan", side_effect=effect) as scan:
            milter.serve(stream, self.config)
        packets = []
        output.seek(0)
        while item := milter.read_packet(output):
            packets.append(item)
        return packets, [(call.args[1], call.args[3]) for call in scan.call_args_list]

    def test_smtp_mapping(self):
        frames = message_frames(b"fixture", b"F059A546F83")
        accepted, _ = self.session(frames)
        self.assertEqual([item[0] for item in accepted], [b"O", b"c", b"c", b"c", b"a"])
        self.assertEqual(accepted[-1], (b"a", b""))
        for effect, prefix in ((milter.Rejected("550 5.7.1 Attachment rejected by DLP policy"), b"y550 5.7.1"),
                               (milter.Unavailable(), b"y451 4.7.1")):
            with self.subTest(effect=type(effect).__name__):
                response, _ = self.session(frames, effect)
                self.assertTrue((response[-1][0] + response[-1][1]).startswith(prefix), response[-1])

    def test_smtp_session_keeps_next_message_after_accept_and_rejection(self):
        frames = (message_frames(b"first", b"QUEUE1") + message_frames(b"second", b"QUEUE2") +
                  message_frames(b"third", b"QUEUE3"))
        responses, scans = self.session(frames, [None, milter.Rejected("550 5.7.1 Blocked"), None])
        self.assertEqual([response for response in responses if response[0] not in (b"O", b"c")],
                         [(b"a", b""), (b"y", b"550 5.7.1 Blocked\0"), (b"a", b"")])
        self.assertEqual(scans, [(b"first", "QUEUE1"), (b"second", "QUEUE2"), (b"third", "QUEUE3")])

    def test_abort_discards_message_and_queue_without_reply(self):
        frames = message_frames(b"cancelled", b"QUEUE1", end=b"A") + message_frames(b"next")
        responses, scans = self.session(frames)
        self.assertEqual([command for command, _ in responses], [b"O", *([b"c"] * 6), b"a"])
        headers = b"Content-Type: text/plain\r\nContent-Disposition: attachment\r\n"
        fallback_queue = milter.hashlib.sha256(headers + b"next").hexdigest()[:16]
        self.assertEqual(scans, [(b"next", fallback_queue)])

    def test_scan_requires_matching_decision(self):
        operation = uuid.uuid4()
        config = types.SimpleNamespace(route="corp-relay", key="a" * 64, dlp_origin="https://dlp.test")

        def response(status, decision):
            body = json.dumps({"operationId": str(operation), "decision": decision}).encode()
            if status >= 400:
                return urllib.error.HTTPError("https://dlp.test", status, "", None, io.BytesIO(body))
            result = io.BytesIO(body)
            result.status = status
            return result

        for status, decision, expected in ((201, "allowed", None), (403, "blocked", milter.Rejected),
                                           (422, "unscannable", milter.Rejected), (403, None, milter.Unavailable),
                                           (201, "blocked", milter.Unavailable)):
            with self.subTest(status=status, decision=decision):
                config.opener = types.SimpleNamespace(open=lambda *args, **kwargs: response(status, decision))
                if expected:
                    with self.assertRaises(expected):
                        milter.scan("text/plain", b"fixture", operation, "F059A546F83", config)
                else:
                    self.assertIsNone(milter.scan("text/plain", b"fixture", operation, "F059A546F83", config))

    def test_packet_limit(self):
        with self.assertRaises(ValueError):
            milter.read_packet(io.BytesIO(struct.pack("!I", milter.MAX_PACKET + 1)))


if __name__ == "__main__":
    unittest.main()
