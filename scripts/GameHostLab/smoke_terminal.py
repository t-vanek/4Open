"""V1 console checks for one disposable two-node lab, across two MFA sessions."""
import json
import re
import time
import uuid

from terminal import require


IMAGE = re.compile(r"[a-z0-9][a-z0-9.:/_-]{0,255}@sha256:[a-f0-9]{64}")


def _command(send, read, command, confirming=False, timeout=16):
    send(command.encode("ascii") + b"\r")
    prompt = b" to confirm" if confirming else b"4open> "
    reply = read(prompt, timeout=timeout)
    if not confirming:
        reply = reply.removesuffix(prompt)
    # Console.ReadLine can echo the command and switch the terminal's keypad mode.
    text = re.sub(rb"\x1b\[\?1[hl]\x1b[=>]", b"", reply).decode("ascii")
    lines = [line.strip() for line in text.splitlines() if line.strip()]
    return lines[1:] if lines and lines[0] == command else lines


def _json(lines):
    try:
        return json.loads("\n".join(lines))
    except ValueError:
        raise RuntimeError("Missing or malformed deployment response") from None


def _status(send, read, instance, revision=0, operation=None):
    require(re.fullmatch(r"smoke-[a-f0-9]{16}", instance), "Expected an isolated smoke instance")
    progress = f"{operation}   revision {revision}   Succeeded   Maintenance Off" if operation else "No deployment yet."
    empty = "No registered services."
    first = ["node-a   ONLINE", "probe   Running" if revision == 1 else empty]
    second = ["node-b   ONLINE", empty]
    checks = ["probe   Running   Monitor Unverified"] if revision == 1 else []
    end = time.monotonic() + 12
    while True:
        lines = _command(send, read, "status", timeout=max(0.1, end - time.monotonic()))
        require(lines[:2] == [f"lab / {instance}", progress], "Unexpected lab or deployment revision")
        if lines[2:] in (first + second + checks, second + first + checks):
            return
        # Complete clears the reporting Agent's inventory until the next report.
        require(any(row in lines for row in ("node-a   OFFLINE", "node-b   OFFLINE"))
                and time.monotonic() < end, "Unexpected probe inventory or verification")
        time.sleep(0.2)


def _plan(lines, instance, image, remove=False):
    action = "Remove" if remove else "Create"
    require(len(lines) == 5 and lines[:4] == [
        f"lab / {instance}   revision {1 if remove else 0}   Assisted",
        f"{action}  probe  on node-a   Patch 0/1",
        "smoke   Running   CPU 0   RAM 0 MiB",
        "Service interruption. Players may disconnect." if remove else "Image " + image,
    ], f"Expected exactly one {action} for the approved probe on node-a")
    match = re.fullmatch(r"Expires \S+   Code ([A-F0-9]{12})", lines[4])
    require(match, "Missing deployment approval code")
    return match[1]


def _guid(value):
    try:
        parsed = uuid.UUID(value)
        return value == str(parsed) and parsed.int != 0
    except (ValueError, AttributeError, TypeError):
        return False


def _apply(send, read, instance, image, remove=False):
    command = "apply /remove.yaml" if remove else "apply /smoke.yaml"
    lines = _command(send, read, command, confirming=True)
    code = _plan(lines[:-1], instance, image, remove)
    require(lines[-1] == f"Type {code} to confirm", "Wrong deployment confirmation prompt")
    result = _json(_command(send, read, code))
    require(isinstance(result, dict) and _guid(result.get("operationId")), "Missing operation ID")
    return result["operationId"]


def apply_probe(send, read, instance, image):
    """Return the operation ID, then let terminal.interactive close this session."""
    require(IMAGE.fullmatch(image), "Expected a pinned lab image")
    _status(send, read, instance)
    _plan(_command(send, read, "preview /smoke.yaml"), instance, image)
    require(_json(_command(send, read, "history")) == [], "Preview changed deployment history")
    return _apply(send, read, instance, image)


def _receipt(history, instance, operation, revision):
    # A clean Create prepares its image inside DeploymentEngine. Fleet only
    # issues a separate Prepare when the plan also interrupts a service.
    require([(r["status"], r["cursor"]) for r in history] == [
        ("Succeeded", 1), ("Issued", 0), ("Pending", 0)
    ], "Expected one completed operation with one grant")
    done, issued, pending = history
    require(_guid(operation) and _guid(done["actor"].lower()) and re.fullmatch("[0-9A-F]{64}", done["hash"])
            and all(row["operationId"] == operation and row["revision"] == revision
                    and row["actor"] == done["actor"] and row["hash"] == done["hash"]
                    and row["maintenance"] == "Off" and row["automatic"] is False for row in history)
            and pending.get("issued") is None and done.get("issued") is None,
            "Deployment identity changed in history")
    grant, result = issued["issued"], done["last"]
    target = grant["target"]
    require(grant["operationId"] == result["operationId"] == operation and grant["revision"] == revision
            and _guid(grant["stepId"]) and grant["stepId"] == result["stepId"]
            and grant["action"] == ("Create" if revision == 1 else "Remove")
            and grant.get("prepared", False) is False and result["outcome"] == "Succeeded"
            and target["environment"] == "lab" and target["instance"] == instance
            and target["node"] == "node-a" and target["name"] == "probe" and target["type"] == "Patch"
            and target["packageSet"] == "smoke" and target["state"] == "Running",
            "Wrong grant or target in deployment history")
    return grant, result["observed"]


def _wait(send, read, operation, revision):
    require(_guid(operation), "Invalid operation ID")
    lines = _command(send, read, "wait " + operation, timeout=60)
    prefix = f"{operation}   revision {revision}   "
    action = "Create" if revision == 1 else "Remove"
    progress = [prefix + f"{state}   Maintenance Off   1/1 {action} probe on node-a"
                for state in ("Pending", "Issued")]
    require(lines and lines[-1] == prefix + "Succeeded   Maintenance Off"
            and all(line in progress for line in lines[:-1]), "Unexpected probe operation result")


def _created(send, read, instance, image, operation=None):
    history = _json(_command(send, read, "history"))
    try:
        grant, actual = _receipt(history, instance, operation or history[0]["operationId"], 1)
        require(grant.get("expectedId") is None and grant.get("expectedGeneration") is None
                and actual["name"] == "probe" and actual["managed"] is True and actual["running"] is True
                and actual.get("health") is None and actual["image"] == image and IMAGE.fullmatch(image)
                and actual["digest"] == grant["digest"] and re.fullmatch("[A-F0-9]{64}", actual["digest"])
                and re.fullmatch("[a-f0-9]{64}", actual["id"]) and re.fullmatch("[A-F0-9]{64}", actual["generation"]),
                "Unexpected container in the probe receipt")
    except (IndexError, KeyError, TypeError, AttributeError):
        raise RuntimeError("Missing or malformed deployment history") from None
    return history, actual


def verify_probe(send, read, instance, operation_id, image):
    """In the new MFA session, check the original grant and return the observed Docker ID."""
    _wait(send, read, operation_id, 1)
    _, actual = _created(send, read, instance, image, operation_id)
    _status(send, read, instance, 1, operation_id)
    return actual["id"]


def remove_probe(send, read, instance, image):
    """Approve only removal of the lab's own probe, then verify both inventories."""
    created, actual = _created(send, read, instance, image)
    _status(send, read, instance, 1, created[0]["operationId"])
    operation = _apply(send, read, instance, image, remove=True)
    _wait(send, read, operation, 2)
    history = _json(_command(send, read, "history"))
    try:
        grant, observed = _receipt(history[:3], instance, operation, 2)
        require(history[3:] == created and history[0]["actor"] == created[0]["actor"]
                and operation != created[0]["operationId"] and observed is None
                and grant["expectedId"] == actual["id"] and grant["expectedGeneration"] == actual["generation"]
                and grant["digest"] == actual["digest"], "Removal did not match the created container")
    except (KeyError, TypeError, AttributeError):
        raise RuntimeError("Missing or malformed removal history") from None
    _status(send, read, instance, 2, operation)
    return operation
