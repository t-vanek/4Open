import os
from hashlib import sha256
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest


OPENSSL = shutil.which("openssl")
ARCHIVE = "4OpenLab-linux-amd64.tar.gz"
WORLD = "Europe.v2.example.yaml"
IMAGES = ("4OpenLab-runtime-linux-amd64.tar.gz", "4OpenLab-postgres-linux-amd64.tar.gz")
SOURCES = ("run.py", "terminal.py", "controller.py", "journey.py", "lab_images.py", "README.md",
           "journey_probe.py", "check_interruption.py", "interruption_verify.sql",
           "check_restore.py", "restore_verify.sql", "restore_access.sql")

PUBLISH = """#!/usr/bin/env python3
import os, pathlib, sys
Path = pathlib.Path
args = sys.argv[1:]
project = Path(args[1])
assert args[0] == "publish" and project.is_file()
for flag, value in [("-c", "Release"), ("-r", "linux-x64"), ("--self-contained", "true")]:
    assert args[args.index(flag) + 1] == value
assert "-p:UseAppHost=true" in args
target = Path(args[args.index("-o") + 1])
assert target.is_dir() and not any(target.iterdir())
with open("calls", "a") as log:
    print(project.stem, file=log)
fault = os.environ["FAULT"]
if target.name == "admin":
    if fault == "second-build":
        sys.exit(7)
    if fault == "race":
        out = Path(os.environ["OUTPUT"])
        out.mkdir()
        (out / "release.pem").write_text("existing")
    if fault == "link":
        (target / "untrusted").symlink_to("missing")
else:
    world = "Europe.v2.example.yaml"
    data = (Path("docs/modularni-jadro") / world).read_bytes()
    (target / world).write_bytes(b"edited" if fault == "world" else data)
    if fault != "no-sql":
        (target / "001_local.sql").write_bytes(b"migration")
    (target / "journey.sql").write_bytes(b"fixture")
    (target / "journey_verify.sql").write_bytes(b"edited" if fault == "sql" else b"checks")
if fault != "no-host" or target.name == "game":
    (target / project.stem).write_bytes(b"apphost")
(target / "libcoreclr.so").write_bytes(b"runtime")
(target / "symbols.pdb").write_bytes(b"symbols")
"""

VERIFY = """#!/usr/bin/env python3
import os, sys
if "-verify" in sys.argv and os.environ["FAULT"] == "signature":
    with open(sys.argv[-1], "ab") as archive:
        archive.write(b"changed")
os.execv(os.environ["OPENSSL"], ["openssl", *sys.argv[1:]])
"""


class PackageTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="lab package ")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.output = self.root / "release"
        self.lab = self.root / "scripts/GameHostLab"
        self.lab.mkdir(parents=True)
        self.cli = self.lab / "package.py"
        shutil.copyfile(Path(__file__).with_name("package.py"), self.cli)
        for name in (*SOURCES, "FourOpen.Game.Lab.csproj", "runtime.env"):
            (self.lab / name).write_text(name)
        admin = self.root / "Tools/4OpenAdmin/src/4OpenAdmin.Console"
        admin.mkdir(parents=True)
        (admin / "4OpenAdmin.Console.csproj").touch()
        world = self.root / "docs/modularni-jadro" / WORLD
        world.parent.mkdir(parents=True)
        world.write_bytes(b"world: Europe")
        migration = self.root / "Servers/FourOpen.Game.Persistence/Migrations/001_local.sql"
        migration.parent.mkdir(parents=True)
        migration.write_bytes(b"migration")
        (self.lab / "journey.sql").write_bytes(b"fixture")
        (self.lab / "journey_verify.sql").write_bytes(b"checks")
        self.tools = self.root / "tools"
        self.tools.mkdir()
        (self.tools / "python3").symlink_to(sys.executable)
        for name, script in (("dotnet", PUBLISH), ("openssl", VERIFY)):
            path = self.tools / name
            path.write_text(script)
            path.chmod(0o700)
        self.key = self.root / "one time.pem"
        subprocess.run([OPENSSL, "genpkey", "-algorithm", "EC", "-pkeyopt",
                        "ec_paramgen_curve:prime256v1", "-out", self.key], check=True)

    def invoke(self, fault="", success=False, *, offline=False):
        before = self.key.read_bytes()
        command = [sys.executable, "-B", self.cli, self.output, self.key]
        if offline:
            command.append("--offline")
        result = subprocess.run(command, cwd=self.root,
                                env={"PATH": str(self.tools), "FAULT": fault, "OPENSSL": OPENSSL,
                                     "OUTPUT": str(self.output)}, stdin=subprocess.DEVNULL,
                                capture_output=True, timeout=20)
        self.assertEqual(success, result.returncode == 0, result.stderr)
        self.assertEqual(before, self.key.read_bytes())
        self.assertEqual([], list(self.root.glob(".4open-lab-*")))

    def test_self_contained_apps_and_signature(self):
        self.invoke(success=True)
        self.assertEqual({ARCHIVE, ARCHIVE + ".sig", "release.pem"}, {p.name for p in self.output.iterdir()})
        public = self.output / "release.pem"
        self.assertEqual(public.read_bytes(), subprocess.check_output([OPENSSL, "pkey", "-in", self.key, "-pubout"]))
        archive = self.output / ARCHIVE
        subprocess.check_output([OPENSSL, "dgst", "-sha256", "-verify", public, "-signature",
                                 self.output / (ARCHIVE + ".sig"), archive])
        executables = ("game/FourOpen.Game.Lab", "admin/4OpenAdmin.Console")
        expected = {*SOURCES, *executables, "game", "admin", "game/" + WORLD,
                    "game/001_local.sql", "game/journey.sql", "game/journey_verify.sql",
                    "game/libcoreclr.so", "admin/libcoreclr.so"}
        with tarfile.open(archive) as tar:
            self.assertCountEqual(tar.getnames(), ["4OpenLab", *("4OpenLab/" + p for p in expected)])
            for path in executables:
                self.assertEqual(0o755, tar.getmember("4OpenLab/" + path).mode)
            self.assertEqual(b"world: Europe", tar.extractfile("4OpenLab/game/" + WORLD).read())

    def test_offline_manifest_binds_three_archives_and_failed_export_publishes_nothing(self):
        exporter = self.lab / "export_images.py"
        (self.lab / "lab_images.py").write_text("RUNTIME = 'runtime'\nPOSTGRES = 'postgres'\n")
        exporter.write_text("def export_images(path, repo):\n    path.write_bytes(repo.encode())\n"
                            "    if repo == 'postgres': raise ValueError('invalid')\n")
        self.invoke(offline=True)
        self.assertFalse(self.output.exists())
        self.assertFalse((self.root / "calls").exists())
        exporter.write_text("def export_images(path, repo):\n    path.write_bytes(repo.encode())\n")
        self.invoke(offline=True, success=True)
        public = self.output / "release.pem"
        manifest = self.output / "SHA256SUMS"
        self.assertEqual(manifest.read_text(), "".join(
            sha256((self.output / name).read_bytes()).hexdigest() + "  " + name + "\n" for name in (ARCHIVE, *IMAGES)))
        self.assertEqual([(self.output / name).read_bytes() for name in IMAGES], [b"runtime", b"postgres"])
        for name in (ARCHIVE, *IMAGES, "SHA256SUMS"):
            subprocess.check_output([OPENSSL, "dgst", "-sha256", "-verify", public, "-signature",
                                     self.output / (name + ".sig"), self.output / name])

    def test_partial_or_changed_release_is_not_published(self):
        for fault in ("second-build", "world", "no-sql", "sql", "no-host", "link", "signature"):
            with self.subTest(fault=fault):
                self.invoke(fault)
                self.assertFalse(self.output.exists())
                self.assertEqual(["FourOpen.Game.Lab", "4OpenAdmin.Console"],
                                 (self.root / "calls").read_text().splitlines())
                (self.root / "calls").unlink()

    def test_invalid_key_or_wrong_signing_algorithm_rejected_before_publish(self):
        for algorithm in (None, "ED25519", "RSA"):
            with self.subTest(algorithm=algorithm):
                if algorithm:
                    subprocess.run([OPENSSL, "genpkey", "-algorithm", algorithm, "-out", self.key],
                                   check=True, capture_output=True)
                else:
                    self.key.write_bytes(b"invalid")
                self.invoke()
                self.assertFalse((self.root / "calls").exists())
                self.assertFalse(self.output.exists())

    def test_existing_directory_key_alias_and_concurrent_writer_are_preserved(self):
        self.output.symlink_to(self.root)
        self.invoke()
        self.assertTrue(self.output.is_symlink())
        self.output.unlink()
        self.output.mkdir()
        self.invoke()
        self.output.rmdir()
        (self.lab / "README.md").unlink()
        os.link(self.key, self.lab / "README.md")
        self.invoke()
        self.assertFalse((self.root / "calls").exists())
        (self.lab / "README.md").unlink()
        (self.lab / "README.md").touch()
        self.invoke("race")
        self.assertEqual(["release.pem"], [p.name for p in self.output.iterdir()])
        self.assertEqual("existing", (self.output / "release.pem").read_text())
