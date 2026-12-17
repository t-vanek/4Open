"""Publish the probe and World, then run them on loopback in a disposable Linux container."""
import argparse
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
WORLD = HERE.parents[1] / "Servers" / "TWorldSvr.Net" / "TWorld.Server" / "TWorld.Server.csproj"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", help="Optional NuGet source for both builds")
    parser.add_argument("--mode", choices=("channel", "region", "both"), default="both")
    args = parser.parse_args()
    with TemporaryDirectory(prefix="map-visibility-") as directory:
        root = Path(directory)
        for folder, project in (("probe", HERE / "MapVisibility.csproj"), ("world", WORLD)):
            command = ["dotnet", "publish", project, "-c", "Release", "-o", root / folder,
                       "--artifacts-path", root / "build", "-p:UseAppHost=false"]
            if args.source:
                command.extend(["--source", args.source])
            subprocess.run(command, check=True)

        # Neither the repository nor any host certificate is mounted. No ports are exposed.
        for mode in ("channel", "region") if args.mode == "both" else (args.mode,):
            subprocess.run([
                "docker", "run", "--rm", "--network", "none", "--read-only",
                "--tmpfs", "/tmp:rw,nosuid,nodev,size=32m", "--workdir", "/tmp",
                "--mount", f"type=bind,source={root / 'probe'},target=/probe,readonly",
                "--mount", f"type=bind,source={root / 'world'},target=/world,readonly",
                "mcr.microsoft.com/dotnet/aspnet:10.0",
                "timeout", "--kill-after=5s", "75s", "dotnet", "/probe/MapVisibility.dll", mode
            ], check=True)


if __name__ == "__main__":
    main()
