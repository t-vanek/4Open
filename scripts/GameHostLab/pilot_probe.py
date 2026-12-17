"""Opt-in real Create/Remove test of one pinned, disconnected workload in the signed v1 pilot."""
from contextlib import closing
from hashlib import sha256
import json
from pathlib import Path
import re
import sqlite3
import time

from lab_images import RUNTIME
from run import await_evidence, create, docker, runtime_arguments
from smoke_terminal import apply_probe, remove_probe, verify_probe
from terminal import interactive


PAUSE = "registry.k8s.io/pause@sha256:ee6521f290b2168b6e0935a181d4cff9be1ac3f505666ef0e3c98fae8199917a"


def read_rows(db, query):
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=3)) as connection:
        return [json.loads(row[0]) for row in connection.execute(query)]


def local_image(reference):
    data = json.loads(docker("image", "inspect", reference))[0]
    if (reference not in data["RepoDigests"] or not re.fullmatch("sha256:[0-9a-f]{64}", data["Id"])
            or data["Architecture"] != "amd64" or data["Os"] != "linux"):
        raise ValueError("The exact local Linux image must be available before the smoke test")
    return data["Id"]


class PilotProbe:
    def __init__(self, root, node, run_id):
        if not re.fullmatch("[0-9a-f]{16}", run_id):
            raise ValueError("Invalid run ID")
        self.root, self.run_id = root, run_id
        self.instance = "smoke-" + run_id
        identity = {"Environment": "lab", "Instance": self.instance, "Name": "probe"}
        self.service = sha256(json.dumps(identity, separators=(",", ":")).encode()).hexdigest().upper()
        self.name = "4open-" + self.service[:20].lower()
        self.directory = root / "ownership"
        self.owner = self.directory / "probe.id"
        self.directory.mkdir(mode=0o700)
        self.catalog = root / "smoke.json"
        self.manifest = root / "smoke.yaml"
        self.remove = root / "remove.yaml"
        self.fleet = root / "authority/fleet/fleet.db"
        self.started = False
        self.claimed = None
        original = json.loads((node / "catalog.example.json").read_bytes())
        allowed = {"Environment": "lab", "Instance": "europe", "ConnectionRef": "game-database",
                   "Sets": {"smoke": {"probe": {"Type": "Patch", "Nodes": ["node-a"], "Image": PAUSE}}}}
        if original != allowed:
            raise ValueError("Expected just the signed, port-free and volume-free probe")
        self.catalog.write_text(json.dumps(dict(allowed, Instance=self.instance)))
        text = (node / "smoke.yaml").read_text(encoding="utf-8")
        if (text != (Path(__file__).resolve().parents[2] / "deploy/distributed/smoke.yaml").read_text(encoding="utf-8")
                or text.count("name: europe,") != 1 or text.count("baseRevision: 0") != 1
                or text.count("  services:\n") != 1):
            raise ValueError("The pilot differs from the local smoke template")
        installed = text.replace("name: europe,", f"name: {self.instance},")
        self.manifest.write_text(installed)
        self.remove.write_text(installed.split("  services:\n")[0].replace("baseRevision: 0", "baseRevision: 1")
                               + "  services: []\n")
        local_image(RUNTIME)
        self.image = local_image(PAUSE)
        if self.candidates():
            raise ValueError("The disposable name or instance is already in use")

    def candidates(self):
        def find(*filters):
            return set(docker("ps", "--all", "--quiet", "--no-trunc", *filters).splitlines())
        return (find("--filter", "label=io.4open.environment=lab",
                     "--filter", "label=io.4open.instance=" + self.instance)
                | find("--filter", "name=^/" + self.name + "$"))

    def helpers(self, runtime, base_image, containers, observer):
        """Use only the two signed Docker adapters, with the same split as compose.yaml."""
        control = self.root / "control-a"
        engine = Path("/var/run/docker.sock")
        for role, mode, directory, path, leaf in (
                ("observer", "CONTROL_OBSERVE_SERVICES", observer, "/run/4open-observer", "patch.sock"),
                ("controller", "CONTROL_AGENT", control, "/run/4open", "control.sock")):
            directory.mkdir(mode=0o700)
            options = [*runtime_arguments(self.root / "helper", "none"), "--env-file", runtime / "helper.env",
                       "-e", mode + "=1", "--group-add", str(engine.stat().st_gid),
                       "--mount", f"type=bind,source={engine},target=/var/run/docker.sock,readonly",
                       "-v", f"{directory}:{path}", "-v", f"{runtime}/catalog:/catalog:ro",
                       "-v", f"{self.directory}:/ownership" + (":ro" if role == "observer" else "")]
            helper = create(self.root, self.run_id, containers, role, base_image, options,
                            ["/opt/dotnet/dotnet", "FourOpen.Orchestrator.Docker.dll"])
            docker("start", helper)
            await_evidence((directory / leaf).is_socket, f"Could not start the signed {role}", seconds=15)
        return ["-v", f"{control}:/run/4open:ro"]

    def grant(self):
        issued = read_rows(self.fleet, "SELECT Payload FROM Events WHERE Revision=1 ORDER BY Id")
        steps = [job["Issued"] for job in issued if job["Status"] == "Issued"]
        if len(steps) != 1 or steps[0]["Action"] != "Create":
            raise ValueError("The lab did not authorize one creation")
        target = steps[0]["Target"]
        if ((target["Environment"], target["Instance"], target["Node"], target["Name"], target["Type"])
                != ("lab", self.instance, "node-a", "probe", "Patch")):
            raise ValueError("Unexpected pilot assignment")
        return steps[0]

    def inspect(self, expected=None):
        ids = self.candidates()
        if len(ids) != 1:
            raise ValueError("Expected exactly one probe")
        cid = ids.pop()
        step = self.grant()
        if (not re.fullmatch("[0-9a-f]{64}", cid) or not re.fullmatch("[A-F0-9]{64}", step["Digest"])
                or expected is not None and expected != cid):
            raise ValueError("Pilot ownership has changed")
        self._confirm_claim(cid, expected is not None)
        details = json.loads(docker("container", "inspect", cid))[0]
        labels = {"environment": "lab", "instance": self.instance, "name": "probe", "node": "node-a",
                  "service": self.service, "revision": "1", "digest": step["Digest"]}
        config, host = details["Config"], details["HostConfig"]
        if (details["Id"] != cid or details["Name"] != "/" + self.name or details["Image"] != self.image
                or config["Image"] != PAUSE or host["NetworkMode"] != "none" or host["Privileged"] is not False
                or details["Mounts"] or host["PortBindings"] or config.get("ExposedPorts")
                or any(config["Labels"].get("io.4open." + k) != v for k, v in labels.items())
                or expected is not None and details["State"]["Running"] is not True):
            raise ValueError("Unexpected probe identity or configuration")
        self._confirm_claim(cid, expected is not None)
        if self.claimed is None and (details["State"].get("Status") != "created" or details["State"]["Running"] is not False):
            raise ValueError("A started probe requires its owner record")
        return cid

    def _confirm_claim(self, cid, required=False):
        # A missing claim is tolerable only between Create and the first ownership
        # write. Once observed, an ownership change rules out emergency cleanup.
        if self.owner.is_symlink() or self.claimed not in (None, cid):
            raise ValueError("Pilot ownership changed")
        if self.owner.exists():
            if not self.owner.is_file() or self.owner.read_text() != cid:
                raise ValueError("Unexpected pilot claim")
            self.claimed = cid
        elif required or self.claimed is not None:
            raise ValueError("The pilot lost its claim")

    def exercise(self, client, account):
        with interactive(client, account) as (send, read, otp_step):
            if self.candidates() or local_image(PAUSE) != self.image:
                raise ValueError("The deployment environment changed")
            self.started = True
            created = apply_probe(send, read, self.instance, PAUSE)
        print("Signed pilot requested one Create through Admin. Reopening with a new MFA code.", flush=True)
        with interactive(client, account, previous=otp_step) as (send, read, _):
            cid = verify_probe(send, read, self.instance, created, PAUSE)
            # The signed pilot's receipt fixes the identity even if the first
            # independent Engine inspection fails part way through.
            self.claimed = cid
            self.inspect(cid)
            print("Probe running on node-a. Engine ID, approval, Agent ownership and Admin history agree.", flush=True)
            removed = remove_probe(send, read, self.instance, PAUSE)
        rows = read_rows(self.root / "journal-a/steps.db", "SELECT Result FROM Deployments ORDER BY rowid")
        if (self.candidates() or self.owner.exists() or len(rows) != 2 or
                [row["OperationId"] for row in rows] != [created, removed]
                or any(row["Outcome"] != "Succeeded" for row in rows)
                or rows[0]["Observed"]["Id"] != cid or rows[1]["Observed"] is not None):
            raise RuntimeError("The Agent journal or actual state did not match the two approvals")
        self.started = False
        print("Confirmed removal through node-a. Two receipts, no remaining probe and no ownership claim.", flush=True)

    def cleanup(self):
        # A create can race a broken connection. After the helpers exit, clean
        # only an exact match for our unique name, issued digest and local image.
        if self.started:
            for _ in range(5):
                if self.candidates():
                    docker("rm", "--force", self.inspect())
                    break
                time.sleep(0.2)
            if self.candidates():
                raise RuntimeError("The isolated smoke instance did not become empty")
