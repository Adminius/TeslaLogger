#!/usr/bin/env python3
"""Host-side certificate renewal/deployment. Never prints ACME output or keys."""
import argparse
import fcntl
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.parse

ROOT = Path(__file__).resolve().parents[1]


def configured_targets():
    # Read only public hostname settings, never execute/source the dotenv file.
    values = {}
    dotenv = ROOT / ".env"
    for line in dotenv.read_text(encoding="utf-8").splitlines() if dotenv.exists() else []:
        key, separator, value = line.strip().partition("=")
        if separator and key in ("PROXY_DOMAIN", "TELEMETRY_DOMAIN"):
            values[key] = value.strip().strip("\"'")
    for key in ("PROXY_DOMAIN", "TELEMETRY_DOMAIN"):
        if os.environ.get(key):
            values[key] = os.environ[key]
    targets = []
    for key, name, service, port in (
            ("PROXY_DOMAIN", "fleet", "command-proxy", 4443),
            ("TELEMETRY_DOMAIN", "telemetry", "telemetry", 35626)):
        domain = values.get(key, "")
        if not re.fullmatch(r"(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?", domain) or "." not in domain:
            raise ValueError("Missing or invalid " + key + " in .env")
        targets.append((name, domain, service, port))
    return targets


def run(args, **kwargs):
    kwargs.setdefault("timeout", 30)
    return subprocess.run(args, check=True, capture_output=True, **kwargs).stdout


def compose(*args):
    if os.environ.get("FLEET_CONTAINER_RUNTIME") == "1":
        if len(args) != 2 or args[0] != "restart":
            raise ValueError("Only targeted service restarts are supported")
        return restart_container(args[1])
    return run(["docker", "compose", "--project-directory", str(ROOT),
                "-f", str(ROOT / "docker-compose.yaml"), *args], timeout=1200)


class DockerConnection(http.client.HTTPConnection):
    def __init__(self):
        super().__init__("localhost", timeout=90)

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.settimeout(self.timeout)
        self.sock.connect("/var/run/docker.sock")


def docker_request(method, path):
    connection = DockerConnection()
    try:
        connection.request(method, path)
        response = connection.getresponse()
        content = response.read()
        if response.status >= 300:
            raise RuntimeError("Docker service restart request failed")
        return content
    finally:
        connection.close()


def restart_container(service):
    if service not in ("command-proxy", "telemetry"):
        raise ValueError("Service is not permitted for certificate restart")
    project = os.environ.get("FLEET_COMPOSE_PROJECT", "fleet")
    filters = json.dumps({"label": ["com.docker.compose.project=" + project,
                                    "com.docker.compose.service=" + service]})
    containers = json.loads(docker_request("GET", "/containers/json?filters=" + urllib.parse.quote(filters)))
    if len(containers) != 1:
        raise RuntimeError("Expected exactly one running Fleet service")
    return docker_request("POST", "/containers/" + containers[0]["Id"] + "/restart?t=30")


def private_acme(args):
    result = subprocess.run(["acme.sh", *args, "--config-home", str(ROOT / "state/acme")],
                            capture_output=True, timeout=1200)
    atomic_text(ROOT / "state/last-acme.log",
                (result.stdout + result.stderr).decode("utf-8", errors="replace"))
    if result.returncode:
        raise RuntimeError("ACME operation failed; see protected state/last-acme.log")


def renew_acme(targets, bootstrap=False):
    if os.environ.get("FLEET_CONTAINER_RUNTIME") == "1":
        missing = [domain for _, domain, _, _ in targets
                   if not (ROOT / "state/acme" / (domain + "_ecc/fullchain.cer")).exists()]
        if missing:
            if not bootstrap:
                raise RuntimeError("Missing certificate; bootstrap required")
            email = os.environ.get("ACME_EMAIL", "")
            if not email or not os.environ.get("CF_Token"):
                raise ValueError("Initial TLS issuance requires ACME_EMAIL and CF_Token")
            private_acme(["--register-account", "--server", "letsencrypt", "-m", email])
            for domain in missing:
                private_acme(["--issue", "--server", "letsencrypt", "--dns", "dns_cf",
                              "-d", domain, "--keylength", "ec-256"])
        private_acme(["--cron"])
        return
    result = subprocess.run(
        ["docker", "compose", "--project-directory", str(ROOT),
         "-f", str(ROOT / "docker-compose.yaml"), "run", "--rm", "--no-deps", "acme",
         "--cron", "--config-home", "/acme.sh"], capture_output=True, timeout=1200)
    atomic_text(ROOT / "state/last-acme.log",
                (result.stdout + result.stderr).decode("utf-8", errors="replace"))
    if result.returncode:
        raise RuntimeError("ACME renewal failed")


def validate(cert, key, domain):
    # Reject expired/near-expiry certificates and names that do not match.
    run(["openssl", "x509", "-in", str(cert), "-noout",
         "-checkend", "604800", "-checkhost", domain])
    cert_pub = run(["openssl", "x509", "-in", str(cert), "-pubkey", "-noout"])
    key_pub = run(["openssl", "pkey", "-in", str(key), "-pubout"])
    if cert_pub.strip() != key_pub.strip():
        raise RuntimeError("certificate/key mismatch")
    # Check the chain using the host trust store, not merely certificate dates.
    run(["openssl", "verify", "-purpose", "sslserver", "-verify_hostname", domain,
         "-untrusted", str(cert), str(cert)])


def atomic_text(path, text):
    tmp = path.with_suffix(".tmp")
    tmp.write_text(text, encoding="utf-8")
    tmp.chmod(0o600)
    tmp.replace(path)


def switch_link(directory, target):
    tmp = directory / "current.next"
    tmp.unlink(missing_ok=True)
    tmp.symlink_to(target, target_is_directory=True)
    tmp.replace(directory / "current")


def verify_served(cert, domain, port):
    expected = run(["openssl", "x509", "-in", str(cert), "-outform", "DER"])
    # Fleet Telemetry may require a client certificate after serving its leaf.
    # A raw s_client probe still retrieves the leaf, even when mTLS then fails.
    host = "127.0.0.1"
    if os.environ.get("FLEET_CONTAINER_RUNTIME") == "1":
        host = "command-proxy" if port == 4443 else "telemetry"
    for attempt in range(10):
        try:
            response = subprocess.run(
                ["openssl", "s_client", "-connect", host + ":" + str(port),
                 "-servername", domain, "-showcerts"], input=b"", capture_output=True,
                timeout=10).stdout
            start = response.index(b"-----BEGIN CERTIFICATE-----")
            end = response.index(b"-----END CERTIFICATE-----", start) + len(b"-----END CERTIFICATE-----")
            actual = ssl.PEM_cert_to_DER_cert(response[start:end].decode("ascii"))
            if actual == expected:
                return
        except (OSError, ValueError, subprocess.TimeoutExpired):
            pass
        time.sleep(2)
    raise RuntimeError("service did not present deployed certificate")


def deploy(name, domain, service, port, prepare_only):
    source = ROOT / "state" / "acme" / (domain + "_ecc")
    cert, key = source / "fullchain.cer", source / (domain + ".key")
    validate(cert, key, domain)
    digest = hashlib.sha256(cert.read_bytes() + key.read_bytes()).hexdigest()
    directory = ROOT / "state" / "certs" / name
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    version = directory / digest
    if not version.exists():
        with tempfile.TemporaryDirectory(dir=directory) as tmp:
            stage = Path(tmp) / "version"
            stage.mkdir(mode=0o700)
            for src, filename in ((cert, "fullchain.pem"), (key, "private.pem")):
                dest = stage / filename
                dest.write_bytes(src.read_bytes())
                dest.chmod(0o600)
            stage.rename(version)
    current = directory / "current"
    old = os.readlink(current) if current.is_symlink() else None
    applied = directory / "applied.sha256"
    changed = old != digest
    if changed:
        switch_link(directory, digest)
    if prepare_only:
        print(name + ": certificate prepared; service not restarted", flush=True)
        return
    if changed or not applied.exists() or applied.read_text().strip() != digest:
        try:
            compose("restart", service)
            verify_served(version / "fullchain.pem", domain, port)
        except Exception:
            if old:
                switch_link(directory, old)
                compose("restart", service)
            else:
                current.unlink(missing_ok=True)
            raise
        atomic_text(applied, digest + "\n")
    else:
        # Also detect a stale/stopped service after an otherwise successful renewal.
        verify_served(version / "fullchain.pem", domain, port)
    print(name + ": certificate valid and served", flush=True)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepare-only", action="store_true",
                        help="Validate/install existing certificates without renewal or restart")
    args = parser.parse_args(argv)
    os.umask(0o077)
    state = ROOT / "state"
    state.mkdir(exist_ok=True, mode=0o700)
    with (state / "cert-renew.lock").open("w") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        try:
            targets = configured_targets()
            if not args.prepare_only:
                renew_acme(targets)
            for target in targets:
                deploy(*target, args.prepare_only)
            atomic_text(state / "certificate-status.json", json.dumps(
                {"ok": True, "checked_at": int(time.time()), "prepare_only": args.prepare_only}))
        except Exception:
            atomic_text(state / "certificate-status.json", json.dumps(
                {"ok": False, "checked_at": int(time.time())}))
            # Exception details/command output may contain secrets; report only type.
            print("Fleet certificate check/deployment failed; inspect protected diagnostics locally.",
                  file=sys.stderr)
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
