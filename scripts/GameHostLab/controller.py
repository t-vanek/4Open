"""One EmptyHost with one restart attempt, or one read-only Population binding."""
from contextlib import closing
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import socket
import socketserver
import stat
import threading
import time
import uuid


class _Docker(http.client.HTTPConnection):
    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX)
        self.sock.settimeout(self.timeout)
        self.sock.connect("/var/run/docker.sock")


def _unique(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError("Duplicate JSON field")
    return obj


def _remaining(deadline):
    seconds = deadline - time.monotonic()
    if seconds <= 0:
        raise TimeoutError("EmptyHost did not become ready in time")
    return seconds


def _valid_deadline(unix_ms):
    return type(unix_ms) is int and 0 < unix_ms - time.time_ns() // 1_000_000 <= 60_000


def _request(peer):
    deadline = time.monotonic() + 1
    data = bytearray()
    while len(data) < 4096:
        peer.settimeout(_remaining(deadline))
        chunk = peer.recv(4096 - len(data))
        if not chunk:
            break
        data.extend(chunk)
        if b"\n" in chunk:
            if data.count(b"\n") == 1 and data.endswith(b"\n"):
                return json.loads(data.decode("utf-8"), object_pairs_hook=_unique)
            break
    raise ValueError("Expected one JSON line")


class Controller:
    def __init__(self, node, run_id, container_id, image_id, directory, digest, *, standalone=False, journey=False):
        here = Path(__file__).resolve().parent
        source = (here / "game" if standalone else here.parents[1] / "docs/modularni-jadro") / "Europe.v2.example.yaml"
        config = hashlib.sha256(source.read_bytes()).hexdigest().upper()
        name = "population" if node == "c" else f"host-{node}"
        package = "population" if node == "c" else f"game-{name}"
        expected = hashlib.sha256(json.dumps(f"{package}-{config}").encode()).hexdigest().upper()
        if (node not in ("a", "b", "c") or not re.fullmatch("[0-9a-f]{16}", run_id)
                or not re.fullmatch("[0-9a-f]{64}", container_id)
                or not re.fullmatch("sha256:[0-9a-f]{64}", image_id) or digest != expected):
            raise ValueError("Invalid EmptyHost binding")
        self._directory = directory
        self._cold_start = 20 if journey and node == "a" else 5
        self._socket = directory / "adapter" / "control.sock"
        self._path = "/v1.45/containers/" + container_id
        self._name = f"/fop4-{run_id}-{name}"
        self._can_restart = node in ("a", "b")
        self._generation = 1
        self._image = image_id
        self._labels = {"io.4open.lab": run_id, "io.4open.lab.host": name,
                        "io.4open.lab.digest": digest}
        self._target = {"ContainerId": container_id, "ServiceId": name, "Digest": digest}
        self.restarts = 0
        self.confirmed = False

    def _inspect(self, deadline):
        with closing(_Docker("localhost", timeout=min(1, _remaining(deadline)))) as api:
            api.request("GET", self._path + "/json")
            with api.getresponse() as response:
                data = response.read(1048577)
                if response.status != 200 or len(data) > 1048576:
                    raise OSError("EmptyHost inspect unavailable")
        obj = json.loads(data, object_pairs_hook=_unique)
        host, state, labels = obj["HostConfig"], obj["State"], obj["Config"]["Labels"]
        if (obj["Id"] != self._target["ContainerId"] or obj["Name"] != self._name
                or obj["Image"] != self._image or not self._labels.items() <= labels.items()
                or host["NetworkMode"] != "none" or host["ReadonlyRootfs"] is not True
                or host["Privileged"] is not False or state["Running"] is not True
                or state.get("Restarting") or state.get("Paused")
                or not isinstance(state["StartedAt"], str) or not state["StartedAt"]):
            raise ValueError("Unexpected EmptyHost identity or isolation")
        return state["StartedAt"]

    def _ready(self):
        flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
        directory = os.open(self._directory / "service", flags | os.O_DIRECTORY)
        try:
            fd = os.open("ready.json", flags, dir_fd=directory)
        finally:
            os.close(directory)
        try:
            info = os.fstat(fd)
            # Atomic replacement can unlink our open file while we read it.
            if not stat.S_ISREG(info.st_mode) or info.st_nlink > 1 or info.st_size > 4096:
                raise ValueError("Invalid readiness file")
            data = os.read(fd, 4097)
        finally:
            os.close(fd)
        if len(data) != info.st_size:
            raise ValueError("Incomplete readiness file")
        ready = json.loads(data.decode("utf-8"), object_pairs_hook=_unique)
        process, step = ready["ProcessId"], ready["Step"]
        if (set(ready) != {"ProcessId", "Step"} or type(step) is not int or not 0 <= step < 2**63
                or not isinstance(process, str) or str(uuid.UUID(process)) != process or uuid.UUID(process).int == 0):
            raise ValueError("Invalid EmptyHost progress")
        return process, step

    def _wait(self, previous=None):
        deadline = time.monotonic() + (self._cold_start if previous is None else 5)
        first = None
        while True:
            started = self._inspect(deadline)
            try:
                process, step = self._ready()
            except FileNotFoundError:
                pass
            else:
                _remaining(deadline)
                if previous is None:
                    return started, process
                if first is not None:
                    if (started, process) != first[:2] or step < first[2]:
                        raise ValueError("Unexpected second EmptyHost process change")
                    if step > first[2]:
                        return started, process
                elif started != previous[0] and process != previous[1]:
                    first = started, process, step
            time.sleep(min(0.05, _remaining(deadline)))

    def _dispatch(self, request):
        if self.restarts and not self.confirmed:
            return None
        started, process = self._current
        observe = request == {"Action": "observe"}
        if observe and not self._can_restart:
            # Only follow the same approved read-only container after an external
            # failure and recovery. Both the Docker start and service UUID must change.
            seen = self._inspect(time.monotonic() + 1)
            current, _ = self._ready()
            if seen != started or current != process:
                if seen == started or current == process:
                    return None
                self._current = seen, current
                started, process = self._current
                self._generation += 1
        target = dict(self._target, ProcessId=process, Generation=self._generation)
        if not observe:
            deadline = request.get("DeadlineUnixMs") if isinstance(request, dict) else None
            if (not self._can_restart or self.restarts or not _valid_deadline(deadline)
                    or request != dict(target, Action="restart", DeadlineUnixMs=deadline)
                    or type(request["Generation"]) is not int):
                return False
        if self._ready()[0] != process or self._inspect(time.monotonic() + 1) != started:
            return None
        if observe:
            return dict(target, Running=True, Managed=True, Hello=None)

        with closing(_Docker("localhost", timeout=4)) as api:
            # Inspect may have consumed the remaining time. Once sent, never retry a lost reply.
            if not _valid_deadline(deadline):
                return False
            self.restarts += 1
            api.request("POST", self._path + "/restart?t=3")
            with api.getresponse() as response:
                if response.status != 204:
                    return False
        self._current = self._wait(self._current)
        self._generation += 1
        self.confirmed = True
        return True

    def __enter__(self):
        controller = self

        class Handler(socketserver.BaseRequestHandler):
            def handle(self):
                try:
                    result = controller._dispatch(_request(self.request))
                except (OSError, http.client.HTTPException, ValueError, TypeError, KeyError, AttributeError, RecursionError):
                    result = None
                try:
                    self.request.settimeout(1)
                    self.request.sendall(json.dumps(result, separators=(",", ":")).encode() + b"\n")
                except OSError:
                    pass

        if self._directory.is_symlink() or self._socket.parent.is_symlink():
            raise ValueError("Expected a private lab directory")
        self._socket.parent.mkdir(mode=0o700, exist_ok=True)
        self._current = self._wait()
        # Serial request handling makes the check and reservation indivisible across clients.
        self._server = socketserver.UnixStreamServer(str(self._socket), Handler)
        try:
            self._socket.chmod(0o600)
            self._thread = threading.Thread(target=self._server.serve_forever, args=(0.05,), daemon=True)
            self._thread.start()
        except BaseException:
            self._server.server_close()
            self._socket.unlink(missing_ok=True)
            raise
        return self

    def __exit__(self, *_):
        self._server.shutdown()
        self._thread.join()
        self._server.server_close()
        self._socket.unlink(missing_ok=True)
