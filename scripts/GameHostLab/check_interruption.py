"""Interrupt a disposable game host inside an actual PostgreSQL transaction, outside management."""
import argparse
from contextlib import contextmanager
import os
from pathlib import Path
import re
import secrets
import subprocess
import tempfile

from journey import Journey
from journey_probe import add_options, prepare, psql, query
from lab_images import LabImageError, runtime_image
from run import HERE, await_evidence, docker, issue, logs, start


# Each stage starts with a new isolated DB and one actor. The target is a fixed
# statement inside GameStore. No trigger or entry point is added to the server.
STAGES = {
    "movement": "AFTER INSERT ON runtime.events FOR EACH ROW WHEN (NEW.version = 3)",
    "trade": "AFTER INSERT ON operations.outbox FOR EACH ROW",
    "quest": "AFTER INSERT ON game.mail FOR EACH ROW",
    "delivery": "AFTER INSERT ON game.notifications FOR EACH ROW",
    "ack": "AFTER UPDATE ON operations.outbox FOR EACH ROW WHEN (NEW.delivered)",
}
LOCK = "45004, 17"


def locks(db):
    # The two-int advisory key has objsubid=2. The normal store also uses
    # advisory locks, so counting all waiters would not prove the crash point.
    return query(db, """
        SELECT count(*) FILTER (WHERE granted AND usename='postgres'),
               count(*) FILTER (WHERE NOT granted AND usename='four_open_lab')
          FROM pg_locks JOIN pg_stat_activity USING(pid)
         WHERE locktype='advisory' AND classid=45004 AND objid=17 AND objsubid=2
           AND datname=current_database();
        """)


def waiter(db):
    # AFTER triggers have already written in this transaction. Keep the
    # PostgreSQL session and transaction IDs across SIGKILL so a command
    # timeout followed by an unrelated host exit cannot satisfy this probe.
    identity = query(db, """
        SELECT pid, backend_xid FROM pg_locks JOIN pg_stat_activity USING(pid)
         WHERE locktype='advisory' AND classid=45004 AND objid=17 AND objsubid=2
           AND datname=current_database() AND usename='four_open_lab' AND NOT granted;
        """)
    if not re.fullmatch(r"[1-9][0-9]*\|[1-9][0-9]*", identity):
        raise RuntimeError("Missing or ambiguous blocked game transaction")
    return identity


@contextmanager
def barrier(db, stage):
    query(db, f"""
        CREATE FUNCTION runtime.block_lab() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            PERFORM pg_advisory_xact_lock({LOCK});
            RETURN NEW;
        END $$;
        CREATE TRIGGER hold_lab {STAGES[stage]} EXECUTE FUNCTION runtime.block_lab();
        """)
    # Keep one connection open. No timing-based sleep decides when to kill the
    # host. PostgreSQL must show the exact waiter belonging to the game role.
    with subprocess.Popen(psql(db), env=dict(os.environ, PGPASSWORD=db.admin),
                          stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE) as gate:
        try:
            gate.stdin.write(f"SELECT pg_advisory_lock({LOCK});\n".encode("ascii"))
            gate.stdin.flush()
            await_evidence(lambda: locks(db) == "1|0", "Could not arm the PostgreSQL gate")
            yield
        finally:
            gate.stdin.close()
            try:
                gate.wait(timeout=5)
            except subprocess.TimeoutExpired:
                gate.kill()
                gate.wait()
                raise
    if gate.returncode:
        raise RuntimeError("Unable to release the PostgreSQL gate")


def verify(db, stage):
    result = query(db, (HERE / "interruption_verify.sql").read_text(encoding="utf-8"), "-v", "stage=" + stage)
    if not re.fullmatch("[0-9a-f]{64}", result):
        raise RuntimeError("Missing or invalid fingerprint of the last committed state")
    return result


def exercise(root, build, standalone, stage, offline):
    run_id = secrets.token_hex(8)
    containers = {}
    ready = root / "a/service/ready.json"
    ready.parent.mkdir(parents=True, mode=0o700)
    try:
        image = runtime_image(offline=offline)
        db = Journey(root, build, run_id, containers, offline=offline)
        issue(root, build, image, run_id, containers, standalone)
        with barrier(db, stage):
            target = start(root, build, image, run_id, containers, "host", "a", db.host_mounts,
                           standalone=standalone)
            await_evidence(lambda: locks(db) == "1|1", f"Host never reached the {stage} write", seconds=22)
            if ready.exists():
                raise RuntimeError("An incomplete host advertised readiness")
            transaction = waiter(db)
            docker("kill", "--signal", "SIGKILL", target, timeout=5)
            if docker("wait", target, timeout=10) != "137":
                raise RuntimeError("The host did not exit on SIGKILL")
            if waiter(db) != transaction:
                raise RuntimeError("The original transaction stopped waiting before the host exited")

        def disconnected():
            return query(db, "SELECT count(*) FROM pg_stat_activity WHERE usename='four_open_lab';") == "0"

        await_evidence(disconnected, "The original database session was not closed")
        if locks(db) != "0|0":
            raise RuntimeError("An advisory lock remained after disconnect")
        query(db, "DROP FUNCTION runtime.block_lab() CASCADE;")
        expected = verify(db, stage)
        # Reopen the same host without the test barrier. The demonstration does
        # not have a durable instruction to continue any partially executed series.
        docker("start", target)
        status = docker("wait", target, timeout=25)
        reason = ("Missing or inconsistent lab checkpoint, transfer or reward."
                  if stage in ("delivery", "ack") else "Unexpected or partially committed lab journey.")
        if status == "0" or ready.exists() or reason not in logs(target):
            raise RuntimeError("A partial journey was not explicitly rejected at startup")
        if verify(db, stage) != expected:
            raise RuntimeError("A rejected startup modified the durable state")
        print(f"{stage} passed. SIGKILL at blocked write, transaction rolled back, incomplete start refused, "
              "committed rows unchanged.", flush=True)
    finally:
        if containers:
            docker("rm", "--force", "--volumes", *reversed(containers.values()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    add_options(parser)
    parser.add_argument("--stage", choices=list(STAGES), help="Default runs all stages against separate databases")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="fop-cut-") as directory:
        root = Path(directory)
        build = prepare(parser, root, args.standalone, args.offline)
        for stage in ([args.stage] if args.stage else STAGES):
            (root / stage).mkdir(mode=0o700)
            exercise(root / stage, build, bool(args.standalone), stage, args.offline)


if __name__ == "__main__":
    try:
        main()
    except LabImageError as error:
        raise SystemExit(str(error)) from None
