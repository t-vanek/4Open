"""Registry references and their Linux x86-64 Docker image IDs for this lab release."""
import platform
import re
import subprocess


CLI = ["docker", "--host", "unix:///var/run/docker.sock"]
RUNTIME = "mcr.microsoft.com/dotnet/runtime-deps@sha256:60f122b04983d628ade272415da828786a987d929162c9e73c7e7baf6a8c2871"
POSTGRES = "postgres@sha256:af0fdbc877fc571fd90e131fc083cd84b6ab35e2123a34192592c016cffb8428"
# Docker save/load preserves the configuration digest. It does not preserve the
# registry's multi-architecture index digest, nor must it introduce a local tag.
IMAGES = {
    RUNTIME: "sha256:52fdb24b625b9b08d0fa599bf3d0a5ed7e63ff558963c50e2315a8371d5057f7",
    POSTGRES: "sha256:14ade0acda6af2a51c3d6710bc2b8a16f12e58eb147907ec754ae7c332cb8178",
}


class LabImageError(RuntimeError):
    """A missing or incompatible lab image is an operator-facing error."""


def runtime_image(reference=RUNTIME, *, offline=False):
    if reference not in IMAGES:
        raise ValueError("Unknown lab image")
    expected = IMAGES[reference]
    lookup = expected if offline else reference
    command = [*CLI, "image", "inspect", "--format", "{{.Id}} {{.Os}} {{.Architecture}}", lookup]
    result = subprocess.run(command, capture_output=True, text=True, timeout=30)
    if result.returncode:
        if offline:
            name = "postgres" if reference == POSTGRES else "runtime"
            raise LabImageError(f"Missing offline image {expected}. Check the local Docker Engine and "
                                f"load the verified 4OpenLab-{name}-linux-amd64.tar.gz archive.")
        subprocess.run([*CLI, "pull", reference], check=True, stdout=subprocess.DEVNULL, timeout=600)
        result = subprocess.run(command, check=True, capture_output=True, text=True, timeout=30)
    fields = result.stdout.split()
    if len(fields) != 3 or fields[1] != "linux" or not re.fullmatch("sha256:[0-9a-f]{64}", fields[0]):
        raise LabImageError("Docker did not return a valid Linux image ID")
    amd64 = offline or platform.machine().lower() in ("amd64", "x86_64")
    if (amd64 and fields[2] != "amd64") or (fields[2] == "amd64" and fields[0] != expected):
        raise LabImageError(f"Expected linux/amd64 image {expected}")
    return fields[0]
