"""Connect the signed v1 Agent and Admin applications over a private Docker loopback."""
import argparse
from contextlib import contextmanager, ExitStack
from hashlib import sha256
from http.server import BaseHTTPRequestHandler
import io
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socketserver
import subprocess
import tarfile
import tempfile
import threading
import time

from check_enrollment import bootstrap, SERVER_NAME
from check_release import COMPONENTS, journal_identity, single_image, unpack
from lab_images import runtime_image
from run import create, docker, runtime_arguments
from terminal import interactive


def applications(root, images, node, *, include_helper=False):
    """Reuse the actual published applications, without copying OS layers for each process."""
    ids = (node / "image-ids").read_text().splitlines()
    with tarfile.open(fileobj=io.BytesIO(images)) as archive:
        manifest = json.load(archive.extractfile("manifest.json"))
        for role, record, identity in zip(COMPONENTS, manifest, ids, strict=True):
            if role == "helper" and not include_helper:
                continue
            single_image(archive, record, identity, role, f"open-lab/{role}:isolated")
            with tarfile.open(fileobj=archive.extractfile(record["Layers"][-1])) as layer:
                for entry in layer:
                    if entry.isdir():
                        continue
                    path = Path(entry.name)
                    if not entry.isfile() or ".." in path.parts or not path.is_relative_to("app"):
                        raise ValueError("Unexpected application file")
                    dest = root / role / path.relative_to("app")
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    with dest.open("xb") as output:
                        shutil.copyfileobj(layer.extractfile(entry), output)


@contextmanager
def empty_observer(directory):
    """Only the observer is simulated. There is deliberately no command socket."""
    directory.mkdir()
    reported = threading.Condition()
    inventory = accepted = 0.0

    def wait_report(after=0.0, timeout=25):
        with reported:
            if not reported.wait_for(lambda: accepted > after, timeout):
                raise TimeoutError("The signed Agent failed to report a fresh inventory")
            return accepted

    class Observer(BaseHTTPRequestHandler):
        def do_GET(self):
            nonlocal inventory, accepted
            if self.path == "/changes":
                # The Agent requests changes only after Report succeeds. Use the
                # preceding inventory read as a lower bound on the acceptance time.
                with reported:
                    accepted = inventory
                    reported.notify_all()
                self.send_response(503)
            elif self.path == "/inventory":
                inventory = time.monotonic()
                self.send_response(200)
            else:
                self.send_response(404)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(b"[]")

        def log_message(self, fmt, *args):
            pass

    with socketserver.UnixStreamServer(str(directory / "patch.sock"), Observer) as server:
        thread = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        thread.start()
        try:
            yield wait_report
        finally:
            server.shutdown()
            thread.join()


def provision(command, args):
    password = secrets.token_hex(18) + "Az!"
    # Separate private processes for initialization, the redirected password and
    # a private TTY for the authenticator URI. None of these containers logs.
    def run(options, *action, data=b""):
        return subprocess.check_output(["docker", "--host", "unix:///var/run/docker.sock",
                                        "run", "--rm", *options, *command, *args, *action],
                                       input=data, stderr=subprocess.PIPE, timeout=60)
    run([], "--init-db")
    run(["-i"], "--create-operator", "lab-admin", "1", data=(password + "\n").encode())
    response = run(["-t"], "--enroll-mfa", "lab-admin")
    secret = re.search(rb"\?secret=([A-Z2-7]+)&issuer=4OpenAdmin", response)
    if not secret:
        raise RuntimeError("The first operator did not receive an authenticator URI")
    return {"password": password, "secret": secret[1].decode("ascii")}


def check(root, folder, fingerprint, *, apply_smoke=False):
    node = root / "4OpenAgent"
    remote = root / "worker"
    remote.mkdir()
    applications(root, unpack(folder, fingerprint, root), node, include_helper=apply_smoke)
    run_id = secrets.token_hex(8)
    probe = None
    if apply_smoke:
        from pilot_probe import PilotProbe
        probe = PilotProbe(root, node, run_id)
    first, second = node / "runtime", remote / "runtime"
    shutil.copyfile(node / "bootstrap.py", remote / "bootstrap.py")
    bootstrap(first, "init", "--host", SERVER_NAME, *(["--catalog", probe.catalog] if probe else []))
    bootstrap(first, "invite", "node-b")
    bootstrap(second, "request", first / "node-b.invitation")
    digest = sha256((second / "offline/identity.csr").read_bytes()).hexdigest()
    bootstrap(first, "approve", second / "request.json", "--csr-sha256", digest)
    bootstrap(second, "join", first / "responses/node-b")

    authority = root / "authority"
    authority.mkdir()
    image = runtime_image()
    server = [*runtime_arguments(root / "host", "none"), "--env-file", first / "host.env",
              "-v", f"{authority}:/authority", "-v", f"{first}/host:/credentials:ro",
              "-v", f"{first}/catalog:/catalog:ro", "--add-host", f"{SERVER_NAME}:127.0.0.1",
              "--add-host", "orchestrator:127.0.0.1"]
    host = ["/opt/dotnet/dotnet", "FourOpen.Orchestrator.Host.dll"]
    account = provision([*server, "--log-driver", "none"], [image, *host])
    print("Signed pilot provisioned with the first operator and MFA.", flush=True)
    containers = {}
    try:
        with ExitStack() as stack:
            control = create(root, run_id, containers, "control", image, server, host)
            docker("start", control)
            link = "container:" + control
            # Docker can inject system proxy settings on creation. These DNS
            # names exist only on the private loopback shared with control.
            local = "127.0.0.1,localhost,orchestrator," + SERVER_NAME
            direct = ["-e", "NO_PROXY=" + local, "-e", "no_proxy=" + local]
            seen = []
            for name, runtime in (("a", first), ("b", second)):
                observer = root / ("observer-" + name)
                if probe and name == "a":
                    commands = probe.helpers(runtime, image, containers, observer)
                else:
                    commands = []
                    seen.append(stack.enter_context(empty_observer(observer)))
                journal = root / ("journal-" + name)
                journal.mkdir(mode=0o700)
                options = [*runtime_arguments(root / "agent", link), *direct, "--env-file", runtime / "agent.env",
                           "-v", f"{runtime}/agent:/credentials:ro", "-v", f"{journal}:/var/lib/4open-agent",
                           "-v", f"{observer}:/run/4open-observer:ro", *commands]
                agent = create(root, run_id, containers, "agent-" + name, image, options,
                               ["/opt/dotnet/dotnet", "FourOpen.Agent.Worker.dll"])
                docker("start", agent)
            for wait_report in seen:
                wait_report()
            if not probe:
                print("Both installed Agents authenticated and reported empty inventories.", flush=True)

            options = [*runtime_arguments(root / "4OpenAdmin", link), *direct, "--tty", "--interactive",
                       "--log-driver", "none", "-e", "TERM=xterm-256color",
                       "-v", f"{first}/host/ca.pem:/trust.pem:ro", "-e", "SSL_CERT_FILE=/trust.pem",
                       "-v", f"{probe.manifest if probe else node / 'smoke.yaml'}:/smoke.yaml:ro"]
            if probe:
                options += ["-v", f"{probe.remove}:/remove.yaml:ro"]
            client = create(root, run_id, containers, "console", image, options, [
                "/opt/dotnet/dotnet", "4OpenAdmin.Console.dll", "--infrastructure", f"https://{SERVER_NAME}:7443"])
            if probe:
                probe.exercise(client, account)
                return
            with interactive(client, account) as (send, read, _):
                def status(online, deadline=None):
                    if deadline is None:
                        deadline = time.monotonic() + 16
                    while time.monotonic() < deadline:
                        send(b"status\r")
                        rows = [line.strip() for line in read(b"4open> ", deadline - time.monotonic()).splitlines()]
                        if time.monotonic() >= deadline:
                            break
                        a = [row for row in rows if row.startswith(b"node-a ")]
                        b = [row for row in rows if row.startswith(b"node-b ")]
                        if a != [b"node-a   ONLINE"] or b not in ([b"node-b   ONLINE"], [b"node-b   OFFLINE"]):
                            raise ValueError("Unexpected status of the paired Agents")
                        if online == (b == [b"node-b   ONLINE"]):
                            return
                        if online:
                            raise RuntimeError("The paired Agent is already offline")
                        time.sleep(0.1)
                    raise TimeoutError("Agent status did not change within the observation window")

                def both_running(deadline):
                    remaining = deadline - time.monotonic()
                    if remaining <= 0 or docker("inspect", "-f", "{{.State.Running}}", containers["agent-a"],
                                                containers["agent-b"], timeout=remaining).splitlines() != ["true", "true"]:
                        raise RuntimeError("Expected both Agents to remain running during revocation")

                def empty_history():
                    send(b"history\r")
                    if not any(line.strip() == b"[]" for line in read(b"4open> ").splitlines()):
                        raise RuntimeError("The preview created an unintended deployment")

                status(True)
                send(b"preview /smoke.yaml\r")
                preview = read(b"4open> ")
                if b"Create  probe  on node-a" not in preview:
                    raise ValueError("The packaged pilot manifest could not be previewed")
                empty_history()
                original = node_journal(root)
                docker("stop", "--time", "5", containers["agent-b"])
                status(False, time.monotonic() + 3)
                restarting = time.monotonic()
                docker("start", containers["agent-b"])
                seen[1](after=restarting, timeout=20)
                if original != node_journal(root):
                    raise RuntimeError("The Agent did not reopen the same journal")
                pin = re.search(r"^Infrastructure__Nodes__node-b=([A-F0-9]+)$",
                                (first / "host.env").read_text(), re.M)[1]
                started = seen[1](after=time.monotonic(), timeout=8)
                deadline = started + 10  # Fleet.Fresh expires older reports after ten seconds.
                both_running(deadline)
                status(True, deadline)
                bootstrap(first, "revoke", "node-b", "--previous", pin)
                status(False, deadline)
                both_running(deadline)
                elapsed = time.monotonic() - started
                if elapsed >= 10:
                    raise TimeoutError("Revocation could not be distinguished from an expired report")
                print(f"Both Agents running, only node-b offline within {elapsed:.3f}s of inventory.", flush=True)
                empty_history()
            print("Admin MFA and preview passed. Remote journal retained. Live revocation left only node-a online.")
    except Exception:
        for name, container in containers.items():
            if name != "console":
                print(name, docker("inspect", "-f", "{{.State.Status}}", container), flush=True)
        raise
    finally:
        if containers:
            docker("rm", "--force", "--volumes", *reversed(containers.values()))
        if probe:
            probe.cleanup()


def node_journal(root):
    return journal_identity(root / "journal-b/steps.db", root / "worker/runtime/agent.env")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("folder", type=Path)
    cli.add_argument("--key-sha256", required=True, help="Independent SHA256 of release.pem")
    cli.add_argument("--apply-smoke", action="store_true",
                     help="Give the two signed Docker adapters local Engine access to create and remove one pinned probe")
    args = cli.parse_args()
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="fop-pilot-") as directory:
        check(Path(directory), args.folder, args.key_sha256, apply_smoke=args.apply_smoke)
