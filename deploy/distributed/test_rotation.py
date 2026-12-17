"""Exercise remote Agent certificate changes on disposable pilot installations only."""
from hashlib import sha256
import json
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest


HERE = Path(__file__).resolve().parent
REMOTE = "node-b"
PREFIX = f"Infrastructure__Nodes__{REMOTE}="


def snapshot(node):
    """Compare permissions and content without displaying keys in assertion failures."""
    return {str(p.relative_to(node)): (stat.S_IMODE(p.stat().st_mode),
                                      sha256(p.read_bytes()).digest() if p.is_file() else None)
            for p in node.rglob("*")}


def signed_bytes(request):
    fields = {k: v for k, v in request.items() if k != "proof"}
    return json.dumps(fields, sort_keys=True, separators=(",", ":")).encode()


def fingerprint(request):
    return sha256(request["csr"].encode("ascii")).hexdigest()


class RotationTests(unittest.TestCase):
    @classmethod
    def run_process(cls, node, *args, data=b"", success=True):
        # Neither Docker nor an existing runtime is accessible through the commands below.
        result = subprocess.run(args, cwd=node, input=data, capture_output=True, timeout=90,
                                env={"PATH": str(cls.tools), "HOME": str(node),
                                     "TMPDIR": str(node), "LC_ALL": "C"})
        if success:
            result.check_returncode()
        return result

    @classmethod
    def cli(cls, node, *args, success=True):
        result = cls.run_process(node, sys.executable, "-B", "-E", "-s", "bootstrap.py", *args,
                                 success=success)
        if b"PRIVATE KEY" in result.stdout + result.stderr:
            raise AssertionError("CLI disclosed private key material")
        return result

    @classmethod
    def openssl(cls, node, *args, data=b""):
        return cls.run_process(node, "openssl", *args, data=data).stdout

    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory(prefix="rotation-fixture-")
        cls.addClassCleanup(temp.cleanup)
        base = Path(temp.name)
        cls.tools = base / "tools"
        cls.tools.mkdir()
        executable = shutil.which("openssl")
        if not executable:
            raise RuntimeError("The rotation CLI requires OpenSSL 3")
        (cls.tools / "openssl").symlink_to(Path(executable).resolve())
        if not cls.openssl(base, "version").startswith(b"OpenSSL 3."):
            raise RuntimeError("Run rotation tests with OpenSSL 3")

        def fresh(name):
            node = base / name
            node.mkdir(mode=0o700)
            for filename in ("bootstrap.py", "catalog.example.json"):
                shutil.copyfile(HERE / filename, node / filename)
            return node

        cls.authority = fresh("primary")
        cls.cli(cls.authority, "init", "--host", "lab.example.test", "--node", "primary")
        # A second remote name shares the prefix. Neither its pin nor the local pin may change.
        for name in (REMOTE, "node-b2"):
            worker = fresh(name)
            cls.cli(cls.authority, "invite", name)
            cls.cli(worker, "request", cls.authority / f"runtime/{name}.invitation")
            source = worker / "runtime/request.json"
            cls.cli(cls.authority, "approve", source, "--csr-sha256", fingerprint(json.loads(source.read_bytes())))
            cls.cli(worker, "join", cls.authority / f"runtime/responses/{name}")

        cls.worker = base / REMOTE
        cls.original = snapshot(cls.worker / "runtime")
        cls.started = int(time.time())
        cls.cli(cls.worker, "rotate-request")
        cls.finished = int(time.time())

    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="rotation-case-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.first = shutil.copytree(self.authority, self.root / "first")
        self.second = shutil.copytree(self.worker, self.root / REMOTE)
        self.host = self.first / "runtime/host.env"
        self.request = self.second / "runtime/rotation-request.json"
        self.payload = json.loads(self.request.read_bytes())
        self.previous = self.pin(REMOTE)

    def pin(self, name):
        prefix = f"Infrastructure__Nodes__{name}="
        values = [s[len(prefix):] for s in self.host.read_text().splitlines() if s.startswith(prefix)]
        self.assertEqual(len(values), 1)
        self.assertRegex(values[0], r"^[A-F0-9]{64}$")
        return values[0]

    def reject(self, node, *args):
        before = snapshot(node)
        result = self.cli(node, *args, success=False)
        self.assertGreater(result.returncode, 0, f"{args[0]} did not reject the request")
        self.assertEqual(before, snapshot(node), f"{args[0]} changed files on rejection")

    def approval(self, payload, source):
        return ("rotate-approve", source, "--previous", payload["previous"],
                "--csr-sha256", fingerprint(payload))

    def approve(self, payload):
        self.cli(self.first, *self.approval(payload, self.request))
        cert = self.first / f"runtime/rotations/{REMOTE}-{fingerprint(payload)}.pem"
        self.assertEqual(cert.read_bytes(), self.openssl(self.first, "x509", "-in", cert))
        self.openssl(self.first, "verify", "-purpose", "sslclient", "-trusted",
                     self.first / "runtime/host/ca.pem", cert)
        return cert

    def installed(self):
        pfx = self.second / "runtime/agent/agent.pfx"
        args = ("pkcs12", "-in", pfx, "-passin", "pass:")
        certificate = self.openssl(self.second, *args, "-clcerts", "-nokeys")
        private = self.openssl(self.second, *args, "-nocerts", "-noenc")
        public = self.openssl(self.second, "pkey", "-pubout", data=private)
        self.assertEqual(public, self.openssl(self.second, "x509", "-noout", "-pubkey", data=certificate))
        return self.openssl(self.second, "x509", data=certificate), public

    def test_two_successive_rotations_keep_the_identity_and_change_only_the_one_pin(self):
        cert, public = self.installed()
        seen = {public}
        revoked = b"4open-revoked-v1\n"
        start, end = self.started, self.finished
        for turn in (1, 2):
            if turn == 2:
                start = int(time.time())
                self.cli(self.second, "rotate-request")
                end = int(time.time())
            request = json.loads(self.request.read_bytes())
            self.assertEqual(set(request), {"kind", "node", "expires", "previous", "certificate", "csr", "proof"})
            self.assertEqual(request["kind"], "4open.rotate/1")
            self.assertEqual(request["node"], REMOTE)
            self.assertTrue(start + 900 <= request["expires"] <= end + 900)
            self.assertEqual(request["certificate"].encode(), cert)
            old = sha256(self.openssl(self.second, "x509", "-outform", "DER", data=cert)).hexdigest().upper()
            self.assertEqual(request["previous"], old)
            self.assertEqual(self.pin(REMOTE), old)
            self.assertEqual(self.installed(), (cert, public))
            verify, proof = self.root / "public.pem", self.root / "proof.bin"
            verify.write_bytes(public)
            proof.write_bytes(bytes.fromhex(request["proof"]))
            self.openssl(self.second, "dgst", "-sha256", "-verify", verify, "-signature", proof,
                         data=signed_bytes(request))
            pending = self.openssl(self.second, "req", "-pubkey", "-noout", data=request["csr"].encode())
            self.assertNotIn(pending, seen)
            seen.add(pending)
            original = self.host.read_bytes()
            issued = self.approve(request)
            new = sha256(self.openssl(self.first, "x509", "-in", issued, "-outform", "DER")).hexdigest().upper()
            self.assertNotEqual(old, new)
            self.assertEqual(self.pin(REMOTE), new)
            revoked += old.encode() + b"\n"
            self.assertEqual((self.first / "runtime/host/revoked-pins").read_bytes(), revoked)
            self.assertEqual(self.host.read_bytes(), original.replace((PREFIX + old).encode(), (PREFIX + new).encode()))
            self.reject(self.first, *self.approval(request, self.request))
            self.reject(self.first, "revoke", REMOTE, "--previous", old)
            self.cli(self.second, "rotate-install", issued)
            cert, public = self.installed()
            self.assertEqual(cert, issued.read_bytes())
            self.assertEqual(public, pending)
            self.reject(self.second, "rotate-install", issued)
            actual = snapshot(self.second / "runtime")
            self.assertEqual(self.original["agent/agent.pfx"][0], actual["agent/agent.pfx"][0])
            self.assertEqual(actual["offline/agent.pfx"][1], actual["agent/agent.pfx"][1])
            for path, state in self.original.items():
                if path in ("agent.env", "helper.env", "agent/ca.pem") or path.startswith("catalog/"):
                    self.assertEqual(actual[path], state, path)

    def test_interrupted_rotation_reuses_the_pending_key_and_already_issued_certificate(self):
        self.cli(self.second, "rotate-request")
        retried = json.loads(self.request.read_bytes())
        self.assertEqual(self.payload["csr"], retried["csr"])
        self.assertEqual(self.previous, retried["previous"])

        # Snapshot the interval after publishing the response but before the pin update.
        original = self.host.read_bytes()
        issued = self.approve(retried)
        certificate = issued.read_bytes()
        updated = self.host.read_bytes()
        self.host.write_bytes(original)
        issued.write_bytes((self.first / "runtime/responses/node-b2/agent.pem").read_bytes())
        self.reject(self.first, *self.approval(retried, self.request))
        issued.write_bytes(certificate)
        self.assertEqual(self.approve(retried).read_bytes(), certificate)
        self.assertEqual(self.host.read_bytes(), updated)

        # The mounted PFX can already be committed when cleanup is interrupted.
        pending = self.second / "runtime/offline/rotation"
        saved = shutil.copytree(pending, self.root / "pending")
        self.cli(self.second, "rotate-install", issued)
        expected = snapshot(self.second)
        shutil.copytree(saved, pending)
        self.cli(self.second, "rotate-install", issued)
        self.assertEqual(snapshot(self.second), expected)

    def test_requires_both_independently_verified_fingerprints(self):
        approval = self.approval(self.payload, self.request)
        self.reject(self.first, *approval[:2])
        self.reject(self.first, *approval[:4])
        self.reject(self.first, *approval[:2], *approval[4:])
        self.reject(self.first, *approval[:3], self.pin("node-b2"), *approval[4:])
        self.reject(self.first, *approval[:-1], sha256(b"unrelated").hexdigest())

    def test_rejects_replaced_proof_csr_and_certificate_without_touching_the_authority(self):
        other = self.first / "runtime/responses/node-b2/agent.pem"
        wrong_key = self.root / "new.key"
        self.openssl(self.second, "genrsa", "-out", wrong_key, "3072")
        csr = self.openssl(self.second, "req", "-new", "-key", wrong_key, "-subj", "/CN=node-b")
        proof = self.payload["proof"]
        forged = bytes([int(proof[:2], 16) ^ 1]).hex() + proof[2:]
        for field, value in (("proof", forged), ("node", "node-b2"), ("certificate", other.read_text()),
                             ("csr", csr.decode()), ("kind", "unsupported")):
            with self.subTest(field=field):
                request = dict(self.payload, **{field: value})
                self.request.write_text(json.dumps(request))
                self.reject(self.first, *self.approval(request, self.request))

    def test_even_a_valid_old_signature_cannot_approve_expired_or_invalid_requests(self):
        key = self.second / "runtime/offline/identity.key"
        csr = self.openssl(self.second, "req", "-new", "-key", key, "-subj", "/CN=node-b2")
        reused = self.openssl(self.second, "req", "-new", "-key", key, "-subj", "/CN=node-b")
        der = self.openssl(self.second, "req", "-outform", "DER", data=self.payload["csr"].encode())
        damaged = self.openssl(self.second, "req", "-inform", "DER", data=der[:-1] + bytes([der[-1] ^ 1]))
        now = int(time.time())
        for field, value in (("expires", now - 1), ("expires", now + 3600),
                             ("csr", csr.decode()), ("csr", reused.decode()), ("csr", damaged.decode()),
                             ("kind", "4open.rotate/2")):
            with self.subTest(field=field, value=value if field != "csr" else sha256(value.encode()).hexdigest()):
                request = dict(self.payload, **{field: value})
                request["proof"] = self.openssl(self.second, "dgst", "-sha256", "-sign", key,
                                                data=signed_bytes(request)).hex()
                self.request.write_text(json.dumps(request))
                self.reject(self.first, *self.approval(request, self.request))

    def test_install_requires_the_pending_new_key_and_the_right_agent_certificate(self):
        issued = self.approve(self.payload)
        for name in (REMOTE, "node-b2"):
            self.reject(self.second, "rotate-install", self.first / f"runtime/responses/{name}/agent.pem")
        altered = self.root / "substituted.pem"
        altered.write_bytes(issued.read_bytes() + issued.read_bytes())
        self.reject(self.second, "rotate-install", altered)
        altered.write_bytes(b"not a certificate")
        self.reject(self.second, "rotate-install", altered)
        self.cli(self.second, "rotate-install", issued)
        self.assertEqual(self.installed()[0], issued.read_bytes())

    def test_correct_new_key_and_subject_signed_by_a_different_ca_cannot_be_installed(self):
        key, ca = self.root / "other.key", self.root / "other-ca.pem"
        self.openssl(self.second, "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:prime256v1",
                     "-out", key)
        self.openssl(self.second, "req", "-new", "-x509", "-key", key, "-subj", "/CN=Other Test CA", "-days", "1",
                     "-addext", "basicConstraints=critical,CA:TRUE", "-out", ca)
        profile = self.root / "client.ext"
        profile.write_text("basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\n"
                           "extendedKeyUsage=clientAuth\n")
        cert = self.root / "other-agent.pem"
        csr = self.payload["csr"].encode()
        self.openssl(self.second, "x509", "-req", "-CA", ca, "-CAkey", key, "-set_serial", "123", "-days", "1",
                     "-extfile", profile, "-out", cert, data=csr)
        self.openssl(self.second, "verify", "-purpose", "sslclient", "-trusted", ca, cert)
        self.assertEqual(self.openssl(self.second, "req", "-pubkey", "-noout", data=csr),
                         self.openssl(self.second, "x509", "-in", cert, "-noout", "-pubkey"))
        self.reject(self.second, "rotate-install", cert)

    def test_ambiguous_pin_records_block_both_changes(self):
        original = self.host.read_bytes()
        for prefix in (PREFIX, PREFIX.lower(), "Infrastructure__Nodes__duplicate="):
            with self.subTest(prefix=prefix):
                self.host.write_bytes(original + (prefix + self.previous + "\n").encode())
                self.reject(self.first, "revoke", REMOTE, "--previous", self.previous)
                self.reject(self.first, *self.approval(self.payload, self.request))

    def test_revoke_rejects_the_local_node_and_invalidates_pending_rotation_of_only_the_remote(self):
        self.reject(self.first, "rotate-request")
        self.reject(self.first, "revoke", "primary", "--previous", self.pin("primary"))
        self.reject(self.first, "revoke", REMOTE, "--previous", self.pin("node-b2"))
        self.reject(self.first, "revoke", REMOTE)
        before = self.host.read_bytes()
        command = ("revoke", REMOTE, "--previous", self.previous)
        self.cli(self.first, *command)
        self.assertEqual(self.host.read_bytes(), before.replace((PREFIX + self.previous + "\n").encode(), b""))
        self.reject(self.first, *command)
        self.reject(self.first, *self.approval(self.payload, self.request))
        self.reject(self.first, "invite", REMOTE)

    def test_retirement_survives_transfer_of_public_response_and_interruption_before_pin_removal(self):
        (self.first / "runtime/responses" / REMOTE).rename(self.root / "transferred")
        before = self.host.read_bytes()
        command = ("revoke", REMOTE, "--previous", self.previous)
        self.cli(self.first, *command)
        deny = self.first / "runtime/host/revoked-pins"
        expected = f"4open-revoked-v1\n{self.previous}\n".encode("ascii")
        self.assertEqual(deny.read_bytes(), expected)
        self.assertEqual(stat.S_IMODE(deny.stat().st_mode), 0o444)
        self.reject(self.first, "invite", REMOTE)
        # Replay just the interval between a durable retirement receipt and the .env rename.
        self.host.write_bytes(before)
        self.reject(self.first, *self.approval(self.payload, self.request))
        self.cli(self.first, *command)
        self.assertEqual(deny.read_bytes(), expected)
        self.reject(self.first, "invite", REMOTE)

    def test_a_second_revocation_retains_the_original_pin_and_rejects_malformed_lists(self):
        path = self.first / "runtime/host/revoked-pins"
        command = ("revoke", REMOTE, "--previous", self.previous)
        header = b"4open-revoked-v1\n"
        entry = self.previous.encode() + b"\n"
        path.unlink()
        self.reject(self.first, *command)
        for invalid in (b"", b"4open-revoked-v2\n", header + b"abc\n", header + entry.lower(),
                        header + entry + entry, header + entry.rstrip(b"\n"), header + entry * 4097):
            path.write_bytes(invalid)
            self.reject(self.first, *command)
            self.reject(self.first, *self.approval(self.payload, self.request))
        path.write_bytes(header)
        self.cli(self.first, *command)
        other = self.pin("node-b2")
        self.cli(self.first, "revoke", "node-b2", "--previous", other)
        self.assertEqual(path.read_bytes(), header + entry + other.encode() + b"\n")

    def test_legacy_authority_warns_that_revoke_needs_a_restart(self):
        (self.first / "runtime/host/revoked-pins").unlink()
        self.host.write_text("".join(line for line in self.host.read_text().splitlines(keepends=True)
                                     if not line.startswith("Infrastructure__RevokedPinsFile=")))
        run = self.cli(self.first, "revoke", REMOTE, "--previous", self.previous)
        self.assertIn(b"Legacy installation", run.stdout)
        self.assertNotIn(PREFIX, self.host.read_text())


if __name__ == "__main__":
    unittest.main()
