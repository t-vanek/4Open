"""Linux integration check for two published .NET 10 components. No production configuration."""
import argparse
from contextlib import closing
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import shutil
import socketserver
import sqlite3
import ssl
import subprocess
import tempfile
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler


HOST = "FourOpen.Orchestrator.Host"
WORKER = "FourOpen.Agent.Worker"


def docker(*args, check=True):
    return subprocess.run(["docker", *args], check=check, timeout=150,
                          stdout=subprocess.PIPE, text=True).stdout.strip()


def wait_for(check, description):
    deadline = time.monotonic() + 100
    while time.monotonic() < deadline:
        if check():
            return
        time.sleep(0.5)
    raise TimeoutError(description)


def certificates(root, address):
    def generate(*args):
        subprocess.run(["openssl", *args], cwd=root, check=True, stdout=subprocess.DEVNULL,
                       stderr=subprocess.DEVNULL, timeout=30)

    generate("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
             "-subj", "/CN=Temporary lab CA", "-addext", "basicConstraints=critical,CA:TRUE",
             "-keyout", "ca.key", "-out", "ca.pem")
    pins = {}
    for name in ("server", "client", "next"):
        usage = "serverAuth" if name == "server" else "clientAuth"
        generate("req", "-newkey", "rsa:2048", "-nodes", "-subj", "/CN=" + name,
                 "-keyout", name + ".key", "-out", name + ".csr")
        (root / "extensions").write_text(
            f"basicConstraints=CA:FALSE\nsubjectAltName=IP:{address}\nextendedKeyUsage={usage}\n")
        generate("x509", "-req", "-in", name + ".csr", "-CA", "ca.pem", "-CAkey", "ca.key",
                 "-CAcreateserial", "-out", name + ".pem", "-days", "1", "-extfile", "extensions")
        generate("pkcs12", "-export", "-out", name + ".pfx", "-inkey", name + ".key",
                 "-in", name + ".pem", "-passout", "pass:")
        der = ssl.PEM_cert_to_DER_cert((root / (name + ".pem")).read_text())
        pins[name] = hashlib.sha256(der).hexdigest()
    return pins


class Observer(BaseHTTPRequestHandler):
    instance = str(uuid.uuid4())
    available = True
    paths = {"/patchsvr", "/observe/513", "/observe/1793", "/observe/66305", "/observe/66561", "/observe/66562"}
    seen = set()

    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path not in self.paths or not self.available:
            self.send_error(503)
            return
        self.seen.add(self.path)
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps({"identity": self.instance, "running": True}).encode())


def run(root, publish, image, network, host, agent):
    subnet = docker("network", "inspect", network, "--format", "{{(index .IPAM.Config 0).Subnet}}")
    address = str(ipaddress.ip_network(subnet)[3])
    pins = certificates(root, address)
    node = str(uuid.uuid4())
    state, identity, journal = (root / name for name in ("state", "identity", "journal"))
    for directory in (state, identity, journal):
        directory.mkdir(mode=0o700)
        if directory != journal:
            shutil.copyfile(root / "ca.pem", directory / "ca.pem")
    shutil.copyfile(root / "server.pfx", state / "server.pfx")
    shutil.copyfile(root / "client.pfx", identity / "client.pfx")

    def start(name, component, options, mounts, env, *cmd):
        flags = ["--network", network, "--user", f"{os.getuid()}:{os.getgid()}",
                 "--cap-drop=ALL", "--security-opt=no-new-privileges", "--workdir=/state",
                 "--read-only", "--tmpfs=/tmp", "-e", "HOME=/tmp", "-e", "DOTNET_EnableDiagnostics=0",
                 "-e", "ASPNETCORE_HTTP_PORTS=", "-v", f"{publish / component}:/bin4open:ro"]
        for key, value in env.items():
            flags.extend(["-e", key + "=" + value])
        for path, target in mounts.items():
            flags.extend(["-v", f"{path}:{target}"])
        docker("run", "-d", "--name", name, *flags, *options, "--entrypoint", cmd[0], image, *cmd[1:])

    host_dll = "/bin4open/" + HOST + ".dll"
    start(host, HOST, ["--ip", address], {state: "/state"}, {
        "DOTNET_ENVIRONMENT": "Development", "ASPNETCORE_URLS": "https://127.0.0.1:7443",
        "Kestrel__Certificates__Default__Path": "/state/server.pfx",
        "ConnectionStrings__LocalState": "Data Source=/state/test.db;Pooling=False",
        "Control__ProcessStateDirectory": "/state/processes", "Identity__KeyDirectory": "/state/keys",
        "Agents__Enabled": "true", "Agents__EnvironmentId": "lab", "Agents__NodeId": node,
        **{f"Agents__Services__{i}__{key}": str(value)
           for i, (kind, group, number) in enumerate([
               ("Patch", 0, 1), ("Login", 0, 1), ("TLog", 0, 1), ("World", 1, 1), ("Map", 1, 1), ("Map", 1, 2)])
           for key, value in (("Kind", kind), ("Group", group), ("ServerId", number))},
        "Agents__NodeName": "P01", "Agents__ServerPfx": "/state/server.pfx",
        "Agents__ClientCa": "/state/ca.pem", "Agents__Address": address, "Agents__Port": "7444",
        "Control__ConfiguredServersOnly": "true", "Control__Servers__0__Type": "5",
        "Control__Servers__0__ServerId": "1", "Control__Servers__0__Group": "0",
        "Control__Servers__0__Host": agent, "Control__Servers__0__Port": "3717",
        "Control__Servers__0__MonitorChannel": "true", "Control__Servers__0__PeerTls__ServerName": agent
    }, "sh", "-ec", 'if ! test -f test.db; then dotnet "$1" --init-db && dotnet "$1" --approve-agent "$2"; fi; exec dotnet "$1"',
          "lab", host_dll, pins["client"])

    def cli(*args):
        return docker("exec", host, "dotnet", host_dll, *args)

    def connected(count):
        def check():
            for container in (host, agent):
                if docker("inspect", "-f", "{{.State.Running}}", container) != "true":
                    raise RuntimeError(docker("logs", "--tail", "20", container))
            return docker("logs", agent).count("Monitoring 6 services") >= count
        wait_for(check, "Agent session")
        print("mTLS session", count, flush=True)

    def probe(expected):
        operation = str(uuid.uuid4())
        cli("--probe-agent", operation)
        result = None

        def terminal():
            nonlocal result
            with closing(sqlite3.connect(state / "test.db")) as db:
                result = db.execute("SELECT Status, StepId, BindingRevision FROM AgentProbes "
                                    "WHERE OperationId=?", (operation.upper(),)).fetchone()
            return result and result[0] not in ("Queued", "Issued")

        wait_for(terminal, operation)
        if result[0] != expected:
            raise RuntimeError(result)
        print(operation, result, flush=True)
        return operation

    start(agent, WORKER, [], {journal: "/state", identity: "/identity:ro",
                              root / "socket": "/run/4open-observer:ro"}, {
        "Agent__EnvironmentId": "lab", "Agent__NodeId": node,
        "Agent__Endpoint": f"https://{address}:7444/agents/v1",
        "Agent__ServerCa": "/identity/ca.pem", "Agent__CertificateFile": "/identity/client.pfx",
        "Agent__JournalDirectory": "/state"
    }, "dotnet", "/bin4open/" + WORKER + ".dll")
    connected(1)
    wait_for(lambda: Observer.seen == Observer.paths, "All six assigned services")
    print("All six assigned services observed", flush=True)
    original = probe("Observed")
    Observer.available = False
    probe("Unavailable")
    Observer.available = True
    os.replace(root / "next.pfx", identity / "client.pfx")
    cli("--rotate-agent", pins["client"], pins["next"])
    connected(2)
    probe("Observed")
    # Crash only this test's disposable host, without an orderly .NET shutdown.
    docker("kill", "--signal=KILL", host)
    docker("start", host)
    connected(3)
    Observer.seen.clear()
    wait_for(lambda: Observer.seen == Observer.paths, "Inventory after restart")
    probe("Observed")
    docker("stop", "--time=3", agent)
    journal.chmod(0o755)
    docker("start", agent)
    connected(4)
    wait_for(lambda: "Journal unavailable" in docker("logs", agent), "Inaccessible journal")
    journal.chmod(0o700)
    connected(5)
    probe("Observed")
    docker("stop", "--time=3", agent)
    os.replace(journal / "steps.db", root / "original.db")
    docker("start", agent)
    connected(6)
    probe("JournalChanged")
    docker("stop", "--time=3", agent)
    with closing(sqlite3.connect(journal / "steps.db")) as db:
        if db.execute("SELECT COUNT(*) FROM Steps").fetchone()[0]:
            raise RuntimeError("Dispatched a check to a replacement journal")
    os.replace(root / "original.db", journal / "steps.db")
    docker("start", agent)
    connected(7)
    probe("Observed")
    if "status=Observed" not in cli("--probe-agent", original):
        raise RuntimeError("Original result lost")
    with closing(sqlite3.connect(journal / "steps.db")) as db:
        steps = db.execute("SELECT StepId FROM Steps WHERE FinishedMs IS NOT NULL").fetchall()
        owner = db.execute("SELECT Journal FROM Owner").fetchone()
    with closing(sqlite3.connect(state / "test.db")) as db:
        binding = db.execute("SELECT Revision, PinnedJournalId FROM AgentBindings").fetchone()
        issued = db.execute("SELECT StepId FROM AgentProbes WHERE Status IN ('Observed','Unavailable')").fetchall()
    if len(steps) != 6 or sorted(steps) != sorted(issued) or binding != (2, owner[0]):
        raise RuntimeError("Mismatched journal, revision or step IDs")
    print("Six confirmed steps, replacement blocked, original journal restored and no replay.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish", type=Path, help="Parent of the two published component folders")
    parser.add_argument("--image", default="mcr.microsoft.com/dotnet/aspnet:10.0")
    args = parser.parse_args()
    for component in (HOST, WORKER):
        if not (args.publish / component / (component + ".dll")).is_file():
            parser.error("Publish " + component + " first")
    network = "agent-lab-" + uuid.uuid4().hex[:12]
    host, agent = network + "-host", network + "-agent"
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "socket").mkdir()
        with socketserver.UnixStreamServer(str(root / "socket/patch.sock"), Observer) as observer:
            threading.Thread(target=observer.serve_forever, daemon=True).start()
            docker("network", "create", "--internal", network)
            try:
                run(root, args.publish.resolve(), args.image, network, host, agent)
            finally:
                docker("rm", "-f", agent, host, check=False)
                docker("network", "rm", network, check=False)
                observer.shutdown()


if __name__ == "__main__":
    main()
