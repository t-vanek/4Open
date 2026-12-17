"""Local setup of the first authority or credentials for one remote node."""
import argparse
import fcntl
import getpass
import hashlib
import hmac
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import stat
import time
import shutil
import subprocess
import sys
import tempfile
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE / "runtime"
PRIVATE = ROOT / "offline"
REVOKED_HEADER = b"4open-revoked-v1\n"
REVOKED_KEY = "Infrastructure__RevokedPinsFile=/credentials/revoked-pins"
REVOKED_LIMIT = 4096


def openssl(*args, data=None):
    return subprocess.check_output(["openssl", *args], input=data, stderr=subprocess.PIPE)


def check_name(value):
    if not isinstance(value, str) or not re.fullmatch(r"[a-z][a-z0-9-]{0,39}", value):
        raise ValueError("Invalid service or node name")
    return value


def sync_directory(path):
    fd = os.open(path, os.O_DIRECTORY | os.O_RDONLY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def atomic_write(path, data, mode=0o600):
    if path.is_symlink() or path.exists() and not path.is_file():
        raise ValueError(f"Expected a regular file: {path.name}")
    fd, tmp = tempfile.mkstemp(prefix=".4open-", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(data)
            stream.flush()
            os.fchmod(fd, mode)
            os.fsync(fd)
        os.replace(tmp, path)
        sync_directory(path.parent)
    finally:
        Path(tmp).unlink(missing_ok=True)


class FirstNode:
    """Initialize out of view of Compose, reusing only files checked against this run's journal."""
    def __init__(self, host, node, source):
        self.base = HERE / "runtime.init"
        self.path = self.base / "journal.json"
        if ROOT.exists() or ROOT.is_symlink():
            raise ValueError("Runtime already exists. Use start for an initialized node.")
        settings = {"version": 1, "host": host, "node": node, "catalog": digest(source)}
        if not self.base.exists() and not self.base.is_symlink():
            with tempfile.TemporaryDirectory(prefix=".4open-init-", dir=HERE) as name:
                plan = dict(settings=settings, nodeId=str(uuid.uuid4()), files={}, pending=None)
                atomic_write(Path(name) / "journal.json", json.dumps(plan).encode())
                os.rename(name, self.base)
                sync_directory(HERE)
        info = self.base.lstat()
        if (not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o077
                or self.path.is_symlink() or not self.path.is_file()):
            raise ValueError("Unrecognized first-node staging directory")
        self.plan = json.loads(self.path.read_bytes())
        if self.plan.get("settings") != settings or str(uuid.UUID(self.plan["nodeId"])) != self.plan["nodeId"]:
            raise ValueError("Repeat init with the original host, node and catalog")
        # A SIGKILL between mkstemp and replace can leave a private key outside
        # its intended destination. Only collect our own single-link work files.
        for item in self.base.iterdir():
            if re.fullmatch(r"\.4open-[a-z0-9_]{8}", item.name):
                info = item.lstat()
                if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_uid != os.getuid():
                    raise ValueError("Unexpected installation work file")
                item.unlink()
        self.seen = set()
        for folder in ("offline", "host", "agent", "catalog"):
            path = self.base / folder
            if path.is_symlink():
                raise ValueError("Invalid first-node directory")
            path.mkdir(mode=0o700, exist_ok=True)
            path.chmod(0o700 if folder == "offline" else 0o755)
        sync_directory(self.base)

    def save(self):
        atomic_write(self.path, json.dumps(self.plan, sort_keys=True).encode())

    def fixed(self, relative, contents, mode=0o600):
        target = self.ensure(relative, lambda: contents, mode)
        # A valid receipt alone does not bind a resumed .env to the journal's nodeId.
        self.check(target, digest(contents), mode)
        return target

    def ensure(self, relative, produce, mode=0o600):
        # Paths come only from the fixed installation recipe, never from the journal.
        target = self.base / relative
        self.seen.add(relative)
        files = self.plan["files"]
        if relative in files:
            self.check(target, files[relative], mode)
            return target

        # A crash can occur either side of the final rename. Keep the content digest
        # and a single pending destination durably bound before exposing the new file.
        tmp = self.base / "pending"
        if self.plan["pending"] is None:
            if target.exists() or target.is_symlink():
                raise ValueError(f"Untracked installation file: {relative}")
            data = produce()
            atomic_write(tmp, data, mode)
            self.plan["pending"] = [relative, digest(data)]
            self.save()
        recorded, expected = self.plan["pending"]
        if relative != recorded:
            raise ValueError("Unexpected installation step")
        if not target.exists():
            self.check(tmp, expected, mode)
            os.replace(tmp, target)
            sync_directory(target.parent)
            sync_directory(self.base)
        self.check(target, expected, mode)
        files[relative] = expected
        self.plan["pending"] = None
        self.save()
        return target

    @staticmethod
    def check(path, expected, mode):
        info = path.lstat()
        if (not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_uid != os.getuid()
                or stat.S_IMODE(info.st_mode) != mode or digest(path.read_bytes()) != expected):
            raise ValueError(f"Installation file changed: {path.name}")

    def publish(self):
        if self.plan["pending"] or self.seen != set(self.plan["files"]):
            raise ValueError("Incomplete installation journal")
        allowed = {"offline", "host", "agent", "catalog", "journal.json", "agent.env", "helper.env", "host.env"}
        if {path.name for path in self.base.iterdir()} != allowed:
            raise ValueError("Unexpected files in first-node staging directory")
        for folder in ("offline", "host", "agent", "catalog"):
            for path in (self.base / folder).iterdir():
                if str(path.relative_to(self.base)) not in self.seen:
                    raise ValueError("Unexpected file in a staged credentials directory")
        if ROOT.exists() or ROOT.is_symlink():
            raise ValueError("A runtime appeared during initialization")
        self.base.rename(ROOT)
        sync_directory(HERE)


def credentials(stage, name, dest, kind, hostname=None):
    private = stage.base / "offline"
    key = stage.ensure(f"offline/{name}.key", lambda: openssl("genrsa", "3072"))
    if kind == "authority":
        return stage.ensure("offline/root.pem", lambda: openssl(
            "req", "-x509", "-new", "-key", key, "-subj", "/CN=4Open Pilot Root",
            "-days", "3650", "-addext", "basicConstraints=critical,CA:TRUE"))
    csr = stage.ensure(f"offline/{name}.csr", lambda: openssl(
        "req", "-new", "-key", key, "-subj", "/CN=" + name))
    flags = ["basicConstraints=critical,CA:FALSE", "keyUsage=critical,digitalSignature,keyEncipherment"]
    if kind in ("serverAuth", "clientAuth"):
        flags.append("extendedKeyUsage=" + kind)
    if hostname:
        try:
            san = "IP:" + str(ipaddress.IPv4Address(hostname))
        except ValueError:
            san = "DNS:" + hostname
        flags.append("subjectAltName=DNS:orchestrator," + san)
    ext = stage.fixed(f"offline/{name}.ext", ("\n".join(flags) + "\n").encode())
    crt = stage.ensure(f"offline/{name}.pem", lambda: openssl(
        "x509", "-req", "-in", csr, "-CA", private / "root.pem", "-CAkey", private / "root.key",
        "-days", "365", "-set_serial", "0x" + uuid.uuid4().hex, "-extfile", ext))
    stage.ensure(dest, lambda: openssl("pkcs12", "-export", "-inkey", key, "-in", crt, "-passout", "pass:"), 0o444)
    purpose = {"serverAuth": "sslserver", "clientAuth": "sslclient"}.get(kind, "any")
    openssl("verify", "-purpose", purpose, "-trusted", private / "root.pem", crt)
    return digest(openssl("x509", "-in", crt, "-outform", "DER")).upper()


def mount(path):
    path.mkdir()
    path.chmod(0o755)
    return path


def sign(source):
    data = source.read_bytes()
    catalog = json.loads(data)
    check_name(catalog["Environment"])
    check_name(catalog["Instance"])
    directory = ROOT / "catalog"
    with tempfile.TemporaryDirectory(dir=ROOT) as temp:
        path = Path(temp)
        (path / "catalog.json").write_bytes(data)
        openssl("dgst", "-sha256", "-sign", PRIVATE / "publisher.key", "-out", path / "catalog.sig", path / "catalog.json")
        openssl("pkey", "-in", PRIVATE / "publisher.key", "-pubout", "-out", path / "publisher.pem")
        for file in path.iterdir():
            file.chmod(0o444)
            file.replace(directory / file.name)


def agent_environment(node, endpoint, catalog, node_id):
    common = "Infrastructure__Enabled=true\n"
    agent = common + f"""Agent__Endpoint=https://{endpoint}:9443/agents/v2
Agent__Node={node}
Agent__NodeId={node_id}
Agent__EnvironmentId={catalog['Environment']}
Agent__Instance={catalog['Instance']}
Agent__JournalDirectory=/var/lib/4open-agent
Agent__CertificateFile=/credentials/agent.pfx
Agent__ServerCa=/credentials/ca.pem
"""
    helper = common + f"""Infrastructure__Node={node}
Infrastructure__Catalog=/catalog
Infrastructure__Directory=/ownership
"""
    return {"agent.env": agent.encode(), "helper.env": helper.encode()}


def write_agent(node, endpoint, path, catalog):
    for name, data in agent_environment(node, endpoint, catalog, uuid.uuid4()).items():
        atomic_write(path / name, data)


def approve(node, pin):
    check_name(node)
    env = ROOT / "host.env"
    original = env.read_bytes()
    prefix = f"Infrastructure__Nodes__{node}="
    if not re.fullmatch(r"[A-F0-9]{64}", pin) or prefix.lower().encode() in original.lower():
        raise ValueError("Invalid pin or already approved node")
    atomic_write(env, original.rstrip(b"\r\n") + f"\n{prefix}{pin}\n".encode())
    print(f"{node} SHA256 {pin}")


def initialize(args):
    check_name(args.node)
    if len(args.host) > 253 or not all(
            re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", label)
            for label in args.host.split(".")):
        raise ValueError("Invalid server hostname")
    data = args.catalog.read_bytes()
    catalog = json.loads(data)
    check_name(catalog["Environment"])
    check_name(catalog["Instance"])
    stage = FirstNode(args.host, args.node, data)
    ca = credentials(stage, "root", None, "authority")
    stage.fixed("host/ca.pem", ca.read_bytes(), 0o444)
    stage.fixed("host/revoked-pins", REVOKED_HEADER, 0o444)
    for name in ("signing", "encryption"):
        credentials(stage, name, f"host/{name}.pfx", name)
    credentials(stage, "server", "host/server.pfx", "serverAuth", args.host)
    publisher = stage.ensure("offline/publisher.key", lambda: openssl(
        "genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:prime256v1"))
    source = stage.fixed("catalog/catalog.json", data, 0o444)
    stage.ensure("catalog/catalog.sig", lambda: openssl("dgst", "-sha256", "-sign", publisher, source), 0o444)
    stage.ensure("catalog/publisher.pem", lambda: openssl("pkey", "-in", publisher, "-pubout"), 0o444)
    pin = credentials(stage, "client-" + args.node, "agent/agent.pfx", "clientAuth")
    stage.fixed("agent/ca.pem", ca.read_bytes(), 0o444)
    for name, contents in agent_environment(args.node, "orchestrator", catalog, stage.plan["nodeId"]).items():
        stage.fixed(name, contents)
    stage.fixed("host.env", f"""ASPNETCORE_URLS=https://+:7443
ASPNETCORE_Kestrel__Certificates__Default__Path=/credentials/server.pfx
Infrastructure__Enabled=true
Infrastructure__Directory=/authority/fleet
Infrastructure__ClientCa=/credentials/ca.pem
{REVOKED_KEY}
Infrastructure__ServerPfx=/credentials/server.pfx
Infrastructure__SingleHostSqlite=true
Infrastructure__Catalog=/catalog
ConnectionStrings__LocalState=Data Source=/authority/control.db
Identity__Issuer=https://{args.host}:7443
Identity__RequireMfa=true
Identity__KeyDirectory=/authority/keys
Identity__SigningFile=/credentials/signing.pfx
Identity__EncryptionFile=/credentials/encryption.pfx
Permissions__1=services.read,agents.read,agents.control,services.start,services.stop,audit.read
Infrastructure__Nodes__{args.node}={pin}
""".encode())
    stage.publish()
    print(f"{args.node} SHA256 {pin}")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def invite(name):
    check_name(name)
    host = _pair_issuer(name)
    dest = ROOT / (name + ".invitation")
    if dest.exists():
        previous = _pair_json(dest)
        expires = previous.get("expires")
        if type(expires) is not int or expires > int(time.time()) or previous.get("node") != name:
            raise ValueError("An invitation already exists for this node")
    entry = dict(node=name, host=host, expires=int(time.time()) + 900, nonce=secrets.token_hex(32),
                 root=digest(_pair_read(PRIVATE / "root.pem")),
                 publisher=digest(_pair_read(ROOT / "catalog/publisher.pem")))
    validate_entry(entry)
    atomic_write(dest, json.dumps(entry).encode())
    print("Transfer privately within 15 minutes", dest)


def _pair_read(path, limit=65536):
    # External files are never passed directly to OpenSSL. Neither symlinks nor
    # a FIFO in place of a regular file should be able to redirect a read.
    if path.parent.is_symlink():
        raise ValueError("Unexpected pairing directory")
    with open(path, "rb", opener=lambda p, flags: os.open(p, flags | os.O_NOFOLLOW | os.O_NONBLOCK)) as src:
        if not stat.S_ISREG(os.fstat(src.fileno()).st_mode):
            raise ValueError("Expected a regular file")
        data = src.read(limit + 1)
    if not data or len(data) > limit:
        raise ValueError("Invalid pairing file size")
    return data


def _pair_json(path, limit=65536):
    def unique(pairs):
        obj = dict(pairs)
        if len(obj) != len(pairs):
            raise ValueError("Duplicate JSON field")
        return obj

    data = json.loads(_pair_read(path, limit).decode("utf-8"), object_pairs_hook=unique)
    if not isinstance(data, dict):
        raise ValueError("Expected a JSON object")
    return data


def _pins(config):
    # Match the generated Compose keys exactly. Ambiguous case, spaces, duplicates
    # and reuse of the same certificate by another node must stop any update.
    result = {}
    for line in config.splitlines():
        if not re.match(r"\s*(?:export\s+)?Infrastructure(?:__|:)Nodes", line, re.I):
            continue
        match = re.fullmatch(r"Infrastructure__Nodes__([a-z][a-z0-9-]{0,39})=([A-F0-9]{64})", line)
        if not match or match[1] in result or match[2] in result.values():
            raise ValueError("Invalid or ambiguous agent pin")
        result[match[1]] = match[2]
    return result


def _pair_issuer(node, *, approving=False):
    config = _pair_read(ROOT / "host.env").decode("utf-8")
    retired = PRIVATE / f"{node}.retired"
    if (node in _pins(config) or retired.exists() or retired.is_symlink()
            or not approving and (ROOT / "responses" / node).exists()):
        raise ValueError("Already approved or retired node name")
    hosts = re.findall(r"^Identity__Issuer=https://([^:\n]+):7443$", config, re.MULTILINE)
    if len(hosts) != 1:
        raise ValueError("Expected one HTTPS issuer")
    return hosts[0]


def validate_entry(entry):
    if not isinstance(entry, dict) or set(entry) != {"node", "host", "expires", "nonce", "root", "publisher"}:
        raise ValueError("Invalid invitation")
    check_name(entry["node"])
    host = entry["host"]
    if (not isinstance(host, str) or len(host) > 253 or host.lower() == "localhost"
            or any(not re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", part)
                   for part in host.split("."))):
        raise ValueError("Remote agents require a reachable HTTPS hostname at init")
    if re.fullmatch(r"[0-9.]+", host):
        address = ipaddress.IPv4Address(host)
        if address.is_loopback or address.is_unspecified:
            raise ValueError("Expected a remote issuer address")
    if (type(entry["expires"]) is not int or not 0 < entry["expires"] - int(time.time()) <= 900
            or any(not isinstance(entry[k], str) or not re.fullmatch("[0-9a-f]{64}", entry[k])
                   for k in ("nonce", "root", "publisher"))):
        raise ValueError("Invalid or expired invitation")


def request_identity(source):
    entry = _pair_json(source)
    validate_entry(entry)
    if any(p.exists() or p.is_symlink() for p in (ROOT, HERE / "runtime.init")):
        raise ValueError("This installation already has a runtime or a pending authority")
    with tempfile.TemporaryDirectory(dir=ROOT.parent, prefix=".4open-init-") as temp:
        worker = Path(temp) / "runtime"
        worker.mkdir(mode=0o700)
        private = worker / "offline"
        private.mkdir(mode=0o700)
        key = private / "identity.key"
        atomic_write(key, openssl("genrsa", "3072"))
        csr = openssl("req", "-new", "-key", key, "-subj", "/CN=" + entry["node"])
        atomic_write(private / "identity.csr", csr)
        tag = hmac.new(bytes.fromhex(entry["nonce"]), csr, hashlib.sha256).hexdigest()
        request = dict(node=entry["node"], csr=csr.decode("ascii"), proof=tag)
        atomic_write(private / "invitation", json.dumps(entry).encode())
        atomic_write(worker / "request.json", json.dumps(request).encode())
        validate_entry(entry)
        worker.rename(ROOT)
        sync_directory(ROOT.parent)
    print("Return the public request and compare the SHA256 fingerprint separately", ROOT / "request.json", digest(csr))


def _pair_trust(entry, ca, catalog, stage):
    # Verify the same private snapshot that will be signed or installed.
    root, publisher = _pair_read(ca), _pair_read(catalog / "publisher.pem")
    if digest(root) != entry["root"] or digest(publisher) != entry["publisher"]:
        raise ValueError("Authority mismatch")
    atomic_write(stage / "ca.pem", root, 0o444)
    target = mount(stage / "catalog")
    atomic_write(target / "publisher.pem", publisher, 0o444)
    atomic_write(target / "catalog.sig", _pair_read(catalog / "catalog.sig"), 0o444)
    atomic_write(target / "catalog.json", _pair_read(catalog / "catalog.json", 16 << 20), 0o444)
    openssl("dgst", "-sha256", "-verify", target / "publisher.pem", "-signature", target / "catalog.sig",
            target / "catalog.json")
    data = _pair_json(target / "catalog.json", 16 << 20)
    check_name(data.get("Environment"))
    check_name(data.get("Instance"))
    return data


def _pair_csr(stage, node, csr):
    req = stage / "request.csr"
    atomic_write(req, csr)
    # Some OpenSSL 3 versions report an invalid self-signature but exit zero.
    verification = subprocess.check_output(["openssl", "req", "-in", req, "-verify", "-noout"],
                                           stderr=subprocess.STDOUT)
    subject = openssl("req", "-in", req, "-subject", "-nameopt", "RFC2253", "-noout").strip()
    if (verification.strip() != b"Certificate request self-signature verify OK"
            or openssl("req", "-in", req) != csr.replace(b"\r\n", b"\n")
            or subject != f"subject=CN={check_name(node)}".encode("ascii")):
        raise ValueError("Invalid CSR signature or node name")
    public = openssl("req", "-in", req, "-pubkey", "-noout")
    if not openssl("rsa", "-pubin", "-noout", "-text", data=public).startswith(b"Public-Key: (3072 bit)"):
        raise ValueError("Expected the agent's RSA-3072 public key")
    return public


def _pair_agent(stage, node, key):
    cert = stage / "agent.pem"
    openssl("verify", "-purpose", "sslclient", "-trusted", stage / "ca.pem", cert)
    # OpenSSL purpose alone accepts leaves with no EKU. Require the issued v1
    # client profile and a single canonical PEM matching the enrolled key.
    profile = openssl("x509", "-in", cert, "-noout", "-nameopt", "RFC2253", "-subject",
                      "-ext", "basicConstraints,keyUsage,extendedKeyUsage,subjectAltName")
    expected = (f"subject=CN={node} X509v3 Basic Constraints: critical CA:FALSE "
                "X509v3 Key Usage: critical Digital Signature "
                "X509v3 Extended Key Usage: TLS Web Client Authentication")
    if (b" ".join(profile.split()) != expected.encode("ascii")
            or openssl("x509", "-in", cert) != cert.read_bytes().replace(b"\r\n", b"\n")
            or openssl("x509", "-in", cert, "-noout", "-pubkey") != key):
        raise ValueError("Certificate does not match the requested node, key or role")


def _check_fingerprint(csr, csr_sha256):
    if csr_sha256 is None:
        if not sys.stdin.isatty() or not sys.stderr.isatty():
            raise ValueError("Provide --csr-sha256 from an independent channel or use a private terminal")
        csr_sha256 = getpass.getpass("Independent CSR SHA256: ")
    if (not isinstance(csr_sha256, str) or not re.fullmatch("[0-9a-fA-F]{64}", csr_sha256)
            or not hmac.compare_digest(csr_sha256.lower(), digest(csr))):
        raise ValueError("CSR fingerprint mismatch")


def _issue_client(stage, node, key):
    flags = stage / "extensions"
    atomic_write(flags, b"basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\n"
                        b"extendedKeyUsage=clientAuth\n")
    certificate = openssl("x509", "-req", "-in", stage / "request.csr", "-CA", stage / "ca.pem",
                          "-CAkey", PRIVATE / "root.key", "-days", "365", "-set_serial", "0x" + uuid.uuid4().hex,
                          "-copy_extensions", "none", "-extfile", flags)
    atomic_write(stage / "agent.pem", certificate)
    _pair_agent(stage, node, key)
    return digest(openssl("x509", "-in", stage / "agent.pem", "-outform", "DER")).upper()


def issue_identity(source, csr_sha256=None):
    data = _pair_json(source)
    if (set(data) != {"node", "csr", "proof"} or not isinstance(data["csr"], str)
            or not isinstance(data["proof"], str) or not re.fullmatch("[0-9a-f]{64}", data["proof"])):
        raise ValueError("Invalid enrollment request")
    node = check_name(data["node"])
    host = _pair_issuer(node, approving=True)
    dest = ROOT / (node + ".invitation")
    entry = _pair_json(dest)
    validate_entry(entry)
    csr = data["csr"].encode("ascii")
    expected = hmac.new(bytes.fromhex(entry["nonce"]), csr, hashlib.sha256).hexdigest()
    if node != entry["node"] or host != entry["host"] or not hmac.compare_digest(expected, data["proof"]):
        raise ValueError("Invalid invitation proof")
    _check_fingerprint(csr, csr_sha256)

    response = ROOT / "responses" / node
    receipt = PRIVATE / f"{node}.approval"
    if (response.parent.is_symlink() or response.is_symlink() or receipt.is_symlink()
            or response.exists() and not receipt.exists()):
        raise ValueError("Unexpected existing response")
    with tempfile.TemporaryDirectory(dir=ROOT) as temp:
        stage = Path(temp) / "response"
        stage.mkdir(mode=0o700)
        key = _pair_csr(stage, node, csr)
        _pair_trust(entry, PRIVATE / "root.pem", ROOT / "catalog", stage)
        validate_entry(entry)
        # Record the exact issued leaf outside the public directory first. If
        # publication is interrupted, neither a second signature nor a different
        # issuance for the same key can change the certificate that we approve.
        inputs = {path: digest((stage / path).read_bytes()) for path in (
            "request.csr", "ca.pem", "catalog/catalog.json", "catalog/catalog.sig", "catalog/publisher.pem")}
        inputs["invitation"] = digest(_payload(entry))
        if receipt.exists():
            saved = _pair_json(receipt)
            if saved["inputs"] != inputs:
                raise ValueError("Repeat approve with the original invitation, CSR and catalog")
            certificate = saved["certificate"].encode("ascii")
            atomic_write(stage / "agent.pem", certificate)
            _pair_agent(stage, node, key)
            pin = _der_pin(certificate)
        else:
            pin = _issue_client(stage, node, key)
            (stage / "extensions").unlink()
            validate_entry(entry)
            atomic_write(receipt, _payload(dict(inputs=inputs, certificate=(stage / "agent.pem").read_text())))
        validate_entry(entry)
        response.parent.mkdir(mode=0o700, exist_ok=True)
        if response.exists():
            if (not response.is_dir() or (response / "catalog").is_symlink()
                    or {p.name for p in response.iterdir()} != {p.name for p in stage.iterdir()}
                    or {p.name for p in (response / "catalog").iterdir()} != {"catalog.json", "catalog.sig", "publisher.pem"}):
                raise ValueError("Unexpected enrollment response contents")
            for path in stage.rglob("*"):
                if path.is_file() and _pair_read(response / path.relative_to(stage), 16 << 20) != path.read_bytes():
                    raise ValueError("Enrollment response changed")
        else:
            sync_directory(stage)
            stage.rename(response)
            sync_directory(response.parent)
            sync_directory(ROOT)
        validate_entry(entry)
        approve(node, pin)
        dest.unlink()
        receipt.unlink()
        sync_directory(ROOT)
        sync_directory(PRIVATE)
    print("Return only this response directory and recreate the authority", response)


def install_identity(response):
    pending, key = ROOT / "join.pending", PRIVATE / "identity.key"
    targets = {name: ROOT / name for name in ("agent", "catalog", "agent.env", "helper.env")}
    targets["agent.pfx"] = PRIVATE / "agent.pfx"
    folders = {"agent": {"agent.pfx", "ca.pem"}, "catalog": {"catalog.json", "catalog.sig", "publisher.pem"}}

    def present(path):
        return path.exists() or path.is_symlink()

    def directory(path, mode):
        info = path.lstat()
        if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) != mode:
            raise ValueError(f"Unexpected installation directory: {path.name}")

    def checked(path, mode=0o600):
        info = path.lstat()
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_nlink != 1
                or stat.S_IMODE(info.st_mode) != mode):
            raise ValueError(f"Unexpected installation file: {path.name}")
        return _pair_read(path, 16 << 20)

    def fingerprint(path, mode=0o600):
        return digest(checked(path, mode))

    def snapshot(path):
        if path.name not in folders:
            return fingerprint(path)
        directory(path, 0o755)
        if {p.name for p in path.iterdir()} != folders[path.name]:
            raise ValueError("Unexpected files in a mounted directory")
        return {name: fingerprint(path / name, 0o444) for name in folders[path.name]}

    directory(ROOT, 0o700)
    directory(PRIVATE, 0o700)
    resume = present(pending)
    if resume:
        directory(pending, 0o700)
    if response.is_symlink() or (not resume and any(map(present, targets.values()))):
        raise ValueError("Unexpected response or existing agent")
    invitation, consumed = PRIVATE / "invitation", pending / "invitation"
    if present(invitation) == present(consumed):
        raise ValueError("Expected exactly one local invitation")
    source = invitation if present(invitation) else consumed
    entry = _pair_json(source)
    if not resume:
        validate_entry(entry)

    with tempfile.TemporaryDirectory(dir=ROOT) as temp:
        stage = Path(temp) / "verified"
        stage.mkdir(mode=0o700)
        data = _pair_trust(entry, response / "ca.pem", response / "catalog", stage)
        cert = stage / "agent.pem"
        atomic_write(cert, _pair_read(response / "agent.pem"))
        inputs = dict(invitation=fingerprint(source), key=fingerprint(key), csr=fingerprint(PRIVATE / "identity.csr"),
                      certificate=fingerprint(cert), catalog=snapshot(stage / "catalog"),
                      ca=fingerprint(stage / "ca.pem", 0o444))
        _pair_agent(stage, entry["node"], openssl("pkey", "-in", key, "-passin", "pass:", "-pubout"))
        if not resume:
            pfx = openssl("pkcs12", "-export", "-inkey", key, "-in", cert, "-passout", "pass:")
            atomic_write(stage / "agent.pfx", pfx)
            agent = mount(stage / "agent")
            atomic_write(agent / "agent.pfx", pfx, 0o444)
            (stage / "ca.pem").rename(agent / "ca.pem")
            sync_directory(agent)
            write_agent(entry["node"], entry["host"], stage, data)
            plan = dict(inputs=inputs, outputs={name: snapshot(stage / name) for name in targets})
            atomic_write(stage / "journal.json", json.dumps(plan, sort_keys=True).encode())
            atomic_write(stage / "journal.sig", openssl("dgst", "-sha256", "-sign", key, stage / "journal.json"))
            validate_entry(entry)
            stage.rename(pending)  # Commit one authorized identity before exposing any credential.
            sync_directory(ROOT)

        # A committed join can finish after invitation expiry. Recheck the live certificate,
        # exact original inputs and every output before moving another file.
        journal, signature = checked(pending / "journal.json"), pending / "journal.sig"
        checked(signature)
        openssl("dgst", "-sha256", "-prverify", key, "-signature", signature, data=journal)
        plan = json.loads(journal)
        if plan["inputs"] != inputs or fingerprint(pending / "agent.pem") != inputs["certificate"]:
            raise ValueError("Repeat join with the original identity and signed response")
        expected = {"journal.json", "journal.sig", "agent.pem"}
        if present(consumed):
            expected.add("invitation")
        for name, target in targets.items():
            staged = pending / name
            if present(staged) == present(target):
                raise ValueError(f"Missing or conflicting join output: {name}")
            if present(staged):
                expected.add(name)
            if snapshot(staged if present(staged) else target) != plan["outputs"][name]:
                raise ValueError(f"Modified join output: {name}")
        if {p.name for p in pending.iterdir()} != expected:
            raise ValueError("Unexpected files in join staging directory")
        for name, target in targets.items():
            if name in expected:
                if present(target):
                    raise ValueError(f"Unexpected join destination: {name}")
                (pending / name).rename(target)
            if snapshot(target) != plan["outputs"][name]:
                raise ValueError(f"Modified installed output: {name}")
        sync_directory(ROOT)
        sync_directory(PRIVATE)
        sync_directory(pending)
        openssl("verify", "-purpose", "sslclient", "-trusted", ROOT / "agent/ca.pem", pending / "agent.pem")
        if present(invitation):
            invitation.rename(consumed)
        sync_directory(PRIVATE)
        sync_directory(pending)
        pending.rename(Path(temp) / "done")
        sync_directory(ROOT)
    print("Ready for docker compose up -d --no-build")


def _local_node():
    config = _pair_read(ROOT / "agent.env").decode("utf-8")
    keys = [line for line in config.splitlines() if re.match(r"\s*(?:export\s+)?Agent(?:__|:)Node\s*=", line, re.I)]
    if len(keys) != 1 or not keys[0].startswith("Agent__Node="):
        raise ValueError("Expected one local agent identity")
    return check_name(keys[0].split("=", 1)[1])


def _remote_config(node, previous):
    check_name(node)
    local = _local_node()
    config = _pair_read(ROOT / "host.env").decode("utf-8")
    pins = _pins(config)
    if (node == local or local not in pins or not re.fullmatch("[0-9A-Fa-f]{64}", previous)
            or pins.get(node) != previous.upper()):
        raise ValueError("Expected the current fingerprint of a remote node")
    return config


def _revocations(config):
    path = ROOT / "host/revoked-pins"
    settings = [line for line in config.splitlines()
                if re.match(r"\s*(?:export\s+)?Infrastructure(?:__|:)RevokedPinsFile", line, re.I)]
    if not settings and not path.exists() and not path.is_symlink():
        return None  # Older pilots load pins only at process start.
    if settings != [REVOKED_KEY]:
        raise ValueError("Unexpected revocation configuration")
    data = _pair_read(path, len(REVOKED_HEADER) + REVOKED_LIMIT * 65)
    if not data.startswith(REVOKED_HEADER):
        raise ValueError("Invalid certificate revocation header")
    entries = data[len(REVOKED_HEADER):].splitlines(keepends=True)
    if any(not re.fullmatch(b"[0-9A-F]{64}\n", line) for line in entries) or len(set(entries)) != len(entries):
        raise ValueError("Invalid certificate revocation list")
    return entries


def _deny_pin(entries, old):
    if entries is not None and old + b"\n" not in entries:
        if len(entries) >= REVOKED_LIMIT:
            raise ValueError("The revocation list has reached its limit")
        # The authority re-opens this read-only mount by name on access checks.
        atomic_write(ROOT / "host/revoked-pins", REVOKED_HEADER + b"".join(entries) + old + b"\n", 0o444)


def revoke(node, previous):
    original = _remote_config(node, previous)
    # Keep retired names even if the public enrollment response was moved away.
    # A retry after interruption may only finish the exact same revocation.
    retired = PRIVATE / f"{node}.retired"
    old = previous.upper().encode("ascii")
    if retired.exists() and _pair_read(retired) != old:
        raise ValueError("Different pending revocation")
    entries = _revocations(original)
    if entries is not None and len(entries) >= REVOKED_LIMIT and old + b"\n" not in entries:
        raise ValueError("Revocation list full. Replace the authority before adding certificates.")
    atomic_write(retired, old)
    if entries is None:
        print("Legacy installation. Revocation will not take effect until the authority has restarted.")
    _deny_pin(entries, old)
    _change_pin(node, previous, None, original)


def _change_pin(node, previous, replacement, original):
    config = _remote_config(node, previous)
    if config != original:
        raise ValueError("The authority configuration changed")
    old = f"Infrastructure__Nodes__{node}={previous.upper()}"
    new = f"Infrastructure__Nodes__{node}={replacement}" if replacement else ""
    updated = re.sub(rf"^{re.escape(old)}(?P<end>\r?\n|$)", new + r"\g<end>" if replacement else "",
                     config, flags=re.MULTILINE)
    if _pins(updated).get(node) != replacement:
        raise ValueError("Cannot update the requested agent pin")
    atomic_write(ROOT / "host.env", updated.encode("utf-8"))
    print(node, "SHA256 " + replacement if replacement else "removed",
          "- recreate the authority to apply the change")


def _remote_agent():
    if any(item.exists() or item.is_symlink() for item in (ROOT / "host.env", PRIVATE / "root.key")):
        raise ValueError("Rotate only an enrolled remote agent")
    return _local_node()


def _leaf(pfx):
    cert = openssl("pkcs12", "-passin", "pass:", "-clcerts", "-nokeys", data=pfx)
    return openssl("x509", data=cert)


def _der_pin(cert):
    return digest(openssl("x509", "-outform", "DER", data=cert)).upper()


def _payload(request):
    return json.dumps(request, sort_keys=True, separators=(",", ":")).encode("ascii")


def _rotation_time(expires):
    if type(expires) is not int or not 0 < expires - int(time.time()) <= 900:
        raise ValueError("Invalid or expired rotation request")


def rotation_request():
    node = _remote_agent()
    pfx = _pair_read(ROOT / "agent/agent.pfx")
    cert = _leaf(pfx)
    previous = _der_pin(cert)
    pending = PRIVATE / "rotation"
    with tempfile.TemporaryDirectory(dir=PRIVATE) as temp:
        stage = Path(temp)
        atomic_write(stage / "agent.pem", cert)
        atomic_write(stage / "ca.pem", _pair_read(ROOT / "agent/ca.pem"))
        _pair_agent(stage, node, openssl("x509", "-pubkey", "-noout", data=cert))
        if not pending.exists() and not pending.is_symlink():
            fresh = stage / "new"
            fresh.mkdir(mode=0o700)
            atomic_write(fresh / "identity.key", openssl("genrsa", "3072"))
            atomic_write(fresh / "previous", previous.encode("ascii"))
            fresh.rename(pending)
            sync_directory(PRIVATE)
        if _pair_read(pending / "previous") != previous.encode("ascii"):
            raise ValueError("Finish the previous rotate-install first")
        # A retry renews the request for the same key, even if its approval was lost.
        csr = openssl("req", "-new", "-key", pending / "identity.key", "-subj", "/CN=" + node)
        packet = dict(kind="4open.rotate/1", node=node, previous=previous, expires=int(time.time()) + 900,
                      csr=csr.decode("ascii"), certificate=cert.decode("ascii"))
        atomic_write(stage / "payload", _payload(packet))
        private = openssl("pkcs12", "-passin", "pass:", "-nocerts", "-noenc", data=pfx)
        proof = openssl("dgst", "-sha256", "-sign", "/dev/stdin", stage / "payload", data=private)
        atomic_write(pending / "identity.csr", csr)
        dest = ROOT / "rotation-request.json"
        atomic_write(dest, _payload(dict(packet, proof=proof.hex())))
    print("Transfer only", dest, "and compare independently. Previous", previous, "CSR SHA256", digest(csr))


def rotation_approve(source, previous, fingerprint):
    packet = _pair_json(source)
    if set(packet) != {"kind", "node", "previous", "expires", "csr", "certificate", "proof"}:
        raise ValueError("Invalid rotation request")
    node = check_name(packet["node"])
    original = _remote_config(node, previous)
    entries = _revocations(original)
    if (PRIVATE / f"{node}.retired").exists():
        raise ValueError("Finish the pending revocation")
    if (packet["kind"] != "4open.rotate/1" or packet["previous"] != previous.upper()
            or not all(isinstance(packet[name], str) for name in ("csr", "certificate", "proof"))
            or not re.fullmatch("[0-9a-f]{768}", packet["proof"])):
        raise ValueError("Invalid agent or signature")
    _rotation_time(packet["expires"])
    csr, cert = packet["csr"].encode("ascii"), packet["certificate"].encode("ascii")
    _check_fingerprint(csr, fingerprint)
    old = previous.upper().encode("ascii")
    receipt = PRIVATE / f"{previous.upper()}.switch"
    if receipt.exists():
        switch = _pair_json(receipt)
        if switch.get("node") != node or switch.get("csr") != digest(csr):
            raise ValueError("A different client certificate was approved for this rotation")
    else:
        switch = None
        if entries is not None and (old + b"\n" in entries or len(entries) >= REVOKED_LIMIT):
            raise ValueError("The previous certificate is revoked or the list is full")
    if _der_pin(cert) != previous.upper():
        raise ValueError("Unexpected previous certificate")
    with tempfile.TemporaryDirectory(dir=ROOT) as temp:
        stage = Path(temp)
        atomic_write(stage / "ca.pem", _pair_read(PRIVATE / "root.pem"))
        atomic_write(stage / "agent.pem", cert)
        current_key = openssl("x509", "-pubkey", "-noout", data=cert)
        _pair_agent(stage, node, current_key)
        atomic_write(stage / "public.pem", current_key)
        atomic_write(stage / "signature", bytes.fromhex(packet.pop("proof")))
        openssl("dgst", "-sha256", "-verify", stage / "public.pem",
                "-signature", stage / "signature", data=_payload(packet))
        new_key = _pair_csr(stage, node, csr)
        if current_key == new_key:
            raise ValueError("Expected a fresh agent key")
        response = ROOT / "rotations" / f"{node}-{digest(csr)}.pem"
        if response.parent.is_symlink() or response.is_symlink() or switch and not response.exists():
            raise ValueError("Invalid rotation output")
        if response.exists():
            # A crash can publish the public certificate before changing the pin.
            issued = _pair_read(response)
            atomic_write(stage / "agent.pem", issued)
            _pair_agent(stage, node, new_key)
            replacement = _der_pin(issued)
        else:
            replacement = _issue_client(stage, node, new_key)
            _rotation_time(packet["expires"])
            response.parent.mkdir(mode=0o700, exist_ok=True)
            atomic_write(response, (stage / "agent.pem").read_bytes())
            sync_directory(ROOT)
        _rotation_time(packet["expires"])
        if entries is not None:
            selected = dict(node=node, csr=digest(csr), replacement=replacement)
            if switch is not None and selected != switch:
                raise ValueError("The issued rotation certificate changed")
            if switch is None:
                atomic_write(receipt, _payload(selected))
            # Stop the previous session even before Compose reads the replacement
            # pin. A retry in this interval can finish only the approved switch.
            _deny_pin(entries, old)
        _change_pin(node, previous, replacement, original)
    print("Transfer only the issued public certificate", response)


def rotation_install(source):
    node = _remote_agent()
    pending = PRIVATE / "rotation"
    previous = _pair_read(pending / "previous")
    active = ROOT / "agent/agent.pfx"
    current = _der_pin(_leaf(_pair_read(active)))
    issued = _pair_read(source)
    with tempfile.TemporaryDirectory(dir=PRIVATE) as temp:
        stage = Path(temp)
        atomic_write(stage / "agent.pem", issued)
        atomic_write(stage / "ca.pem", _pair_read(active.parent / "ca.pem"))
        key = _pair_read(pending / "identity.key")
        csr = _pair_read(pending / "identity.csr")
        public = _pair_csr(stage, node, csr)
        if openssl("pkey", "-passin", "pass:", "-pubout", data=key) != public:
            raise ValueError("Invalid local rotation key")
        _pair_agent(stage, node, public)
        replacement = _der_pin(issued)
        if replacement.encode("ascii") == previous or current not in (previous.decode("ascii"), replacement):
            raise ValueError("The active agent changed")
        if current != replacement:
            # Commit the mounted PFX last. Interrupted writes can be resumed with
            # the original response and do not involve the node ID or its journal.
            pfx = openssl("pkcs12", "-export", "-inkey", pending / "identity.key",
                          "-in", stage / "agent.pem", "-passout", "pass:")
            atomic_write(PRIVATE / "identity.key", key)
            atomic_write(PRIVATE / "identity.csr", csr)
            atomic_write(PRIVATE / "agent.pfx", pfx)
            atomic_write(stage / "next.pfx", pfx, 0o444)
            os.replace(stage / "next.pfx", active)
            sync_directory(active.parent)
        pending.rename(stage / "completed")
        sync_directory(PRIVATE)
    print(node, "SHA256", replacement, "- recreate the agent to activate its certificate")


def compose(*args, **kwargs):
    subprocess.run(["docker", "compose", "--profile", "first", *args], cwd=HERE, check=True, **kwargs)


IMAGES = ["open-local/agent:dev", "open-local/helper:dev", "open-local/host:dev"]


def check_images():
    if not (HERE / "image-ids").exists():
        return
    ids = subprocess.check_output(["docker", "image", "inspect", "--format", "{{.Id}}", *IMAGES], text=True)
    if ids.splitlines() != (HERE / "image-ids").read_text().splitlines():
        raise ValueError("Docker image IDs differ from the verified release")


def main():
    os.umask(0o077)
    cli = argparse.ArgumentParser(description=__doc__)
    commands = cli.add_subparsers(dest="action", required=True)
    init = commands.add_parser("init")
    init.add_argument("--host", default="localhost")
    init.add_argument("--node", default="node-a")
    init.add_argument("--catalog", type=Path, default=HERE / "catalog.example.json")
    commands.add_parser("start")
    commands.add_parser("load")
    commands.add_parser("worker")
    commands.add_parser("operator").add_argument("login")
    commands.add_parser("sign").add_argument("catalog", type=Path)
    commands.add_parser("invite").add_argument("name")
    commands.add_parser("request").add_argument("invitation", type=Path)
    approval = commands.add_parser("approve")
    approval.add_argument("request", type=Path)
    approval.add_argument("--csr-sha256", help="Expected SHA-256 from the independent CSR check")
    commands.add_parser("join").add_argument("response", type=Path)
    commands.add_parser("rotate-request")
    rotation = commands.add_parser("rotate-approve")
    rotation.add_argument("request", type=Path)
    rotation.add_argument("--previous", required=True, help="Current agent certificate SHA-256 (DER)")
    rotation.add_argument("--csr-sha256", help="Independent fingerprint of the new CSR")
    commands.add_parser("rotate-install").add_argument("certificate", type=Path)
    revoke = commands.add_parser("revoke")
    revoke.add_argument("name")
    revoke.add_argument("--previous", required=True, help="Current agent certificate SHA-256 (DER)")
    args = cli.parse_args()
    # Serialize the installation, invitation and pin changes even before runtime exists.
    # The kernel releases this lease on process exit, including an interrupted init.
    fd = os.open(HERE, os.O_DIRECTORY | os.O_RDONLY)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            cli.error("Another installation command owns this directory")
        incomplete = HERE / "runtime.init"
        if args.action not in ("init", "load") and (incomplete.exists() or incomplete.is_symlink()):
            cli.error("Repeat init with the original host, node and catalog before continuing")
        if args.action not in ("join", "load") and any(
                item.exists() or item.is_symlink() for item in (ROOT / "join.pending", PRIVATE / "invitation")):
            cli.error("Complete the remote enrollment with join before continuing")
        execute(args)
    finally:
        os.close(fd)


def execute(args):
    if args.action == "init":
        initialize(args)
    elif args.action == "sign":
        sign(args.catalog)
    elif args.action == "invite":
        invite(check_name(args.name))
    elif args.action == "request":
        request_identity(args.invitation)
    elif args.action == "approve":
        issue_identity(args.request, args.csr_sha256)
    elif args.action == "join":
        install_identity(args.response)
    elif args.action == "rotate-request":
        rotation_request()
    elif args.action == "rotate-approve":
        rotation_approve(args.request, args.previous, args.csr_sha256)
    elif args.action == "rotate-install":
        rotation_install(args.certificate)
    elif args.action == "revoke":
        revoke(args.name, args.previous)
    elif args.action == "load":
        subprocess.run(["docker", "image", "load", "-i", HERE / "images.tar"], check=True)
        check_images()
    elif args.action == "worker":
        check_images()
        subprocess.run(["docker", "compose", "up", "-d", "--no-build", "agent"], cwd=HERE, check=True)
    elif args.action == "start":
        check_images()
        compose("run", "--rm", "-T", "--no-deps", "orchestrator", "--init-db")
        compose("up", "-d", "--no-build")
    elif args.action == "operator":
        check_images()
        if not sys.stdin.isatty() or not sys.stdout.isatty():
            raise ValueError("Use a private terminal for operator setup")
        password = getpass.getpass("Operator password (14–256 characters) ")
        if password != getpass.getpass("Repeat password "):
            raise ValueError("Passwords differ")
        compose("run", "--rm", "-T", "--no-deps", "orchestrator", "--create-operator", args.login, "1",
                input=(password + "\n").encode())
        compose("run", "--rm", "--no-deps", "orchestrator", "--enroll-mfa", args.login)


if __name__ == "__main__":
    main()
