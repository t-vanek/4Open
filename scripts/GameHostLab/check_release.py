"""Verify a signed SDK-built pilot set. Optionally start each image under a unique local test tag."""
import argparse
from contextlib import closing, contextmanager
from hashlib import sha256
import gzip
import io
import json
import os
from pathlib import Path
import re
import secrets
import socket
import sqlite3
import subprocess
import sys
import tarfile
import tempfile
import time
from uuid import UUID

from run import create, docker


YAML = Path(__file__).resolve().parents[2] / "docs/modularni-jadro/Europe.v2.example.yaml"
COMPONENTS = ("agent", "helper", "host")
AGENT = {"bootstrap.py", "image-ids", "images.tar", "compose.yaml", "README.md", "smoke.yaml",
         "catalog.example.json", "upgrade.example.json", "4Open-Europe.example.yaml"}


def unpack(folder, expected, root):
    public = (folder / "release.pem").read_bytes()
    if sha256(public).hexdigest() != expected.lower():
        raise ValueError("Check the independent release key fingerprint")
    key = root / "trusted.pem"
    key.write_bytes(public)
    files = ("4OpenAgent-linux-amd64-pilot.tar.gz", "4OpenAdmin-pilot.tar.gz")
    # Verify both packages before running either of them. Use the same signed bytes.
    verified = {}
    for name in files:
        data = (folder / name).read_bytes()
        subprocess.run(["openssl", "dgst", "-sha256", "-verify", key, "-signature", folder / (name + ".sig")],
                       input=data, check=True, timeout=30)
        verified[name] = data
    for name, component in zip(files, ("4OpenAgent", "4OpenAdmin")):
        path = root / component
        path.mkdir()
        seen = set()
        with tarfile.open(fileobj=io.BytesIO(verified[name]), mode="r|gz") as archive:
            for item in archive:
                if item.isdir() and item.name == component:
                    continue
                leaf = Path(item.name).name
                if (not item.isfile() or item.name != f"{component}/{leaf}" or leaf in seen or
                        not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9._-]+", leaf)):
                    raise ValueError("Unexpected archive member")
                seen.add(leaf)
                data = archive.extractfile(item).read()
                if component == "4OpenAgent" and leaf == "images.tar":
                    images = data
                else:
                    if component == "4OpenAdmin" and not leaf.endswith((".dll", ".json", ".pdb", ".md")):
                        raise ValueError("Unexpected Admin file")
                    (path / leaf).write_bytes(data)
        if component == "4OpenAgent" and seen != AGENT:
            raise ValueError("Unexpected Agent files")
    return images


def single_image(archive, manifest, identifier, role, tag):
    raw = archive.extractfile(manifest["Config"]).read()
    config = json.loads(raw)
    if (identifier != "sha256:" + sha256(raw).hexdigest() or config["os"] != "linux" or
            config["architecture"] != "amd64" or manifest["RepoTags"] != [f"open-local/{role}:dev"]):
        raise ValueError("Unexpected image identity or platform")
    if manifest["Config"] != identifier[7:] + ".json" or not manifest["Layers"]:
        raise ValueError("Invalid image configuration or layer list")
    for path, diff in zip(manifest["Layers"], config["rootfs"]["diff_ids"], strict=True):
        compressed = archive.extractfile(path).read()
        if path != sha256(compressed).hexdigest() + "/layer.tar":
            raise ValueError("Image layer digest mismatch")
        digest = sha256()
        with gzip.GzipFile(fileobj=io.BytesIO(compressed)) as stream:
            while chunk := stream.read(1024 * 1024):
                digest.update(chunk)
        if diff != "sha256:" + digest.hexdigest():
            raise ValueError("Unpacked layer digest mismatch")
    # Preserve the configuration and every layer exactly. Substitute just the tag
    # to avoid overwriting the user's images, even if the SDK uses the same tags.
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w") as result:
        for path in [manifest["Config"], *manifest["Layers"]]:
            if not re.fullmatch(r"[a-f0-9]{64}(?:/layer\.tar|\.json)", path):
                raise ValueError("Unexpected Docker archive path")
            item = archive.getmember(path)
            if not item.isfile():
                raise ValueError("Expected an ordinary image layer")
            result.addfile(item, archive.extractfile(item))
        data = json.dumps([dict(manifest, RepoTags=[tag])]).encode()
        item = tarfile.TarInfo("manifest.json")
        item.size = len(data)
        result.addfile(item, io.BytesIO(data))
    return output.getvalue()


@contextmanager
def temporary_image(data, identity, tag):
    if docker("image", "ls", "--quiet", tag):
        raise RuntimeError("The temporary tag already exists")
    try:
        subprocess.run(["docker", "--host", "unix:///var/run/docker.sock", "image", "load", "--quiet"],
                       input=data, timeout=120, check=True)
        if docker("image", "inspect", "--format", "{{.Id}}", tag) != identity:
            raise ValueError("Unexpected image ID after loading")
        yield
    finally:
        if docker("image", "ls", "--quiet", tag):
            if docker("image", "inspect", "--format", "{{.Id}}", tag) == identity:
                docker("image", "rm", "--no-prune", tag)


def journal_identity(path, environment):
    expected, = [line.split("=", 1)[1] for line in environment.read_text().splitlines()
                 if line.lower().startswith("agent__nodeid=")]
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        row = db.execute("SELECT Node, Journal FROM Owner WHERE Id=1").fetchone()
    if not row or not all(isinstance(value, str) for value in row):
        raise RuntimeError("Missing Agent journal owner")
    node, journal = map(UUID, row)
    if not node.int or node != UUID(expected) or not journal.int:
        raise RuntimeError("Journal identity mismatch")
    return node, journal


def smoke(root, role, tag):
    runtime = root / "4OpenAgent/runtime"
    args = ["--pull", "never", "--network", "none", "--read-only", "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges", "--tmpfs", "/tmp", "--env-file", runtime / f"{role}.env"]
    command = []
    with socket.socket(socket.AF_UNIX) as fixture:
        if role == "helper":
            # Never grant this test container an Engine socket. Supply only a
            # synthetic Docker version so the real Controller can open its API.
            for path in ("api", "owner"):
                (root / path).mkdir()
            fixture.bind(str(root / "version.sock"))
            fixture.listen(1)
            fixture.settimeout(15)
            # The disposable API socket belongs to the calling test user.
            args += ["--user", f"{os.getuid()}:{os.getgid()}", "-e", "HOME=/tmp",
                     "-e", "CONTROL_AGENT=1", "-v", f"{root}/version.sock:/var/run/docker.sock:ro",
                     "-v", f"{root}/api:/run/4open", "-v", f"{root}/owner:/ownership",
                     "-v", f"{runtime}/catalog:/catalog:ro"]
        else:
            args += ["-v", f"{runtime}/{role}:/credentials:ro"]
            if role == "host":
                args += ["--mount", "type=volume,target=/authority", "-v", f"{runtime}/catalog:/catalog:ro"]
                command = ["--init-db"]
            else:
                args += ["--mount", "type=volume,target=/var/lib/4open-agent"]
        containers = {}
        try:
            image = docker("image", "inspect", "--format", "{{.Id}}", tag)
            container = create(root, secrets.token_hex(8), containers, role, image, args, command)
            docker("start", container)
            if role == "host":
                if docker("wait", container, timeout=60) != "0":
                    raise RuntimeError("Failed to prepare the isolated authority")
                docker("cp", f"{container}:/authority/control.db", root / "control.db")
                if not (root / "control.db").stat().st_size:
                    raise RuntimeError("The authority database is empty")
            elif role == "helper":
                with fixture.accept()[0] as stream:
                    stream.settimeout(5)
                    with stream.makefile("rb") as request:
                        if not request.readline(4096).startswith(b"GET /version HTTP/"):
                            raise ValueError("Unexpected Engine call")
                        for _ in range(32):
                            if request.readline(4096) == b"\r\n":
                                break
                        else:
                            raise ValueError("Missing header terminator")
                    body = b'{"ApiVersion":"1.52","MinAPIVersion":"1.44","Os":"linux"}'
                    stream.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n"
                                   b"Content-Length: %d\r\n\r\n" % len(body) + body)
                until = time.monotonic() + 15
                while True:
                    try:
                        with socket.socket(socket.AF_UNIX) as probe:
                            probe.settimeout(1)
                            probe.connect(str(root / "api/control.sock"))
                        break
                    except (FileNotFoundError, ConnectionRefusedError, TimeoutError):
                        if time.monotonic() >= until:
                            raise TimeoutError("Controller did not accept a local connection")
                        time.sleep(0.1)
            else:
                target = root / "steps.db"
                until = time.monotonic() + 15
                while True:
                    proc = subprocess.run(["docker", "--host", "unix:///var/run/docker.sock", "cp",
                                           f"{container}:/var/lib/4open-agent/steps.db", target],
                                          capture_output=True, timeout=10)
                    if proc.returncode == 0 and target.stat().st_size:
                        break
                    if time.monotonic() >= until:
                        raise TimeoutError("Agent did not create its journal on the new volume")
                    time.sleep(0.2)
                journal_identity(target, runtime / "agent.env")
            if role != "host" and docker("inspect", "-f", "{{.State.Running}}", container, timeout=5) != "true":
                raise RuntimeError(f"{role} stopped during its readiness check")
        finally:
            if containers:
                docker("rm", "-f", "-v", *containers.values())
    print(f"{role} started on the isolated Linux Engine.", flush=True)


def check(folder, expected, root, engine):
    images = unpack(folder, expected, root)
    node = root / "4OpenAgent"
    subprocess.run(["dotnet", root / "4OpenAdmin/4OpenAdmin.Console.dll", "--validate-world", YAML],
                   cwd=root, check=True, timeout=30)
    subprocess.run([sys.executable, "-B", "bootstrap.py", "init"], cwd=node, check=True, timeout=90)
    ids = (node / "image-ids").read_text().splitlines()
    if engine:
        subprocess.run(["docker", "compose", "--profile", "first", "config", "--quiet"], cwd=node, check=True)
    with tarfile.open(fileobj=io.BytesIO(images)) as archive:
        manifest = json.load(archive.extractfile("manifest.json"))
        for role, record, identity in zip(COMPONENTS, manifest, ids, strict=True):
            tag = f"open-lab/{role}:check-{secrets.token_hex(12)}"
            data = single_image(archive, record, identity, role, tag)
            if engine:
                with temporary_image(data, identity, tag):
                    smoke(root, role, tag)
    print("Signed pilot set verified.")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("folder", type=Path)
    cli.add_argument("--key-sha256", required=True, help="Independent SHA256 of release.pem")
    cli.add_argument("--docker", action="store_true", help="Load temporary tags and smoke-test each isolated image")
    args = cli.parse_args()
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="fop-sdk-release-") as directory:
        check(args.folder, args.key_sha256, Path(directory), args.docker)
