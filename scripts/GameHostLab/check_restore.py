"""Restore a quiesced 4Open lab database to an independent, empty PostgreSQL cluster."""
import argparse
from contextlib import contextmanager
from hashlib import sha256
import os
from pathlib import Path
import re
import secrets
import subprocess
import tempfile
from time import monotonic
from uuid import UUID

from journey import DATABASE, Journey
from journey_probe import add_options, prepare, query
from lab_images import CLI, LabImageError, runtime_image
from run import HERE, await_evidence, docker, issue, simulation, start


class ArchiveFailure(RuntimeError):
    """The database tool could not produce or restore the lab archive."""


class TruncatedArchive(ArchiveFailure):
    """pg_restore itself reached a read error, independent of the Docker client."""


class RestoreMismatch(RuntimeError):
    """The contents or access rights differ from the quiesced source."""


def archive_command(db, data=None, expected=None):
    # Only an in-memory archive made in this process is ever fed to pg_restore.
    # No TTY, text decoding, trimming or merging stderr into the binary stream.
    command = [*CLI, "exec", "-i", "--env", "PGPASSWORD", "--env", "LC_ALL=C", db.pg]
    if data is None:
        if expected is not None:
            raise RuntimeError("The private lab archive is missing")
        command.extend(["pg_dump", "-Fc", "--no-owner"])
    else:
        if not data.startswith(b"PGDMP") or sha256(data).hexdigest() != expected:
            raise RuntimeError("The private lab archive is missing or damaged")
        command.extend(["pg_restore", "--single-transaction", "--exit-on-error", "--no-owner"])
    command.extend(["-U", "postgres", "-d", DATABASE])
    result = subprocess.run(command, input=data, capture_output=True, timeout=60,
                            env=dict(os.environ, PGPASSWORD=db.admin))
    if result.returncode and data is not None and re.search(
            rb"^pg_restore: error: (could not read from input file|unexpected end of file)", result.stderr, re.MULTILINE):
        raise TruncatedArchive("pg_restore could not read the complete lab archive")
    if result.returncode or (data is None and not result.stdout.startswith(b"PGDMP")):
        raise ArchiveFailure("The PostgreSQL archive operation failed")
    return result.stdout


def require_empty(db):
    if query(db, """SELECT count(*) FROM pg_namespace
                    WHERE nspname NOT IN ('pg_catalog', 'information_schema', 'public')
                    AND nspname NOT LIKE 'pg_%';""") != "0":
        raise RuntimeError("The target already contains application schemas")


def restore(db, root, data, digest, *, truncated=False):
    require_empty(db)
    # pg_dump contains the role's ACLs and RLS policy, but no cluster-level role
    # or login secret. Keep it disabled through the transactional restore.
    query(db, "CREATE ROLE four_open_lab NOLOGIN;")
    if truncated:
        # Deliberately pass the hash of an incomplete archive, so this also
        # exercises pg_restore itself, beyond the transport checksum.
        partial = data[:len(data) * 9 // 10]
        try:
            archive_command(db, partial, sha256(partial).hexdigest())
        except TruncatedArchive:
            require_empty(db)
            if query(db, "SELECT rolcanlogin FROM pg_roles WHERE rolname='four_open_lab';") != "f":
                raise RuntimeError("A failed restore enabled the game role")
        else:
            raise RuntimeError("The truncated lab backup was accepted")
        print("Truncated archive refused. No application schemas left in the empty target.", flush=True)
    archive_command(db, data, digest)
    password = (root / "journey/password").read_text()
    result = subprocess.run([*CLI, "exec", "-i", "--env", "PGPASSWORD", "--env", "LAB_PASSWORD", db.pg,
                             "psql", "-XqAt", "-v", "ON_ERROR_STOP=1", "-U", "postgres", "-d", DATABASE],
                            capture_output=True, text=True, timeout=10,
                            env=dict(os.environ, PGPASSWORD=db.admin, LAB_PASSWORD=password),
                            input=r"""\getenv new_password LAB_PASSWORD
BEGIN;
REVOKE ALL ON DATABASE fouropen_lab FROM PUBLIC;
GRANT CONNECT ON DATABASE fouropen_lab TO four_open_lab;
ALTER ROLE four_open_lab LOGIN PASSWORD :'new_password';
COMMIT;
""")
    if result.returncode:
        raise RuntimeError("Could not enable the new, limited lab role")


def fingerprint(db, filename):
    value = query(db, (HERE / filename).read_text(encoding="utf-8"))
    if not re.fullmatch("[0-9a-f]{64}", value):
        raise RuntimeError(f"Expected a single SHA-256 digest from {filename}")
    return value


def logical_state(db):
    return fingerprint(db, "restore_verify.sql"), fingerprint(db, "restore_access.sql")


@contextmanager
def cluster(root, build, *, seed, offline):
    root.mkdir(mode=0o700)
    (root / "a/service").mkdir(mode=0o700, parents=True)
    run_id = secrets.token_hex(8)
    containers = {}
    try:
        db = Journey(root, build, run_id, containers, seed=seed, offline=offline)
        identifier = query(db, "SELECT system_identifier FROM pg_control_system();")
        if not re.fullmatch("[1-9][0-9]+", identifier):
            raise RuntimeError("Missing PostgreSQL cluster identity")
        yield db, run_id, identifier
    finally:
        if containers:
            docker("rm", "--force", "--volumes", *reversed(containers.values()))


def run_host(db, root, run_id, image, standalone, previous=None):
    issue(root, db.build, image, run_id, db.containers, standalone)
    pin = (root / "keys/agent-a/host-a.sha256").read_text()
    if not re.fullmatch("[A-F0-9]{64}", pin) or (previous and pin == previous[0]):
        raise RuntimeError("Expected a freshly issued host certificate")
    host = start(root, db.build, image, run_id, db.containers, "host", "a", db.host_mounts,
                 standalone=standalone)
    await_evidence((root / "a/service/ready.json").is_file, "The host did not become ready", seconds=25)
    process, step = simulation(root, "a")
    if not UUID(process).int or (previous and process == previous[1]):
        raise RuntimeError("Expected a new host process")

    def advanced():
        current, tick = simulation(root, "a")
        return current == process and tick > step

    await_evidence(advanced, "The host did not advance after opening its database")
    ready = monotonic()
    docker("stop", "--time", "12", host, timeout=16)
    if docker("wait", host, timeout=5) != "0":
        raise RuntimeError("The host did not shut down cleanly")
    await_evidence(lambda: query(db, "SELECT count(*) FROM pg_stat_activity WHERE usename='four_open_lab';") == "0",
                   "A writer is still connected")
    return (pin, process), ready


def verify_restored(db, state):
    proof = db.projection()
    if logical_state(db) != state:
        raise RestoreMismatch("Restored data or privileges differ from the original")
    return proof


def exercise_faults(root, build, archive, digest, state, offline):
    # This third cluster never receives a host. Mutate only this scratch copy,
    # without weakening or editing the archive or the accepted evidence.
    with cluster(root, build, seed=False, offline=offline) as (db, _, _):
        restore(db, root, archive, digest, truncated=True)
        proof = verify_restored(db, state)
        query(db, """BEGIN;
            SET LOCAL ROLE four_open_lab;
            DO $test$
            BEGIN
                PERFORM 1 FROM runtime.authority FOR SHARE;
                IF NOT FOUND THEN RAISE EXCEPTION 'Missing authority row'; END IF;
                BEGIN
                    UPDATE runtime.authority SET world_id = world_id;
                    RAISE EXCEPTION 'The game role could rewrite authority';
                EXCEPTION WHEN insufficient_privilege THEN NULL;
                END;
            END $test$;
            ROLLBACK;""")
        query(db, "GRANT DELETE ON game.players TO four_open_lab;")
        try:
            verify_restored(db, state)
        except RestoreMismatch:
            data, grants = logical_state(db)
            if data != state[0] or grants == state[1] or db.projection() != proof:
                raise RuntimeError("Expected only the access fingerprint to change")
        else:
            raise RuntimeError("The database with an extra privilege was accepted")
        query(db, "REVOKE DELETE ON game.players FROM four_open_lab;")
        if verify_restored(db, state) != proof:
            raise RuntimeError("The access test changed the game state")
        print("Authority lock allowed, rewrite denied. Extra player DELETE grant detected.", flush=True)
        query(db, """BEGIN;
            UPDATE runtime.events SET operation_id = '10000000-0000-4000-8000-000000000099' WHERE version = 4;
            UPDATE operations.receipts SET operation_id = '10000000-0000-4000-8000-000000000099'
              WHERE kind = 'move' AND stream_version = 4;
            COMMIT;""")
        if query(db, """SELECT (SELECT count(*) FROM operations.receipts),
                               (SELECT count(*) FROM runtime.events);""") != "6|7":
            raise RuntimeError("The operation ID check changed the row counts")
        try:
            verify_restored(db, state)
        except RuntimeError as error:
            if "query returned no rows" not in str(error):
                raise
        else:
            raise RuntimeError("A substituted receipt ID was accepted")
        if logical_state(db)[0] == state[0]:
            raise RuntimeError("The logical checksum missed the substituted receipt ID")
        print("Substituted operation ID detected despite unchanged receipt and event counts.", flush=True)
        query(db, """BEGIN;
            DELETE FROM runtime.events WHERE version = 4;
            DELETE FROM operations.receipts WHERE kind = 'move' AND stream_version = 4;
            COMMIT;""")
        if query(db, """SELECT (SELECT count(*) FROM operations.receipts),
                               (SELECT count(*) FROM runtime.events);""") != "5|6":
            raise RuntimeError("Failed to remove exactly one lab receipt and its event")
        try:
            verify_restored(db, state)
        except RuntimeError as error:
            if "Unexpected row count in runtime.events" not in str(error):
                raise
        else:
            raise RuntimeError("An incomplete movement history was accepted")
        if logical_state(db)[0] == state[0]:
            raise RuntimeError("The logical checksum missed the absent movement")
        print("Missing movement and receipt detected before any host could start.", flush=True)


def exercise(root, build, standalone, faults, offline):
    image = runtime_image(offline=offline)
    with cluster(root / "source", build, seed=True, offline=offline) as (source, run_id, origin):
        identity, _ = run_host(source, root / "source", run_id, image, standalone)
        source.capture()
        state = logical_state(source)
        last = query(source, "SELECT max(committed_at) AT TIME ZONE 'UTC' FROM operations.receipts;")
        started = monotonic()
        archive = archive_command(source)
        digest = sha256(archive).hexdigest()
        print(f"Dumped {len(archive)} bytes in {monotonic() - started:.2f}s. SHA-256 {digest}.", flush=True)
        if source.projection() != source.initial or logical_state(source) != state:
            raise RuntimeError("Source changed during backup")
        print(f"Last receipt timestamp {last} UTC. Source cluster {origin}.", flush=True)

    # No overlapping authorities. Remove the original host, PG container and
    # database volume before provisioning the replacement. No files are shared.
    started = monotonic()
    with cluster(root / "target", build, seed=False, offline=offline) as (target, run_id, replacement):
        if origin == replacement:
            raise RuntimeError("Expected a different PostgreSQL cluster")
        restore(target, root / "target", archive, digest)
        before = verify_restored(target, state)
        print(f"Restored to empty cluster {replacement}. Logical data and grants match.", flush=True)
        _, ready = run_host(target, root / "target", run_id, image, standalone, identity)
        if target.snapshot() != [("recovered", source.hash)]:
            raise RuntimeError("The new host did not recover exactly the committed movement state")
        if target.projection() != before or logical_state(target) != state:
            raise RuntimeError("The new host rewrote rows or altered the restored state")
        print(f"Restore passed. New cluster creation to running simulation {ready - started:.2f}s. "
              "New certificate and process, original authority, movement and receipts, no repeated effects.", flush=True)
    if faults:
        exercise_faults(root / "faults", build, archive, digest, state, offline)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--faults", action="store_true", help="Also test an incomplete archive, grants and missing rows")
    add_options(parser)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="fop-restore-") as directory:
        root = Path(directory)
        build = prepare(parser, root, args.standalone, args.offline)
        exercise(root, build, bool(args.standalone), args.faults, args.offline)


if __name__ == "__main__":
    try:
        main()
    except LabImageError as error:
        raise SystemExit(str(error)) from None
