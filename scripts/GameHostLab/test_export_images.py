"""Verify offline Docker archives built entirely from synthetic layers and configs."""
from contextlib import ExitStack
from hashlib import sha256
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

with patch.object(sys, "path", [str(Path(__file__).resolve().parent), *sys.path]):
    import export_images


def encode(value):
    return json.dumps(value, separators=(",", ":")).encode()


def add(archive, name, data):
    entry = tarfile.TarInfo(name)
    entry.size = len(data)
    archive.addfile(entry, io.BytesIO(data))


def layer(name):
    raw = io.BytesIO()
    with tarfile.open(fileobj=raw, mode="w") as archive:
        add(archive, "app/fixture", name.encode())
    return raw.getvalue()


def descriptor(media_type, data):
    return dict(mediaType="application/vnd.oci.image." + media_type,
                digest="sha256:" + sha256(data).hexdigest(), size=len(data))


class VerifyImagesTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        stack.enter_context(patch.object(subprocess, "Popen", side_effect=AssertionError("External process")))
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.path = self.root / "images.tar.gz"
        self.images = {}
        stack.enter_context(patch.object(export_images, "IMAGES", self.images))
        self.prepare()

    def prepare(self, only=None, **platform):
        self.files, self.manifest = {}, []
        self.images.clear()
        self.index = dict(schemaVersion=2, mediaType="application/vnd.oci.image.index.v1+json", manifests=[])
        for name in ("runtime", "database"):
            raw = layer(name)
            layer_id = sha256(raw).hexdigest()
            config = encode({"os": "linux", "architecture": "amd64", **platform,
                             "rootfs": {"type": "layers", "diff_ids": ["sha256:" + layer_id]}})
            config_id = sha256(config).hexdigest()
            description = encode(dict(schemaVersion=2, mediaType="application/vnd.oci.image.manifest.v1+json",
                                      config=descriptor("config.v1+json", config),
                                      layers=[descriptor("layer.v1.tar", raw)]))
            entry = descriptor("manifest.v1+json", description)
            # The pinned registry index is distinct from the exported platform manifest.
            registry_id = sha256(("registry-index/" + name).encode()).hexdigest()
            repository = f"example.invalid/{name}@sha256:{registry_id}"
            self.images[repository] = "sha256:" + config_id
            # Keep both pins installed even when writing only one image.
            if only is not None and repository != only:
                continue
            self.index["manifests"].append(entry)
            self.files["blobs/sha256/" + sha256(description).hexdigest()] = description
            cfg_path, layer_path = "blobs/sha256/" + config_id, "blobs/sha256/" + layer_id
            self.files[cfg_path] = config
            self.files[layer_path] = raw
            self.manifest.append(dict(Config=cfg_path, RepoTags=None, Layers=[layer_path]))
        self.files["index.json"] = encode(self.index)
        self.files["oci-layout"] = encode({"imageLayoutVersion": "1.0.0"})

    def verify(self, extra=(), *, repository=None):
        with tarfile.open(self.path, "w:gz") as archive:
            add(archive, "manifest.json", encode(self.manifest))
            for name, data in [*self.files.items(), *extra]:
                if isinstance(data, tarfile.TarInfo):
                    archive.addfile(data)
                else:
                    add(archive, name, data)
        if repository is None:
            return export_images.verify_images(self.path)
        return export_images.verify_images(self.path, repository=repository)

    def test_single_export_is_bound_to_its_full_repository_pin_and_config(self):
        for repository in tuple(self.images):
            with self.subTest(repository=repository):
                self.prepare(only=repository)
                self.assertIsNone(self.verify(repository=repository))
                with self.assertRaises(ValueError):
                    self.verify()
                other = next(ref for ref in self.images if ref != repository)
                name, digest = repository.split("@")
                for wrong in (other, self.images[repository], name, "example.invalid/other@" + digest,
                              name + "@" + other.split("@")[1]):
                    with self.subTest(wrong=wrong), self.assertRaises(ValueError):
                        self.verify(repository=wrong)
                self.images[repository], self.images[other] = self.images[other], self.images[repository]
                with self.assertRaises(ValueError):
                    self.verify(repository=repository)

    def test_a_pair_is_not_a_valid_single_image_export(self):
        for repository in self.images:
            with self.subTest(repository=repository), self.assertRaises(ValueError):
                self.verify(repository=repository)

    def test_two_docker_images_with_only_one_oci_descriptor_are_rejected(self):
        # Docker 29.9.2 can omit the second index entry when saving two untagged IDs together.
        self.index["manifests"].pop()
        self.files["index.json"] = encode(self.index)
        with self.assertRaises(ValueError):
            self.verify()
        with self.assertRaises(ValueError):
            self.verify(repository=next(iter(self.images)))

    def test_exact_untagged_pair_is_accepted_in_either_order(self):
        self.assertIsNone(self.verify())
        self.manifest.reverse()
        self.manifest[0]["RepoTags"] = []
        self.assertIsNone(self.verify())

    def test_oci_index_layout_and_manifest_descriptors_are_required(self):
        for change in ("index.json", "oci-layout", "schemaVersion", "digest", "size"):
            with self.subTest(change=change):
                self.prepare()
                if change in self.files:
                    del self.files[change]
                elif change == "schemaVersion":
                    self.index[change] = 1
                    self.files["index.json"] = encode(self.index)
                else:
                    ref = self.index["manifests"][0]
                    ref[change] = "sha256:" + "f" * 64 if change == "digest" else ref["size"] + 1
                    self.files["index.json"] = encode(self.index)
                with self.assertRaises(ValueError):
                    self.verify()

    def test_rejects_docker_tags_and_oci_reference_annotations(self):
        self.manifest[1]["RepoTags"] = ["example.invalid/database:latest"]
        with self.assertRaises(ValueError):
            self.verify()
        for key in ("org.opencontainers.image.ref.name", "io.containerd.image.name"):
            with self.subTest(key=key):
                self.prepare()
                self.index["manifests"][0]["annotations"] = {key: "runtime:latest"}
                self.files["index.json"] = encode(self.index)
                with self.assertRaises(ValueError):
                    self.verify()

    def test_config_count_does_not_substitute_for_exact_identity_and_layer_binding(self):
        for change in ("missing", "extra", "duplicated", "swapped", "unpinned"):
            with self.subTest(change=change):
                self.prepare()
                first, second = self.manifest
                if change == "missing":
                    self.manifest.pop()
                elif change == "extra":
                    self.manifest.append(first)
                elif change == "duplicated":
                    self.manifest[1] = first
                elif change == "swapped":
                    first["Config"], second["Config"] = second["Config"], first["Config"]
                else:
                    self.images[next(iter(self.images))] = "sha256:" + "f" * 64
                with self.assertRaises(ValueError):
                    self.verify()

    def test_index_platform_must_agree_with_the_image(self):
        for os, arch, valid in (("linux", "amd64", True), ("linux", "arm64", False), ("windows", "amd64", False)):
            with self.subTest(os=os, arch=arch):
                self.index["manifests"][0]["platform"] = {"os": os, "architecture": arch}
                self.files["index.json"] = encode(self.index)
                if valid:
                    self.assertIsNone(self.verify())
                else:
                    with self.assertRaises(ValueError):
                        self.verify()

    def test_platform_is_checked_even_when_all_ids_match(self):
        for platform in ({"os": "windows"}, {"architecture": "arm64"}):
            with self.subTest(platform=platform):
                self.prepare(**platform)
                with self.assertRaises(ValueError):
                    self.verify()

    def test_corrupted_config_or_layer_is_rejected_even_if_still_parseable(self):
        for change in ("config", "layer", "missing config", "missing layer"):
            with self.subTest(change=change):
                self.prepare()
                first = self.manifest[0]
                path = first["Config"] if "config" in change else first["Layers"][0]
                if change.startswith("missing"):
                    del self.files[path]
                elif change == "config":
                    self.files[path] += b"\n"
                else:
                    self.files[path] = layer("replaced")
                with self.assertRaises(ValueError):
                    self.verify()

    def test_duplicate_tar_entries_and_unsafe_paths_are_rejected(self):
        config = self.manifest[0]["Config"]
        outside = self.root / "unexpected"
        for name, data in (("manifest.json", encode(self.manifest)), (config, self.files[config]),
                           ("../unexpected", b"x"), ("blobs/../unexpected", b"x"), (str(outside), b"x")):
            with self.subTest(path=name), self.assertRaises(ValueError):
                self.verify([(name, data)])
            self.assertFalse(outside.exists())

    def test_links_are_rejected_even_when_their_target_is_a_valid_member(self):
        for kind in (tarfile.SYMTYPE, tarfile.LNKTYPE):
            with self.subTest(kind=kind):
                alias = tarfile.TarInfo("blobs/sha256/" + "a" * 64)
                alias.type = kind
                target = self.manifest[0]["Config"]
                alias.linkname = Path(target).name if kind == tarfile.SYMTYPE else target
                with self.assertRaises(ValueError):
                    self.verify([(alias.name, alias)])


if __name__ == "__main__":
    unittest.main()
