"""Shared helpers for recovery checks confined to a disposable lab."""
import os
from pathlib import Path
import platform
import subprocess

from journey import DATABASE
from lab_images import CLI
from run import HERE


def psql(db):
    return [*CLI, "exec", "-i", "--env", "PGPASSWORD", db.pg, "psql", "-XqAt",
            "-v", "ON_ERROR_STOP=1", "-U", "postgres", "-d", DATABASE]


def query(db, sql, *options):
    result = subprocess.run([*psql(db), *options], env=dict(os.environ, PGPASSWORD=db.admin),
                            input=sql, text=True, capture_output=True, timeout=10)
    if result.returncode:
        raise RuntimeError("Lab database verification failed. " + result.stderr[-512:])
    return result.stdout.strip()


def add_options(parser):
    parser.add_argument("--standalone", type=Path, nargs="?", const=HERE,
                        help="Use this unpacked 4OpenLab or provide its verified directory")
    parser.add_argument("--offline", action="store_true", help="Never pull any images. Requires --standalone.")


def prepare(parser, root, standalone, offline):
    if offline and not standalone:
        parser.error("--offline requires --standalone and the preloaded lab images.")
    if not Path("/var/run/docker.sock").is_socket():
        parser.error("Use a local Linux Docker Engine")
    if standalone:
        build = standalone.resolve(strict=True) / "game"
        app = build / "FourOpen.Game.Lab"
        if platform.machine().lower() not in ("x86_64", "amd64") or not app.is_file() or not os.access(app, os.X_OK):
            parser.error("Use the verified, unpacked 4OpenLab for Linux x86-64.")
        # Comparing a developer checkout to an external build checks compatibility.
        # Within the signed distribution all of these resources are under game/.
        if build.parent != HERE and any((build / p.name).read_bytes() != p.read_bytes() for p in (
                HERE / "journey.sql", HERE / "journey_verify.sql",
                HERE.parents[1] / "Servers/FourOpen.Game.Persistence/Migrations/001_local.sql",
                HERE.parents[1] / "docs/modularni-jadro/Europe.v2.example.yaml")):
            parser.error("Use the matching signed lab release")
        return build
    if not (HERE / "FourOpen.Game.Lab.csproj").is_file():
        parser.error("Use --standalone with the packaged lab.")
    build = root / "build"
    subprocess.run(["dotnet", "publish", HERE, "-c", "Release", "-p:UseAppHost=false", "-o", build],
                   check=True)
    return build
