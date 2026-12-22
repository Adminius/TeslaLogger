#!/usr/bin/env python3
"""Compose entry point: automatic, idempotent key/TLS initialization and renewal."""
import importlib.util
import json
import os
from pathlib import Path
import sys
import time

ROOT = Path(__file__).resolve().parents[1]


def load(filename, name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "scripts" / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def prepare_directories(include_keys=False):
    uid, gid = int(os.environ.get("FLEET_UID", "1000")), int(os.environ.get("FLEET_GID", "1000"))
    if uid < 1 or gid < 1:
        raise ValueError("FLEET_UID and FLEET_GID must identify an unprivileged user")
    directories = ["state", "state/acme", "state/certs", "state/proxy", "state/public"]
    if include_keys:
        directories.insert(0, "secrets")
    for relative in directories:
        directory = ROOT / relative
        if directory.is_symlink():
            raise ValueError("Refusing symbolic link for runtime directory")
        directory.mkdir(parents=True, exist_ok=True, mode=0o700)
        if os.geteuid() == 0:
            # Only these exact mount roots: never recursively change imported data.
            os.chown(directory, uid, gid)
            directory.chmod(0o700)
    if os.geteuid() == 0:
        os.setgroups([])
        os.setgid(gid)
        os.setuid(uid)


def initialize_keys():
    module = load("setup-fleet-key.py", "fleet_keys")
    directory = ROOT / "secrets"
    legacy = directory / "private-key.pem"
    mode = os.environ.get("FLEET_KEY_MODE", "generate")
    if mode not in ("generate", "import"):
        raise ValueError("FLEET_KEY_MODE must be generate or import")
    source = legacy if legacy.is_file() else None
    fingerprint = module.setup(directory, generate=(mode == "generate"), import_private=source)
    # Caddy receives a separate directory containing only the public key.
    public = ROOT / "state/public/public-key.pem"
    expected = (directory / "public-key.pem").read_bytes()
    if public.is_symlink() or (public.exists() and public.read_bytes() != expected):
        raise ValueError("Published public key differs; refusing replacement")
    if not public.exists():
        with public.open("xb") as output:
            output.write(expected)
        public.chmod(0o644)
    print("Fleet signing key ready. Public-key SHA-256: " + fingerprint, flush=True)


def certificates(bootstrap=False):
    module = load("renew-certificates.py", "fleet_certs")
    module.ROOT = ROOT
    if bootstrap:
        targets = module.configured_targets()
        module.renew_acme(targets, bootstrap=True)
        for target in targets:
            module.deploy(*target, prepare_only=True)
        return 0
    return module.main([])


def health():
    status = json.loads((ROOT / "state/certificate-status.json").read_text())
    return 0 if status.get("ok") and not status.get("prepare_only") and time.time() - status["checked_at"] < 46800 else 1


def main():
    command = sys.argv[1] if len(sys.argv) > 1 else ""
    try:
        if command == "health":
            return health()
        os.umask(0o077)
        prepare_directories(include_keys=(command == "keys"))
        if command == "keys":
            initialize_keys()
            return 0
        if command == "certificates":
            return certificates(bootstrap=True)
        if command == "renew":
            while True:
                try:
                    code = certificates()
                except Exception:
                    code = 1
                    print("Certificate renewal failed; retry in one hour.", file=sys.stderr)
                time.sleep(3600 if code else 43200)
        raise ValueError("Unknown stack initialization command")
    except Exception:
        print("Fleet initialization failed; check configuration and protected diagnostics.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
