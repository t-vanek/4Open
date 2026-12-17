"""Drive 4OpenAdmin in a real disposable Linux terminal. No credentials in argv or logs."""
import base64
from contextlib import contextmanager
import fcntl
import hmac
import json
import os
import pty
import re
import select
import signal
import struct
import subprocess
import termios
import time
import tty
import uuid


def wait_path(path):
    end = time.monotonic() + 25
    while not path.is_file():
        if time.monotonic() >= end:
            raise TimeoutError(f"Management did not publish {path.name}")
        time.sleep(0.1)


def enroll(root):
    path = root / "control/operator.json"
    wait_path(path)
    if path.stat().st_mode & 0o077:
        raise RuntimeError("The lab user must be private")
    account = json.loads(path.read_bytes())
    path.unlink()
    actor = str(uuid.UUID(account["actor"]))
    for node in ("a", "b"):
        (root / f"keys/agent-{node}/operator").write_text(actor)
    return account


def otp(secret, step):
    key = base64.b32decode(secret)
    digest = hmac.digest(key, step.to_bytes(8, "big"), "sha1")
    offset = digest[-1] & 15
    value = int.from_bytes(digest[offset:offset + 4], "big") & 0x7FFFFFFF
    return f"{value % 1000000:06d}"


@contextmanager
def interactive(client, account, previous=None, manual=False):
    master, slave = pty.openpty()
    size = fcntl.ioctl(0, termios.TIOCGWINSZ, bytes(8)) if manual else struct.pack("HHHH", 44, 128, 0, 0)
    fcntl.ioctl(slave, termios.TIOCSWINSZ, size)
    try:
        proc = subprocess.Popen(["docker", "--host", "unix:///var/run/docker.sock", "start", "-ai", client],
                                stdin=slave, stdout=slave, stderr=slave)
    finally:
        os.close(slave)
    buffer = bytearray()

    def send(data):
        if os.write(master, data) != len(data):
            raise OSError("Incomplete input to Admin terminal")

    def read(label, timeout=16):
        end = time.monotonic() + timeout
        while len(buffer) <= 1024 * 1024:
            if label in buffer:
                stop = buffer.index(label) + len(label)
                result = bytes(buffer[:stop])
                del buffer[:stop]
                return result
            if time.monotonic() >= end or proc.poll() is not None:
                break
            if select.select([master], [], [], 0.1)[0]:
                try:
                    data = os.read(master, 65536)
                except OSError:
                    break
                if not data:
                    break
                buffer.extend(data)
        # Never include the transcript. A terminal with echo misconfigured could leak credentials.
        raise RuntimeError(f"Missing Admin prompt {label!r}")

    try:
        read(b"Operator  ")
        send(b"lab-admin\r")
        read(b"Password  ")
        send(account["password"].encode("ascii") + b"\r")
        read(b"MFA  ")
        # A TOTP time step is valid for one sign-in only.
        step = int(time.time()) // 30
        if previous is not None and step <= previous:
            time.sleep((previous + 1) * 30 - time.time() + 0.2)
            step = int(time.time()) // 30
        send(otp(account["secret"], step).encode("ascii") + b"\r")
        read(b"4open> ")
        if manual:
            yield master, proc
        else:
            yield send, read, step
            send(b"exit\r")
        if proc.wait(timeout=10) != 0:
            raise RuntimeError("4OpenAdmin returned an error")
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait()
        os.close(master)


def manual_session(root, client, account, *, journey=False):
    """Forward only the signed-in lab session. The user performs every edit and approval."""
    wait_path(root / "control/ready")
    with interactive(client, account, manual=True) as (master, proc):
        scenario = "Two test characters on host-a" if journey else "Two empty Game Hosts"
        print(f"\n4Open lab/europe   {scenario}   One restart group   Up to 10 minutes")
        print("Temporary operator signed in. All lab data, including /tmp drafts, is removed on exit.")
        print("world-population 1   world-edit   F4 check   F5 review   F6 confirm   Ctrl+X close   world-history   exit")
        print("4open> ", end="", flush=True)

        def resize(*_):
            fcntl.ioctl(master, termios.TIOCSWINSZ, fcntl.ioctl(0, termios.TIOCGWINSZ, bytes(8)))

        previous = signal.signal(signal.SIGWINCH, resize)
        settings = termios.tcgetattr(0)
        try:
            tty.setraw(0)
            end = time.monotonic() + 580
            while proc.poll() is None:
                if time.monotonic() >= end:
                    raise TimeoutError("Interactive lab time expired")
                for source in select.select([master, 0], [], [], 0.25)[0]:
                    try:
                        chunk = os.read(source, 16384)
                    except OSError:
                        if source != master:
                            raise
                        chunk = b""
                    if not chunk:
                        break
                    while chunk:
                        count = os.write(1 if source == master else master, chunk)
                        chunk = chunk[count:]
                else:
                    continue
                break
        finally:
            termios.tcsetattr(0, termios.TCSADRAIN, settings)
            signal.signal(signal.SIGWINCH, previous)
    (root / "control/finished").touch(exist_ok=False)


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def exercise_draft(send, read):
    def edit(keys):
        send(keys)
        return read(b"V2 check")

    def validate():
        send(b"\x1bOS")  # F4
        summary = read(b"Esc Back")
        require(b"GameWorld v2 passed local validation." in summary and b"World lab/europe" in summary
                and b"No files saved or sent." in summary, "Expected a local-only GameWorld validation")
        edit(b"\x18")  # Ctrl+X leaves the review

    path = b"/tmp/Europe.yaml"
    local = b"world-edit " + path + b"\r"
    require(b"Installed draft" in edit(b"world-edit\r"), "Missing the installed draft")
    send(b"\x07")  # Ctrl+G
    require(b"Tab inserts two spaces." in read(b"Esc Back"), "Missing YAML editor help")
    edit(b"\x18")
    send(b"\x17")  # Ctrl+W
    read(b"Find  ")
    found = edit(b"apiVersion\r")
    require(b"Match" in found and b" 2/" in found and b"Col 1 " in found, "Search missed apiVersion")
    indented = edit(b"\t")
    require(b"  apiVersion:" in indented and b"Col 3 " in indented, "Tab did not indent the key")
    restored = edit(b"\x1b[Z")  # Shift+Tab
    require(b"Installed draft *" not in restored and b"Col 1 " in restored, "Indentation was not restored")

    require(b"apiVersion:" not in edit(b"\x0b"), "Ctrl+K did not cut apiVersion")
    require(b"Invalid GameWorld" in edit(b"\x1bOS"), "F4 accepted a missing apiVersion")
    # Validation can move the cursor to the parser's error location.
    send(b"\x14")  # Ctrl+T
    read(b"Go to line  ")
    edit(b"2\r")
    pasted = edit(b"\x15")  # Ctrl+U
    require(b"apiVersion:" in pasted and b"Installed draft *" not in pasted, "Paste changed the draft")
    require(b"apiVersion:" not in edit(b"\x1b[18~"), "F7 did not undo the paste")
    redone = edit(b"\x1b[19~")  # F8
    require(b"apiVersion:" in redone and b"Installed draft *" not in redone, "F8 did not restore the draft")
    validate()
    send(b"\x0f")  # Ctrl+O
    read(b"Write file  ")
    require(b"Local draft saved. No changes were sent to the server." in edit(path + b"\r"),
            "The local draft was not saved")
    send(b"\x18")
    read(b"4open> ")

    opened = edit(local)
    comment = re.search(rb"\x1b\[92m#[^\x1b]+", opened)
    require(path in opened and comment and b" 1/" in opened, "Missing the saved draft's first comment")
    validate()
    changed = edit(b"\x0b")
    require(comment[0] not in changed and path + b" *" in changed and b"apiVersion:" in changed,
            "Expected an unsaved comment-only edit")
    validate()
    # F5 paints once before the request and again after the conflict.
    require(b"Checking the installed GameWorld" in edit(b"\x1b[15~"), "Missing the preview request")
    require(b"HTTP 409." in read(b"V2 check"), "The server accepted a different YAML draft")
    send(b"\x18")
    read(b"Write local draft before exit? Y/N or Esc")
    send(b"n\r")
    read(b"4open> ")
    require(comment[0] in edit(local), "Discarding changes overwrote the local draft")
    send(b"\x18")
    read(b"4open> ")
    send(b"world-history\r")
    require(b"No Game Host restart plans." in read(b"4open> "), "Draft editing created a server plan")
    print("P4 draft checks passed. The edited local copy returned HTTP 409 and history is empty.", flush=True)


def check_population(send, read, offline=False, recovering=False, *, journey=False):
    for channel in (b"1", b"2"):
        end = time.monotonic() + 10
        prefix = b"lab/europe channel " + channel + b": "
        while True:
            send(b"world-population " + channel + b"\r")
            output = read(b"4open> ")
            if offline:
                require(prefix + b"Unknown, players ?, regions ?/?, oldest ? ms" in output,
                        "A missing Population service must not produce an old estimate or a known zero")
                break
            players = b"2" if journey and channel == b"1" else b"0"
            match = re.search(prefix + b"Complete, players " + players + rb", regions 1/1, oldest (\d+) ms", output)
            if match:
                require(int(match[1]) < 15000, "Expired Population estimate")
                break
            # Empty is a valid response before the first five-second sample.
            waiting = prefix + b"Empty, players ?, regions 0/1, oldest ? ms" in output
            unavailable = prefix + b"Unknown, players ?, regions ?/?, oldest ? ms" in output
            require((waiting or recovering and unavailable) and time.monotonic() < end,
                    "Missing a fresh Population estimate")
            time.sleep(0.25)


def exercise_single(root, client, account, service, players=None):
    wait_path(root / "control/ready")
    target = service.encode("ascii")
    other = b"host-a" if target == b"host-b" else b"host-b"
    with interactive(client, account) as (send, read, _):
        exercise_draft(send, read)
        check_population(send, read, journey=players is not None)
        send(b"world-restart /tmp/Europe.yaml population\r")
        require(b"HTTP 409" in read(b"4open> "), "Read-only service accepted as a restart target")
        send(b"world-restart /tmp/Europe.yaml " + target + b"\r")
        preview = read(b" to confirm")
        plan = re.search(rb"Plan ([0-9a-f-]{36})   Preview", preview)
        code = re.search(rb"Type ([0-9A-F]{12}) to confirm", preview)
        require(plan and code and b"Restart only Game Host " + target + b" on " in preview
                and other not in preview and account["actor"].encode() in preview,
                "The single-service approval has a wrong target or actor")
        send(code[1] + b"\r")
        for operation in (None, b"world-status ", b"world-verify ", b"world-history"):
            if operation:
                send(operation + (plan[1] if operation.endswith(b" ") else b"") + b"\r")
            result = read(b"4open> ", timeout=25)
            require(plan[1] + b"   Closed" in result and target + b" on " in result and other not in result
                    and result.count(b"Succeeded") == 1, "Expected one successful restart")
        if players:
            players.fresh_sample()
        check_population(send, read, journey=players is not None)
    print(f"Admin confirmed {service} alone. The observer had no restart authorization.", flush=True)
    (root / "control/finished").touch(exist_ok=False)


def exercise_editor(root, client, account, exercise_outage, reconnect=None, players=None):
    wait_path(root / "control/ready")
    with interactive(client, account) as (send, read, step):
        exercise_draft(send, read)
        check_population(send, read, journey=players is not None)
        counts = "2 / 0" if players else "0 / 0"
        print(f"Population confirmed players {counts} on channels 1 / 2 via agent-c.", flush=True)
        send(b"world-edit\r")
        read(b"Installed draft")
        read(b"V2 check")
        send(b"\x1bOS")  # F4
        require(b"GameWorld v2 passed local validation" in read(b"Esc Back"), "Missing local validation")
        send(b"\x18")
        read(b"V2 check")

        def preview():
            send(b"\x1b[15~")  # F5
            text = read(b"PgUp/PgDn Scroll")
            match = re.search(rb"Plan ([0-9a-f-]{36})   Preview", text)
            code = re.search(rb"F6 Confirm ([0-9A-F]{12})", text)
            require(match and code and b"host-a on node-a" in text and b"host-b on node-b" in text and
                    account["actor"].encode() in text, "Missing a target or unbound approval")
            return match[1], code[1]

        discarded, _ = preview()
        send(b"\x1b")
        read(b"Plan discarded")
        confirmed, code = preview()
        require(confirmed != discarded, "The editor reused a discarded plan")
        # A directory lease lasts only 10 s. Approval must survive fresh snapshots of unchanged targets.
        time.sleep(11)
        send(b"\x1b[17~")  # F6
        read(b"Enter confirmation code")
        send(code + b"\r")
        result = read(b"4open> ", timeout=25)
        def verify_state(text, pending):
            phase = b"   Pending" if pending else b"   Closed"
            require(confirmed + phase in text, "Unexpected plan state")
            if pending:
                require(b"Unknown" in text and b"Not issued" in text and b"Succeeded" not in text and
                        b"world-verify " + confirmed in text, "Unknown result not reported to Admin")
            else:
                count = 1 if reconnect else 2
                require(text.count(b"Succeeded") == count and (b"Not issued" in text) == bool(reconnect),
                        "Unexpected number of confirmed steps")

        verify_state(result, bool(reconnect))
        print("P4 console: MFA, installed YAML, F4, F5, Esc, fresh F5 and F6 after 11 seconds passed.", flush=True)

    if reconnect:
        reconnect()
        wait_path(root / "control/reconnected")
    with interactive(client, account, previous=step) as (send, read, _):
        pending = bool(reconnect)
        for command in [b"world-history", b"world-status " + confirmed, b"world-verify " + confirmed,
                        b"world-status " + confirmed]:
            send(command + b"\r")
            text = read(b"4open> ")
            if command.startswith(b"world-verify "):
                pending = False
            verify_state(text, pending)
            require((discarded + b"   Preview" in text) == (command == b"world-history"),
                    "Unexpected status of the discarded preview")
        if players:
            players.fresh_sample()
        # A local test fixture deliberately keeps one read beyond its deadline.
        (root / "c/service/slow-read").touch(exist_ok=False)
        send(b"world-population 1\r")
        require(b"channel 1: Unknown, players ?, regions ?/?, oldest ? ms" in read(b"4open> "),
                "A late answer must be unavailable")
        require(not (root / "c/service/slow-read").exists(), "The slow read did not reach Population")
        check_population(send, read, recovering=True, journey=players is not None)
        exercise_outage(lambda **options: check_population(send, read, journey=players is not None, **options))
    print("P4 console: history, status and verification passed in a new MFA session.", flush=True)
    (root / "control/finished").touch(exist_ok=False)
