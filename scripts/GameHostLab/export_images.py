"""Export an installed Linux lab image by its pinned ID, without repository tags."""
import gzip
from hashlib import sha256
import json
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import zlib

from lab_images import CLI, IMAGES


CHUNK = 1024 * 1024
DOCUMENTS = {"manifest.json", "index.json", "oci-layout"}
PREFIX = "blobs/sha256/"
OCI = "application/vnd.oci.image."


def _object(pairs):
    obj = dict(pairs)
    if (len(obj) != len(pairs) or obj.get("RepoTags") not in (None, [])
            or "org.opencontainers.image.ref.name" in obj or "io.containerd.image.name" in obj):
        raise ValueError("Duplicate JSON key or tagged Docker archive")
    return obj


def _read(path):
    # Keep only small metadata in memory. Layer names cover the raw layer bytes
    # produced by the Linux Docker Engine classic store.
    seen, files = set(), {}
    with gzip.open(path, "rb") as source, tarfile.open(fileobj=source, mode="r|", bufsize=CHUNK) as archive:
        for item in archive:
            name = item.name
            if name in seen or len(seen) >= 128:
                raise ValueError("Duplicate or excess Docker archive entries")
            seen.add(name)
            if item.isdir() and name in ("blobs", "blobs/sha256"):
                continue
            if (item.type not in (tarfile.REGTYPE, tarfile.AREGTYPE) or item.issparse() or item.size <= 0
                    or name not in DOCUMENTS and not re.fullmatch(PREFIX + "[a-f0-9]{64}", name)):
                raise ValueError("Unexpected Docker archive member")
            with archive.extractfile(item) as stream:
                data = stream.read() if item.size <= CHUNK else None
                digest = sha256(data or b"")
                if data is None:
                    while chunk := stream.read(CHUNK):
                        digest.update(chunk)
            if name not in DOCUMENTS and name != PREFIX + digest.hexdigest():
                raise ValueError("Docker blob digest mismatch")
            files[name] = (item.size, data)
        # Drain the gzip trailer for CRC verification and reject a second archive.
        while chunk := archive.fileobj.read(CHUNK):
            if chunk.strip(b"\0"):
                raise ValueError("Unexpected data following Docker archive")
    return files


def _blob(digest):
    if not re.fullmatch("sha256:[a-f0-9]{64}", digest):
        raise ValueError("Expected a complete Docker image digest")
    return PREFIX + digest[7:]


def _verify(files, expected):
    def document(name):
        return json.loads(files[name][1], object_pairs_hook=_object)

    def descriptor(item, media):
        name = _blob(item["digest"])
        if item["mediaType"] != OCI + media or item["size"] != files[name][0]:
            raise ValueError("OCI descriptor type or size mismatch")
        used.add(name)
        return name

    index = document("index.json")
    manifest = document("manifest.json")
    if (document("oci-layout") != {"imageLayoutVersion": "1.0.0"} or index["schemaVersion"] != 2
            or index["mediaType"] != OCI + "index.v1+json"
            or len(manifest) != len(expected) or len(index["manifests"]) != len(expected)):
        raise ValueError("Expected exactly the requested untagged OCI images")

    # Both Docker's manifest and the OCI index must bind exactly the same raw
    # layers, in order, to each pinned config. The images can appear in either order.
    used, layers = set(DOCUMENTS), {}
    for image in manifest:
        name = image["Config"]
        expected.remove(name)
        config = document(name)
        paths = [_blob(diff) for diff in config["rootfs"]["diff_ids"]]
        if (config["os"] != "linux" or config["architecture"] != "amd64" or config["rootfs"]["type"] != "layers"
                or not paths or paths != image["Layers"]):
            raise ValueError("Image platform or layer list does not match the pinned config")
        layers[name] = paths
    layer_count = sum(map(len, layers.values()))
    for item in index["manifests"]:
        if "platform" in item and (item["platform"]["os"], item["platform"]["architecture"]) != ("linux", "amd64"):
            raise ValueError("OCI index does not describe the pinned Linux amd64 image")
        image = document(descriptor(item, "manifest.v1+json"))
        config = descriptor(image["config"], "config.v1+json")
        paths = [descriptor(layer, "layer.v1.tar") for layer in image["layers"]]
        if image["schemaVersion"] != 2 or layers.pop(config) != paths:
            raise ValueError("OCI and Docker image manifests disagree")

    # Classic Docker also writes one unreferenced legacy JSON record per layer.
    metadata = files.keys() - used
    if len(metadata) > layer_count:
        raise ValueError("Excess legacy Docker metadata")
    for name in metadata:
        legacy = document(name)
        if (not re.fullmatch("[a-f0-9]{64}", legacy["id"]) or legacy["os"] != "linux"
                or "container_config" not in legacy or "rootfs" in legacy):
            raise ValueError("Unexpected non-layer blob")


def _identity(repository):
    if not isinstance(repository, str) or repository not in IMAGES:
        raise ValueError("Unknown lab image reference")
    return IMAGES[repository]


def verify_images(path: Path, repository: str | None = None) -> None:
    expected = ({_blob(identity) for identity in IMAGES.values()} if repository is None
                else {_blob(_identity(repository))})
    if path.is_symlink() or not path.is_file():
        raise ValueError("Expected a regular Docker image archive")
    try:
        _verify(_read(path), expected)
    except (OSError, EOFError, zlib.error, tarfile.TarError, KeyError, TypeError, RecursionError) as error:
        raise ValueError("Invalid Docker image archive") from error


def export_images(destination: Path, repository: str) -> None:
    # Docker 29 can lose one OCI descriptor when saving two untagged IDs together.
    identity = _identity(repository)
    _blob(identity)
    installed = json.loads(subprocess.check_output([*CLI, "image", "inspect", repository], timeout=30))
    if not isinstance(installed, list) or len(installed) != 1 or not isinstance(installed[0], dict):
        raise ValueError("Expected one installed lab image")
    image = installed[0]
    if (image.get("Id") != identity or image.get("Os") != "linux" or image.get("Architecture") != "amd64"
            or not isinstance(image.get("RepoDigests"), list) or repository not in image["RepoDigests"]):
        raise ValueError("Installed lab image does not match its pin")

    target = destination.open("xb")
    try:
        command = [*CLI, "image", "save", identity]
        with target, gzip.GzipFile(filename="", fileobj=target, mode="wb", compresslevel=5, mtime=0) as output, \
                subprocess.Popen(command, stdout=subprocess.PIPE) as process:
            try:
                shutil.copyfileobj(process.stdout, output, length=CHUNK)
                status = process.wait(timeout=30)
            except BaseException:
                process.kill()
                raise
            if status:
                raise subprocess.CalledProcessError(status, command)
        verify_images(destination, repository)
    except BaseException:
        destination.unlink(missing_ok=True)
        raise
