# Tesla Fleet Telemetry mit TeslaLogger einrichten

Diese Anleitung beginnt mit einer frischen Installation. Die Befehle laufen auf Linux, entweder direkt am Rechner oder über SSH. Ersetze überall die Beispielnamen unter `example.com` und die Beispiel-IP durch deine eigenen Werte. Führe die Schritte der Reihe nach aus.

> **Sicherheit und Eigenverantwortung.** Ein zum Internet geöffneter Port ist ein Sicherheitsrisiko. Der Dienst dahinter kann aus dem Internet erreicht und angegriffen werden. Du nimmst alle Einstellungen und den Betrieb auf eigenes Risiko vor. Gib nur TCP 35626 für den Fahrzeugeingang frei. Halte Linux, Docker und die Container aktuell. Proxy, ZMQ, Logger-API und Admin-Oberfläche bleiben privat. Veröffentliche keine Tokens, privaten Schlüssel oder ausgefüllten .env-Dateien.

## 1. Was du brauchst

- **Einen Linux-Rechner oder eine Linux-VM**, die dauerhaft läuft und auf der du Docker installieren darfst. Debian und Ubuntu sind geeignete Ausgangspunkte. Für den Einstieg können Fleet-Stack und TeslaLogger auf demselben Rechner laufen. Bei zwei Rechnern müssen sie sich über das private Netz oder ein VPN erreichen.
- **Eine eigene Domain**, deren DNS du bei Cloudflare verwalten kannst, und ein Cloudflare-Konto. DNS übersetzt Namen wie `telemetry.example.com` in IP-Adressen.
- **Einen direkt aus dem Internet erreichbaren TCP-Port für das Auto.** Diese Anleitung verwendet IPv4 und Port `35626`. Im Heimnetz brauchst du dafür eine öffentliche IPv4 und Zugriff auf die Router-Einstellungen. Bei CGNAT oder DS-Lite ohne eigene öffentliche IPv4 brauchst du für diesen Aufbau einen Anschluss mit öffentlicher IPv4 oder einen öffentlich erreichbaren Linux-Server.
- **Ein Tesla-Konto mit Fahrzeugzugriff**, die Tesla-App und Zugang zum Tesla-Entwicklerportal. Prüfe die Fahrzeug- und Firmware-Voraussetzungen sowie die möglichen API-Kosten. [Tesla Fleet Telemetry](https://developer.tesla.com/docs/fleet-api/fleet-telemetry) · [Tesla API-Kosten](https://developer.tesla.com/docs/fleet-api/billing-and-limits)
- **Einen Link zum vorbereiteten GitHub-Teststand.** Du bekommst ihn zusammen mit dieser Anleitung. Der Teststand enthält den Fleet-Stack und die TeslaLogger-Konfiguration für Local Telemetry und Telemetry Config. Verwende den angegebenen Stand, damit Anleitung und Dateien zusammenpassen.

### Setup von GitHub laden und starten

Installiere zuerst Docker und die Werkzeuge aus Schritt 2. Melde dich mit deinem normalen Linux-Benutzer an und kopiere diese Zeile **ohne sudo** ins Linux-Terminal:

~~~sh
mkdir ~/fleet-telemetry && cd ~/fleet-telemetry && wget -O setup-local-telemetry.sh https://raw.githubusercontent.com/Adminius/TeslaLogger/telemetry/docker/fleet/setup-local-telemetry.sh && chmod +x setup-local-telemetry.sh && ./setup-local-telemetry.sh
~~~

Der Befehl legt einen neuen Ordner an, lädt das Skript aus dem Test-Fork, macht es ausführbar und startet es. Das Skript lädt die Fleet-Compose-Datei und die benötigten Vorlagen selbst nach. Der Link funktioniert, sobald der Teststand im angegebenen Branch veröffentlicht und öffentlich abrufbar ist. Die passenden Logger- und Webserver-Images werden aus `ghcr.io/adminius` geladen. Verwendet wird die feste Testversion `telemetry-test-v0.1.0`. Der Herausgeber muss diese Version vor der Übergabe veröffentlichen und den Zugriff auf beide Container-Pakete freigeben.

Das Skript führt dich durch Router, Cloudflare und das Tesla-Entwicklerportal. Es erstellt die geschützte Fleet-`.env`, startet Compose und übernimmt die Tesla-Registrierung. Wenn der Fleet-Stack bereits läuft und du nur die Registrierung wiederholen musst, verwende im Fleet-Ordner `./setup-local-telemetry.sh --register`.

Nach erfolgreicher Registrierung übernimmst du die Einstellungen aus `teslalogger.setup.env` in die Logger-`.env` und machst mit **Schritt 7** weiter. Die Abschnitte 3 bis 6 dienen als Referenz für die Einstellungen, durch die dich das Skript führt.

### Welche Namen und Ports wofür da sind

| Beispiel | Wer verbindet sich? | Was du dafür einrichtest |
| --- | --- | --- |
| `https://fleet.example.com` | Browser und Tesla | Cloudflare Tunnel. Liefert den öffentlichen Fahrzeugschlüssel aus und leitet den Rücksprung nach der Tesla-Anmeldung weiter. |
| `telemetry.example.com:35626` | Das Auto | Öffentlicher DNS-Eintrag und direkter TCP-Zugang zum Fleet-Host. |
| `fleet.example.com:4443` | TeslaLogger | Private Zuordnung auf die Fleet-IP im Logger-Container. Hierüber sendet der Logger signierte Tesla-Anfragen. |
| `192.168.1.20:5284` | TeslaLogger | Private Fleet-IP. Hier liest der Logger die empfangenen Fahrzeugdaten über ZMQ. |
| `192.168.1.20:5010` | Fleet-Stack | Private Logger-API für den Anmelde-Rücksprung. Verwende den tatsächlich veröffentlichten Hostport. |
| `192.168.1.20:8888` | Dein Browser | Private TeslaLogger-Verwaltung. Verwende den tatsächlichen Webport. |

Der Tunnel übernimmt den Webzugang. Das Auto baut seine eigene Verbindung zum Telemetrie-Port auf. Ein TLS-Zertifikat weist die Identität des Servers nach und ermöglicht eine verschlüsselte Verbindung. Cloudflare verwaltet das öffentliche Web-Zertifikat für `fleet.example.com`. Compose besorgt und erneuert die Zertifikate für den Telemetrie-Eingang und den privaten Proxy.

## 2. Linux und Docker vorbereiten

Du brauchst ein normales Linux-Benutzerkonto, etwa das Konto, das du bei der Installation angelegt hast. Du solltest dich lokal oder per SSH anmelden, Befehle kopieren und im Browser zwischen der Anleitung, Cloudflare und Tesla wechseln können. Für die Systemvorbereitung brauchst du außerdem ein Konto mit Administratorrechten (`sudo`). Wenn du selbst keine Administratorrechte hast, lass diesen Teil vom Betreiber des Rechners erledigen.

| Aufgabe | Welches Konto? |
| --- | --- |
| Docker und Systempakete installieren, Docker-Zugriff einrichten | Ein Linux-Konto mit `sudo`. Setze `sudo` vor die entsprechenden Installations- und Verwaltungsbefehle. |
| Fleet-Setup herunterladen, ausführbar machen und starten | Dein normales Linux-Konto **ohne `sudo`**. Das Skript legt Dateien in deinem Benutzerordner an und lehnt den Start als `root` ab. |
| `.env` bearbeiten, `docker compose` ausführen, Status prüfen | Dasselbe normale Linux-Konto mit funktionierendem Docker-Zugriff, jeweils ohne `sudo`. |
| Portweiterleitung, DNS, Tunnel und Tesla-App einrichten | Die jeweiligen Konten im Browser mit Zugriff auf Router, Cloudflare-Domain und Tesla-Entwicklerportal. Linux-Administratorrechte gelten nur auf dem Linux-Rechner. |

1. Wenn du von einem anderen Rechner arbeitest, melde dich per SSH an. Ersetze Benutzername und IP durch deine Werte.

   ~~~sh
   ssh deinbenutzer@192.168.1.20
   whoami
   hostname
   ~~~

   `whoami` zeigt dein Linux-Konto. `hostname` hilft dir zu prüfen, ob du auf dem richtigen Rechner bist. Falls `whoami` den Namen `root` ausgibt, melde dich für das Fleet-Setup mit deinem normalen Konto an.

2. Installiere Docker Engine nach der Anleitung für [Debian](https://docs.docker.com/engine/install/debian/) oder [Ubuntu](https://docs.docker.com/engine/install/ubuntu/) einschließlich Buildx und Compose-Plugin. Installiere auf Debian oder Ubuntu außerdem die Werkzeuge für Download und spätere Tests.

   ~~~sh
   sudo apt update
   sudo apt install -y curl wget openssl dnsutils python3 nano
   ~~~

   Wenn `sudo` nach deinem Linux-Passwort fragt, bleiben beim Tippen normalerweise auch die Platzhalter unsichtbar.

3. Prüfe **ohne `sudo`**, ob dein Konto Docker verwenden kann.

   ~~~sh
   docker compose version
   docker info --format '{{.ServerVersion}}'
   ~~~

   Beide Befehle sollen eine Versionsnummer ausgeben. Meldet der zweite Befehl `permission denied` am Docker-Socket, kannst du bei einer Standardinstallation dein normales Konto zur Docker-Gruppe hinzufügen. Führe den folgenden Befehl aus der Sitzung dieses normalen Kontos aus.

   ~~~sh
   sudo usermod -aG docker "$USER"
   ~~~

   Melde dich danach vollständig ab und wieder an. Bei SSH trennst du die Verbindung und baust sie neu auf. Wiederhole dann `docker info`. Die Docker-Gruppe gewährt weitreichende Rechte auf dem Rechner. Gib diesen Zugriff nur vertrauenswürdigen Benutzern. Der Fleet-Renewer verwendet den Docker-Socket, um nach einem Zertifikatswechsel die betroffenen Fleet-Dienste neu zu starten. [Docker unter Linux ohne sudo verwenden](https://docs.docker.com/engine/install/linux-postinstall/)

   Lautet der Fehler `Cannot connect to the Docker daemon`, prüfe auf Debian oder Ubuntu mit `sudo systemctl status docker --no-pager`, ob der Dienst läuft. Ist er gestoppt, starte ihn mit `sudo systemctl enable --now docker` und wiederhole die Prüfung.

4. Sobald beide Prüfungen funktionieren, führe den GitHub-Einzeiler aus Schritt 1 **ohne `sudo`** aus. Die Zugangsdaten gibst du erst ein, wenn das Skript danach fragt. Wenn du für die Fehlersuche einen Befehl weitergibst, verwende nur Beispiele ohne echte Tokens oder Passwörter.

## 3. Domain, Router und privates DNS einrichten

1. Füge die Domain bei Cloudflare hinzu. Übernimm benötigte bestehende DNS-Einträge und trage beim Domain-Anbieter die von Cloudflare angegebenen Nameserver ein. Warte, bis die Domain in Cloudflare aktiv ist. [Domain bei Cloudflare einrichten](https://developers.cloudflare.com/fundamentals/manage-domains/add-site/)
2. Gib dem Fleet-Rechner eine feste private IP, etwa über eine DHCP-Reservierung im Router. Im Beispiel ist das `192.168.1.20`.
3. Lege in Cloudflare für `telemetry.example.com` einen **A-Eintrag** auf deine öffentliche IPv4 an. Wähle **DNS only**, in Cloudflare die graue Wolke. Bei wechselnder öffentlicher IP brauchst du eine DynDNS-Aktualisierung dieses Eintrags. Einen AAAA-Eintrag brauchst du erst, wenn der IPv6-Weg einschließlich Firewall getestet ist.
4. Leite am Heimrouter **TCP 35626** an Port **35626** der privaten Fleet-IP weiter. Auf einem öffentlich erreichbaren Server erlaube TCP 35626 in der Server- und gegebenenfalls Anbieter-Firewall. Die Ports 5284 und 4443 bleiben privat und werden nur für den Logger freigegeben. Die Logger-Weboberfläche bleibt im LAN oder VPN. Die Logger-API muss vom Fleet-Host erreichbar sein.
5. Für den Proxy verwenden wir denselben Namen wie für den Tunnel. Der Logger bekommt dafür in Schritt 7 eine eigene Zuordnung mit `extra_hosts`. So erreicht der Logger `fleet.example.com:4443` auf der privaten Fleet-IP und dein Browser `https://fleet.example.com` weiterhin über Cloudflare. Caddy beantwortet HTTP-Anfragen und übernimmt in diesem Aufbau keine lokale Namensauflösung. Ein LAN-weiter DNS-Override für den gemeinsamen Namen würde auch die Browser betreffen. Wenn mehrere interne Dienste den Proxy nutzen sollen, kannst du stattdessen einen eigenen Namen wie `proxy.example.com` im lokalen DNS anlegen und diesen Namen als `PROXY_DOMAIN` und in der Proxy-URL eintragen.
6. Wenn das Auto im Heim-WLAN den öffentlichen Telemetrie-Namen nicht erreicht, prüfe NAT Loopback am Router. Alternativ kann ein gezielter privater DNS-Eintrag den Telemetrie-Namen im Fahrzeug-WLAN auf die Fleet-IP auflösen. Prüfe Mobilfunk und WLAN später getrennt.

## 4. Cloudflare Tunnel und DNS-Token anlegen

1. Erstelle im Cloudflare-One-Dashboard einen **remote verwalteten Cloudflare Tunnel**. Kopiere den Connector-Token in deinen Passwortmanager. Compose startet den Connector mit diesem Token.
2. Lege am Tunnel eine veröffentlichte Anwendungsroute für `fleet.example.com` an. Als Dienst trägst du **HTTP** und **`localhost:8934`** ein. Der Tunnel-Container nutzt in dieser Compose-Datei das Netzwerk von Caddy. Der Router braucht für diesen Webzugang keine zusätzlichen Portweiterleitungen. [Cloudflare Tunnel im Dashboard erstellen](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/get-started/create-remote-tunnel/)
3. Erstelle unter **My Profile → API Tokens** zusätzlich einen **DNS-API-Token**. Nutze die Vorlage zum Bearbeiten von DNS-Zonen und beschränke den Token auf deine Domain. Gib ihm `Zone → DNS → Edit` und bei Bedarf `Zone → Zone → Read` für die Zonensuche. Notiere Account-ID und Zone-ID aus der Cloudflare-Übersicht. [Cloudflare API-Token erstellen](https://developers.cloudflare.com/fundamentals/api/get-started/create-token/)
4. Lege beide Tokens getrennt ab. `TUNNEL_TOKEN` verbindet den Connector. `CF_Token` erlaubt dem Zertifikatsdienst, kurzzeitig einen DNS-Texteintrag als Besitznachweis zu setzen. Damit lässt sich auch der private Proxy-Name zertifizieren.

## 5. Referenz zur Fleet-Konfiguration

> Das Setup-Skript erstellt die Fleet-`.env` und startet den Stack. Wenn du den GitHub-Einzeiler verwendet hast, überspringe die folgenden Befehle. Sie gelten nur für eine manuelle Installation.

Wechsle in den Fleet-Ordner aus dem entpackten GitHub-Download. In den folgenden Befehlen steht `~/fleet-telemetry` für diesen Ordner. Ersetze den Pfad durch deinen tatsächlichen Pfad.

```sh
cd ~/fleet-telemetry
umask 077
cp -n .env.example .env
chmod 600 .env
id -u
id -g
stat -c %g /var/run/docker.sock
nano .env
```

Trage die drei angezeigten Zahlen der Reihe nach bei `FLEET_UID`, `FLEET_GID` und `FLEET_DOCKER_GID` ein. Die folgende Liste zeigt die übrigen Einstellungen. Werte mit `DEIN_` sind Platzhalter.

```dotenv
FLEET_LAN_IP=192.168.1.20
FLEET_DOMAIN=fleet.example.com
PROXY_DOMAIN=fleet.example.com
TELEMETRY_DOMAIN=telemetry.example.com
FLEET_KEY_MODE=generate
TUNNEL_TOKEN=DEIN_TUNNEL_TOKEN
ACME_EMAIL=admin@example.com
CF_Token=DEIN_DNS_API_TOKEN
CF_Account_ID=DEINE_ACCOUNT_ID
CF_Zone_ID=DEINE_ZONE_ID
LOGGER_OAUTH_UPSTREAM=http://192.168.1.20:5010
```

Bei getrennten Rechnern gehört bei `LOGGER_OAUTH_UPSTREAM` die private IP oder der private DNS-Name des **Logger-Rechners** hinein. Speichere in Nano mit **Strg+O**, **Enter**, **Strg+X**. Die `.env` enthält Geheimnisse. Bewahre sie lokal geschützt auf.

```sh
docker compose config --quiet
docker compose up -d --build
docker compose ps -a
```

`key-init` erzeugt den privaten Signaturschlüssel und die öffentliche Datei. `cert-init` besorgt die beiden Zertifikate. Beide Init-Dienste dürfen danach mit **Exit 0** beendet sein. `caddy`, `tunnel`, `telemetry`, `command-proxy` und `cert-renewer` sollen laufen. Die DNS-Prüfung und der Healthcheck können etwas Zeit brauchen. Die private Logger-API wird erst beim späteren Anmeldeschritt benötigt.

Teste aus dem Browser oder Terminal, ob der öffentliche Schlüssel erreichbar ist.

```sh
curl -fsS https://fleet.example.com/.well-known/appspecific/com.tesla.3p.public-key.pem
```

Erwartet ist HTTP 200 mit einer PEM-Datei, die mit `-----BEGIN PUBLIC KEY-----` beginnt. Die URL muss dauerhaft erreichbar bleiben. Prüfe auch, dass `/admin/` und `/localfleet/mode` am öffentlichen Fleet-Namen keine Logger-Seiten liefern.

## 6. Tesla-Anwendung erstellen und registrieren

1. Erstelle im [Tesla-Entwicklerportal](https://developer.tesla.com/) eine Fleet-API-Anwendung. Trage als Allowed Origin den öffentlichen Web-Ursprung `https://fleet.example.com` ein und als Redirect URI exakt `https://fleet.example.com/tesla/auth/callback`. Stelle Benutzer-OAuth (Authorization Code) und den für die Partnerregistrierung benötigten Client-Credentials-Zugang gemäß den Portalvorgaben bereit. Aktiviere die für Fahrzeugdaten und die Telemetriekonfiguration benötigten Berechtigungen. Für Standortfelder brauchst du zusätzlich `vehicle_location`. Bewahre Client-ID und Client-Secret geschützt auf.
2. Stelle sicher, dass der **von Tesla für die Registrierung akzeptierte Domainname** genau der Host ist, an dem der öffentliche Schlüssel erreichbar ist. Tesla prüft den Registrierungsnamen gegen die Allowed Origins. Falls das Portal für deine Domain einen anderen Registrierungsnamen verlangt, passe Web-Hostname, öffentliche Schlüssel-URL und Tesla-App konsistent an, bevor du weitergehst.
3. Fordere mit Client-ID und Client-Secret ein **Partner-Token** an. Die Tesla-Anleitung enthält einen kopierbaren Terminal-Aufruf. Wähle als `audience` die Fleet-API-Basisadresse deiner Region. Für Europa ist das `https://fleet-api.prd.eu.vn.cloud.tesla.com`. [Tesla Partner-Token](https://developer.tesla.com/docs/fleet-api/authentication/partner-tokens)
4. Registriere die Anwendung in derselben Region mit `POST /api/1/partner_accounts`. Sende das Partner-Token als Bearer-Token und den Domainnamen als JSON, etwa `{"domain":"fleet.example.com"}`. Mit `GET /api/1/partner_accounts/public_key?domain=fleet.example.com` kannst du die Registrierung kontrollieren. Nutze die offiziellen Beispiele und teile bei Fehlern nur den HTTP-Status und bereinigte Fehlermeldungen. [Tesla Partner-Endpunkte](https://developer.tesla.com/docs/fleet-api/endpoints/partner-endpoints)

## 7. TeslaLogger anschließen

Für eine frische Installation lade auf dem Logger-Rechner den Branch `telemetry`. Der folgende Clone-Befehl wählt ihn bereits aus. Installiere zusätzlich Git mit `sudo apt install -y git`.

~~~sh
git clone --branch telemetry --depth 1 https://github.com/Adminius/TeslaLogger.git ~/teslalogger-test
cd ~/teslalogger-test
cp .env.telemetry-test.example .env
chmod 600 .env
nano .env
~~~

Die Vorlage lädt `docker-compose.yml` und `compose.telemetry-test.yaml` gemeinsam. Beide angepassten Images kommen aus deiner freigegebenen GitHub Container Registry. Der API-Hostport ist in dieser Vorlage `5010`. Trage deshalb beim Fleet-Setup als Logger-Upstream beispielsweise `http://192.168.1.20:5010` ein. Bei getrennten Hosts verwende die private IP des Logger-Rechners.

Erzeuge mit `openssl rand -hex 32` einen zufälligen `FleetTelemetryAdminKey` und trage ihn in `.env` ein. Der Override reicht diesen Wert auch an den Webserver weiter. Setze `FleetTelemetryHostname` auf deinen öffentlichen Telemetrie-DNS-Namen und `FleetTelemetryPort=35626`. Die Vorlage verwendet `/etc/ssl/certs/ISRG_Root_X1.pem` für die vom Fleet-Setup ausgestellten Zertifikate von Let's Encrypt. Prüfe nach dem Start mit `docker compose exec teslalogger test -r /etc/ssl/certs/ISRG_Root_X1.pem`, dass die CA im Image vorhanden ist. Prüfe die tatsächliche TLS-Kette vor dem Senden gemäß Schritt 8.

Übernimm die vom Fleet-Setup erzeugten Werte aus `teslalogger.setup.env` in diese `.env`. Behalte `COMPOSE_FILE`, `COMPOSE_PROJECT_NAME` und die Image-Version aus der Vorlage bei. Setze `FleetOAuthAdminUrl` auf die im Browser verwendete private Logger-Adresse.

Bei privaten GHCR-Paketen melde dich vor dem Pull mit `docker login ghcr.io -u DEIN_GITHUB_NAME` an. Verwende beim Passwort-Prompt deinen eigenen GitHub-Token (classic) mit `read:packages` und freigegebenem Paketzugriff. Für öffentliche Pakete kannst du direkt fortfahren.

1. Öffne auf dem Logger-Rechner das Verzeichnis des **TeslaLogger-Compose-Projekts**. Verwende die zum Installationspaket passenden Logger- und Webserver-Images. Die folgenden Variablen gehören in die Logger-Konfiguration. Prüfe anhand des gelieferten Compose-Overrides, dass sie an den Logger-Container durchgereicht werden. Compose verwendet eine `.env` zunächst zum Einsetzen von Variablen in der Compose-Datei.

   ```dotenv
   TelemetryServerType=ZMQ
   TelemetryServerURL=tcp://192.168.1.20:5284
   TeslaHttpProxyURL=https://fleet.example.com:4443
   TelemetryClientID=DEINE_TESLA_CLIENT_ID
   FleetOAuthClientSecret=DEIN_TESLA_CLIENT_SECRET
   FleetOAuthAudience=https://fleet-api.prd.eu.vn.cloud.tesla.com
   FleetOAuthRedirectUri=https://fleet.example.com/tesla/auth/callback
   FleetOAuthAdminUrl=http://192.168.1.20:8888/admin/password_local.php
   FLEET_DOMAIN=fleet.example.com
   FLEET_PROXY_LAN_IP=192.168.1.20
   ```

   Der mitgelieferte Logger-Override muss die private Zuordnung für den Dienst `teslalogger` enthalten. Wenn du die Datei überprüfst, sieht der relevante Ausschnitt so aus.

   ~~~yaml
   services:
     teslalogger:
       extra_hosts:
         - "${FLEET_DOMAIN}:${FLEET_PROXY_LAN_IP}"
   ~~~

   `FLEET_PROXY_LAN_IP` ist die private IP des Fleet-Hosts, auch wenn TeslaLogger auf einem anderen Rechner läuft. Der Override muss beim Compose-Start mitgeladen werden.

2. Passe den Admin-Link an den privaten Namen und Port an, unter dem dein Browser TeslaLogger öffnet. Nutze beim Start der Anmeldung und beim Rücksprung denselben Namen, damit die Browser-Sitzung erhalten bleibt. Bei einer anderen Tesla-Region verwende überall deren API-Basisadresse.
3. Starte im Logger-Projekt `docker compose config --quiet` und anschließend `docker compose pull` sowie `docker compose up -d`. Prüfe mit `docker compose ps`, dass die Dienste laufen. Mit `docker compose exec teslalogger getent hosts fleet.example.com` prüfst du, ob der Logger die private Fleet-IP erhält. Öffne die private Verwaltung unter `http://192.168.1.20:8888/admin/password.php`. Bei einem getrennten Logger-Host setzt du hier dessen Adresse ein.
4. Wähle **Local Telemetry**, dann **Sign in with Tesla**. Melde dich an, erteile den Zugriff, wähle nach dem Rücksprung das gewünschte Fahrzeug und speichere es. Wenn **Local Telemetry** fehlt, prüfe den ZMQ-Modus und die eingesetzten Images beider Logger-Dienste.

## 8. Fahrzeug koppeln und Datenempfang prüfen

1. Öffne auf dem Handy `https://tesla.com/_ak/fleet.example.com` mit deiner registrierten Domain und folge der Tesla-App, um den virtuellen Schlüssel hinzuzufügen. Verwende das Konto, das du gerade autorisiert hast. [Tesla-Anleitung zum virtuellen Schlüssel](https://developer.tesla.com/docs/fleet-api/virtual-keys/developer-guide)
2. Öffne am gespeicherten Fahrzeug **Telemetry Config**. Nutze für den ersten Test **Recommended settings**. Prüfe in der Vorschau den öffentlichen Telemetrie-Namen und Port `35626`. Die Fahrzeugkonfiguration muss außerdem die zum TLS-Server passende vertrauenswürdige CA verwenden. Falls der bereitgestellte Logger-Build diese Zielwerte oder die CA nicht eindeutig bereitstellt, kläre sie mit dem Paket-Anbieter vor dem Absenden. Tesla beschreibt die Prüfung mit `check_server_cert.sh`. [Tesla Fahrzeugkonfiguration und TLS-Prüfung](https://developer.tesla.com/docs/fleet-api/fleet-telemetry)
3. Klicke **Send configuration** und danach **Check vehicle status**. Warte, bis das Fahrzeug beim nächsten Kontakt mit Tesla die Konfiguration übernimmt. Die Übernahme kann sich verzögern, wenn das Auto schläft.
4. Kontrolliere bei einem wachen Fahrzeug, ob Fleet Telemetry eine Verbindung annimmt und im vorgesehenen Empfänger frische Fahrzeugdaten ankommen. Prüfe einmal über Mobilfunk und einmal im heimischen WLAN. Ein erfolgreicher Login oder eine angenommene Fahrzeugkonfiguration allein bestätigt den Datenempfang noch nicht. Welche Felder TeslaLogger anzeigt oder speichert, hängt vom installierten Build ab.

## 9. Zertifikatserneuerung kontrollieren

Der Container `cert-renewer` prüft ungefähr alle zwölf Stunden, ob eine Erneuerung fällig ist. Bei einem Fehler versucht er es nach etwa einer Stunde erneut. Bei einem Wechsel startet er den betroffenen Fleet-Dienst neu und prüft das ausgelieferte Zertifikat. Der DNS-Token muss deshalb auch nach der Installation gültig bleiben.

```sh
cd ~/fleet-telemetry
docker compose ps cert-renewer
cat state/certificate-status.json
```

Prüfe die Zertifikate am echten Anschluss. Führe die erste Prüfung außerhalb deines Heimnetzes aus. Die zweite Prüfung läuft im privaten Netz des Loggers. Ersetze Name und Port bei Bedarf.

```sh
name=telemetry.example.com
port=35626
openssl s_client -connect "$name:$port" -servername "$name" \
  -verify_hostname "$name" -verify_return_error </dev/null
```

Für den Proxy prüfst du vom Logger-Host aus direkt die private Fleet-IP. Als TLS-Name verwendest du weiterhin `fleet.example.com`.

~~~sh
openssl s_client -connect 192.168.1.20:4443 -servername fleet.example.com -verify_hostname fleet.example.com -verify_return_error </dev/null
~~~

 Achte auf `Verify return code: 0 (ok)`. Mit dem folgenden Befehl siehst du Ablaufdatum und Fingerabdruck. Für den Proxy setze `name=fleet.example.com`, `port=4443` und ersetze bei `-connect` den Namen durch die private Fleet-IP.

```sh
openssl s_client -connect "$name:$port" -servername "$name" </dev/null 2>/dev/null |
  openssl x509 -noout -dates -fingerprint -sha256
```

Halte die beiden Ablaufdaten nach der Installation fest. Nach der ersten fälligen Erneuerung muss der jeweilige Port einen neuen Fingerabdruck und ein späteres Ablaufdatum zeigen. Prüfe anschließend erneut den Fahrzeugdatenempfang. Ein gesonderter Alarm für weniger als 14 Tage Restlaufzeit an den TLS-Ports hilft, einen Fehler früh zu bemerken. Die Anleitung beschreibt den vorgesehenen Ablauf des Stacks. Ein vollständiger Test mit echter DNS-Erstausstellung und anschließender automatischer Erneuerung steht für diese Vorlage noch aus.

## 10. Fehler eingrenzen und Daten sichern

| Symptom | Als Erstes prüfen |
| --- | --- |
| `cert-init` endet mit Fehler | DNS-Token, Zone-ID, Account-ID, Zonenrechte und aktive Nameserver. Der lokale Diagnosepfad ist `state/last-acme.log`. Teile daraus nur bereinigte Auszüge. |
| Schlüssel-URL liefert 502 | Tunnelstatus, Route `http://localhost:8934` und laufenden Caddy prüfen. |
| Schlüssel-URL geht, Anmeldung scheitert | Exakte Redirect URI, richtige Client-ID und Region sowie Erreichbarkeit des privaten Logger-Upstreams aus Caddy prüfen. |
| Kein Fahrzeugdatenempfang | Fahrzeugstatus, virtuelle Schlüsselkopplung, öffentlichen A-Eintrag, TCP-Portweiterleitung und TLS-CA prüfen. Mobilfunk und WLAN getrennt testen. |
| Proxy-TLS schlägt fehl | Privates DNS im Logger-Container, TCP 4443, Name in der Proxy-URL und Zertifikat prüfen. |
| Zertifikat läuft bald ab | Renewer-Status und DNS-Token prüfen. Vergleiche die Zertifikate an den Ports mit den Dateien unter `state/certs`. |

Sichere die Fleet-`.env`, `secrets/` und `state/` verschlüsselt. Der private Fleet-Signaturschlüssel verbindet deine Anwendung mit den gekoppelten Fahrzeugen. Sichere beim Logger dessen Datenbank und den dazugehörigen Verschlüsselungsschlüssel `data/encryption.txt` gemeinsam. Bewahre auch die verwendeten Compose-Dateien und Image-Tags auf.
