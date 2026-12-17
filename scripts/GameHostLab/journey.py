"""Disposable PostgreSQL world for the two-player Game Host exercise."""
import json
import os
import re
import secrets
import subprocess

from lab_images import CLI, POSTGRES, runtime_image
from run import accepted_sample, await_evidence, create, docker, logs


DATABASE = "fouropen_lab"


class Journey:
    """Only host A receives the local socket and the temporary DML password."""
    def __init__(self, root, build, run_id, containers, *, seed=True, offline=False):
        self.build = build
        self.containers = containers
        self.reporter = root / "a/checkpoints/reporter.json"
        self.admin = secrets.token_hex(24)
        self.directory = root / "pg"
        self.directory.mkdir()
        # The postgres UID in Docker differs from the runner. The parent stays 0700.
        self.directory.chmod(0o777)
        credentials = root / "journey"
        credentials.mkdir(mode=0o700)
        password = secrets.token_hex(24)
        (credentials / "password").write_text(password)
        secret = root / "bootstrap"
        secret.write_text(self.admin)
        secret.chmod(0o444)  # only this file, under a private parent, is mounted by the DB
        options = ["--network", "none", "--read-only", "--tmpfs", "/var/run/postgresql", "--tmpfs", "/tmp",
                   "--env", "POSTGRES_DB=" + DATABASE, "--env", "POSTGRES_PASSWORD_FILE=/private/bootstrap",
                   "--env", "POSTGRES_INITDB_ARGS=--auth-local=scram-sha-256 --auth-host=scram-sha-256",
                   "--mount", f"type=bind,source={secret},target=/private/bootstrap,readonly",
                   "--mount", f"type=bind,source={self.directory},target=/pg"]
        self.pg = create(root, run_id, containers, "database", runtime_image(POSTGRES, offline=offline), options,
                         ["-c", "listen_addresses=", "-c", "unix_socket_directories=/var/run/postgresql,/pg"])
        docker("start", self.pg)
        await_evidence(self.ready, "The private PostgreSQL instance did not start", seconds=35)
        if seed:
            self.sql("001_local.sql")
            self.sql("journey.sql", password)
        self.host_mounts = ["--mount", f"type=bind,source={self.directory},target=/pg,readonly",
                            "--mount", f"type=bind,source={credentials},target=/journey,readonly"]

    def ready(self):
        # The temporary server in the official entrypoint is not the final postmaster.
        if not (self.directory / ".s.PGSQL.5432").is_socket():
            return False
        return subprocess.run([*CLI, "exec", self.pg, "sh", "-ec",
                               'test "$(cat /proc/1/comm)" = postgres && pg_isready -q -U postgres -d ' + DATABASE],
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5).returncode == 0

    def sql(self, script, password=None):
        env = dict(os.environ, PGPASSWORD=self.admin)
        options = ["--env", "PGPASSWORD"]
        if password is not None:
            options.extend(["--env", "FOUROPEN_LAB_PASSWORD"])
            env["FOUROPEN_LAB_PASSWORD"] = password
        result = subprocess.run([*CLI, "exec", "-i", *options, self.pg, "psql", "-XqAt", "-v", "ON_ERROR_STOP=1",
                                 "-U", "postgres", "-d", DATABASE], env=env, input=(self.build / script).read_bytes(),
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30)
        if result.returncode:
            # Do not log SQL containing a password or any shell environment.
            detail = "" if password is not None else result.stderr.decode(errors="replace")[-512:]
            raise RuntimeError(f"Database check failed in {script}. {detail}")
        return result.stdout.strip()

    def projection(self):
        result = self.sql("journey_verify.sql")
        if not re.fullmatch(b"[0-9a-f]{64}", result):
            raise RuntimeError("Expected one validated database fingerprint")
        return result

    def snapshot(self):
        return re.findall(r"^Journey (committed|recovered) ([A-F0-9]{64})$",
                          logs(self.containers["host-a"]), flags=re.MULTILINE)

    def capture(self):
        self.initial = self.projection()
        proof = self.snapshot()
        if len(proof) != 1 or proof[0][0] != "committed":
            raise RuntimeError("Host A did not commit the journey exactly once")
        self.hash = proof[0][1]
        print("Journey committed. Two characters, four moves, one trade and one quest checked in PostgreSQL.", flush=True)

    def fresh_sample(self):
        # Start observing only after restart confirmation. Require new reports
        # rather than accepting a still-valid pre-restart estimate.
        def latest():
            return accepted_sample(logs(self.containers["population"]), "a")

        # The previous host persists the sequence before transmitting. Require
        # both clocks to advance past the checkpoint, including in-flight data.
        before = latest()
        data = json.loads(self.reporter.read_bytes())["Data"]
        sequence = max(data["Reporter"]["Sequence"], before[0])
        step = max(data["Step"], before[1])
        if data["Reporter"]["Sequence"] < 1 or data["ActiveMainPlayers"] != 2:
            raise RuntimeError("The reporter did not preserve the two-player checkpoint")

        def advanced():
            current, tick, count = latest()
            return current > sequence and tick > step and count == 2
        await_evidence(advanced, "No new sample from the recovered host", seconds=12)
        print("Population accepted a new two-player measurement beyond the restored checkpoint.", flush=True)

    def recover_database(self):
        # Only the disposable PostgreSQL container created by this instance.
        original = docker("inspect", "-f", "{{.State.StartedAt}}", self.pg)
        docker("restart", "--signal", "SIGKILL", self.pg)
        await_evidence(self.ready, "The private database failed to recover", seconds=35)
        if (original == docker("inspect", "-f", "{{.State.StartedAt}}", self.pg)
                or "automatic recovery in progress" not in logs(self.pg) or self.projection() != self.initial):
            raise RuntimeError("The test did not observe a matching PostgreSQL crash recovery")
        print("PostgreSQL WAL recovery after SIGKILL verified before the host restart.", flush=True)

    def verify(self, restarted):
        expected = [("committed", self.hash)]
        if restarted:
            expected.append(("recovered", self.hash))
        if self.snapshot() != expected or self.projection() != self.initial:
            raise RuntimeError("The recovered movement state or database projection changed")
        print("PostgreSQL and movement fingerprints match. No replayed writes or effects.", flush=True)
