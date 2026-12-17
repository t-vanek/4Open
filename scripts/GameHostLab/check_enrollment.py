"""Probe the distributed .NET listener with disposable certificates and SQLite on loopback."""
import argparse
from contextlib import contextmanager
from hashlib import sha256
import http.client
import json
import os
from pathlib import Path
import select
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time


ROOT = Path(__file__).resolve().parents[2]
INSTALLER = ROOT / "deploy/distributed"
HOST = ROOT / "Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/bin/Release/net10.0/FourOpen.Orchestrator.Host.dll"
LAB = Path(__file__).resolve().parent / "bin/Release/net10.0/FourOpen.Game.Lab.dll"
ADDRESS = "127.0.0.1"
SERVER_NAME = "enrollment.example.test"  # certificate name only, never resolved


def install(root, name):
    node = root / name
    node.mkdir(mode=0o700)
    for source in ("bootstrap.py", "catalog.example.json"):
        shutil.copyfile(INSTALLER / source, node / source)
    return node / "runtime"


def bootstrap(runtime, *args):
    subprocess.run([sys.executable, "-B", "bootstrap.py", *args], cwd=runtime.parent, check=True,
                   timeout=90, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)


def certificate(root, runtime, name):
    # Read the installed PFX, not a separately issued test certificate. Preserve the
    # original credentials to open a fresh connection after rotation and revocation.
    pem = root / (name + ".pem")
    with pem.open("xb") as out:
        subprocess.run(["openssl", "pkcs12", "-in", runtime / "agent/agent.pfx", "-passin", "pass:",
                        "-noenc", "-clcerts"], check=True, stdout=out, stderr=subprocess.PIPE, timeout=10)
    der = subprocess.check_output(["openssl", "x509", "-in", pem, "-outform", "DER"], timeout=10)
    return pem, sha256(der).hexdigest().upper()


def negotiate(port, ca, client):
    # A new context and connection for every probe rule out TLS session resumption.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.load_verify_locations(cafile=ca)
    if client:
        context.load_cert_chain(client)
    with socket.create_connection((ADDRESS, port), timeout=4) as connection:
        with context.wrap_socket(connection, server_hostname=SERVER_NAME) as stream:
            stream.sendall(("POST /agents/v2/negotiate?negotiateVersion=1 HTTP/1.1\r\n"
                            f"Host: {SERVER_NAME}:{port}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").encode("ascii"))
            with http.client.HTTPResponse(stream) as response:
                response.begin()
                if response.status != 200:
                    raise RuntimeError(f"Unexpected HTTP response: {response.status}")
                body = json.loads(response.read(65536))
                if (body.get("negotiateVersion") != 1 or not body.get("connectionToken") or
                        not any(t["transport"] == "WebSockets" for t in body["availableTransports"])):
                    raise RuntimeError("Not the expected SignalR negotiation")


def require_rejection(port, ca, client):
    try:
        negotiate(port, ca, client)
    except ssl.SSLCertVerificationError:
        raise  # a client-side rejection of the server proves nothing about its pin list
    except (ssl.SSLEOFError, ConnectionResetError, BrokenPipeError, http.client.RemoteDisconnected):
        return
    except ssl.SSLError as error:
        if "ALERT" not in str(error.reason):
            raise
        return
    raise RuntimeError("The listener accepted credentials outside its approved set")


def isolated_environment(root):
    # Keep unrelated ambient .NET settings, particularly database URLs and pins,
    # out of both the listener and the SignalR client.
    return {"PATH": os.environ["PATH"], "HOME": str(root), "TMPDIR": str(root),
            "DOTNET_EnableDiagnostics": "0", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"}


@contextmanager
def listener(root, authority, local, initialize=False):
    env = isolated_environment(root)
    for line in (authority / "host.env").read_text().splitlines():
        key, value = line.split("=", 1)
        env[key] = (value.replace("/credentials/", str(authority / "host") + "/")
                    .replace("/authority/", str(root / "state") + "/")
                    .replace("/catalog", str(authority / "catalog")))
    command = ["dotnet", HOST]
    with socket.socket() as reservation:
        reservation.bind((ADDRESS, 0))
        port = reservation.getsockname()[1]
        env.update(ASPNETCORE_URLS=f"https://{ADDRESS}:0", Infrastructure__Address=ADDRESS,
                   Infrastructure__Port=str(port))
        if initialize:
            subprocess.run([*command, "--init-db"], cwd=root, env=env, check=True, timeout=60,
                           stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    process = subprocess.Popen(command, cwd=root, env=env, stdin=subprocess.DEVNULL,
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        ca = authority / "host/ca.pem"
        until = time.monotonic() + 25
        while True:
            if process.poll() is not None:
                raise RuntimeError(f"The isolated Host exited with code {process.returncode}")
            try:
                negotiate(port, ca, local)
                break
            except ConnectionRefusedError:
                if time.monotonic() >= until:
                    raise TimeoutError("The isolated listener did not start")
                time.sleep(0.1)
        yield port, ca
        negotiate(port, ca, local)  # distinguish a negative result from an unavailable service
    finally:
        process.terminate()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def revoke_connected(root, first, port, pin):
    # Synchronize on the first successful Report, not on a fixed sleep. The second
    # must receive AgentDenied on the same connection without reopening the Host.
    with subprocess.Popen(["dotnet", LAB, "enrollment", str(port)], cwd=root, env=isolated_environment(root),
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as client:
        try:
            if not select.select([client.stdout], [], [], 20)[0] or client.stdout.readline().strip() != "ready":
                raise RuntimeError("The enrolled Agent did not open a session and report successfully")
            bootstrap(first, "revoke", "node-b", "--previous", pin)
            output, _ = client.communicate("revoked\n", timeout=10)
            if client.returncode != 0 or output.strip() != "denied":
                raise RuntimeError("Expected AgentDenied on the original SignalR connection")
        finally:
            if client.poll() is None:
                client.kill()


def exercise(root, initial_only):
    (root / "state").mkdir(mode=0o700)
    first, worker = install(root, "first"), install(root, "worker")
    bootstrap(first, "init", "--host", SERVER_NAME, "--node", "node-a")
    bootstrap(first, "invite", "node-b")
    bootstrap(worker, "request", first / "node-b.invitation")
    csr = sha256((worker / "offline/identity.csr").read_bytes()).hexdigest()
    bootstrap(first, "approve", worker / "request.json", "--csr-sha256", csr)
    bootstrap(worker, "join", first / "responses/node-b")
    local, _ = certificate(root, first, "local")
    original, old_pin = certificate(root, worker, "original")
    with listener(root, first, local, initialize=True) as endpoint:
        require_rejection(*endpoint, None)
        negotiate(*endpoint, original)
        print("Enrollment passed. Both Agents negotiated over mTLS. Anonymous access was refused.", flush=True)
        if initial_only:
            return

        bootstrap(worker, "rotate-request")
        request = worker / "rotation-request.json"
        rotation = json.loads(request.read_bytes())
        if rotation["previous"] != old_pin:
            raise RuntimeError("The request does not match the installed Agent")
        csr = sha256((worker / "offline/rotation/identity.csr").read_bytes()).hexdigest()
        bootstrap(first, "rotate-approve", request, "--previous", old_pin, "--csr-sha256", csr)
        # Revocations take effect on the existing listener. A new approval requires a restart.
        require_rejection(*endpoint, original)
        bootstrap(worker, "rotate-install", first / "rotations" / f"node-b-{csr}.pem")
        current, new_pin = certificate(root, worker, "current")
        if new_pin == old_pin:
            raise RuntimeError("The Agent certificate did not change")
        require_rejection(*endpoint, current)
    print("Before restart neither remote certificate was accepted. The local certificate still worked.", flush=True)

    with listener(root, first, local) as endpoint:
        require_rejection(*endpoint, original)
        negotiate(*endpoint, current)
        print("Rotation passed. The restarted Host refused the old certificate and accepted the new one.", flush=True)
        negotiate(*endpoint, local)
        revoke_connected(root, first, endpoint[0], new_pin)
        require_rejection(*endpoint, original)
        require_rejection(*endpoint, current)
    print("Live revocation passed. The active Report and both remote certificates were refused.", flush=True)

    with listener(root, first, local) as endpoint:
        require_rejection(*endpoint, original)
        require_rejection(*endpoint, current)
    print("After restart both remote certificates were refused. The local Agent still negotiated.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--initial-only", action="store_true", help="Stop after the first enrollment check")
    args = parser.parse_args()
    if not HOST.is_file():
        parser.error("Build FourOpen.Orchestrator.Host in Release first")
    if not args.initial_only and not LAB.is_file():
        parser.error("Build scripts/GameHostLab in Release first")
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="fop-enrollment-") as directory:
        exercise(Path(directory), args.initial_only)
