"""Check that the offline caller never tries the registry or creates a partial deployment."""
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from lab_images import CLI, IMAGES, POSTGRES, RUNTIME, runtime_image
import run


def result(value="", code=0):
    return subprocess.CompletedProcess([], code, stdout=value)


class OfflineTests(unittest.TestCase):
    def setUp(self):
        external = patch("subprocess.Popen", side_effect=AssertionError("Unexpected external command"))
        external.start()
        self.addCleanup(external.stop)

    def test_requires_exact_configuration_and_platform_without_using_a_tag(self):
        for reference, identity in IMAGES.items():
            with self.subTest(reference=reference), patch("subprocess.run") as engine:
                engine.return_value = result(identity + " linux amd64\n")
                self.assertEqual(identity, runtime_image(reference, offline=True))
                engine.assert_called_once()
                command = engine.call_args.args[0]
                self.assertEqual(command[:5], [*CLI, "image", "inspect"])
                self.assertEqual(command[-1], identity)
                self.assertNotIn(reference, command)
                for answer in (identity + " linux arm64", identity + " windows amd64",
                               "sha256:" + "f" * 64 + " linux amd64", "", identity + " linux amd64 extra"):
                    engine.reset_mock()
                    engine.return_value = result(answer)
                    with self.assertRaises(RuntimeError):
                        runtime_image(reference, offline=True)
                    engine.assert_called_once()

    def test_missing_image_cannot_trigger_pull_or_start_a_single_container(self):
        for missing in (RUNTIME, POSTGRES):
            with self.subTest(missing=missing), tempfile.TemporaryDirectory() as tmp, \
                    patch("subprocess.run") as engine, patch.object(run, "docker") as docker:
                calls = []
                if missing == POSTGRES:
                    calls.append(result(IMAGES[RUNTIME] + " linux amd64"))
                engine.side_effect = [*calls, result(code=1)]
                with self.assertRaisesRegex(RuntimeError, "Missing offline image"):
                    run.exercise(Path(tmp), Path(tmp), False, True, False, standalone=True, journey=True, offline=True)
                self.assertEqual(engine.call_count, len(calls) + 1)
                for request in engine.call_args_list:
                    self.assertEqual(request.args[0][:5], [*CLI, "image", "inspect"])
                docker.assert_not_called()

    def test_create_never_falls_back_to_pull_even_if_image_disappears_after_inspection(self):
        for name, reference in (("database", POSTGRES), ("host-a", RUNTIME), ("console", RUNTIME)):
            with self.subTest(name=name), patch.object(run, "docker", return_value="b" * 64) as docker:
                containers = {}
                run.create(Path("root"), "abcdefgh", containers, name, IMAGES[reference], [], [])
                docker.assert_called_once()
                self.assertEqual(docker.call_args.args[:2], ("create", "--pull=never"))
                self.assertEqual(docker.call_args.args[-1], IMAGES[reference])
                self.assertEqual(containers, {name: "b" * 64})

    def test_corrupted_reporter_probe_is_also_offline(self):
        with patch("subprocess.run", return_value=result(code=1)) as engine, tempfile.TemporaryDirectory() as tmp:
            with self.assertRaisesRegex(RuntimeError, "Missing offline image"):
                run.damaged_reporter(Path(tmp) / "corrupt", Path(tmp), standalone=True, offline=True)
            engine.assert_called_once()
            self.assertEqual(engine.call_args.args[0][-1], IMAGES[RUNTIME])

    def test_x64_host_also_rejects_arm_image_found_by_registry_digest(self):
        with patch("lab_images.platform.machine", return_value="x86_64"), \
                patch("subprocess.run", return_value=result(IMAGES[RUNTIME] + " linux arm64")) as engine:
            with self.assertRaises(RuntimeError):
                runtime_image()
            engine.assert_called_once()

    def test_online_mode_only_pulls_a_known_digest_and_rechecks_the_image(self):
        for reference, identity in IMAGES.items():
            with self.subTest(reference=reference), patch("subprocess.run") as engine:
                engine.side_effect = (result(code=1), result(), result(identity + " linux amd64"))
                self.assertEqual(identity, runtime_image(reference))
                self.assertEqual(engine.call_args_list[1].args[0], [*CLI, "pull", reference])
                self.assertEqual(engine.call_args_list[0].args[0], engine.call_args_list[2].args[0])
        with self.assertRaises(ValueError):
            runtime_image("postgres:latest")
