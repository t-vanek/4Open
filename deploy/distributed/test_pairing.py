"""Exercise the real bootstrap CLI in private node copies with OpenSSL 3 and no Docker."""
from hashlib import sha256
import hmac
import json
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest
import uuid


HERE = Path(__file__).resolve().parent
INIT = ("init", "--host", "lab.example.test", "--node", "node-a")

# Run the local CLI in a separate interpreter. Terminate *after* the actual rename,
# without allowing exception handlers or TemporaryDirectory cleanup to run.
INTERRUPT_AFTER_RENAME = """
import os
from pathlib import Path
import sys
import bootstrap

assert bootstrap.HERE == Path.cwd()
stop = bootstrap.ROOT / sys.argv.pop(1)
rename = Path.rename
def publish(source, destination):
    result = rename(source, destination)
    if result == stop:
        os._exit(79)
    return result
Path.rename = publish
bootstrap.main()
"""


def empty_node(path):
    path.mkdir(mode=0o700)
    for source in [HERE / "catalog.example.json", *HERE.glob("*.py")]:
        if not source.name.startswith("test_"):
            shutil.copyfile(source, path / source.name)
    return path


def node_state(node):
    """Compare permissions and content without ever printing private material."""
    return {str(p.relative_to(node)): (stat.S_IMODE(p.stat().st_mode), p.is_symlink(),
                                      sha256(p.read_bytes()).digest() if p.is_file() else None)
            for p in node.rglob("*")}


class PairingTests(unittest.TestCase):
    @classmethod
    def run_process(cls, node, *args, data=b"", success=True):
        # Even a regression in the CLI cannot find Docker on this PATH.
        result = subprocess.run(args, cwd=node, input=data, capture_output=True, timeout=90,
                                env={"PATH": str(cls.tools), "HOME": str(node),
                                     "TMPDIR": str(node), "LC_ALL": "C"})
        if success:
            result.check_returncode()
        return result

    @classmethod
    def cli(cls, node, *args, success=True):
        return cls.run_process(node, sys.executable, "-B", "-E", "-s", "bootstrap.py", *args,
                               success=success)

    @classmethod
    def openssl(cls, node, *args, data=b""):
        return cls.run_process(node, "openssl", *args, data=data).stdout

    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory(prefix="pairing-fixture-")
        cls.addClassCleanup(temp.cleanup)
        base = Path(temp.name)
        cls.tools = base / "tools"
        cls.tools.mkdir()
        executable = shutil.which("openssl")
        if not executable:
            raise RuntimeError("The pairing CLI requires OpenSSL 3")
        (cls.tools / "openssl").symlink_to(Path(executable).resolve())
        if not cls.openssl(base, "version").startswith(b"OpenSSL 3."):
            raise RuntimeError("Run pairing tests with OpenSSL 3")

        # Generate the authority and the applicant's key once. Each case then starts
        # with its own unconsumed invitation, pending request and independent files.
        cls.authority = empty_node(base / "first")
        cls.applicant = empty_node(base / "second")
        cls.cli(cls.authority, *INIT)
        cls.cli(cls.authority, "invite", "node-b")
        invitation = cls.authority / "runtime/node-b.invitation"
        cls.display = cls.cli(cls.applicant, "request", invitation).stdout
        cls.other_key = base / "other.key"
        cls.openssl(base, "genrsa", "-out", cls.other_key, "3072")

    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="pairing-case-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.first = shutil.copytree(self.authority, self.root / "node-a")
        self.second = shutil.copytree(self.applicant, self.root / "node-b")
        self.invitation = self.first / "runtime/node-b.invitation"
        self.pending = self.second / "runtime/offline/invitation"
        self.request = self.second / "runtime/request.json"
        self.response = self.first / "runtime/responses/node-b"
        self.csr = json.loads(self.request.read_bytes())["csr"].encode()
        self.pin = sha256(self.csr).hexdigest()

    def reject(self, node, *args):
        before = node_state(node)
        result = self.cli(node, *args, success=False)
        self.assertGreater(result.returncode, 0, f"{args[0]} did not reject the request")
        self.assertEqual(before, node_state(node), f"{args[0]} changed local state on rejection")

    def approve(self):
        self.cli(self.first, "approve", self.request, "--csr-sha256", self.pin)

    def interrupt(self, node, destination, *args):
        result = self.run_process(node, sys.executable, "-B", "-E", "-s", "-c", INTERRUPT_AFTER_RENAME,
                                  destination, *args, success=False)
        self.assertEqual(79, result.returncode, f"{args[0]} never published {destination}")
        self.assertTrue((node / "runtime" / destination).exists())

    def interrupt_join(self, node, destination):
        self.interrupt(node, destination, "join", self.response)

    def interrupt_approval(self):
        env = self.first / "runtime/host.env"
        original = env.read_bytes()
        self.interrupt(self.first, "responses/node-b", "approve", self.request, "--csr-sha256", self.pin)
        self.assertEqual(original, env.read_bytes())
        self.assertTrue(self.invitation.is_file())
        self.assertTrue((self.response / "agent.pem").is_file())
        return original

    def test_round_trip_pins_the_issued_client_and_preserves_the_local_private_key(self):
        self.assertIn(self.pin.encode(), self.display.lower())
        key = self.second / "runtime/offline/identity.key"
        public = self.openssl(self.second, "pkey", "-in", key, "-pubout")
        self.approve()
        self.assertFalse(self.invitation.exists())
        self.assertFalse(any(p.suffix in (".key", ".pfx") for p in self.response.rglob("*")))
        cert = self.response / "agent.pem"
        self.openssl(self.first, "verify", "-purpose", "sslclient", "-CAfile", self.response / "ca.pem", cert)
        self.assertEqual(public, self.openssl(self.first, "x509", "-in", cert, "-noout", "-pubkey"))
        issued = self.openssl(self.first, "x509", "-in", cert, "-outform", "DER")
        lines = (self.first / "runtime/host.env").read_text().splitlines()
        self.assertEqual([s for s in lines if s.startswith("Infrastructure__Nodes__node-b=")],
                         ["Infrastructure__Nodes__node-b=" + sha256(issued).hexdigest().upper()])

        self.cli(self.second, "join", self.response)
        self.assertFalse(self.pending.exists())
        self.assertFalse((self.second / "runtime/host.env").exists())
        self.assertFalse((self.second / "runtime/offline/root.key").exists())
        env = (self.second / "runtime/agent.env").read_text().splitlines()
        self.assertIn("Agent__Node=node-b", env)
        self.assertIn("Agent__Endpoint=https://lab.example.test:9443/agents/v2", env)
        pfx = self.second / "runtime/agent/agent.pfx"
        installed = self.openssl(self.second, "pkcs12", "-in", pfx, "-passin", "pass:", "-clcerts", "-nokeys")
        self.assertEqual(issued, self.openssl(self.second, "x509", "-outform", "DER", data=installed))
        for name in ("catalog.json", "catalog.sig", "publisher.pem"):
            self.assertEqual((self.first / "runtime/catalog" / name).read_bytes(),
                             (self.second / "runtime/catalog" / name).read_bytes())

    def test_approval_and_join_cannot_replay_or_overwrite_existing_identities(self):
        invitation = self.invitation.read_bytes()
        self.reject(self.first, *INIT)
        self.reject(self.second, "request", self.invitation)
        self.approve()
        self.reject(self.first, "approve", self.request, "--csr-sha256", self.pin)
        self.reject(self.first, "invite", "node-b")
        self.cli(self.second, "join", self.response)
        self.reject(self.second, "join", self.response)
        # Restoring a saved invitation on either side cannot rotate an installed key.
        self.invitation.write_bytes(invitation)
        self.pending.write_bytes(invitation)
        self.reject(self.first, "approve", self.request, "--csr-sha256", self.pin)
        self.reject(self.second, "join", self.response)
        self.reject(self.second, "request", self.invitation)
        self.reject(self.second, *INIT)

    def test_expiry_is_checked_at_request_approval_and_join(self):
        original = self.invitation.read_bytes()
        expired = dict(json.loads(original), expires=int(time.time()) - 1)
        self.invitation.write_text(json.dumps(expired))
        self.reject(empty_node(self.root / "fresh"), "request", self.invitation)
        self.reject(self.first, "approve", self.request, "--csr-sha256", self.pin)
        self.invitation.write_bytes(original)
        self.approve()
        self.pending.write_text(json.dumps(expired))
        self.reject(self.second, "join", self.response)

    def test_noninteractive_approval_requires_the_exact_out_of_band_digest(self):
        self.reject(self.first, "approve", self.request)
        for fingerprint in (self.pin[:-1], sha256(b"another request").hexdigest()):
            self.reject(self.first, "approve", self.request, "--csr-sha256", fingerprint)
        self.approve()

    def test_resume_approval_pins_the_original_certificate_exactly_once(self):
        settings = self.interrupt_approval()
        leaf = self.response / "agent.pem"
        original = leaf.read_bytes()
        der = self.openssl(self.first, "x509", "-in", leaf, "-outform", "DER")
        pin = sha256(der).hexdigest().upper()
        self.reject(self.first, "approve", self.request, "--csr-sha256", sha256(b"wrong").hexdigest())

        # A different valid request for the same node is not a retry of this approval.
        csr = self.openssl(self.second, "req", "-new", "-key", self.other_key, "-subj", "/CN=node-b")
        nonce = bytes.fromhex(json.loads(self.invitation.read_bytes())["nonce"])
        replacement = self.root / "replacement.json"
        replacement.write_text(json.dumps(dict(node="node-b", csr=csr.decode(),
                                                proof=hmac.new(nonce, csr, sha256).hexdigest())))
        self.reject(self.first, "approve", replacement, "--csr-sha256", sha256(csr).hexdigest())

        # Reject even a second signing attempt that would later discard its certificate.
        retry = """
import bootstrap, os, sys
def audit(event, args):
    if event == "subprocess.Popen" and "x509" in args[1] and "-req" in args[1]:
        os._exit(80)
sys.addaudithook(audit)
bootstrap.main()
"""
        self.run_process(self.first, sys.executable, "-B", "-E", "-s", "-c", retry,
                         "approve", self.request, "--csr-sha256", self.pin)
        self.assertEqual(original, leaf.read_bytes())
        self.assertEqual(settings + f"Infrastructure__Nodes__node-b={pin}\n".encode(),
                         (self.first / "runtime/host.env").read_bytes())
        self.assertFalse(self.invitation.exists())
        self.reject(self.first, "approve", self.request, "--csr-sha256", self.pin)
        self.cli(self.second, "join", self.response)

    def test_interrupted_approval_refuses_a_substituted_valid_leaf_for_the_same_csr(self):
        self.interrupt_approval()
        # A separate fixture branch issues another valid certificate for the exact
        # same subject, public key and CA. Only the original response can be pinned.
        other = shutil.copytree(self.authority, self.root / "other-issuance")
        self.cli(other, "approve", self.request, "--csr-sha256", self.pin)
        replacement = (other / "runtime/responses/node-b/agent.pem").read_bytes()
        leaf = self.response / "agent.pem"
        self.assertNotEqual(leaf.read_bytes(), replacement)
        leaf.write_bytes(replacement)
        self.openssl(self.first, "verify", "-purpose", "sslclient", "-CAfile", self.response / "ca.pem", leaf)
        self.reject(self.first, "approve", self.request, "--csr-sha256", self.pin)

    def test_substitution_requires_proof_independent_digest_and_exact_subject(self):
        original = self.request.read_bytes()
        secret = bytes.fromhex(json.loads(self.invitation.read_bytes())["nonce"])
        for cn, renew_proof, use_replacement_digest in (
            ("node-b", False, True),  # correct new digest, stale proof
            ("node-b", True, False),  # invitation disclosed, independently verified digest still protects the key
            ("node-c", True, True),   # even both checks cannot authorize another subject
        ):
            with self.subTest(cn=cn, proof=renew_proof, fingerprint=use_replacement_digest):
                csr = self.openssl(self.second, "req", "-new", "-key", self.other_key, "-subj", "/CN=" + cn)
                request = dict(json.loads(original), csr=csr.decode())
                if renew_proof:
                    request["proof"] = hmac.new(secret, csr, sha256).hexdigest()
                self.request.write_text(json.dumps(request))
                pin = sha256(csr).hexdigest() if use_replacement_digest else self.pin
                self.reject(self.first, "approve", self.request, "--csr-sha256", pin)
        self.request.write_bytes(original)
        self.approve()

    def test_bad_csr_self_signature_with_valid_subject_proof_and_fingerprint(self):
        # A damaged RSA signature still parses, and some OpenSSL 3 versions even
        # report a successful exit status from "req -verify" for this input.
        der = self.openssl(self.second, "req", "-outform", "DER", data=self.csr)
        damaged = der[:-1] + bytes([der[-1] ^ 1])
        csr = self.openssl(self.second, "req", "-inform", "DER", data=damaged)
        secret = bytes.fromhex(json.loads(self.invitation.read_bytes())["nonce"])
        proof = hmac.new(secret, csr, sha256).hexdigest()
        self.request.write_text(json.dumps(dict(node="node-b", csr=csr.decode(), proof=proof)))
        self.reject(self.first, "approve", self.request, "--csr-sha256", sha256(csr).hexdigest())

    def test_join_rejects_an_otherwise_valid_client_chain_from_an_uninvited_ca(self):
        self.approve()
        ca = self.response / "ca.pem"
        cert = self.response / "agent.pem"
        extensions = self.root / "client.ext"
        extensions.write_text("basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\n"
                              "extendedKeyUsage=clientAuth\n")
        ca.unlink()
        cert.unlink()
        self.openssl(self.first, "req", "-new", "-x509", "-key", self.other_key, "-subj", "/CN=Wrong CA",
                     "-days", "1", "-addext", "basicConstraints=critical,CA:TRUE", "-out", ca)
        self.openssl(self.first, "x509", "-req", "-CA", ca, "-CAkey", self.other_key, "-set_serial", "42",
                     "-days", "1", "-extfile", extensions, "-out", cert, data=self.csr)
        self.openssl(self.first, "verify", "-purpose", "sslclient", "-CAfile", ca, cert)
        self.reject(self.second, "join", self.response)

    def test_join_rejects_a_modified_catalog_and_a_damaged_signature(self):
        self.approve()
        for name in ("catalog.json", "catalog.sig"):
            with self.subTest(file=name):
                response = shutil.copytree(self.response, self.root / name)
                path = response / "catalog" / name
                original = path.read_bytes()
                path.unlink()
                if name == "catalog.json":
                    path.write_text(json.dumps(dict(json.loads(original), ConnectionRef="changed")))
                else:
                    path.write_bytes(original[:-1] + bytes([original[-1] ^ 1]))
                self.reject(self.second, "join", response)
        self.cli(self.second, "join", self.response)

    def test_valid_catalog_signature_from_an_uninvited_publisher_is_rejected(self):
        self.approve()
        catalog = self.response / "catalog"
        publisher = catalog / "publisher.pem"
        signature = catalog / "catalog.sig"
        publisher.unlink()
        signature.unlink()
        key = self.root / "different.key"
        self.openssl(self.first, "genpkey", "-algorithm", "EC", "-pkeyopt",
                     "ec_paramgen_curve:prime256v1", "-out", key)
        self.openssl(self.first, "pkey", "-in", key, "-pubout", "-out", publisher)
        self.openssl(self.first, "dgst", "-sha256", "-sign", key, "-out", signature, catalog / "catalog.json")
        self.openssl(self.first, "dgst", "-sha256", "-verify", publisher,
                     "-signature", signature, catalog / "catalog.json")
        self.reject(self.second, "join", self.response)

    def test_resume_join_after_each_publication_keeps_the_staged_identity(self):
        self.approve()
        original_key = sha256((self.second / "runtime/offline/identity.key").read_bytes()).digest()
        for i, point in enumerate(("join.pending", "agent", "catalog", "agent.env", "helper.env",
                                   "offline/agent.pfx", "join.pending/invitation")):
            with self.subTest(interrupted_after=point):
                node = shutil.copytree(self.second, self.root / f"interrupted-{i}")
                self.interrupt_join(node, point)
                runtime = node / "runtime"
                stage = runtime / "join.pending"
                prepared = runtime if (runtime / "agent.env").exists() else stage
                settings = (prepared / "agent.env").read_bytes()
                node_id = dict(line.split("=", 1) for line in settings.decode().splitlines())["Agent__NodeId"]
                self.assertNotEqual(0, uuid.UUID(node_id).int)
                agent = runtime if (runtime / "agent").exists() else stage
                pfx = sha256((agent / "agent/agent.pfx").read_bytes()).digest()

                self.cli(node, "join", self.response)
                self.assertFalse(stage.exists())
                self.assertFalse((runtime / "offline/invitation").exists())
                self.assertEqual(settings, (runtime / "agent.env").read_bytes())
                self.assertEqual(original_key, sha256((runtime / "offline/identity.key").read_bytes()).digest())
                for path in ("agent/agent.pfx", "offline/agent.pfx"):
                    self.assertEqual(pfx, sha256((runtime / path).read_bytes()).digest())
                self.assertIn("Infrastructure__Node=node-b", (runtime / "helper.env").read_text().splitlines())
                self.assertEqual(node_state(self.response / "catalog"), node_state(runtime / "catalog"))
                self.reject(node, "join", self.response)

    def test_interrupted_join_neither_adopts_nor_overwrites_unexpected_files(self):
        self.approve()
        self.interrupt_join(self.second, "agent")
        for i, path in enumerate(("agent/agent.pfx", "agent/foreign", "agent/ca.pem", "catalog", "helper.env",
                                  "offline/identity.key", "offline/identity.csr", "join.pending/agent.env")):
            with self.subTest(replaced=path):
                node = shutil.copytree(self.second, self.root / f"foreign-{i}")
                target = node / "runtime" / path
                if path == "catalog":
                    # Even a correct copy is ambiguous if both sides of the move exist.
                    shutil.copytree(node / "runtime/join.pending/catalog", target)
                elif path == "agent/ca.pem":
                    # The expected bytes and permissions cannot make an external link safe.
                    target.unlink()
                    target.symlink_to(self.response / "ca.pem")
                else:
                    mode = stat.S_IMODE(target.stat().st_mode) if target.exists() else 0o600
                    target.unlink(missing_ok=True)
                    target.write_bytes(b"not produced by this installation")
                    target.chmod(mode)
                self.reject(node, "join", self.response)

    def test_a_second_crash_during_recovery_still_finishes_the_original_join(self):
        self.approve()
        self.interrupt_join(self.second, "join.pending")
        runtime = self.second / "runtime"
        original_env = (runtime / "join.pending/agent.env").read_bytes()
        original_pfx = sha256((runtime / "join.pending/agent.pfx").read_bytes()).digest()
        for point in ("agent", "agent.env", "offline/agent.pfx", "join.pending/invitation"):
            self.interrupt_join(self.second, point)
        self.cli(self.second, "join", self.response)
        self.assertEqual(original_env, (runtime / "agent.env").read_bytes())
        self.assertEqual(original_pfx, sha256((runtime / "agent/agent.pfx").read_bytes()).digest())
        self.assertFalse((runtime / "join.pending").exists())
        self.reject(self.second, "join", self.response)

    def test_updating_the_journal_digest_cannot_authorize_a_changed_endpoint(self):
        self.approve()
        self.interrupt_join(self.second, "agent")
        stage = self.second / "runtime/join.pending"
        env, journal = stage / "agent.env", stage / "journal.json"
        old = env.read_text()
        self.assertIn("lab.example.test", old)
        env.write_text(old.replace("lab.example.test", "other.example.test"))
        changes = json.loads(journal.read_bytes())
        changes["outputs"]["agent.env"] = sha256(env.read_bytes()).hexdigest()
        journal.write_text(json.dumps(changes, sort_keys=True))
        self.reject(self.second, "join", self.response)

    def test_expired_invitation_can_finish_only_a_previously_committed_join(self):
        self.approve()
        # Move only the child's application clock. Keep all signed inputs and
        # the real certificate checks intact, without waiting for fifteen minutes.
        expires = json.loads(self.pending.read_bytes())["expires"]
        command = (sys.executable, "-B", "-E", "-s", "-c",
                   f"import bootstrap; bootstrap.time.time = lambda: {expires + 1}; bootstrap.main()",
                   "join", self.response)
        before = node_state(self.second)
        self.assertGreater(self.run_process(self.second, *command, success=False).returncode, 0)
        self.assertEqual(before, node_state(self.second))
        self.interrupt_join(self.second, "join.pending")
        prepared = (self.second / "runtime/join.pending/agent.env").read_bytes()
        self.run_process(self.second, *command)
        self.assertEqual(prepared, (self.second / "runtime/agent.env").read_bytes())
        self.reject(self.second, "join", self.response)

    def test_restart_requires_the_approved_response_even_if_a_new_catalog_is_trusted(self):
        self.approve()
        self.interrupt_join(self.second, "catalog")
        replacement = shutil.copytree(self.response, self.root / "different-response")
        catalog = replacement / "catalog/catalog.json"
        signature = replacement / "catalog/catalog.sig"
        data = dict(json.loads(catalog.read_bytes()), ConnectionRef="new-connection")
        catalog.unlink()
        signature.unlink()
        catalog.write_text(json.dumps(data))
        self.openssl(self.first, "dgst", "-sha256", "-sign", self.first / "runtime/offline/publisher.key",
                     "-out", signature, catalog)
        self.openssl(self.first, "dgst", "-sha256", "-verify", replacement / "catalog/publisher.pem",
                     "-signature", signature, catalog)
        self.reject(self.second, "join", replacement)
        self.cli(self.second, "join", shutil.copytree(self.response, self.root / "resent"))


if __name__ == "__main__":
    unittest.main()
