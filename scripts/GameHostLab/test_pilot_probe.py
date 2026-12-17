"""V1 deployment evidence and cleanup against a simulated Engine and temporary SQLite journals."""
from contextlib import ExitStack, closing, contextmanager, redirect_stdout
from copy import deepcopy
from hashlib import sha256
import io
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from uuid import uuid4

HERE = Path(__file__).resolve().parent
with patch.object(sys, "path", [str(HERE), *sys.path]):
    import pilot_probe as pilot

RUN = "0123456789abcdef"
INSTANCE = "smoke-" + RUN
SERVICE = sha256(b'{"Environment":"lab","Instance":"smoke-0123456789abcdef","Name":"probe"}').hexdigest().upper()
NAME = "4open-" + SERVICE[:20].lower()
CID, OTHER, DIGEST = "1" * 64, "2" * 64, "D" * 64
IMAGE = "sha256:" + "a" * 64


class PilotProbeTests(unittest.TestCase):
    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.stack.enter_context(patch.object(subprocess, "Popen", side_effect=AssertionError("External process")))
        self.stack.enter_context(patch.object(pilot, "docker", self.engine))
        self.node = Path(self.stack.enter_context(tempfile.TemporaryDirectory()))
        for name in ("catalog.example.json", "smoke.yaml"):
            (self.node / name).write_bytes((HERE.parents[1] / "deploy/distributed" / name).read_bytes())
        self.images = {ref: dict(Id=image, RepoDigests=[ref], Architecture="amd64", Os="linux")
                       for ref, image in ((pilot.RUNTIME, "sha256:" + "b" * 64), (pilot.PAUSE, IMAGE))}
        self.named, self.in_instance, self.removed = set(), set(), []
        self.on_inspect = lambda: None
        labels = dict(environment="lab", instance=INSTANCE, service=SERVICE, name="probe",
                      revision="1", node="node-a", digest=DIGEST)
        self.info = dict(Id=CID, Name="/" + NAME, Image=IMAGE, Mounts=[], State=dict(Running=True, Status="running"),
                         Config=dict(Image=pilot.PAUSE, Labels={"io.4open." + k: v for k, v in labels.items()}),
                         HostConfig=dict(NetworkMode="none", Privileged=False, PortBindings={}))
        self.created, self.removal = str(uuid4()), str(uuid4())
        self.step = dict(OperationId=self.created, StepId=str(uuid4()), Action="Create", Digest=DIGEST,
                         Revision=1, ExpectedId=None, ExpectedGeneration=None, Prepared=False,
                         Target=dict(Environment="lab", Instance=INSTANCE, Name="probe", Type="Patch",
                                     Node="node-a", PackageSet="smoke", State="Running", Group=0, Number=1,
                                     Channels="", Cpu=0, MemoryMiB=0, ServiceId=SERVICE, Container=NAME))

    def engine(self, *args):
        if args[:2] == ("image", "inspect"):
            return json.dumps([self.images[args[2]]])
        if args[:4] == ("ps", "--all", "--quiet", "--no-trunc"):
            if args[4:] == ("--filter", "name=^/" + NAME + "$"):
                return "\n".join(self.named)
            self.assertEqual(args[4:], ("--filter", "label=io.4open.environment=lab",
                                        "--filter", "label=io.4open.instance=" + INSTANCE))
            return "\n".join(self.in_instance)
        if args[:2] == ("container", "inspect"):
            self.assertIn(args[2], self.named | self.in_instance)
            self.on_inspect()
            return json.dumps([self.info])
        if args[0] == "rm":
            self.removed.append(args)
            self.named.discard(args[-1])
            self.in_instance.discard(args[-1])
            return args[-1]
        self.fail(f"Unexpected Engine command: {args!r}")

    def probe(self, run=RUN):
        root = Path(self.stack.enter_context(tempfile.TemporaryDirectory()))
        return pilot.PilotProbe(root, self.node, run)

    def grant(self, probe, *steps):
        probe.fleet.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(probe.fleet)) as db, db:
            db.execute("CREATE TABLE IF NOT EXISTS Events(Id INTEGER PRIMARY KEY, Revision, Payload)")
            db.execute("DELETE FROM Events")
            for step in steps:
                issued = dict(Status="Issued", Issued=step, Revision=1, OperationId=self.created)
                db.execute("INSERT INTO Events(Revision,Payload) VALUES(1,?)", (json.dumps(issued),))

    def publish(self, probe):
        self.grant(probe, self.step)
        probe.owner.write_text(CID)
        self.named.add(CID)
        self.in_instance.add(CID)

    def interrupted(self):
        probe = self.probe()
        probe.started = True
        self.publish(probe)
        return probe

    def refuse_cleanup(self, probe):
        try:
            with self.assertRaises((ValueError, RuntimeError)):
                probe.cleanup()
        finally:
            self.assertEqual(self.removed, [])

    def test_isolated_identity_and_revisions_are_derived_from_the_signed_template(self):
        probe = self.probe()
        self.assertEqual((probe.instance, probe.service, probe.name), (INSTANCE, SERVICE, NAME))
        original = json.loads((self.node / "catalog.example.json").read_text())
        self.assertEqual(json.loads(probe.catalog.read_text()), dict(original, Instance=INSTANCE))
        text = (self.node / "smoke.yaml").read_text()
        self.assertEqual(probe.manifest.read_text(), text.replace("name: europe,", f"name: {INSTANCE},"))
        self.assertIn(f"name: {INSTANCE}, environment: lab, baseRevision: 1", probe.remove.read_text())
        self.assertTrue(probe.remove.read_text().endswith("  services: []\n"))
        self.assertNotIn("name: probe", probe.remove.read_text())

    def test_changed_catalog_template_or_instance_is_rejected(self):
        for invalid in ("", "europe", RUN.upper(), RUN + "a"):
            with self.subTest(run=invalid), self.assertRaises(ValueError):
                self.probe(invalid)
        path = self.node / "catalog.example.json"
        original = json.loads(path.read_text())
        for key, value in (("Instance", INSTANCE), ("Environment", "prod"), ("Nodes", ["node-b"]),
                           ("Network", "outside"), ("Image", "pause:latest"), ("PublishedPort", 8080)):
            catalog = deepcopy(original)
            target = catalog if key in catalog else catalog["Sets"]["smoke"]["probe"]
            target[key] = value
            path.write_text(json.dumps(catalog))
            with self.subTest(key=key), self.assertRaises(ValueError):
                self.probe()
        path.write_text(json.dumps(original))
        manifest = self.node / "smoke.yaml"
        manifest.write_text(manifest.read_text().replace("node-a", "node-b"))
        with self.assertRaises(ValueError):
            self.probe()
        self.assertEqual(self.removed, [])

    def test_wrong_local_image_or_preexisting_name_or_instance_blocks_startup(self):
        image = self.images[pilot.PAUSE]
        for key, value in (("RepoDigests", []), ("Os", "windows"), ("Architecture", "arm64"), ("Id", "a" * 64)):
            with self.subTest(key=key), patch.dict(image, {key: value}), self.assertRaises(ValueError):
                self.probe()
        for found in (self.named, self.in_instance):
            found.add(OTHER)
            with self.assertRaises(ValueError):
                self.probe()
            found.clear()
        self.assertEqual(self.removed, [])

    def test_cleanup_requires_exactly_one_candidate_and_a_matching_owner(self):
        probe = self.interrupted()
        self.named.add(OTHER)
        self.refuse_cleanup(probe)
        self.named.remove(OTHER)
        probe.owner.write_text(OTHER)
        self.refuse_cleanup(probe)
        probe.owner.write_text(CID)
        with self.assertRaises(ValueError):
            probe.inspect(OTHER)
        self.info["State"]["Running"] = False
        with self.assertRaises(ValueError):
            probe.inspect(CID)

    def test_cleanup_requires_one_issued_create_for_the_exact_target(self):
        probe = self.interrupted()
        for steps in ((), (self.step, self.step), (dict(self.step, Action="Remove"),),
                      (dict(self.step, Digest="F" * 64),), (dict(self.step, Digest="invalid"),)):
            self.grant(probe, *steps)
            self.refuse_cleanup(probe)
        for key in ("Environment", "Instance", "Node", "Name", "Type"):
            with self.subTest(key=key):
                self.grant(probe, dict(self.step, Target=dict(self.step["Target"], **{key: "other"})))
                self.refuse_cleanup(probe)

    def test_cleanup_rejects_relabelled_replaced_or_networked_containers(self):
        probe = self.interrupted()
        config, host = self.info["Config"], self.info["HostConfig"]
        for key in tuple(config["Labels"]):
            with self.subTest(label=key), patch.dict(config["Labels"], {key: "other"}):
                self.refuse_cleanup(probe)
        for part, key, value in ((self.info, "Id", OTHER), (self.info, "Name", "/other"),
                                 (self.info, "Image", "sha256:" + OTHER), (config, "Image", "pause:latest"),
                                 (self.info, "Mounts", [{}]), (host, "Privileged", True),
                                 (host, "NetworkMode", "bridge"), (host, "PortBindings", {"80/tcp": []}),
                                 (config, "ExposedPorts", {"80/tcp": {}})):
            with self.subTest(field=key), patch.dict(part, {key: value}):
                self.refuse_cleanup(probe)

    def test_cleanup_removes_only_the_full_verified_id_after_interrupted_create(self):
        probe = self.interrupted()
        self.assertEqual(probe.inspect(CID), CID)
        probe.cleanup()
        self.assertEqual(self.removed, [("rm", "--force", CID)])
        self.assertFalse(probe.candidates())

    def test_cleanup_rechecks_the_claim_after_engine_inspection(self):
        probe = self.interrupted()
        self.assertEqual(probe.inspect(CID), CID)
        self.on_inspect = probe.owner.unlink
        self.refuse_cleanup(probe)

    def test_a_symlink_with_matching_contents_is_not_ownership_evidence(self):
        probe = self.interrupted()
        other_file = self.node / "other.id"
        other_file.write_text(CID)
        probe.owner.unlink()
        probe.owner.symlink_to(other_file)
        self.refuse_cleanup(probe)

    def test_unstarted_create_before_the_first_claim_can_be_cleaned_up(self):
        probe = self.interrupted()
        probe.owner.unlink()
        self.info["State"] = dict(Running=False, Status="created")
        probe.cleanup()
        self.assertEqual(self.removed, [("rm", "--force", CID)])

    def test_running_container_must_already_have_a_claim_even_when_admin_disconnected(self):
        # DeploymentEngine records the claim before issuing the first start.
        probe = self.interrupted()
        probe.owner.unlink()
        self.refuse_cleanup(probe)

    def exercise(self, probe, mode):
        sessions = []

        @contextmanager
        def terminal(client, account, previous=None):
            sessions.append(previous)
            yield None, None, 123

        def apply(send, read, instance, image):
            self.assertEqual((instance, image), (INSTANCE, pilot.PAUSE))
            self.publish(probe)
            return self.created

        def verify(send, read, instance, operation, image):
            self.assertEqual((instance, operation, image), (INSTANCE, self.created, pilot.PAUSE))
            self.assertEqual(sessions, [None, 123])
            if mode == "before-inspection":
                self.named, self.in_instance = {OTHER}, {OTHER}
                self.info["Id"] = OTHER
                probe.owner.write_text(OTHER)
            elif mode == "missing-claim":
                probe.owner.unlink()
            return CID

        def remove(send, read, instance, image):
            self.assertEqual((instance, image), (INSTANCE, pilot.PAUSE))
            probe.owner.unlink()
            if mode == "lost-claim":
                raise ConnectionError("Removal was interrupted")
            if mode == "replacement":
                self.named, self.in_instance = {OTHER}, {OTHER}
                self.info["Id"] = OTHER
                probe.owner.write_text(OTHER)
                raise ConnectionError("The original probe is gone")
            self.named.clear()
            self.in_instance.clear()
            journal = probe.root / "journal-a/steps.db"
            journal.parent.mkdir()
            created = dict(OperationId=self.created, Outcome="Succeeded", Observed=dict(Id=CID))
            removed = dict(OperationId=self.removal, Outcome="Succeeded", Observed=None)
            if mode == "wrong-receipt":
                removed["OperationId"] = self.created
            with closing(sqlite3.connect(journal)) as db, db:
                db.execute("CREATE TABLE Deployments(Result TEXT)")
                db.executemany("INSERT INTO Deployments VALUES(?)", [(json.dumps(r),) for r in (created, removed)])
            return self.removal

        with patch.multiple(pilot, interactive=terminal, apply_probe=apply, verify_probe=verify,
                            remove_probe=remove), redirect_stdout(io.StringIO()):
            probe.exercise("console", {})

    def test_confirmed_create_and_remove_need_two_matching_receipts_and_no_direct_removal(self):
        probe = self.probe()
        self.exercise(probe, "success")
        self.assertFalse(probe.started)
        probe.cleanup()
        self.assertEqual(self.removed, [])
        self.assertFalse(probe.owner.exists())
        self.assertFalse(probe.candidates())
        with self.assertRaises(RuntimeError):
            self.exercise(self.probe(), "wrong-receipt")

    def test_candidate_appearing_before_approval_is_never_a_cleanup_target(self):
        probe = self.probe()
        self.in_instance.add(OTHER)
        with self.assertRaises(ValueError):
            self.exercise(probe, "success")
        probe.cleanup()
        self.assertEqual(self.in_instance, {OTHER})
        self.assertEqual(self.removed, [])

    def test_lost_claim_during_remove_does_not_authorize_direct_cleanup(self):
        probe = self.probe()
        with self.assertRaises(ConnectionError):
            self.exercise(probe, "lost-claim")
        self.refuse_cleanup(probe)

    def test_another_container_cannot_inherit_the_verified_identity_during_remove(self):
        probe = self.probe()
        with self.assertRaises(ConnectionError):
            self.exercise(probe, "replacement")
        self.refuse_cleanup(probe)

    def test_receipt_identity_is_binding_even_before_first_engine_inspection(self):
        probe = self.probe()
        with self.assertRaises(ValueError):
            self.exercise(probe, "before-inspection")
        self.refuse_cleanup(probe)

    def test_missing_claim_at_first_inspection_cannot_downgrade_to_interrupted_create(self):
        probe = self.probe()
        with self.assertRaises(ValueError):
            self.exercise(probe, "missing-claim")
        self.refuse_cleanup(probe)


if __name__ == "__main__":
    unittest.main()
