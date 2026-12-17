"""Linux-only Game Host lab with optional Population, interactive Admin and a PostgreSQL journey."""
import argparse
from contextlib import ExitStack
from functools import partial
from hashlib import sha256
import json
import os
from pathlib import Path
import platform
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time

from controller import Controller
from lab_images import CLI, LabImageError, runtime_image

HERE = Path(__file__).resolve().parent
DLL = "FourOpen.Game.Lab.dll"
ADMIN = "4OpenAdmin.Console.dll"
NODES = ("a", "b")


def docker(*command, timeout=90):
    # This is the same local endpoint used by the restricted helpers.
    return subprocess.check_output([*CLI, *command],
                                   encoding="utf-8", timeout=timeout).strip()


def runtime_arguments(build, network, standalone=False):
    command = ["--read-only", "--network", network, "--user", f"{os.getuid()}:{os.getgid()}",
               "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--tmpfs", "/tmp",
               "--env", "DOTNET_EnableDiagnostics=0", "--env", "HOME=/tmp", "--workdir", "/app",
               "--mount", f"type=bind,source={build},target=/app,readonly"]
    if standalone:
        return command
    # Share only the installed Linux runtime. This keeps writable layers small
    # even with the vfs storage driver. No SDK or user profile.
    dotnet = Path(shutil.which("dotnet")).resolve()
    for subdir in ("dotnet", "host/fxr", "shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"):
        command.extend(["--mount", f"type=bind,source={dotnet.parent / subdir},target=/opt/dotnet/{subdir},readonly"])
    return command


def executable(dll, standalone):
    return ["/app/" + dll.removesuffix(".dll")] if standalone else ["/opt/dotnet/dotnet", dll]


def issue(root, build, image, run_id, containers, standalone):
    # The issuer sees only the application and a fresh private output directory.
    keys = root / "keys"
    keys.mkdir(mode=0o700)
    options = [*runtime_arguments(build, "none", standalone), "--log-driver", "none",
               "--mount", f"type=bind,source={keys},target=/keys"]
    issuer = create(root, run_id, containers, "keys", image, options,
                    [*executable(DLL, standalone), "keys", "/keys"])
    docker("start", issuer)
    if docker("wait", issuer, timeout=30) != "0":
        raise RuntimeError("Lab certificate issuance failed")
    docker("rm", "--volumes", issuer)
    del containers["keys"]


def start(root, build, image, run_id, containers, role, node=None, extra=(), *, standalone=False):
    name = f"{role}-{node}" if node else role
    # Admin shares only the isolated loopback interface of control. It has no access to
    # operator files, host paths, peer keys, agent links or either restart journal.
    network = "container:" + containers["control"] if role == "console" else "none"
    command = runtime_arguments(build, network, standalone)

    def bind(source, destination, writable=False):
        option = "" if writable else ",readonly"
        command.extend(["--mount", f"type=bind,source={source},target={destination}{option}"])

    if role != "console":
        bind(root / "keys" / name, "/keys")
    args = [*executable(DLL, standalone), role]
    if node:
        args.append(node)
    if role == "host":
        bind(root / node / "service", "/service", True)
        if (root / node / "report").exists():
            bind(root / node / "report", "/report")
            bind(root / node / "checkpoints", "/state", True)
    elif role == "population":
        bind(root / "c/service", "/service", True)
        for machine in NODES:
            bind(root / machine / "report", "/inputs/" + machine, True)
    elif role == "agent":
        for folder in ("service", "adapter", "link"):
            bind(root / node / folder, "/" + folder)
        bind(root / node / "state", "/state", True)
    elif role == "control":
        for machine in (*NODES, "c") if "population" in containers else NODES:
            bind(root / machine / "link", "/links/" + machine, True)
        bind(root / "control", "/state", True)
    elif role == "console":
        bind(root / "keys/control/root.pem", "/trust/root.pem")
        for base in ("/usr/share/terminfo", "/lib/terminfo"):
            source = Path(base) / "x/xterm-256color"
            if source.is_file():
                bind(source.resolve(), "/usr/share/terminfo/x/xterm-256color")
                break
        command.extend(["--tty", "--interactive", "--env", "TERM=xterm-256color",
                        "--env", "SSL_CERT_FILE=/trust/root.pem", "--log-driver", "none"])
        args = [*executable(ADMIN, standalone), "--infrastructure", "https://127.0.0.1:9444"]
    else:
        raise ValueError("Invalid lab role")
    container = create(root, run_id, containers, name, image, [*command, *extra], args)
    if role != "console":
        docker("start", container)
    return container


def create(root, run_id, containers, name, image, command, args):
    # Track the ID before starting the process. A failure during startup still needs cleanup.
    full_name = f"fop4-{run_id}-{name}"
    cid = root / (name + ".cid")
    try:
        container = docker("create", "--pull=never", "--cidfile", str(cid), "--name", full_name, "--label",
                           f"io.4open.lab={run_id}", *command, image, *args)
        if not re.fullmatch("[0-9a-f]{64}", container):
            raise RuntimeError("Docker did not return a container ID.")
        containers[name] = container
    except (subprocess.SubprocessError, RuntimeError, KeyboardInterrupt):
        # A client interrupted after creation can lose stdout. Never remove by name.
        try:
            ref = cid.read_text().strip() if cid.exists() else full_name
            info = json.loads(docker("container", "inspect", ref or full_name))[0]
            if (info["Name"] == "/" + full_name and info["Image"] == image and
                    info["Config"]["Labels"].get("io.4open.lab") == run_id and
                    re.fullmatch("[0-9a-f]{64}", info["Id"])):
                containers[name] = info["Id"]
        except (OSError, ValueError, subprocess.SubprocessError):
            pass
        raise
    return container


def exercise(root, build, lost_reply, console, manual, single=None, *,
             standalone=False, journey=False, crash_db=False, offline=False):
    image = runtime_image(offline=offline)
    run_id = secrets.token_hex(8)
    (root / "control").mkdir(mode=0o700)
    containers, controllers = {}, []
    agents = (*NODES, "c") if console else NODES
    launch = partial(start, root, build, image, run_id, containers, standalone=standalone)
    try:
        players = None
        if journey:
            from journey import Journey
            players = Journey(root, build, run_id, containers, offline=offline)
        issue(root, build, image, run_id, containers, standalone)
        with ExitStack() as stack:
            fault = ["--env", "FOUROPEN_LAB_LOST_REPLY=1"] if lost_reply else []
            if console:
                fault.extend(["--env", "FOUROPEN_LAB_CONSOLE=1"])
            if manual or single:
                fault.extend(["--env", "FOUROPEN_LAB_MANUAL=1"])
            config = sha256((build / "Europe.v2.example.yaml").read_bytes()).hexdigest().upper()
            for node in agents:
                directory = root / node
                for folder in ("service", "state", "link"):
                    (directory / folder).mkdir(mode=0o700, parents=True)
                if console and node != "c":
                    for folder in ("report", "checkpoints"):
                        (directory / folder).mkdir(mode=0o700)
            if console:
                digest = sha256(json.dumps(f"population-{config}").encode()).hexdigest().upper()
                service = launch("population", extra=[
                    *fault, "--label", "io.4open.lab.host=population", "--label", f"io.4open.lab.digest={digest}"])
                observer = stack.enter_context(Controller("c", run_id, service, image, root / "c", digest,
                                                          standalone=standalone))
            for node in NODES:
                digest = sha256(json.dumps(f"game-host-{node}-{config}").encode()).hexdigest().upper()
                mounts = players.host_mounts if players and node == "a" else []
                container = launch("host", node, [*fault, *mounts, "--label", f"io.4open.lab.host=host-{node}",
                                                  "--label", f"io.4open.lab.digest={digest}"])
                controllers.append(stack.enter_context(Controller(node, run_id, container, image, root / node, digest,
                                                                   standalone=standalone, journey=journey)))
            if players:
                players.capture()
                if crash_db:
                    players.recover_database()
            launch("control", extra=fault)
            if console:
                from terminal import enroll, exercise_editor, exercise_single, manual_session
                account = enroll(root)
            for node in agents:
                launch("agent", node, fault)
            if console:
                original = {node: simulation(root, node) for node in NODES}
                client = start(root, (HERE if standalone else root) / "admin", image, run_id, containers, "console",
                               standalone=standalone)
                def reconnect():
                    if docker("wait", containers["agent-a"], timeout=10) != "42":
                        raise RuntimeError("The first Agent did not stop after recording the result")
                    docker("start", containers["agent-a"])

                def exercise_outage(check):
                    population_outage(root, containers, check)

                if manual:
                    manual_session(root, client, account, journey=journey)
                elif single:
                    exercise_single(root, client, account, single, players)
                else:
                    exercise_editor(root, client, account, exercise_outage, reconnect if lost_reply else None, players)
            for role in ["control", *("agent-" + node for node in agents)]:
                expected = "42" if lost_reply and not console and role == "agent-a" else "0"
                if docker("wait", containers[role]) != expected:
                    raise RuntimeError(f"Lab process {role} failed")
                print(docker("logs", containers[role]), flush=True)
            if lost_reply and not console:
                # Restart these same processes over the same journals and new mTLS sessions.
                for role in ("control", "agent-a"):
                    docker("start", containers[role])
                for role in ("control", "agent-a"):
                    if docker("wait", containers[role]) != "0":
                        raise RuntimeError(f"Could not recover {role}")
                    print(docker("logs", "--tail", "1", containers[role]), flush=True)
            if console and observer.restarts:
                raise RuntimeError("Read-only Population service was restarted")
            expected_counts = [1, 0] if lost_reply else [1, 1]
            if manual or single:
                targets = (root / "control/manual-result").read_text().splitlines()
                if targets not in ([], ["host-a"], ["host-b"], ["host-a", "host-b"]) or single and targets != [single]:
                    raise RuntimeError("The audit does not match the selected host")
                expected_counts = [int(f"host-{node}" in targets) for node in NODES]
            if [c.restarts for c in controllers] != expected_counts or not all(
                    c.confirmed == bool(count) for c, count in zip(controllers, expected_counts)):
                raise RuntimeError("Unexpected number of Docker restart attempts or missing confirmation")

            # All agents and the controller application have exited. The same two service
            # processes must continue closing steps without their management connections.
            before = {node: simulation(root, node) for node in NODES}
            if console and any((original[node][0] != before[node][0]) != bool(count)
                               for node, count in zip(NODES, expected_counts)):
                raise RuntimeError("A service changed outside the selected restart set")
            if players:
                players.verify(bool(expected_counts[0]))
            end = time.monotonic() + 4
            while True:
                after = {node: simulation(root, node) for node in NODES}
                if all(after[n][0] == before[n][0] and after[n][1] > before[n][1] for n in NODES):
                    break
                if time.monotonic() >= end:
                    raise RuntimeError("The simulation did not advance after management disconnected")
                time.sleep(0.05)
            mode = "Interactive session finished" if manual else "P4 passed"
            print(f"{mode}. Docker restarts {expected_counts}. Both simulations advanced after agent exit.")
    except BaseException:
        for role, container in containers.items():
            if role not in ("console", "keys", "database"):
                print(role, docker("logs", "--tail", "12", container), file=sys.stderr)
        raise
    finally:
        if containers:
            docker("rm", "--force", "--volumes", *containers.values())


def simulation(root, node):
    ready = json.loads((root / node / "service" / "ready.json").read_bytes())
    return ready["ProcessId"], ready["Step"]


def logs(container):
    return subprocess.check_output(["docker", "--host", "unix:///var/run/docker.sock", "logs", container],
                                   encoding="utf-8", stderr=subprocess.STDOUT, timeout=10)


def await_evidence(predicate, reason, seconds=10):
    end = time.monotonic() + seconds
    while not predicate():
        if time.monotonic() >= end:
            raise RuntimeError(reason)
        time.sleep(0.25)


def accepted_sample(output, node):
    rows = re.findall(rf"Accepted host-{node} sequence (\d+) step (\d+) players (\d+)\.", output)
    return tuple(map(int, rows[-1])) if rows else (0, 0, None)


def population_outage(root, containers, check):
    """Inject a service failure outside management. No additional restarts requested from any Agent."""
    service = containers["population"]

    def received():
        output = logs(service)
        return [accepted_sample(output, node)[0] for node in NODES]

    def fresh(previous):
        await_evidence(lambda: all(new > old > 0 for new, old in zip(received(), previous)),
                       "Population sequence did not advance after restart")

    def dropped(node):
        return logs(containers["host-" + node]).count("Population sample discarded")

    fresh(received())
    check()
    before = {n: simulation(root, n) for n in NODES}
    old_process, _ = simulation(root, "c")
    docker("stop", "--time", "4", service)
    counters = {n: dropped(n) for n in NODES}
    check(offline=True)
    await_evidence(lambda: all(dropped(n) > counters[n] for n in NODES),
                   "Both hosts must attempt delivery during the outage", seconds=12)
    if docker("inspect", "-f", "{{.State.Running}}", containers["agent-c"]) != "true":
        raise RuntimeError("The Population Agent stopped with the service")
    for node in NODES:
        process, step = simulation(root, node)
        if process != before[node][0] or step <= before[node][1]:
            raise RuntimeError("Loss of Population stopped the simulation")
    check(offline=True)
    # Restore the same disposable container. Previously accepted estimates are
    # gone. Only a new service identity and new samples can make both reads succeed.
    previous = received()
    docker("start", service)
    fresh(previous)
    if simulation(root, "c")[0] == old_process:
        raise RuntimeError("Expected a new Population process")
    check(recovering=True)
    print("Both channels recovered after a slow read, service loss and re-registration.", flush=True)


def damaged_reporter(root, build, *, standalone=False, offline=False):
    """Start an independent empty region with an unreadable checkpoint and no management."""
    root.mkdir(mode=0o700)
    for folder in ("service", "report", "checkpoints"):
        (root / "a" / folder).mkdir(mode=0o700, parents=True)
    snapshot = root / "a/checkpoints/reporter.json"
    snapshot.write_bytes(b"truncated")
    containers = {}
    try:
        image, run_id = runtime_image(offline=offline), secrets.token_hex(8)
        issue(root, build, image, run_id, containers, standalone)
        host = start(root, build, image, run_id, containers, "host", "a", standalone=standalone)
        ready = root / "a/service/ready.json"
        await_evidence(lambda: ready.exists() and simulation(root, "a")[1] > 4,
                       "Damaged telemetry checkpoint prevented a simulation tick")
        if "Checkpoint cannot be restored" not in logs(host) or snapshot.read_bytes() != b"truncated":
            raise RuntimeError("Invalid Population state was silently discarded")
        print("Damaged telemetry checkpoint preserved. Simulation is still running.", flush=True)
    finally:
        if containers:
            docker("rm", "--force", "--volumes", *containers.values())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    distribution = parser.add_mutually_exclusive_group()
    distribution.add_argument("--source", help="Optional NuGet source")
    distribution.add_argument("--standalone", action="store_true", help="Use the packaged Linux x64 build without a host .NET SDK")
    parser.add_argument("--offline", action="store_true", help="Use only the verified local Linux x64 images, without pulling")
    parser.add_argument("--lost-reply", action="store_true", help="Interrupt the first Agent before its reply and verify the receipt")
    parser.add_argument("--journey", action="store_true",
                        help="Play the synthetic two-player PostgreSQL scenario on host A, optionally with --interactive")
    parser.add_argument("--crash-db", action="store_true",
                        help="After --journey commits, kill only its disposable database and verify WAL recovery")
    ui = parser.add_mutually_exclusive_group()
    ui.add_argument("--console", action="store_true", help="Exercise the real Admin terminal and MFA over private HTTPS")
    ui.add_argument("--interactive", action="store_true", help="Open the disposable lab in your own terminal for up to 10 minutes")
    ui.add_argument("--single-host", choices=["host-a", "host-b"], help="Use Admin to restart only this installed host")
    args = parser.parse_args()
    if args.offline and not args.standalone:
        parser.error("--offline requires --standalone and the preloaded lab images.")
    if args.crash_db and not args.journey:
        parser.error("--crash-db requires the disposable --journey database.")
    if args.journey:
        if args.single_host:
            parser.error("--journey already selects host-a. Use --console to exercise the full group.")
        if args.lost_reply:
            args.console = True
        if not args.interactive and not args.console:
            args.single_host = "host-a"
    if args.single_host and args.lost_reply:
        parser.error("--lost-reply exercises the full restart group")
    if args.interactive and (args.lost_reply or not sys.stdin.isatty() or not sys.stdout.isatty()):
        parser.error("Use --interactive in a terminal. To test a lost reply use --console --lost-reply.")
    if not sys.platform.startswith("linux") or not Path("/var/run/docker.sock").is_socket():
        parser.error("This test needs a local Linux Docker daemon and Unix socket mounts.")
    if args.standalone:
        if platform.machine().lower() not in ("x86_64", "amd64"):
            parser.error("The packaged lab requires Linux x86-64.")
        for folder, dll in (("game", DLL), ("admin", ADMIN)):
            app = HERE / folder / dll.removesuffix(".dll")
            if not app.is_file() or not os.access(app, os.X_OK):
                parser.error(f"Missing executable {app}. Extract the verified lab archive with tar.")
    elif not (HERE / "FourOpen.Game.Lab.csproj").is_file() or not shutil.which("dotnet"):
        parser.error("Use --standalone with the packaged lab. Publishing from source needs the repository and .NET 10 SDK.")
    with tempfile.TemporaryDirectory(prefix="fop4-") as directory:
        root = Path(directory)
        build = HERE / "game" if args.standalone else root / "build"
        def publish(project, output):
            command = ["dotnet", "publish", project, "-c", "Release", "-p:UseAppHost=false", "-o", output]
            if args.source:
                command.extend(["--source", args.source])
            subprocess.run(command, check=True)
        console = args.console or args.interactive or bool(args.single_host)
        if not args.standalone:
            publish(HERE, build)
            if console:
                publish(HERE.parents[1] / "Tools/4OpenAdmin/src/4OpenAdmin.Console", root / "admin")
        exercise(root, build, args.lost_reply, console, args.interactive, args.single_host,
                 standalone=args.standalone, journey=args.journey, crash_db=args.crash_db, offline=args.offline)
        if args.console:
            damaged_reporter(root / "corrupt", build, standalone=args.standalone, offline=args.offline)


if __name__ == "__main__":
    try:
        main()
    except LabImageError as error:
        raise SystemExit(str(error)) from None
