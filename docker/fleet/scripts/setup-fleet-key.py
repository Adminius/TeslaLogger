#!/usr/bin/env python3
"""Create/import a Tesla P-256 signing key without replacing existing keys."""
import argparse
import fcntl
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def openssl(*args, data=None):
    return subprocess.run(["openssl", *args], input=data, capture_output=True,
                          check=True, timeout=30).stdout


def public_key(private):
    openssl("ec", "-in", str(private), "-check", "-noout", "-passin", "pass:")
    public = openssl("pkey", "-in", str(private), "-pubout", "-passin", "pass:")
    description = openssl("pkey", "-pubin", "-text", "-noout", data=public)
    if b"ASN1 OID: prime256v1" not in description:
        raise ValueError("Fleet signing key must use prime256v1 (P-256)")
    return public


def public_der(public):
    return openssl("pkey", "-pubin", "-outform", "DER", data=public)


def publish(source, destination):
    # Atomic creation, including protection against an existing dangling symlink.
    os.link(source, destination)


def setup(directory, generate=False, import_private=None):
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    private, public = directory / "fleet-key.pem", directory / "public-key.pem"
    if private.is_symlink() or public.is_symlink():
        raise ValueError("Refusing symbolic links for signing-key files")
    with (directory / ".fleet-key.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        with tempfile.TemporaryDirectory(dir=directory) as tmp:
            staged = Path(tmp) / "fleet-key.pem"
            if private.exists():
                expected = public_key(private)
                if import_private and public_der(public_key(import_private)) != public_der(expected):
                    raise ValueError("Imported key differs from the existing key; refusing replacement")
            else:
                if (directory / "private-key.pem").exists() and not import_private:
                    raise ValueError("Legacy private-key.pem exists; import it explicitly")
                if import_private:
                    staged.write_bytes(Path(import_private).read_bytes())
                elif generate:
                    openssl("ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", str(staged))
                else:
                    raise ValueError("No fleet-key.pem: use --import-private PATH or --generate-new")
                staged.chmod(0o600)
                expected = public_key(staged)

            # Validate before publishing either file. Never overwrite a public key.
            if public.exists() and public_der(public.read_bytes()) != public_der(expected):
                raise ValueError("Public key differs; refusing replacement")
            if not private.exists():
                publish(staged, private)
            if not public.exists():
                staged_public = Path(tmp) / "public-key.pem"
                staged_public.write_bytes(expected)
                staged_public.chmod(0o644)
                publish(staged_public, public)
            private.chmod(0o600)
            return hashlib.sha256(public_der(expected)).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--generate-new", action="store_true",
                      help="Only for a new installation; existing keys are retained")
    mode.add_argument("--import-private", type=Path,
                      help="Import an existing signing key for migration")
    args = parser.parse_args()
    os.umask(0o077)
    try:
        fingerprint = setup(ROOT / "secrets", args.generate_new, args.import_private)
    except ValueError as ex:
        print(str(ex), file=sys.stderr)
        return 1
    except Exception:
        # OpenSSL output can contain sensitive material: never echo it.
        print("Fleet key setup failed; key files were not replaced.", file=sys.stderr)
        return 1
    print("Fleet key pair verified. Public-key SHA-256: " + fingerprint)
    return 0


if __name__ == "__main__":
    sys.exit(main())
