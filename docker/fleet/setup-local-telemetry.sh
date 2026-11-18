#!/usr/bin/env bash
set -eu
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
exec python3 - "$@" <<'PY'
import base64
import getpass
import ipaddress
import json
import os
from pathlib import Path
import re
import ssl
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

ENV = Path(".env")
LOGGER_ENV = Path("teslalogger.setup.env")
PUBLIC_KEY = Path("state/public/public-key.pem")
COMPOSE = ["docker", "compose", "--env-file", str(ENV)]
REGIONS = {
    "eu": "https://fleet-api.prd.eu.vn.cloud.tesla.com",
    "na": "https://fleet-api.prd.na.vn.cloud.tesla.com",
}
HOST = re.compile(r"(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?")
VALUE = re.compile(r"[A-Za-z0-9._~:/@%+=,-]+")


SOURCE = "https://raw.githubusercontent.com/Adminius/TeslaLogger/telemetry-test-v0.1.0/docker/fleet/"
FILES = (
    "docker-compose.yaml", ".env.example", ".dockerignore", ".gitignore",
    "config/Caddyfile", "config/telemetry.json", "docker/runtime/Dockerfile",
    "scripts/renew-certificates.py", "scripts/setup-fleet-key.py", "scripts/stack-init.py",
)


def download_fleet():
    missing = [name for name in FILES if not Path(name).is_file()]
    if not missing:
        return
    if any(Path(name).exists() or Path(name).is_symlink() for name in FILES):
        raise SetupError("Unvollständiger Fleet-Ordner. Verwende für den Download einen neuen, leeren Ordner.")
    print("Lade die Fleet-Vorlagen aus dem GitHub-Teststand.")
    with tempfile.TemporaryDirectory(dir=".") as directory:
        staging = Path(directory)
        for name in FILES:
            try:
                with build_opener(NoRedirect()).open(SOURCE + name, timeout=30) as response:
                    data = response.read(1024 * 1024 + 1)
            except (URLError, TimeoutError):
                raise SetupError(f"GitHub-Download fehlgeschlagen: {name}. Prüfe Internetzugang und ob der Teststand veröffentlicht ist.") from None
            if not data or len(data) > 1024 * 1024:
                raise SetupError(f"Unerwartete Dateigröße beim Download: {name}")
            target = staging / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        for name in FILES:
            target = Path(name)
            target.parent.mkdir(parents=True, exist_ok=True)
            os.link(staging / name, target)


class SetupError(Exception):
    pass


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def run(args, error):
    if subprocess.run(args, stdin=subprocess.DEVNULL).returncode:
        raise SetupError(error)


def ask(prompt, valid=lambda value: bool(VALUE.fullmatch(value)), default="", secret=False):
    while True:
        label = f"{prompt} [{default}]: " if default else f"{prompt}: "
        if secret:
            value = getpass.getpass(label)
        else:
            print(label, end="", flush=True)
            value = terminal.readline()
            if not value:
                raise SetupError("Eingabe beendet.")
            value = value.strip() or default
        if valid(value):
            return value
        print("Ungültige Eingabe. Bitte prüfe den Wert.")


def ipv4(value):
    try:
        return ipaddress.IPv4Address(value).is_private
    except ValueError:
        return False


def http_url(value):
    if not VALUE.fullmatch(value):
        return False
    url = urlsplit(value)
    try:
        return (url.scheme in ("http", "https") and bool(url.hostname)
                and url.username is None and url.password is None
                and not url.query and not url.fragment and url.port != 0)
    except ValueError:
        return False


def write_new(path, values):
    # Publish only the complete file and never replace an existing file.
    with tempfile.NamedTemporaryFile(mode="w", dir=path.parent, delete=False) as temporary:
        temp_path = Path(temporary.name)
        try:
            temporary.write("".join(f"{key}={value}\n" for key, value in values.items()))
            temporary.flush()
            os.link(temp_path, path)
        finally:
            temp_path.unlink()


def request(url, data=None, token=None, content_type=None):
    headers = {}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if content_type:
        headers["Content-Type"] = content_type
    try:
        with build_opener(NoRedirect()).open(Request(url, data=data, headers=headers), timeout=15) as response:
            return response.status, response.read(65536)
    except HTTPError as error:
        return error.code, b""
    except (URLError, TimeoutError, ssl.SSLError):
        return 0, b""


def key_bytes(pem):
    match = re.fullmatch(r"\s*-----BEGIN PUBLIC KEY-----\s+([A-Za-z0-9+/=\s]+)-----END PUBLIC KEY-----\s*", pem)
    if not match:
        return None
    try:
        return base64.b64decode("".join(match[1].split()), validate=True)
    except ValueError:
        return None


def matching_tesla_key(body, expected):
    try:
        key = json.loads(body)["response"]["public_key"]
    except (ValueError, KeyError, TypeError):
        return False
    if not isinstance(key, str):
        return False
    # Tesla can return the public key as PEM or Base64-encoded DER.
    try:
        return (key_bytes(key) or base64.b64decode(key, validate=True)) == expected
    except ValueError:
        return False


def register(domain, expected, audience, client_id, secret):
    status, body = request(
        "https://fleet-auth.prd.vn.cloud.tesla.com/oauth2/v3/token",
        urlencode({"grant_type": "client_credentials", "client_id": client_id,
                   "client_secret": secret, "audience": audience}).encode(),
        content_type="application/x-www-form-urlencoded",
    )
    if status != 200:
        raise SetupError(f"Tesla-Token konnte nicht angefordert werden (HTTP {status}). Prüfe Client-ID, Secret und Region.")
    try:
        token = json.loads(body)["access_token"]
        if not isinstance(token, str) or not VALUE.fullmatch(token):
            raise ValueError
    except (ValueError, KeyError, TypeError):
        raise SetupError("Tesla hat kein verwendbares Partner-Token geliefert.") from None

    endpoint = audience + "/api/1/partner_accounts"
    lookup = endpoint + "/public_key?" + urlencode({"domain": domain})
    status, body = request(lookup, token=token)
    if status == 200:
        if not matching_tesla_key(body, expected):
            raise SetupError("Tesla meldet eine Registrierung, deren Schlüssel nicht bestätigt werden konnte.")
        return
    if status != 404:
        raise SetupError(f"Registrierungsstatus konnte nicht geprüft werden (HTTP {status}). Prüfe Region und Tesla-App.")
    status, _ = request(endpoint, json.dumps({"domain": domain}).encode(), token, "application/json")
    if not 200 <= status < 300:
        raise SetupError(f"Tesla-Registrierung fehlgeschlagen (HTTP {status}). Prüfe die Allowed Origin und den öffentlichen Schlüssel.")
    for _ in range(5):
        status, body = request(lookup, token=token)
        if status == 200 and matching_tesla_key(body, expected):
            return
        time.sleep(2)
    raise SetupError("Tesla hat die Registrierung angenommen, der Schlüssel konnte noch nicht bestätigt werden. Wiederhole den Registrierungsschritt.")


def setup_fleet():
    if ENV.exists() or ENV.is_symlink() or Path("secrets/fleet-key.pem").exists():
        raise SetupError("Vorhandene Fleet-Konfiguration oder Schlüssel gefunden. Für eine Erstinstallation nutze einen leeren Ordner. Zum Fortsetzen nutze ./setup-local-telemetry.sh --register.")
    print("\n1. Netzwerk vorbereiten")
    print("Lege bei Cloudflare für den Telemetrie-Namen einen DNS-only A-Eintrag an.\n"
          "Leite TCP 35626 im Router an den Fleet-Rechner weiter. Ein öffentlicher Port\n"
          "ist ein Sicherheitsrisiko. Einrichtung und Betrieb erfolgen auf eigenes Risiko.")
    domain = ask("Öffentlicher Fleet-Name, z. B. fleet.deinedomain.de", HOST.fullmatch)
    telemetry = ask("Öffentlicher Telemetrie-Name", lambda value: HOST.fullmatch(value) and value != domain)
    lan_ip = ask("Private IPv4 des Fleet-Rechners", ipv4)
    upstream = ask("Private Logger-API", http_url, f"http://{lan_ip}:5010")
    print("\n2. Cloudflare im Browser öffnen\n"
          "https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/get-started/create-remote-tunnel/\n"
          f"Erstelle einen remote verwalteten Tunnel. Veröffentliche {domain} als HTTP-Route\n"
          "mit dem Ziel localhost:8934. Kopiere den Connector-Token.\n"
          "Erstelle zusätzlich einen API-Token mit DNS-Bearbeitungsrechten für deine Zone.")
    values = {
        "FLEET_LAN_IP": lan_ip, "FLEET_DOMAIN": domain, "PROXY_DOMAIN": domain,
        "TELEMETRY_DOMAIN": telemetry, "FLEET_UID": os.getuid(), "FLEET_GID": os.getgid(),
        "FLEET_KEY_MODE": "generate",
        "TUNNEL_TOKEN": ask("Cloudflare Connector-Token", secret=True),
        "ACME_EMAIL": ask("E-Mail für das Zertifikatskonto", lambda v: bool(VALUE.fullmatch(v) and "@" in v)),
        "CF_Token": ask("Cloudflare DNS-API-Token", secret=True),
        "CF_Account_ID": ask("Cloudflare Account-ID", lambda v: bool(re.fullmatch("[a-fA-F0-9]{32}", v))),
        "CF_Zone_ID": ask("Cloudflare Zone-ID", lambda v: bool(re.fullmatch("[a-fA-F0-9]{32}", v))),
        "FLEET_DOCKER_GID": Path("/var/run/docker.sock").stat().st_gid,
        "LOGGER_OAUTH_UPSTREAM": upstream,
    }
    write_new(ENV, values)
    print("Fleet-Konfiguration in .env gespeichert.")
    run(COMPOSE + ["config", "--quiet"], "Compose-Konfiguration ungültig.")
    run(COMPOSE + ["up", "-d", "--build"], "Compose-Start fehlgeschlagen. Prüfe docker compose ps -a. Danach erneut starten und ./setup-local-telemetry.sh --register aufrufen.")


def setup_tesla():
    if LOGGER_ENV.exists() or LOGGER_ENV.is_symlink():
        raise SetupError(f"{LOGGER_ENV} existiert bereits. Übernimm die Werte daraus in dein Logger-Projekt.")
    if not ENV.is_file() or not PUBLIC_KEY.is_file():
        raise SetupError("Fleet-Konfiguration oder öffentlicher Schlüssel fehlt. Starte zuerst den Fleet-Stack.")
    config = {}
    for line in ENV.read_text().splitlines():
        key, sep, value = line.partition("=")
        if sep and key in {"FLEET_DOMAIN", "PROXY_DOMAIN", "FLEET_LAN_IP"}:
            config[key] = value
    domain, proxy, ip = (config.get(key, "") for key in ("FLEET_DOMAIN", "PROXY_DOMAIN", "FLEET_LAN_IP"))
    if not HOST.fullmatch(domain) or not HOST.fullmatch(proxy) or not ipv4(ip):
        raise SetupError("Die Fleet-Namen oder die Fleet-IP in .env sind ungültig.")
    expected = key_bytes(PUBLIC_KEY.read_text())
    if not expected:
        raise SetupError("Der lokale öffentliche Schlüssel ist ungültig.")
    key_url = f"https://{domain}/.well-known/appspecific/com.tesla.3p.public-key.pem"
    print("\n3. Öffentlichen Schlüssel über Cloudflare prüfen")
    for _ in range(6):
        status, body = request(key_url)
        if status == 200:
            if key_bytes(body.decode("ascii", errors="replace")) != expected:
                raise SetupError("Der öffentliche Schlüssel stimmt nicht mit dem lokal erzeugten Schlüssel überein.")
            break
        time.sleep(3)
    else:
        raise SetupError(f"Schlüssel-URL nicht erreichbar (Status {status}, 0 bedeutet Verbindungsfehler). Prüfe die Tunnel-Route und starte ./setup-local-telemetry.sh --register erneut.")

    redirect = f"https://{domain}/tesla/auth/callback"
    print("\n4. Im Browser https://developer.tesla.com/ öffnen und eine Fleet-API-App anlegen.\n"
          f"Allowed Origin: https://{domain}\nRedirect URI: {redirect}\n"
          "Aktiviere Benutzer-OAuth und Client Credentials für die Registrierung.\n"
          "Kopiere Client-ID und Client-Secret aus dem Portal.")
    region = ask("Tesla-Region, eu für Europa oder na für Nordamerika", REGIONS.__contains__, "eu")
    client_id = ask("Tesla Client-ID")
    secret = ask("Tesla Client-Secret", secret=True)
    admin = ask("Private TeslaLogger-Admin-URL bis einschließlich /admin/password_local.php",
                lambda v: http_url(v) and urlsplit(v).path.endswith("/admin/password_local.php"),
                f"http://{ip}:8888/admin/password_local.php")
    register(domain, expected, REGIONS[region], client_id, secret)
    write_new(LOGGER_ENV, {
        "TelemetryServerType": "ZMQ", "TelemetryServerURL": f"tcp://{ip}:5284",
        "TeslaHttpProxyURL": f"https://{proxy}:4443", "TelemetryClientID": client_id,
        "FleetOAuthClientSecret": secret, "FleetOAuthAudience": REGIONS[region],
        "FleetOAuthRedirectUri": redirect, "FleetOAuthAdminUrl": admin,
        "FLEET_DOMAIN": proxy, "FLEET_PROXY_LAN_IP": ip,
    })
    print(f"\nTesla-Registrierung bestätigt. Logger-Einstellungen liegen geschützt in {LOGGER_ENV}.\n"
          "Übernimm sie in die .env des Logger-Projekts und lade dessen Local-OAuth-Override.\n"
          "Starte dort docker compose up -d. Öffne danach die private Logger-Verwaltung\n"
          "und wähle Local Telemetry, um das Fahrzeug anzumelden.")


if sys.argv[1:] not in ([], ["--register"]):
    sys.exit("Aufruf: ./setup-local-telemetry.sh [--register]")
try:
    os.umask(0o077)
    with open("/dev/tty") as terminal:
        if not sys.argv[1:]:
            if os.getuid() == 0:
                raise SetupError("Führe das Skript als normaler Benutzer mit Docker-Zugriff aus.")
            run(["docker", "compose", "version"], "Docker Compose fehlt.")
            run(["docker", "info", "--format", "{{.ServerVersion}}"], "Docker ist nicht erreichbar.")
            download_fleet()
            setup_fleet()
        setup_tesla()
except (SetupError, KeyboardInterrupt, OSError, EOFError) as error:
    # OS exception details can include request headers or local paths.
    sys.exit(str(error) if isinstance(error, SetupError) else "Setup abgebrochen. Prüfe Terminal, Docker und Dateiberechtigungen.")
PY
