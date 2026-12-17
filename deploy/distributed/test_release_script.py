"""Use disposable keys and real archive signatures. No Docker or .NET build in these tests."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest


ADMIN = "4OpenAdmin-pilot.tar.gz"
AGENT = "4OpenAgent-linux-amd64-pilot.tar.gz"
BASE = "sha256:" + "a" * 64


class ReleaseScriptTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="release-script-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.trace = self.root / "builds"
        self.key = self.root / "private key"
        self.ssl = shutil.which("openssl")
        subprocess.run([self.ssl, "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:prime256v1",
                        "-out", self.key], check=True)
        self.public = subprocess.check_output([self.ssl, "pkey", "-in", self.key, "-pubout"])
        self.tools = self.root / "tools"
        self.tools.mkdir()
        for name in ("bash", "realpath", "dirname", "find", "mkdir", "mktemp", "rm", "cp", "chmod", "tar", "gzip", "sha256sum"):
            (self.tools / name).symlink_to(shutil.which(name))
        (self.tools / "python3").symlink_to(sys.executable)
        self.script = self.root / "pilot" / "release.sh"
        self.script.parent.mkdir()
        shutil.copyfile(Path(__file__).with_name("release.sh"), self.script)
        for name in ("bootstrap.py", "compose.yaml", "catalog.example.json", "upgrade.example.json", "smoke.yaml",
                     "4Open-Europe.example.yaml", "README.md"):
            (self.script.parent / name).write_text("public")
        (self.script.parent / "build-local.sh").write_text('echo local >> "$TRACE"\n')
        (self.script.parent / "sdk_images.py").write_text("""
import os, sys
from pathlib import Path
if sys.argv[2] != os.environ["BASE"]:
    raise SystemExit(2)
Path(os.environ["TRACE"]).write_text("sdk\\n")
for name in ("image-ids", "images.tar"):
    (Path(sys.argv[1]) / name).write_bytes(b"fixture")
""")
        self.stub("docker", """
case "$*" in
    *Architecture*) echo "$PLATFORM" ;;
    *inspect*) echo ids ;;
    *save*) echo fixture > "$4" ;;
    *) exit 2 ;;
esac
""")
        self.stub("dotnet", """
[[ "$1" == publish ]]
echo console >> "$TRACE"
echo application > "${!#}/4OpenAdmin.Console.dll"
""")
        self.stub("openssl", """
if [[ "$*" == *" -verify "* && "${!#}" == */4OpenAdmin-pilot.tar.gz ]]; then
    echo second >> "$TRACE"
    case "$FAULT" in
        damage) echo changed >> "${!#}" ;;
        race) mkdir -p "$OUTPUT"; echo other > "$OUTPUT/release.pem" ;;
    esac
fi
exec "$SSL" "$@"
""")

    def stub(self, name, body):
        file = self.tools / name
        file.write_text("#!/bin/bash\nset -eu\n" + body)
        file.chmod(0o700)

    def release(self, output, key=None, sdk=False, platform="linux-amd64", fault="", success=True):
        args = ["bash", self.script, output, key or self.key]
        if sdk:
            args.extend(["--sdk-archive", BASE])
        result = subprocess.run(args, cwd=self.root, stdin=subprocess.DEVNULL, capture_output=True, timeout=15,
                                env={"PATH": str(self.tools), "HOME": str(self.root), "TRACE": str(self.trace),
                                     "SSL": self.ssl, "OUTPUT": str(output), "FAULT": fault,
                                     "BASE": BASE, "PLATFORM": platform})
        self.assertEqual(result.returncode == 0, success, result.stderr)
        self.assertFalse(list(self.root.rglob(".4open-release.*")))

    def test_publishes_both_verified_archives_in_a_new_or_empty_directory(self):
        for sdk, platform in ((True, "linux-amd64"), (False, "linux-arm64")):
            with self.subTest(sdk=sdk):
                output = self.root / "release sets" / platform
                if not sdk:
                    output.mkdir(parents=True, mode=0o700)
                self.release(output, sdk=sdk, platform=platform)
                if not sdk:
                    self.assertEqual(0o700, output.stat().st_mode & 0o777)
                self.assertEqual(self.trace.read_text().splitlines(), ["sdk" if sdk else "local", "console", "second"])
                self.trace.unlink()
                agent = f"4OpenAgent-{platform}-pilot.tar.gz"
                self.assertEqual({p.name for p in output.iterdir()}, {"release.pem", agent, agent + ".sig", ADMIN, ADMIN + ".sig"})
                self.assertEqual(self.public, (output / "release.pem").read_bytes())
                for name, member in ((agent, "4OpenAgent/images.tar"), (ADMIN, "4OpenAdmin/4OpenAdmin.Console.dll")):
                    subprocess.run([self.ssl, "dgst", "-sha256", "-verify", output / "release.pem",
                                    "-signature", output / (name + ".sig"), output / name], check=True, capture_output=True)
                    with tarfile.open(output / name) as archive:
                        self.assertIn(member, archive.getnames())

    def test_bad_key_nonempty_directory_and_key_aliases_never_start_a_build(self):
        output = self.root / "existing"
        output.mkdir()
        alias = self.root / "alias"
        alias.symlink_to(output, target_is_directory=True)
        self.release(str(alias) + "/", success=False)
        invalid = self.root / "bad.key"
        invalid.write_text("not a private key")
        self.release(output, key=invalid, success=False)
        original = self.key.read_bytes()
        for index, name in enumerate(("release.pem", AGENT, ADMIN, AGENT + ".sig", ADMIN + ".sig", ".hidden")):
            with self.subTest(name=name):
                destination = output / name
                if index % 2:
                    destination.symlink_to(self.key)
                else:
                    os.link(self.key, destination)
                self.release(output, key=destination if index == 0 else self.key, success=False)
                self.assertTrue(destination.samefile(self.key))
                self.assertTrue(original == self.key.read_bytes())
                destination.unlink()
        self.assertFalse(self.trace.exists())

    def test_key_must_support_sha256_signatures_before_building(self):
        key = self.root / "unsupported.key"
        subprocess.run([self.ssl, "genpkey", "-algorithm", "ED25519", "-out", key], check=True)
        self.release(self.root / "output", key=key, sdk=True, success=False)
        self.assertFalse(self.trace.exists())

    def test_failed_second_verification_leaves_no_partial_release(self):
        output = self.root / "new"
        self.release(output, sdk=True, fault="damage", success=False)
        self.assertFalse(output.exists())
        output.mkdir()
        self.release(output, fault="damage", success=False)
        self.assertEqual([], list(output.iterdir()))
        self.assertEqual(2, self.trace.read_text().splitlines().count("second"))

    def test_final_rename_cannot_replace_a_concurrently_populated_directory(self):
        output = self.root / "race"
        self.release(output, fault="race", success=False)
        self.assertEqual([output / "release.pem"], list(output.iterdir()))
        self.assertEqual("other\n", (output / "release.pem").read_text())


if __name__ == "__main__":
    unittest.main()
