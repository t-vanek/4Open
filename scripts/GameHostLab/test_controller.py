"""Exercise the local adapter and HTTP framing without access to a Docker daemon."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
from http.server import BaseHTTPRequestHandler
import json
import os
from pathlib import Path
import socket
import socketserver
import stat
import tempfile
import threading
import time
import unittest
from unittest.mock import patch
import uuid

import controller


YAML = (Path(__file__).resolve().parents[2] / "docs/modularni-jadro/Europe.v2.example.yaml").read_bytes()
RUN = "0123456789abcdef"
CONTAINER = "c" * 64
IMAGE = "sha256:" + "f" * 64
PATH = "/v1.45/containers/" + CONTAINER
OLD, NEW = str(uuid.uuid4()), str(uuid.uuid4())
OBSERVE = {"Action": "observe"}


def digest(node, source=YAML):
    config = sha256(source).hexdigest().upper()
    return sha256(f'"game-host-{node}-{config}"'.encode("ascii")).hexdigest().upper()


class Clock:
    """Advance the controller's polling deadline without sleeping on failed starts."""
    now = 0

    def __init__(self):
        self.unix_ms = time.time_ns() // 1_000_000

    def time_ns(self):
        return self.unix_ms * 1_000_000

    def monotonic(self):
        return self.now

    def sleep(self, seconds):
        self.now += max(1, seconds)


class ControllerTests(unittest.TestCase):
    def test_standalone_compares_the_bytes_in_the_distributed_configuration(self):
        directory = self.root / "game"
        directory.mkdir()
        config = directory / "Europe.v2.example.yaml"
        with patch.object(controller, "__file__", str(self.root / "controller.py")):
            config.write_bytes(YAML)
            controller.Controller(**self.params, standalone=True)
            config.write_bytes(YAML + b"\n")
            with self.assertRaises(ValueError):
                controller.Controller(**self.params, standalone=True)

    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.root = Path(self.stack.enter_context(tempfile.TemporaryDirectory()))
        self.ready = self.root / "service" / "ready.json"
        self.ready.parent.mkdir()
        self.publish(OLD, 128)
        self.control = self.root / "adapter" / "control.sock"
        self.params = dict(node="a", run_id=RUN, container_id=CONTAINER, image_id=IMAGE,
                           directory=self.root, digest=digest("a"))
        self.target = dict(ServiceId="host-a", ContainerId=CONTAINER, ProcessId=OLD, Generation=1, Digest=digest("a"))
        self.clock = Clock()
        self.inspect_ms = 0
        self.restart = dict(self.target, Action="restart", DeadlineUnixMs=self.clock.unix_ms + 15_000)
        self.labels = {"io.4open.lab": RUN, "io.4open.lab.host": "host-a", "io.4open.lab.digest": digest("a")}
        self.host = dict(NetworkMode="none", ReadonlyRootfs=True, Privileged=False)
        self.state = dict(Running=True, StartedAt="before")
        self.info = dict(Id=CONTAINER, Name=f"/fop4-{RUN}-host-a", Image=IMAGE,
                         Config=dict(Labels=self.labels), HostConfig=self.host, State=self.state)
        self.requests = []
        self.posts = 0
        self.lose_reply = False
        self.progress = [("after", NEW, 0), ("after", NEW, 0), ("after", NEW, 1)]
        self.serve_engine()

    def publish(self, process, step):
        temp = self.ready.with_suffix(".tmp")
        temp.write_text(json.dumps(dict(ProcessId=process, Step=step)), encoding="utf-8")
        temp.replace(self.ready)

    def serve_engine(self):
        lab = self
        engine = str(self.root / "engine.sock")
        connect = socket.socket.connect

        def local_only(peer, address):
            if peer.family != socket.AF_UNIX or address not in ("/var/run/docker.sock", str(lab.control)):
                raise AssertionError(f"Unexpected connection to {address}")
            connect(peer, engine if address == "/var/run/docker.sock" else address)

        self.stack.enter_context(patch.object(socket.socket, "connect", local_only))

        class Engine(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def parse_request(self):
                if not super().parse_request():
                    return False
                lab.requests.append((self.command, self.path))
                return True

            def do_GET(self):
                lab.clock.unix_ms += lab.inspect_ms
                if lab.posts and lab.progress:
                    started, process, step = lab.progress.pop(0)
                    lab.state["StartedAt"] = started
                    lab.publish(process, step)
                data = json.dumps(lab.info).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def do_POST(self):
                lab.posts += 1
                if lab.lose_reply:
                    lab.state["StartedAt"] = "after"
                    lab.publish(NEW, 1)
                    return  # the effect happened but the connection closed before the HTTP reply
                self.send_response(204)
                self.end_headers()

        server = self.stack.enter_context(socketserver.UnixStreamServer(engine, Engine))
        thread = threading.Thread(target=server.serve_forever, args=(0.01,), daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)

    def send(self, value):
        data = value if isinstance(value, bytes) else json.dumps(value).encode() + b"\n"
        with socket.socket(socket.AF_UNIX) as peer:
            peer.settimeout(3)
            peer.connect(str(self.control))
            peer.sendall(data)
            peer.shutdown(socket.SHUT_WR)
            with peer.makefile("rb") as stream:
                reply = stream.read(4097)
        self.assertLessEqual(len(reply), 4096)
        self.assertTrue(reply.endswith(b"\n"))
        return json.loads(reply)

    def tearDown(self):
        self.assertFalse(self.control.exists())
        self.assertLessEqual(self.posts, 1)
        for request in self.requests:
            self.assertIn(request, (("GET", PATH + "/json"), ("POST", PATH + "/restart?t=3")))

    def test_digest_binds_exact_yaml_bytes_node_and_fixed_container(self):
        controller.Controller(**dict(self.params, node="b", digest=digest("b")))
        for bad in (dict(digest=digest("a", YAML + b"\n")), dict(digest=digest("b")),
                    dict(digest=sha256(b'"game-host-a"').hexdigest().upper()), dict(node="c", digest=digest("c")),
                    dict(run_id=RUN[:-1]), dict(container_id=CONTAINER[:12]), dict(container_id=CONTAINER + "/stop"),
                    dict(image_id=IMAGE[7:])):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                controller.Controller(**dict(self.params, **bad))
        self.assertEqual([], self.requests)

    def test_population_is_read_only_even_with_matching_container_and_process(self):
        config = sha256(YAML).hexdigest().upper()
        identity = sha256(f'"population-{config}"'.encode()).hexdigest().upper()
        self.info["Name"] = f"/fop4-{RUN}-population"
        self.labels.update({"io.4open.lab.host": "population", "io.4open.lab.digest": identity})
        with controller.Controller(**dict(self.params, node="c", digest=identity)) as helper:
            target = dict(self.target, ServiceId="population", Digest=identity)
            self.assertEqual(dict(target, Running=True, Managed=True, Hello=None), self.send(OBSERVE))
            self.assertIs(self.send(dict(target, Action="restart", DeadlineUnixMs=self.clock.unix_ms + 5000)), False)
            self.state["StartedAt"] = "after"
            self.assertIsNone(self.send(OBSERVE))
            self.publish(NEW, 0)
            restored = dict(target, Running=True, Managed=True, Hello=None, ProcessId=NEW, Generation=2)
            self.assertEqual(restored, self.send(OBSERVE))
            self.assertEqual(restored, self.send(OBSERVE))
            self.assertEqual((0, 0), (helper.restarts, self.posts))

    def test_only_exact_commands_are_accepted(self):
        with controller.Controller(**self.params) as helper:
            self.assertEqual(0o600, stat.S_IMODE(self.control.stat().st_mode))
            self.assertEqual(dict(self.target, Running=True, Managed=True, Hello=None), self.send(OBSERVE))
            before = len(self.requests)
            for bad in (dict(Action="stop"), dict(Extra=True), dict(ContainerId="b" * 64), dict(ServiceId="host-b"),
                        dict(Digest=digest("b")), dict(ProcessId=NEW), dict(Generation=2),
                        dict(Generation=True), dict(Generation=1.0)):
                with self.subTest(bad=bad):
                    self.assertIs(self.send(dict(self.restart, **bad)), False)
            raw = json.dumps(self.restart).encode()
            for data in (b'{"Action":"observe",' + raw[1:] + b"\n", raw + b"\n{}\n", raw.ljust(4096), raw, b"{\n"):
                with self.subTest(size=len(data)):
                    self.assertIsNone(self.send(data))
            self.assertEqual(before, len(self.requests))
            self.assertEqual((0, 0, False), (self.posts, helper.restarts, helper.confirmed))

    def test_deadline_must_be_an_integer_in_the_next_minute_before_inspect(self):
        with patch.object(controller, "time", self.clock), controller.Controller(**self.params) as helper:
            now = self.clock.unix_ms = 0  # bool True would otherwise expire before testing its type
            self.assertIs(self.send(dict(self.target, Action="restart")), False)
            for value in (True, False, None, now, now - 1, now + 60_001, str(now + 100), float(now + 100)):
                with self.subTest(value=value):
                    self.assertIs(self.send(dict(self.restart, DeadlineUnixMs=value)), False)
            self.assertEqual([("GET", PATH + "/json")], self.requests)
            self.assertEqual(0, helper.restarts)
            self.assertIs(self.send(dict(self.restart, DeadlineUnixMs=now + 60_000)), True)

    def test_deadline_expiring_during_inspect_prevents_post(self):
        with patch.object(controller, "time", self.clock), controller.Controller(**self.params) as helper:
            self.inspect_ms = 250
            self.assertIs(self.send(dict(self.restart, DeadlineUnixMs=self.clock.unix_ms + 250)), False)
            self.assertEqual([("GET", PATH + "/json")] * 2, self.requests)
            self.assertEqual((0, 0, False), (self.posts, helper.restarts, helper.confirmed))

    def test_identity_and_isolation_are_rechecked_before_restart(self):
        with controller.Controller(**self.params) as helper:
            for section, changes in (
                (self.info, dict(Id="b" * 64, Name=f"/fop4-{RUN}-host-b", Image="sha256:" + "a" * 64)),
                (self.labels, {"io.4open.lab": "a" * 16, "io.4open.lab.host": "host-b", "io.4open.lab.digest": digest("b")}),
                (self.state, dict(StartedAt="replaced", Running=False, Restarting=True, Paused=True)),
                (self.host, dict(Privileged=True, ReadonlyRootfs=False, NetworkMode="bridge")),
            ):
                for key, value in changes.items():
                    with self.subTest(key=key), patch.dict(section, {key: value}):
                        self.assertIsNone(self.send(self.restart))
            self.publish(NEW, 1)
            self.assertIsNone(self.send(self.restart))
            self.assertEqual((0, 0), (self.posts, helper.restarts))

    def test_untrusted_readiness_cannot_authorize_restart(self):
        with controller.Controller(**self.params):
            source = self.ready.with_suffix(".original")
            self.ready.rename(source)
            self.ready.symlink_to(source)
            self.assertIsNone(self.send(self.restart))
            self.ready.unlink()
            os.mkfifo(self.ready)
            self.assertIsNone(self.send(self.restart))
            self.ready.unlink()
            self.ready.write_bytes(source.read_bytes().ljust(4097))
            self.assertIsNone(self.send(self.restart))
            for step in (True, -1, 2**63):
                self.publish(OLD, step)
                self.assertIsNone(self.send(self.restart))
            self.assertEqual(0, self.posts)

    def test_simultaneous_restarts_wait_for_new_process_progress_and_issue_one_post(self):
        barrier = threading.Barrier(4, timeout=3)

        def attempt(_):
            barrier.wait()
            return self.send(self.restart)

        with controller.Controller(**self.params) as helper:
            with ThreadPoolExecutor(4) as pool:
                results = list(pool.map(attempt, range(4)))
            self.assertCountEqual([True, False, False, False], results)
            self.assertEqual([], self.progress)
            self.assertEqual((1, 1, True), (self.posts, helper.restarts, helper.confirmed))
            current = dict(self.target, ProcessId=NEW, Generation=2)
            self.assertEqual(dict(current, Running=True, Managed=True, Hello=None), self.send(OBSERVE))
            self.assertIs(self.send(dict(self.restart, **current)), False)

    def test_no_confirmation_without_new_started_at(self):
        self.progress = [("before", NEW, 1), ("before", NEW, 2)]
        self.check_uncertain()

    def test_no_confirmation_without_new_process(self):
        self.progress = [("after", OLD, 129), ("after", OLD, 130)]
        self.check_uncertain()

    def test_no_confirmation_when_new_process_stalls(self):
        self.progress = [("after", NEW, 1)]
        self.check_uncertain()

    def test_lost_reply_does_not_authorize_another_post(self):
        self.lose_reply = True
        self.check_uncertain()

    def check_uncertain(self):
        with patch.object(controller, "time", self.clock), controller.Controller(**self.params) as helper:
            self.assertIsNone(self.send(self.restart))
            self.assertIsNone(self.send(OBSERVE))
            self.assertIsNone(self.send(self.restart))
            self.assertEqual((1, 1, False), (self.posts, helper.restarts, helper.confirmed))
