"""Assemble the three pilot images directly from .NET 10 Docker archives, without a daemon."""
from hashlib import sha256
import gzip
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile


SERVERS = Path(__file__).resolve().parents[2] / "Servers"
# Order is part of bootstrap.check_images(). The SDK creates the application
# layer. Runtime flags, entry points and the journal must match the Dockerfiles.
COMPONENTS = (
    ("agent", "4OpenAgent/FourOpen.Agent.Worker"),
    ("helper", "4OpenOrchestrator/FourOpen.Orchestrator.Docker"),
    ("host", "4OpenOrchestrator/FourOpen.Orchestrator.Host"),
)


def encode(value):
    return json.dumps(value, separators=(",", ":"), sort_keys=True).encode("utf-8")


def add(archive, path, data):
    entry = tarfile.TarInfo(path)
    entry.size = len(data)
    archive.addfile(entry, io.BytesIO(data))


def agent_layer(data):
    # A new Docker volume inherits this directory's owner and permissions.
    # It must be writable by APP_UID even with a read-only container filesystem.
    content = io.BytesIO(gzip.decompress(data))
    with tarfile.open(fileobj=content, mode="a") as archive:
        journal = tarfile.TarInfo("var/lib/4open-agent")
        journal.type = tarfile.DIRTYPE
        journal.mode = 0o700
        journal.uid = 1654
        archive.addfile(journal)
    return gzip.compress(content.getvalue(), compresslevel=5, mtime=0)


def merge(component, project, source, output, copied):
    manifest, = json.load(source.extractfile("manifest.json"))
    config = json.load(source.extractfile(manifest["Config"]))
    tag = f"open-local/{component}:dev"
    settings = config["config"]
    assembly = Path(project).name
    if (manifest["RepoTags"] != [tag] or config["os"] != "linux" or config["architecture"] != "amd64"
            or settings.get("WorkingDir", "").rstrip("/") != "/app"
            or [e for e in settings["Env"] if e.startswith("APP_UID=")] != ["APP_UID=1654"]
            or settings["Entrypoint"] != ["dotnet", f"/app/{assembly}.dll"]
            or settings["User"] != ("1654" if component == "agent" else "root")):
        raise ValueError(f"Unexpected SDK image for {component}")
    if component != "host":
        settings["Env"] = [s for s in settings["Env"]
                           if not s.startswith(("ASPNETCORE_HTTP_PORTS=", "DOTNET_EnableDiagnostics="))]
        settings["Env"].extend(["ASPNETCORE_HTTP_PORTS=", "DOTNET_EnableDiagnostics=0"])
        settings.pop("ExposedPorts", None)
    else:
        settings["ExposedPorts"] = {"7443/tcp": {}}

    layers, ids = manifest["Layers"], config["rootfs"]["diff_ids"]
    if len(layers) != len(ids) or not layers:
        raise ValueError("Invalid layer list")
    for i, name in enumerate(layers):
        if name in copied:
            if copied[name] != ids[i]:
                raise ValueError("Inconsistent shared layer")
            continue
        data = source.extractfile(name).read()
        if name != sha256(data).hexdigest() + "/layer.tar":
            raise ValueError("Invalid SDK layer digest")
        if component == "agent" and i == len(ids) - 1:
            data = agent_layer(data)
            layers[i] = sha256(data).hexdigest() + "/layer.tar"
            ids[i] = "sha256:" + sha256(gzip.decompress(data)).hexdigest()
        add(output, layers[i], data)
        copied[layers[i]] = ids[i]

    data = encode(config)
    identity = sha256(data).hexdigest()
    manifest["Config"] = identity + ".json"
    add(output, manifest["Config"], data)
    return manifest, "sha256:" + identity


def build(destination, base):
    if not re.fullmatch("sha256:[a-f0-9]{64}", base):
        raise ValueError("Supply the trusted linux/amd64 or multi-platform digest of dotnet/aspnet:10.0")
    manifests, identities, layers = [], [], {}
    with tarfile.open(destination / "images.tar", mode="x") as output:
        for component, project in COMPONENTS:
            with tempfile.TemporaryDirectory() as temp:
                archive = Path(temp) / "image.tar"
                subprocess.run([
                    "dotnet", "publish", SERVERS / project, "-c", "Release", "-p:ContainerRuntimeIdentifier=linux-x64",
                    "--self-contained", "false", "-p:UseAppHost=false", "-p:EnableSdkContainerSupport=true",
                    "-t:PublishContainer", "-p:ContainerRepository=open-local/" + component,
                    "-p:ContainerImageTag=dev", "-p:ContainerBaseImage=mcr.microsoft.com/dotnet/aspnet@" + base,
                    "-p:ContainerUser=" + ("1654" if component == "agent" else "root"),
                    "-p:ContainerArchiveOutputPath=" + str(archive), "-o", Path(temp) / "app"
                ], check=True)
                with tarfile.open(archive) as source:
                    manifest, identity = merge(component, project, source, output, layers)
                manifests.append(manifest)
                identities.append(identity)
        add(output, "manifest.json", encode(manifests))
    (destination / "image-ids").write_text("".join(identity + "\n" for identity in identities))


if __name__ == "__main__":
    build(Path(sys.argv[1]), sys.argv[2])
