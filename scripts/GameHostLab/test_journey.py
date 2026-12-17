"""Verify the caller, evidence and isolation checks without a Docker daemon."""
from contextlib import ExitStack, redirect_stderr
from io import StringIO
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import journey
import run


class JourneyTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.stack = stack
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        stack.enter_context(patch("subprocess.Popen", side_effect=AssertionError("Unexpected external command")))
        self.db = journey.Journey.__new__(journey.Journey)
        self.db.pg = "database-for-this-run"
        self.db.containers = {"population": "population", "host-a": "host"}
        self.db.reporter = self.root / "reporter.json"
        self.db.reporter.write_text(json.dumps({"Data": {"Reporter": {"Sequence": 9}, "Step": 75,
                                                        "ActiveMainPlayers": 2}}))
        self.db.initial = b"a" * 64
        self.db.hash = "B" * 64

    def cli(self, *args):
        with patch.object(run, "HERE", self.root), patch.object(run.sys, "argv", ["run.py", *args]), \
                patch.object(run.sys, "platform", "linux"), patch.object(Path, "is_socket", return_value=True), \
                patch.object(run.platform, "machine", return_value="x86_64"), \
                patch.object(run, "exercise") as exercise, patch.object(run, "damaged_reporter"), \
                patch.object(run.shutil, "which", side_effect=AssertionError("Unexpected host SDK lookup")), \
                redirect_stderr(StringIO()):
            for folder, dll in (("game", run.DLL), ("admin", run.ADMIN)):
                app = self.root / folder / dll.removesuffix(".dll")
                app.parent.mkdir(exist_ok=True)
                app.touch(mode=0o700)
            run.main()
            exercise.assert_called_once()
            return exercise.call_args

    def test_standalone_selects_only_a_unless_group_requested_and_forwards_crash(self):
        single = self.cli("--standalone", "--journey")
        self.assertEqual(single.args[1:], (self.root / "game", False, True, False, "host-a"))
        self.assertEqual(single.kwargs, dict(standalone=True, journey=True, crash_db=False, offline=False))
        group = self.cli("--standalone", "--journey", "--crash-db", "--lost-reply")
        self.assertEqual(group.args[1:], (self.root / "game", True, True, False, None))
        self.assertEqual(group.kwargs, dict(standalone=True, journey=True, crash_db=True, offline=False))

    def test_offline_never_publishes_from_source(self):
        offline = self.cli("--standalone", "--journey", "--offline")
        self.assertTrue(offline.kwargs["offline"])
        for args in (("--offline",), ("--offline", "--source", "not-a-feed")):
            with self.subTest(args=args), self.assertRaises(SystemExit):
                self.cli(*args)

    def test_incompatible_options_stop_before_creating_a_database(self):
        for args in (["--crash-db"], ["--journey", "--single-host", "host-b"], ["--standalone", "--source", "elsewhere"]):
            with self.subTest(args=args), self.assertRaises(SystemExit) as exc:
                self.cli(*args)
            self.assertEqual(exc.exception.code, 2)

    def test_database_recovery_requires_all_three_checks_for_this_database(self):
        for start, log, digest, valid in (("a", "automatic recovery in progress", self.db.initial, False),
                                          ("b", "normal shutdown", self.db.initial, False),
                                          ("b", "automatic recovery in progress", b"c" * 64, False),
                                          ("b", "automatic recovery in progress", self.db.initial, True)):
            with self.subTest(start=start, log=log, valid=valid), \
                    patch.object(journey, "docker", side_effect=["a", "", start]) as docker, \
                    patch.object(journey, "logs", return_value=log), patch.object(self.db, "ready", return_value=True), \
                    patch.object(self.db, "projection", return_value=digest):
                if valid:
                    self.db.recover_database()
                else:
                    with self.assertRaises(RuntimeError):
                        self.db.recover_database()
                self.assertEqual(docker.call_args_list[1].args, ("restart", "--signal", "SIGKILL", self.db.pg))
                self.assertTrue(all(call.args[-1] == self.db.pg for call in docker.call_args_list))

    def test_report_must_advance_past_persisted_sequence_and_step_and_carry_two_players(self):
        received = ["Accepted host-a sequence 8 step 68 players 2.",
                    "Accepted host-a sequence 9 step 75 players 2.",
                    "Accepted host-b sequence 11 step 101 players 2.",
                    "Accepted host-a sequence 10 step 75 players 2.",
                    "Accepted host-a sequence 11 step 80 players 0.",
                    "Accepted host-a sequence 12 step 81 players 2."]

        def observe(predicate, reason, seconds):
            self.assertEqual(seconds, 12)
            self.assertEqual([predicate() for _ in received[1:]], [False, False, False, False, True])
        with patch.object(journey, "logs", side_effect=received), patch.object(journey, "await_evidence", observe):
            self.db.fresh_sample()

    def test_host_must_restore_once_with_same_snapshot_and_transaction_fingerprint(self):
        start = "Journey committed " + self.db.hash + "\n"
        restored = "Journey recovered " + self.db.hash + "\n"
        for lines, digest, valid in ((start, self.db.initial, False),
                                     (start * 2, self.db.initial, False),
                                     (start + restored * 2, self.db.initial, False),
                                     (start + restored.replace("B", "A"), self.db.initial, False),
                                     (start + restored, b"c" * 64, False),
                                     (start + restored, self.db.initial, True)):
            with self.subTest(valid=valid), patch.object(journey, "logs", return_value=lines), \
                    patch.object(self.db, "projection", return_value=digest):
                if valid:
                    self.db.verify(True)
                else:
                    with self.assertRaises(RuntimeError):
                        self.db.verify(True)
