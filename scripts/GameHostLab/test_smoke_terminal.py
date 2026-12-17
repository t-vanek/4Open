import json
import unittest
from unittest.mock import patch
from uuid import uuid4

from smoke_terminal import apply_probe, remove_probe, verify_probe


INSTANCE = "smoke-0123456789abcdef"
IMAGE = "example.local/pause@sha256:" + "d" * 64
CONTAINER = "1" * 64
CREATE, REMOVE, ACTOR = str(uuid4()), str(uuid4()), str(uuid4()).upper()
CODE = "123456789ABC"


def plan(remove=False, preview=False):
    code = "FEDCBA987654" if preview else CODE
    return "\n".join([
        f"lab / {INSTANCE}   revision {1 if remove else 0}   Assisted",
        ("Remove" if remove else "Create") + "  probe  on node-a   Patch 0/1",
        "  smoke   Running   CPU 0   RAM 0 MiB",
        "  Service interruption. Players may disconnect." if remove else "  Image " + IMAGE,
        f"Expires 2026-12-17T17:05:12.1234567+00:00   Code {code}",
    ]) + ("" if preview else f"\nType {code} to confirm")


def progress(revision):
    operation = CREATE if revision == 1 else REMOVE
    return f"{operation}   revision {revision}   Succeeded   Maintenance Off"


def status(revision=0, offline=False):
    return "\n".join([
        "lab / " + INSTANCE,
        progress(revision) if revision else "No deployment yet.",
        "  node-b   ONLINE",
        "    No registered services.",
        "  node-a   OFFLINE" if offline else "  node-a   ONLINE",
        "" if offline else "    probe   Running" if revision == 1 else "    No registered services.",
        ("  probe   Unknown" if offline else "  probe   Running") + "   Monitor Unverified" if revision == 1 else "",
    ])


def events(remove=False):
    revision, operation = (2, REMOVE) if remove else (1, CREATE)
    common = dict(operationId=operation, revision=revision, actor=ACTOR, hash=CODE + "A" * 52,
                  maintenance="Off", automatic=False)
    grant = dict(operationId=operation, stepId=str(uuid4()), revision=revision, digest="C" * 64,
                 action="Remove" if remove else "Create", expectedId=CONTAINER if remove else None,
                 expectedGeneration="A" * 64 if remove else None,
                 target=dict(environment="lab", instance=INSTANCE, name="probe", node="node-a",
                             type="Patch", packageSet="smoke", state="Running"))
    observed = dict(id=CONTAINER, name="probe", digest=grant["digest"], generation="A" * 64,
                    image=IMAGE, running=True, managed=True, health=None)
    result = dict(operationId=operation, stepId=grant["stepId"], outcome="Succeeded",
                  observed=None if remove else observed)
    return [dict(common, status="Succeeded", cursor=1, last=result),
            dict(common, status="Issued", cursor=0, issued=grant),
            dict(common, status="Pending", cursor=0)]


class SmokeTerminalTests(unittest.TestCase):
    def session(self, *script):
        steps = list(script)
        awaiting = []
        self.addCleanup(self.assertEqual, steps, [])
        self.addCleanup(self.assertEqual, awaiting, [])

        def send(data):
            self.assertFalse(awaiting)
            self.assertTrue(steps, "Unexpected extra command or confirmation")
            command, reply = steps.pop(0)
            self.assertEqual(data, command.encode() + b"\r")
            awaiting.append((command, reply))

        def read(prompt, timeout):
            self.assertGreater(timeout, 0)
            command, reply = awaiting.pop()
            confirm = command.startswith("apply ")
            self.assertEqual(prompt, b" to confirm" if confirm else b"4open> ")
            if not isinstance(reply, str):
                reply = json.dumps(reply, indent=2)
            echo = b"\x1b[?1h\x1b=" + command.encode() + b"\r\r\n"
            body = reply.replace("\n", "\r\r\n").encode()
            return echo + body + (b"" if confirm else b"\r\r\n" + prompt)

        return send, read

    @patch("smoke_terminal.time.sleep")
    def test_create_reconnect_wait_and_remove(self, sleep):
        first = self.session(("status", status()), ("preview /smoke.yaml", plan(preview=True)),
                             ("history", []), ("apply /smoke.yaml", plan()), (CODE, {"operationId": CREATE}))
        operation = apply_probe(*first, INSTANCE, IMAGE)
        self.assertEqual(operation, CREATE)
        created = events()
        second = self.session(
            ("wait " + CREATE, f"{CREATE}   revision 1   Issued   Maintenance Off   1/1 Create probe on node-a\n"
             + progress(1)), ("history", created), ("status", status(1, offline=True)), ("status", status(1)),
            ("history", created), ("status", status(1)), ("apply /remove.yaml", plan(remove=True)),
            (CODE, {"operationId": REMOVE}), ("wait " + REMOVE, progress(2)), ("history", events(True) + created),
            ("status", status(2, offline=True)), ("status", status(2)))
        self.assertEqual(CONTAINER, verify_probe(*second, INSTANCE, operation, IMAGE))
        self.assertEqual(REMOVE, remove_probe(*second, INSTANCE, IMAGE))
        self.assertEqual(2, sleep.call_count)

    def test_never_confirm_changed_plan_or_wrong_code(self):
        for bad in [plan().replace("node-a", "node-b"), plan().replace(IMAGE, IMAGE[:-1] + "0"),
                    plan().replace("Assisted", "Automatic"), plan().replace(INSTANCE, "europe"),
                    plan().replace("Type " + CODE, "Type FEDCBA987654"), plan(remove=True),
                    plan().replace("Expires", "Remove  other  on node-a   Patch 0/1\nExpires")]:
            with self.subTest(reply=bad), self.assertRaises(RuntimeError):
                session = self.session(("status", status()), ("preview /smoke.yaml", plan(preview=True)),
                                       ("history", []), ("apply /smoke.yaml", bad))
                apply_probe(*session, INSTANCE, IMAGE)

    def test_existing_history_or_non_lab_instance_prevents_apply(self):
        with self.assertRaises(RuntimeError):
            apply_probe(*self.session(), "europe", IMAGE)
        with self.assertRaises(RuntimeError):
            session = self.session(("status", status()), ("preview /smoke.yaml", plan(preview=True)),
                                   ("history", events()))
            apply_probe(*session, INSTANCE, IMAGE)

    def test_wrong_operation_unknown_result_or_wrong_receipt_cannot_trigger_replay(self):
        for text in (progress(1).replace(CREATE, REMOVE), progress(1).replace("Succeeded", "Unknown")):
            with self.assertRaises(RuntimeError):
                verify_probe(*self.session(("wait " + CREATE, text)), INSTANCE, CREATE, IMAGE)
        for field in ("stepId", "actor", "node", "image", "extra"):
            rows = events()
            if field == "stepId":
                rows[0]["last"]["stepId"] = str(uuid4())
            elif field == "actor":
                rows[2]["actor"] = str(uuid4())
            elif field == "node":
                rows[1]["issued"]["target"]["node"] = "node-b"
            elif field == "image":
                rows[0]["last"]["observed"]["image"] = IMAGE.replace("pause", "other")
            else:
                rows.append(rows[1])
            with self.subTest(field=field), self.assertRaises(RuntimeError):
                session = self.session(("wait " + CREATE, progress(1)), ("history", rows))
                verify_probe(*session, INSTANCE, CREATE, IMAGE)

    def test_remove_requires_only_the_original_probe_and_checks_its_identity(self):
        original, removed = events(), events(True)
        with self.assertRaises(RuntimeError):
            session = self.session(("history", original), ("status", status(1).replace(
                "No registered services.", "probe   Running")))
            remove_probe(*session, INSTANCE, IMAGE)
        with self.assertRaises(RuntimeError):
            session = self.session(("history", original), ("status", status(1)),
                                   ("apply /remove.yaml", plan(True).replace("node-a", "node-b")))
            remove_probe(*session, INSTANCE, IMAGE)
        removed[1]["issued"]["expectedGeneration"] = "D" * 64
        with self.assertRaises(RuntimeError):
            session = self.session(("history", original), ("status", status(1)), ("apply /remove.yaml", plan(True)),
                                   (CODE, {"operationId": REMOVE}), ("wait " + REMOVE, progress(2)),
                                   ("history", removed + original))
            remove_probe(*session, INSTANCE, IMAGE)
