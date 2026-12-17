"""First-node bootstrap recovery with real OpenSSL and disposable identities."""

import fcntl
import hashlib
import json
import os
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
HOST = "lab.example.test"
NODE = "node-a"
CATALOG = "catalog.example.json"

# Both os.replace and Path.rename raise this audit event before touching the
# directory entry. Exit the child without executing finally or atexit handlers.
STOP_BEFORE_RENAME = """
import os
from pathlib import Path
import runpy
import sys

destination = Path(sys.argv[1]).absolute()
def interrupt(event, args):
    if event == "os.rename" and Path(args[1]).absolute() == destination:
        os._exit(72)

sys.addaudithook(interrupt)
sys.argv = sys.argv[2:]
runpy.run_path(sys.argv[0], run_name="__main__")
"""


def initialize(folder, *, host=HOST, node=NODE, env=None, stop_before=None, timeout=90):
    command = [sys.executable, "-B"]
    if stop_before:
        command.extend(["-c", STOP_BEFORE_RENAME, stop_before])
    return subprocess.run(
        [*command, "bootstrap.py", "init", "--host", host, "--node", node, "--catalog", CATALOG],
        cwd=folder, env=env, capture_output=True, timeout=timeout)


def openssl(*args, data=b""):
    return subprocess.run(["openssl", *args], input=data, capture_output=True, check=True, timeout=15).stdout


def fingerprint(path):
    # Keep private key contents out of assertion failures.
    return hashlib.sha256(path.read_bytes()).hexdigest()


class FirstNodeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not openssl("version").startswith(b"OpenSSL 3."):
            raise RuntimeError("The first-node lab requires OpenSSL 3")
        temp = tempfile.TemporaryDirectory(prefix="4open-first-node-")
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        cls.interrupted = cls.root / "interrupted"
        cls.interrupted.mkdir()
        for name in ("bootstrap.py", CATALOG):
            shutil.copyfile(HERE / name, cls.interrupted / name)

        # Fail the third key request, after the CA and one leaf have been created.
        # A separate mode moves only the certificate verifier's clock. Neither
        # fault changes the parent environment or the real machine clock.
        wrapper = cls.root / "openssl"
        wrapper.write_text(f"#!{sys.executable}\n" + """\
import os
from pathlib import Path
import sys

if "VERIFY_AT" in os.environ:
    if sys.argv[1] == "verify":
        sys.argv[2:2] = ["-attime", os.environ["VERIFY_AT"]]
        Path(__file__).with_name("checked-time").touch()
elif sys.argv[1] in ("genrsa", "genpkey"):
    count = Path(__file__).with_name("requests")
    number = int(count.read_text()) + 1 if count.exists() else 1
    count.write_text(str(number))
    if number == 3:
        sys.exit(71)
os.execv(os.environ["REAL_OPENSSL"], sys.argv)
""")
        wrapper.chmod(0o700)
        cls.wrapped = dict(os.environ, REAL_OPENSSL=shutil.which("openssl"),
                           PATH=str(cls.root) + os.pathsep + os.environ["PATH"])
        cls.wrapped.pop("VERIFY_AT", None)
        first = initialize(cls.interrupted, env=cls.wrapped)
        if not first.returncode or (cls.root / "requests").read_text() != "3":
            raise RuntimeError("OpenSSL interruption did not reach the third key")

        cls.prepared = shutil.copytree(cls.interrupted, cls.root / "prepared")
        if initialize(cls.prepared, stop_before="runtime").returncode != 72:
            raise RuntimeError("Could not interrupt init immediately before publication")

    def copy_interruption(self, name):
        return shutil.copytree(self.interrupted, self.root / name)

    def assert_rejected(self, folder, **changes):
        def snapshot():
            return {p.relative_to(folder): fingerprint(p) if p.is_file() else None
                    for p in folder.rglob("*")}

        before = snapshot()
        self.assertNotEqual(initialize(folder, **changes).returncode, 0)
        self.assertEqual(before, snapshot(), "Refusal changed the staged or installed node")

    def test_resume_publishes_original_authority_and_node_exactly_once(self):
        folder = self.copy_interruption("resume")
        stage, runtime = folder / "runtime.init", folder / "runtime"
        self.assertFalse(runtime.exists())
        staged = stage.stat()
        original = {name: fingerprint(stage / "offline" / name) for name in ("root.key", "root.pem")}
        node_id = json.loads((stage / "journal.json").read_bytes())["nodeId"]
        self.assertEqual(str(uuid.UUID(node_id)), node_id.lower())
        self.assertNotEqual(uuid.UUID(node_id).int, 0)

        self.assertEqual(initialize(folder).returncode, 0, "Retry of the same init failed")
        self.assertFalse(stage.exists())
        self.assertTrue(os.path.samestat(staged, runtime.stat()), "Expected promotion of the staged directory")
        self.assertEqual(node_id, json.loads((runtime / "journal.json").read_bytes())["nodeId"])
        for name, digest in original.items():
            self.assertEqual(digest, fingerprint(runtime / "offline" / name))
        self.check_credentials(runtime, node_id)
        self.assert_rejected(folder)

    def read_env(self, path):
        pairs = [line.split("=", 1) for line in path.read_text().splitlines() if line and not line.startswith("#")]
        settings = dict(pairs)
        self.assertEqual(len(settings), len(pairs), "Duplicate environment setting")
        return settings

    def check_credentials(self, runtime, node_id):
        host = self.read_env(runtime / "host.env")
        agent = self.read_env(runtime / "agent.env")
        helper = self.read_env(runtime / "helper.env")
        self.assertEqual(host["Identity__Issuer"], f"https://{HOST}:7443")
        self.assertEqual(host["Identity__RequireMfa"], "true")
        self.assertEqual(set(host["Permissions__1"].split(",")), {
            "services.read", "agents.read", "agents.control", "services.start", "services.stop", "audit.read"})
        self.assertEqual(agent["Agent__Node"], NODE)
        self.assertEqual(agent["Agent__NodeId"], node_id)
        self.assertEqual(agent["Agent__Endpoint"], "https://orchestrator:9443/agents/v2")
        self.assertEqual(host["Infrastructure__ServerPfx"], host["ASPNETCORE_Kestrel__Certificates__Default__Path"])
        self.assertEqual(host["Infrastructure__ClientCa"], "/credentials/ca.pem")
        self.assertEqual(host["Infrastructure__RevokedPinsFile"], "/credentials/revoked-pins")
        self.assertEqual((runtime / "host/revoked-pins").read_bytes(), b"4open-revoked-v1\n")
        self.assertEqual(agent["Agent__ServerCa"], host["Infrastructure__ClientCa"])
        self.assertEqual(helper["Infrastructure__Node"], NODE)
        for settings in (host, agent, helper):
            self.assertEqual(settings["Infrastructure__Enabled"], "true")

        catalog = runtime / "catalog"
        source = runtime.parent / CATALOG
        original = json.loads(source.read_bytes())
        self.assertEqual(agent["Agent__EnvironmentId"], original["Environment"])
        self.assertEqual(agent["Agent__Instance"], original["Instance"])
        self.assertEqual(fingerprint(source), fingerprint(catalog / "catalog.json"))
        openssl("dgst", "-sha256", "-verify", catalog / "publisher.pem", "-signature",
                catalog / "catalog.sig", catalog / "catalog.json")
        self.assertEqual(openssl("pkey", "-in", runtime / "offline/publisher.key", "-pubout"),
                         (catalog / "publisher.pem").read_bytes())

        ca = runtime / "offline/root.pem"
        for role in ("host", "agent"):
            self.assertEqual(fingerprint(ca), fingerprint(runtime / role / "ca.pem"))
        self.assertEqual(openssl("pkey", "-in", runtime / "offline/root.key", "-pubout"),
                         openssl("x509", "-in", ca, "-noout", "-pubkey"))
        for folder, configured, name in (
                ("host", host["Identity__SigningFile"], "signing"),
                ("host", host["Identity__EncryptionFile"], "encryption"),
                ("host", host["Infrastructure__ServerPfx"], "server"),
                ("agent", agent["Agent__CertificateFile"], "client-" + NODE)):
            with self.subTest(role=name):
                self.assertEqual(Path(configured).parent, Path("/credentials"))
                pfx = runtime / folder / Path(configured).name
                cert = openssl("pkcs12", "-in", pfx, "-passin", "pass:", "-clcerts", "-nokeys")
                key = openssl("pkcs12", "-in", pfx, "-passin", "pass:", "-nocerts", "-noenc")
                self.assertEqual(openssl("pkey", "-pubout", data=key),
                                 openssl("x509", "-noout", "-pubkey", data=cert))
                self.assertEqual(openssl("x509", "-noout", "-subject", "-nameopt", "RFC2253", data=cert).strip(),
                                 ("subject=CN=" + name).encode())
                if name == "server":
                    for dns in (HOST, "orchestrator"):
                        openssl("verify", "-CAfile", ca, "-purpose", "sslserver", "-verify_hostname", dns, data=cert)
                elif folder == "agent":
                    openssl("verify", "-CAfile", ca, "-purpose", "sslclient", data=cert)
                    der = openssl("x509", "-outform", "DER", data=cert)
                    pins = {k: v for k, v in host.items() if k.startswith("Infrastructure__Nodes__")}
                    self.assertEqual(pins, {"Infrastructure__Nodes__" + NODE: hashlib.sha256(der).hexdigest().upper()})
                else:
                    openssl("verify", "-CAfile", ca, data=cert)

    def test_rejects_changed_host_node_or_valid_catalog(self):
        for field in ("host", "node", "catalog"):
            with self.subTest(field=field):
                folder = self.copy_interruption(field)
                if field == "catalog":
                    source = folder / CATALOG
                    changed = json.loads(source.read_bytes())
                    changed["ConnectionRef"] = "another-database"
                    source.write_text(json.dumps(changed))
                    self.assert_rejected(folder)
                else:
                    self.assert_rejected(folder, **{field: "other.example.test" if field == "host" else "node-b"})

    def test_rejects_corrupted_credentials_without_replacing_them(self):
        for name in ("offline/root.key", "offline/root.pem", "host/signing.pfx"):
            with self.subTest(name=name):
                folder = self.copy_interruption(Path(name).name)
                damaged = folder / "runtime.init" / name
                mode = damaged.stat().st_mode & 0o777
                payload = bytearray(damaged.read_bytes())
                payload[len(payload) // 2] ^= 1
                damaged.chmod(0o600)
                damaged.write_bytes(payload)
                damaged.chmod(mode)
                self.assert_rejected(folder)

    def test_does_not_regenerate_a_missing_root_key(self):
        folder = self.copy_interruption("missing-key")
        (folder / "runtime.init/offline/root.key").unlink()
        self.assert_rejected(folder)

    def test_interrupted_atomic_write_cannot_publish_temporary_key_material(self):
        folder = self.copy_interruption("write-crash")
        stage = folder / "runtime.init"
        original_ca = fingerprint(stage / "offline/root.key")
        self.assertEqual(initialize(folder, stop_before="runtime.init/pending").returncode, 72)
        self.assertFalse((folder / "runtime").exists())
        leftover, = stage.glob(".4open-*")
        info = leftover.lstat()
        self.assertTrue(stat.S_ISREG(info.st_mode))
        self.assertEqual((info.st_uid, info.st_nlink), (os.getuid(), 1))
        self.assertGreater(info.st_size, 0)
        self.assertEqual(initialize(folder).returncode, 0)
        self.assertEqual(original_ca, fingerprint(folder / "runtime/offline/root.key"))
        self.assertFalse(any((folder / "runtime").rglob(".4open-*")), "Published an abandoned temporary file")

    def test_valid_but_changed_node_id_cannot_be_published_over_saved_agent_identity(self):
        folder = shutil.copytree(self.prepared, self.root / "wrong-identity")
        stage = folder / "runtime.init"
        journal = stage / "journal.json"
        raw = journal.read_bytes()
        original = json.loads(raw)["nodeId"]
        self.assertEqual(self.read_env(stage / "agent.env")["Agent__NodeId"], original)
        changed = ("0" if original[0] != "0" else "1") + original[1:]
        self.assertEqual(str(uuid.UUID(changed)), changed)
        journal.write_bytes(raw.replace(original.encode(), changed.encode(), 1))
        self.assertEqual(json.loads(journal.read_bytes())["nodeId"], changed)
        self.assert_rejected(folder)

    def test_init_respects_another_installers_lock_and_can_retry_when_released(self):
        folder = shutil.copytree(self.prepared, self.root / "locked")
        owner = os.open(folder, os.O_RDONLY | os.O_DIRECTORY)
        try:
            fcntl.flock(owner, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.assert_rejected(folder, timeout=5)
        finally:
            os.close(owner)
        self.assertEqual(initialize(folder).returncode, 0)

    def test_resume_rechecks_expiry_of_already_exported_certificates(self):
        folder = shutil.copytree(self.prepared, self.root / "expired")
        self.assertTrue((folder / "runtime.init/host/server.pfx").is_file())
        # One-year leaves have expired, but the original ten-year root is valid.
        future = int(time.time()) + 400 * 86400
        self.assert_rejected(folder, env=dict(self.wrapped, VERIFY_AT=str(future)))
        self.assertTrue((self.root / "checked-time").is_file())

    def test_never_adopts_an_unowned_or_partial_runtime(self):
        for state in ("unknown-stage", "legacy-runtime", "foreign-runtime"):
            with self.subTest(state=state):
                folder = self.copy_interruption(state)
                stage, runtime = folder / "runtime.init", folder / "runtime"
                if state == "foreign-runtime":
                    runtime.mkdir()
                    (runtime / "owner").write_text("another-node")
                else:
                    (stage / "journal.json").unlink()
                    if state == "legacy-runtime":
                        stage.rename(runtime)
                self.assert_rejected(folder)


if __name__ == "__main__":
    unittest.main()
