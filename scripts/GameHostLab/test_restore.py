"""PostgreSQL archive transport checks with no Docker daemon or database."""
from contextlib import ExitStack, redirect_stderr, redirect_stdout
from hashlib import sha256
import io
from pathlib import Path
import random
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

with patch.object(sys, "path", [str(Path(__file__).resolve().parent), *sys.path]):
    import check_restore


# Fixed seed for reproducibility. A textual pipe or strip() would corrupt this payload.
ARCHIVE = b"PGDMP\x01\x10\x00\xff" + random.Random(44017).randbytes(4096) + b"\x00 \t\r\n"
DIGEST = sha256(ARCHIVE).hexdigest()


class ArchiveCommandTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        stack.enter_context(patch.object(subprocess, "Popen", side_effect=AssertionError("External process")))
        self.run = stack.enter_context(patch.object(subprocess, "run"))
        self.db = SimpleNamespace(pg="a" * 64, admin="archive-test-only-password")

    def check_command(self, tool):
        self.run.assert_called_once()
        argv = self.run.call_args.args[0]
        options = self.run.call_args.kwargs
        self.assertNotIn(self.db.admin, repr(argv))
        self.assertFalse(options.get("shell"))
        self.assertFalse(options.get("text") or options.get("encoding") or options.get("universal_newlines"))
        if not options.get("capture_output"):
            self.assertEqual(options.get("stdout"), subprocess.PIPE)
            self.assertEqual(options.get("stderr"), subprocess.PIPE)
        self.assertEqual(argv[0], "docker")
        container = argv.index(self.db.pg)
        flags = argv[argv.index("exec") + 1:container]
        self.assertNotIn("--tty", flags)
        self.assertNotIn("-t", flags)
        self.assertIn("PGPASSWORD", flags)
        self.assertIn(flags[flags.index("PGPASSWORD") - 1], ("-e", "--env"))
        self.assertEqual(options["env"]["PGPASSWORD"], self.db.admin)
        self.assertEqual(argv[container + 1], tool)
        args = argv[container + 2:]
        self.assertEqual(args[args.index("-d") + 1], check_restore.DATABASE)
        for suppress_acl in ("--no-acl", "--no-privileges", "-x"):
            self.assertNotIn(suppress_acl, args)
        return flags, args, options

    def test_dump_returns_all_binary_bytes_including_the_final_whitespace(self):
        self.run.return_value = subprocess.CompletedProcess([], 0, stdout=ARCHIVE, stderr=b"")
        data = check_restore.archive_command(self.db)
        self.assertIsInstance(data, bytes)
        self.assertEqual(data, ARCHIVE)
        _, args, _ = self.check_command("pg_dump")
        self.assertIn("-Fc", args)

    def test_restore_sends_the_verified_bytes_to_one_transaction_and_preserves_grants(self):
        self.run.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"")
        result = check_restore.archive_command(self.db, data=ARCHIVE, expected=DIGEST)
        self.assertIsInstance(result, bytes)
        flags, args, options = self.check_command("pg_restore")
        self.assertIn("-i", flags)
        self.assertEqual(options["input"], ARCHIVE)
        for flag in ("--single-transaction", "--exit-on-error", "--no-owner"):
            self.assertIn(flag, args)

    def test_untrusted_or_changed_archive_is_refused_before_any_process_is_started(self):
        bad_magic = b"PGDXX" + ARCHIVE[5:]
        changed = ARCHIVE[:123] + bytes([ARCHIVE[123] ^ 1]) + ARCHIVE[124:]
        for case, data, expected in (
            ("missing archive", None, DIGEST),
            ("empty", b"", sha256(b"").hexdigest()),
            ("wrong magic with matching hash", bad_magic, sha256(bad_magic).hexdigest()),
            ("changed payload", changed, DIGEST),
            ("removed trailing whitespace", ARCHIVE.rstrip(), DIGEST),
            ("missing digest", ARCHIVE, None),
            ("empty digest", ARCHIVE, ""),
            ("short digest", ARCHIVE, DIGEST[:-1]),
            ("uppercase digest", ARCHIVE, DIGEST.upper()),
            ("different digest", ARCHIVE, "0" * 64),
        ):
            with self.subTest(case=case):
                with self.assertRaises(RuntimeError):
                    check_restore.archive_command(self.db, data=data, expected=expected)
                self.run.assert_not_called()

    def test_dump_success_code_does_not_make_an_invalid_header_valid(self):
        for data in (b"", b"PGDM", b" PGDMP", b"not a dump\nPGDMP"):
            with self.subTest(data=data):
                self.run.reset_mock()
                self.run.return_value = subprocess.CompletedProcess([], 0, stdout=data, stderr=b"")
                with self.assertRaises(RuntimeError):
                    check_restore.archive_command(self.db)
                self.check_command("pg_dump")

    def test_docker_or_permission_error_is_not_evidence_of_a_truncated_archive(self):
        for stderr in (b"docker: Error response from daemon", b"pg_restore: error: connection failed",
                       b"pg_restore: error: could not read from input file: end of file"):
            with self.subTest(stderr=stderr):
                self.run.return_value = subprocess.CompletedProcess([], 1, stdout=b"", stderr=stderr)
                with self.assertRaises(check_restore.ArchiveFailure) as error:
                    check_restore.archive_command(self.db, data=ARCHIVE, expected=DIGEST)
                self.assertEqual(isinstance(error.exception, check_restore.TruncatedArchive),
                                 b"end of file" in stderr)

    def test_nonzero_exit_never_returns_partial_data_or_exposes_credentials(self):
        def fail(argv, **options):
            secret = self.db.admin.encode()
            result = subprocess.CompletedProcess(argv, 1, stdout=ARCHIVE + secret, stderr=b"failed: " + secret)
            if options.get("check"):
                result.check_returncode()
            return result

        self.run.side_effect = fail
        for tool, data, expected in (("pg_dump", None, None), ("pg_restore", ARCHIVE, DIGEST)):
            with self.subTest(tool=tool):
                self.run.reset_mock()
                output = io.StringIO()
                with redirect_stdout(output), redirect_stderr(output), self.assertRaises(RuntimeError) as error:
                    check_restore.archive_command(self.db, data=data, expected=expected)
                self.assertNotIn(self.db.admin, str(error.exception))
                self.assertNotIn(self.db.admin, output.getvalue())
                self.check_command(tool)


if __name__ == "__main__":
    unittest.main()
