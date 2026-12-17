"""Verify synthetic pilot archives with a disposable signing key, without Docker or the SDK."""
from functools import partial
import gzip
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

HERE = Path(__file__).resolve().parent
with patch.object(sys, "path", [str(HERE), str(HERE.parents[1] / "deploy/distributed"), *sys.path]):
    import check_release
    import sdk_images


def archive(entries, mode="w"):
    data = io.BytesIO()
    with tarfile.open(fileobj=data, mode=mode) as output:
        for path, content in entries:
            member = tarfile.TarInfo(path)
            if isinstance(content, str):
                member.type = tarfile.SYMTYPE
                member.linkname = content
                output.addfile(member)
            else:
                member.size = len(content)
                output.addfile(member, io.BytesIO(content))
    return data.getvalue()


class SignedReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.key = self.root / "ephemeral.pem"
        public = self.root / "release.pem"
        subprocess.run(["openssl", "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:prime256v1",
                        "-out", self.key], check=True, timeout=10)
        subprocess.run(["openssl", "pkey", "-in", self.key, "-pubout", "-out", public], check=True, timeout=10)
        self.fingerprint = sha256(public.read_bytes()).hexdigest()
        self.agent = self.root / "4OpenAgent-linux-amd64-pilot.tar.gz"
        self.admin = self.root / "4OpenAdmin-pilot.tar.gz"
        self.sign(self.agent, [("4OpenAgent/" + name, name.encode()) for name in sorted(check_release.AGENT)])
        self.console = ("4OpenAdmin/4OpenAdmin.Console.dll", b"console")
        self.sign(self.admin, [self.console])

    def sign(self, path, entries):
        path.write_bytes(archive(entries, "w:gz"))
        subprocess.run(["openssl", "dgst", "-sha256", "-sign", self.key, "-out", str(path) + ".sig", path],
                       check=True, timeout=10)

    def unpack(self, destination, fingerprint=None):
        # Keep expected OpenSSL verification errors out of the test runner's stderr.
        with patch.object(subprocess, "run", partial(subprocess.run, capture_output=True)):
            return check_release.unpack(self.root, fingerprint or self.fingerprint, destination)

    def test_only_the_trusted_key_allows_extraction(self):
        with self.assertRaises(ValueError):
            self.unpack(self.root, "0" * 64)
        self.assertFalse((self.root / "4OpenAgent").exists())
        self.assertEqual(self.unpack(self.root), b"images.tar")
        self.assertEqual((self.root / self.console[0]).read_bytes(), self.console[1])
        self.assertEqual((self.root / "4OpenAgent/bootstrap.py").read_bytes(), b"bootstrap.py")

    def test_both_signatures_must_be_valid_before_either_archive_is_extracted(self):
        for path in (self.agent, self.admin):
            for target in (path, Path(str(path) + ".sig")):
                with self.subTest(target=target.name):
                    data = target.read_bytes()
                    target.write_bytes(data[:-1] + bytes([data[-1] ^ 1]))
                    with self.assertRaises(subprocess.CalledProcessError):
                        self.unpack(self.root)
                    self.assertFalse((self.root / "4OpenAgent").exists())
                    self.assertFalse((self.root / "4OpenAdmin").exists())
                    target.write_bytes(data)

    def test_signed_members_must_be_unique_regular_files_in_the_expected_directory(self):
        for entry in (("4OpenAdmin/../outside.dll", b"bad"), ("4OpenAdmin/link.dll", "4OpenAdmin.Console.dll"),
                      ("4OpenAdmin/tool.sh", b"bad"), self.console):
            with self.subTest(path=entry[0]), tempfile.TemporaryDirectory(dir=self.root) as out:
                self.sign(self.admin, [self.console, entry])
                with self.assertRaises(ValueError):
                    self.unpack(Path(out))
                self.assertFalse((Path(out) / "outside.dll").exists())


class SdkImageTests(unittest.TestCase):
    project = "4OpenAgent/FourOpen.Agent.Worker"
    tag = "open-lab/agent:disposable"

    def image(self, settings=None, **platform):
        contents = [("base", b"runtime"), ("app/FourOpen.Agent.Worker.dll", b"application")]
        layers = [archive([entry]) for entry in contents]
        compressed = [gzip.compress(data, mtime=0) for data in layers]
        defaults = {"Entrypoint": ["dotnet", "/app/FourOpen.Agent.Worker.dll"], "User": "1654",
                    "WorkingDir": "/app/", "Env": ["APP_UID=1654", "ASPNETCORE_HTTP_PORTS=8080",
                                                   "DOTNET_EnableDiagnostics=1"]}
        config = {"os": "linux", "architecture": "amd64", "config": defaults | (settings or {}), **platform,
                  "rootfs": {"diff_ids": ["sha256:" + sha256(layer).hexdigest() for layer in layers]}}
        data = json.dumps(config).encode()
        digest = sha256(data).hexdigest()
        paths = [sha256(layer).hexdigest() + "/layer.tar" for layer in compressed]
        manifest = {"Config": digest + ".json", "RepoTags": ["open-local/agent:dev"], "Layers": paths}
        files = {manifest["Config"]: data, **dict(zip(paths, compressed))}
        return manifest, "sha256:" + digest, files

    def test_local_copy_changes_only_the_tag(self):
        manifest, identity, files = self.image()
        expected = dict(manifest, RepoTags=[self.tag])
        with tarfile.open(fileobj=io.BytesIO(archive(files.items()))) as source:
            copy = check_release.single_image(source, manifest, identity, "agent", self.tag)
        with tarfile.open(fileobj=io.BytesIO(copy)) as result:
            self.assertCountEqual(result.getnames(), [*files, "manifest.json"])
            self.assertEqual(json.load(result.extractfile("manifest.json")), [expected])
            for path, data in files.items():
                self.assertEqual(result.extractfile(path).read(), data)

    def test_rejects_mismatched_identity_platform_role_and_unexpected_layers(self):
        for case in ("id", "role", "os", "architecture", "config", "path", "symlink", "compressed", "diff"):
            with self.subTest(case=case):
                platform = {"os": {"os": "windows"}, "architecture": {"architecture": "arm64"}}.get(case, {})
                manifest, identity, files = self.image(**platform)
                layer = manifest["Layers"][-1]
                if case == "config":
                    wrong = "0" * 64 + ".json"
                    files[wrong] = files.pop(manifest["Config"])
                    manifest["Config"] = wrong
                elif case == "path":
                    manifest["Layers"][-1] = "../layer.tar"
                    files["../layer.tar"] = files.pop(layer)
                elif case == "symlink":
                    files[layer.removesuffix("layer.tar") + "payload"] = files[layer]
                    files[layer] = "payload"
                elif case == "compressed":
                    # Different gzip mtime, identical uncompressed bytes.
                    files[layer] = gzip.compress(gzip.decompress(files[layer]), mtime=1)
                elif case == "diff":
                    # Valid compressed digest, wrong uncompressed content.
                    replacement = gzip.compress(archive([("changed", b"data")]), mtime=0)
                    manifest["Layers"][-1] = sha256(replacement).hexdigest() + "/layer.tar"
                    files[manifest["Layers"][-1]] = replacement
                with tarfile.open(fileobj=io.BytesIO(archive(files.items()))) as source:
                    with self.assertRaises(ValueError):
                        check_release.single_image(source, manifest, "sha256:" + "0" * 64 if case == "id" else identity,
                                                  "host" if case == "role" else "agent", self.tag)

    def merge(self, manifest, files):
        files["manifest.json"] = json.dumps([manifest]).encode()
        output = io.BytesIO()
        with tarfile.open(fileobj=io.BytesIO(archive(files.items()))) as source, \
                tarfile.open(fileobj=output, mode="w") as target:
            merged, identity = sdk_images.merge("agent", self.project, source, target, {})
        return merged, identity, output.getvalue()

    def test_merge_rejects_a_modified_layer_or_unexpected_runtime_settings(self):
        for options in ({}, {"architecture": "arm64"}, {"settings": {"WorkingDir": "/opt/"}},
                        {"settings": {"Env": ["APP_UID=1654", "APP_UID=1654"]}},
                        {"settings": {"Env": ["APP_UID=0"]}}, {"settings": {"Env": []}}):
            with self.subTest(options=options):
                manifest, _, files = self.image(**options)
                if not options:
                    files[manifest["Layers"][0]] += b"modified"
                with self.assertRaises(ValueError):
                    self.merge(manifest, files)

    def test_agent_merge_adds_private_writable_journal_and_updates_content_ids(self):
        manifest, _, files = self.image()
        merged, identity, output = self.merge(manifest, files)
        with tarfile.open(fileobj=io.BytesIO(output)) as result:
            config = result.extractfile(merged["Config"]).read()
            self.assertEqual(identity, "sha256:" + sha256(config).hexdigest())
            base, app = merged["Layers"]
            self.assertEqual(result.extractfile(base).read(), files[manifest["Layers"][0]])
            data = result.extractfile(app).read()
            self.assertEqual(app, sha256(data).hexdigest() + "/layer.tar")
            raw = gzip.decompress(data)
            self.assertEqual(json.loads(config)["rootfs"]["diff_ids"][-1], "sha256:" + sha256(raw).hexdigest())
        with tarfile.open(fileobj=io.BytesIO(raw)) as layer:
            self.assertEqual(layer.extractfile("app/FourOpen.Agent.Worker.dll").read(), b"application")
            journal = layer.getmember("var/lib/4open-agent")
            self.assertTrue(journal.isdir())
            self.assertEqual((journal.uid, journal.mode), (1654, 0o700))


if __name__ == "__main__":
    unittest.main()
