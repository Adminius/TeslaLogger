# Übergabe: Telemetry Config im TeslaLogger

## Ablauf für die spätere Benutzerdokumentation

1. In der Fahrzeugverwaltung im ZMQ-Modus **Local Telemetry** öffnen, bei Tesla anmelden, das Fahrzeug auswählen und speichern. Falls Standortfelder verwendet werden, die Standortfreigabe im Tesla-Dialog erteilen. Bei älteren Anmeldungen kann dazu eine erneute Autorisierung nötig sein.
2. **Weiter zur Telemetrie-Konfiguration** wählen. Für gespeicherte Fleet-Fahrzeuge steht in der Fahrzeugzeile **Telemetry Config** neben **Local Telemetry**.
3. Bei Bedarf über den Link auf der Konfigurationsseite den virtuellen Schlüssel in der Tesla-App mit dem Fahrzeug koppeln.
4. Beim ersten Öffnen sind die **Recommended settings** geladen. Nach eigenen Änderungen setzt die gleichnamige Schaltfläche die komplette Auswahl und alle Werte auf das Entwicklerprofil zurück. **Save draft** speichert den Entwurf. **Show JSON** zeigt die Sendevorschau.
5. **Send configuration** überträgt die Auswahl über den Vehicle Command Proxy. **Check vehicle status** fragt danach bei Tesla ab, ob das Fahrzeug die Zielkonfiguration übernommen hat. Wenn Tesla sie angenommen hat, erfolgt die Übernahme beim nächsten Kontakt des Fahrzeugs mit dem Tesla-Backend.
6. Für spätere Änderungen direkt über **Telemetry Config** einsteigen. Der gespeicherte Entwurf und der zuletzt von Tesla angenommene Stand bleiben pro Fahrzeug erhalten.

[Tesla Vehicle Setup](https://developer.tesla.com/docs/fleet-api/fleet-telemetry#vehicle-setup) · [Tesla Fleet API](https://developer.tesla.com/docs/fleet-api/endpoints/vehicle-endpoints)

## Betrieb und Pflege

- Logger: `FleetTelemetryHostname` und `FleetTelemetryPort` sind die öffentliche Adresse und der TLS-Port für das Fahrzeug. `FleetTelemetryCaFile` verweist auf die für diese Adresse passende öffentliche PEM-CA-Datei im Logger. Bei Docker die Datei lesbar einbinden. Der interne ZMQ-Endpunkt bleibt separat. Der vorhandene `TeslaHttpProxyURL` dient zum Signieren und Weiterleiten.
- Logger und PHP-Webserver: denselben zufälligen `FleetTelemetryAdminKey` über die jeweiligen privaten Umgebungen bereitstellen. Die Backendroute `/localfleet/telemetry` gehört auf die private Logger-API. Nur den bestehenden OAuth-Callback öffentlich routen.
- `TeslaLogger/TelemetryRecommended.json` enthält das Entwicklerprofil. Grundlage war das alte Registrierungsskript. Bei dessen doppeltem `EstBatteryRange` wurde der letzte Eintrag übernommen (60 s, Delta 0,1). `prefer_typed` wird gemäß aktuellem Tesla-Protokoll weggelassen.
- KVS-Schlüssel `LocalFleetTelemetryConfig:<Fahrzeug-ID>`. Formatversion 1 enthält VIN, Entwurf und zuletzt akzeptierte Felder, Serveradresse und Zeitstempel. Die Synchronisierung wird separat bei Tesla abgefragt.
- Für die spätere Fahrzeugabnahme erst einen isolierten Proxy und eine Test-DB nutzen. Den echten Versand und anschließend den Datenempfang nur mit dem vorgesehenen Fahrzeug prüfen.

## Feldkatalog

Beim ersten Öffnen der Konfigurationsseite lädt der Logger bei leerer Tabelle
Teslas vehicle_data.proto von main. Er übernimmt die Enum-IDs und Namen in
telemetry_fields. Unknown, Experimental und Deprecated sind in der Auswahl
ausgeblendet. Update field catalog aktualisiert den Stand auf Wunsch. Alte
Zuordnungen bleiben erhalten. Konflikte brechen den Import transaktional ab.
Nach der Ersteinrichtung funktioniert die Seite mit dem SQL-Katalog offline.
