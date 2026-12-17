#!/usr/bin/env python3
"""Publish and sign the standalone Linux amd64 Game Host v2 lab."""
import argparse
from hashlib import sha256
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
WORLD = "Europe.v2.example.yaml"
PROJECTS = {
    "game": HERE / "FourOpen.Game.Lab.csproj",
    "admin": ROOT / "Tools/4OpenAdmin/src/4OpenAdmin.Console/4OpenAdmin.Console.csproj",
}


def openssl(*args):
    return subprocess.run(["openssl", *args], check=True, stdout=subprocess.PIPE).stdout


def checksum(path):
    digest = sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def package(output, key, *, offline=False):
    destination = Path(os.path.abspath(output))
    if destination != output.resolve() or destination.exists() or destination.is_symlink():
        raise ValueError("Choose a new release directory without symbolic links")
    key = key.resolve(strict=True)
    if not key.is_file():
        raise ValueError("Expected an ECDSA private key file")
    openssl("pkey", "-in", key, "-check", "-noout")
    destination.parent.mkdir(parents=True, exist_ok=True)

    # Stage on the destination filesystem so a single rename publishes the verified set.
    with tempfile.TemporaryDirectory(prefix=".4open-lab-", dir=destination.parent) as tmp:
        final = Path(tmp) / "publish"
        final.mkdir()
        public = final / "release.pem"
        openssl("pkey", "-in", key, "-pubout", "-out", public)
        if b":id-ecPublicKey" not in openssl("asn1parse", "-in", public).split():
            raise ValueError("An ECDSA signing key is required")

        def sign(path):
            signature = final / (path.name + ".sig")
            openssl("dgst", "-sha256", "-sign", key, "-out", signature, path)
            openssl("dgst", "-sha256", "-verify", public, "-signature", signature, path)

        if offline:
            from export_images import export_images
            from lab_images import POSTGRES, RUNTIME
            # Some Docker versions omit the second untagged ID from an OCI
            # index during a combined save. Keep one unambiguous index per ID.
            images = []
            for name, reference in (("runtime", RUNTIME), ("postgres", POSTGRES)):
                image = final / f"4OpenLab-{name}-linux-amd64.tar.gz"
                export_images(image, reference)
                sign(image)
                images.append(image)

        lab = Path(tmp) / "4OpenLab"
        lab.mkdir()
        configuration = (ROOT / "docs/modularni-jadro" / WORLD,
                         ROOT / "Servers/FourOpen.Game.Persistence/Migrations/001_local.sql",
                         HERE / "journey.sql", HERE / "journey_verify.sql")
        helpers = ("run.py", "terminal.py", "controller.py", "journey.py", "lab_images.py",
                   "journey_probe.py", "check_interruption.py", "interruption_verify.sql",
                   "check_restore.py", "restore_verify.sql", "restore_access.sql", "README.md")
        for source in (*(HERE / helper for helper in helpers), *configuration):
            if source.is_symlink() or not source.is_file() or source.samefile(key):
                raise ValueError(f"Invalid public lab input: {source}")
            if source not in configuration:
                shutil.copyfile(source, lab / source.name)

        executables = set()
        for name, project in PROJECTS.items():
            target = lab / name
            target.mkdir()
            subprocess.run(["dotnet", "publish", project, "-c", "Release", "-r", "linux-x64",
                            "--self-contained", "true", "-p:UseAppHost=true", "-p:DebugType=None",
                            "-p:DebugSymbols=false", "-o", target], check=True)
            executable = target / project.stem
            if not executable.is_file() or not executable.stat().st_size:
                raise ValueError(f"Missing app host: {executable.name}")
            executables.add(executable)

        for source in configuration:
            published = lab / "game" / source.name
            if published.is_symlink() or published.read_bytes() != source.read_bytes():
                raise ValueError(f"Unexpected published input: {source.name}")
        archive = final / "4OpenLab-linux-amd64.tar.gz"
        with tarfile.open(archive, "w:gz", compresslevel=5, dereference=True) as tar:
            for path in (lab, *sorted(lab.rglob("*"))):
                if path.is_symlink() or not (path.is_dir() or path.is_file()) or path.samefile(key):
                    raise ValueError(f"Unsafe lab entry: {path.name}")
                if path.suffix.lower() == ".pdb":
                    continue
                member = tar.gettarinfo(str(path), path.relative_to(tmp).as_posix())
                member.uid = member.gid = 0
                member.uname = member.gname = ""
                member.mode = 0o755 if member.isdir() or path in executables or member.mode & 0o111 else 0o644
                if member.isdir():
                    tar.addfile(member)
                else:
                    with path.open("rb") as stream:
                        tar.addfile(member, stream)

        sign(archive)
        if offline:
            # Bind the three files to one release, even if a publisher reuses a key.
            manifest = final / "SHA256SUMS"
            manifest.write_bytes("".join(f"{checksum(path)}  {path.name}\n"
                                         for path in (archive, *images)).encode("ascii"))
            sign(manifest)
        if destination.exists() or destination.resolve() != destination or destination.is_symlink():
            raise ValueError("Release directory changed during packaging")
        final.rename(destination)
        print(destination / archive.name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--offline", action="store_true", help="Also export the two pinned Linux x64 Docker images")
    parser.add_argument("OUTPUT_DIRECTORY", type=Path)
    parser.add_argument("RELEASE_SIGNING_KEY", type=Path)
    args = parser.parse_args()
    try:
        package(args.OUTPUT_DIRECTORY, args.RELEASE_SIGNING_KEY, offline=args.offline)
    except (ValueError, OSError, RuntimeError, subprocess.SubprocessError) as err:
        parser.error(str(err))
