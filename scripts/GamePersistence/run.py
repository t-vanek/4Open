"""Run P3 against a disposable local PostgreSQL. Never accepts an existing database or credentials."""
import argparse
from collections import Counter
import os
import re
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
STORE = ROOT / "Servers" / "FourOpen.Game.Persistence"
TESTS = ROOT / "Servers" / "FourOpen.Game.Persistence.Tests"
IMAGE = "postgres:17-alpine"
DATABASE = "fouropen_lab"
RESTART = ("RestartTests.", "RestartEconomyTests.")
SUITES = ("AuthorityTests.", "EconomyTests.", "MovementJournalTests.", "MovementWriterTests.",
          "MigrationRoundtripTests.", "GeneratedMappingTests.", "RegionRecoveryTests.",
          "PopulationTimelineTests.", "OutboxTests.", *RESTART)


def run(*args, **kwargs):
    return subprocess.run(args, check=True, text=True, **kwargs)


def ready(container):
    for _ in range(120):
        # The entrypoint first runs a temporary server. Wait for the final postmaster as PID 1.
        check = subprocess.run(
            ["docker", "exec", container, "sh", "-ec",
             'test "$(cat /proc/1/comm)" = postgres && pg_isready -q -U postgres -d fouropen_lab'],
            stderr=subprocess.DEVNULL)
        if check.returncode == 0:
            return
        time.sleep(0.25)
    raise RuntimeError("The isolated PostgreSQL server did not start.")


def exercise(args, root):
    name = "fouropen-p3-" + secrets.token_hex(8)
    password = secrets.token_hex(24)
    env = dict(os.environ, POSTGRES_DB=DATABASE, POSTGRES_PASSWORD=secrets.token_hex(24),
               FOUROPEN_LAB_PASSWORD=password)
    env["PGPASSWORD"] = env["POSTGRES_PASSWORD"]
    # On a local Linux Docker daemon only a private Unix socket is shared. Docker Desktop
    # on other platforms uses a random loopback port with a new password on every run.
    tcp = args.loopback or not sys.platform.startswith("linux")
    if tcp:
        network = ["--publish", "127.0.0.1::5432"]
        settings = []
    else:
        directory = root / "pg"
        directory.mkdir()
        directory.chmod(0o777)  # postgres uid inside Docker, private parent directory on the host
        network = ["--network", "none", "--mount", f"type=bind,source={directory},target=/lab"]
        settings = ["-c", "listen_addresses=", "-c", "unix_socket_directories=/var/run/postgresql,/lab"]

    # Anonymous PGDATA survives the restart. Removing this container also removes its volume.
    cid = root / "pg.cid"
    try:
        run("docker", "create", "--name", name, "--cidfile", cid, "--read-only",
            "--tmpfs", "/var/run/postgresql", "--tmpfs", "/tmp",
            "--env", "POSTGRES_DB", "--env", "POSTGRES_PASSWORD",
            "--env", "POSTGRES_INITDB_ARGS=--auth-local=scram-sha-256 --auth-host=scram-sha-256",
            *network, IMAGE, *settings, env=env, stdout=subprocess.PIPE)
        container = cid.read_text().strip()
        if not re.fullmatch("[0-9a-f]{64}", container):
            raise RuntimeError("Docker did not return a container ID.")
        run("docker", "start", container, stdout=subprocess.DEVNULL)
        ready(container)
        for script in (STORE / "Migrations/001_local.sql", STORE / "Generated/legacy_character.v1.sql", HERE / "lab.sql"):
            run("docker", "exec", "-i", "--env", "PGPASSWORD", "--env", "FOUROPEN_LAB_PASSWORD",
                container, "psql", "-Xq", "-v", "ON_ERROR_STOP=1", "-U", "postgres", "-d", DATABASE,
                env=env, input=script.read_text(encoding="utf-8"))

        expected = Counter()
        for phase in ("write", "restart"):
            if phase == "restart":
                signal = ["--signal", "SIGKILL"] if args.crash else []
                run("docker", "restart", *signal, container, stdout=subprocess.DEVNULL)
                ready(container)
                if args.crash:
                    log = run("docker", "logs", container, stdout=subprocess.PIPE, stderr=subprocess.STDOUT).stdout
                    if "automatic recovery in progress" not in log:
                        raise RuntimeError("The test did not observe crash recovery in PostgreSQL.")
                    print("PostgreSQL 17 / automatic recovery verified", flush=True)
            if tcp:
                endpoint = run("docker", "port", container, "5432/tcp", stdout=subprocess.PIPE).stdout.strip()
                ip, port = endpoint.rsplit(":", 1)
                if ip != "127.0.0.1" or not port.isdecimal():
                    raise RuntimeError("Expected a private loopback endpoint.")
                host = f"Host={ip};Port={port}"
            else:
                host = f"Host={directory}"
            conn = f"{host};Database={DATABASE};Username=four_open_lab;Password={password};Pooling=true;Maximum Pool Size=12"
            # The application process receives only the short-lived DML credentials.
            command = ["dotnet", "test", TESTS, "-c", "Release", "--no-build"]
            if phase == "restart":
                command.extend(["--filter", "|".join(f"FullyQualifiedName~{name}" for name in RESTART)])
            results = args.results or root
            command.extend(["--logger", f"trx;LogFileName={phase}.trx", "--results-directory", results])
            print(f"PostgreSQL 17 / {phase}", flush=True)
            run(*command, env=dict(os.environ, FOUROPEN_TEST_POSTGRES=conn, FOUROPEN_TEST_PHASE=phase,
                                   FOUROPEN_TEST_PROOF=str(root)))
            cases = list(ET.parse(results / f"{phase}.trx").iterfind(".//{*}UnitTestResult"))
            names = Counter(row.get("testName", "") for row in cases)
            if any(row.get("outcome") != "Passed" for row in cases) or not all(
                    any("." + suite in name for name in names) for suite in (SUITES if phase == "write" else RESTART)):
                raise RuntimeError(f"Incomplete PostgreSQL verification in phase {phase}.")
            if phase == "write":
                expected = Counter({k: n for k, n in names.items() if any("." + s in k for s in RESTART)})
            elif names != expected:
                raise RuntimeError("The restarted process did not verify every recorded scenario.")
    finally:
        if cid.exists() and re.fullmatch("[0-9a-f]{64}", created := cid.read_text().strip()):
            run("docker", "rm", "-fv", created, stdout=subprocess.DEVNULL)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", help="Optional NuGet source")
    parser.add_argument("--loopback", action="store_true", help="Use a random loopback port instead of a Unix socket")
    parser.add_argument("--crash", action="store_true", help="Interrupt only the disposable PostgreSQL with SIGKILL and verify WAL recovery")
    parser.add_argument("--results", type=Path, help="Directory for the two TRX reports")
    args = parser.parse_args()
    if args.results:
        args.results = args.results.resolve()
        args.results.mkdir(parents=True, exist_ok=True)
        if any((args.results / name).exists() for name in ("write.trx", "restart.trx")):
            parser.error("Choose a results directory without previous TRX reports.")
    run(sys.executable, "-B", ROOT / "scripts/GameMigration/generate.py", "--check")
    build = ["dotnet", "build", TESTS, "-c", "Release"]
    if args.source:
        build.extend(["--source", args.source])
    run(*build)
    with tempfile.TemporaryDirectory(prefix="fop3-") as directory:
        exercise(args, Path(directory))


if __name__ == "__main__":
    main()
