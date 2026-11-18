# Local Telemetry login

Local Telemetry has its own admin page, `admin/password_local.php`. Open it
through the **Local Telemetry** button/link on `admin/password.php`.
`id=-1` adds a vehicle; an existing positive ID renews that vehicle's authorization.
The existing hosted Fleet page remains available independently.

## Configuration

Merge `local-fleet.env.example` into the Logger `.env`. In addition to the four
ZMQ settings, configure:

```dotenv
FleetOAuthClientSecret=YOUR_TESLA_APP_CLIENT_SECRET
FleetOAuthAudience=https://fleet-api.prd.eu.vn.cloud.tesla.com
FleetOAuthRedirectUri=https://fleet.example.com/tesla/auth/callback
FleetOAuthAdminUrl=http://logger.example.com:8888/admin/password_local.php
```

Use the **same Tesla application** for `TelemetryClientID`, its secret, the
registered redirect URI, public-key hosting and vehicle virtual key. The app
must already be registered with Tesla in the selected region. EU and NA
audiences are supported. `FleetOAuthAdminUrl` is the fixed browser-reachable
URL of the Logger admin page, without query parameters. It may use HTTP on a
trusted private network; use HTTPS when available. Keep its hostname consistent
with the URL used to start login so that the browser returns to the same PHP
session. Protect it like the other admin pages.

The Logger needs outbound HTTPS to Tesla auth and its selected Fleet API.
The PHP webserver talks to the Logger over its existing internal admin connection.
Client secrets and tokens are never sent to the PHP page or browser.

On the Fleet host set:

```dotenv
LOGGER_OAUTH_UPSTREAM=http://logger.example.com:5010
```

This must be routable **from Caddy** to the Logger HTTP port (5000 inside the
Logger container, default published port 5010). A separate host is supported;
no cross-project Docker alias or shared network is required. Use a private
network/VPN, or HTTPS with a trusted certificate if the route crosses an
untrusted network. Permit the port only from the Fleet host and authorized
admin clients. Only the exact public `/tesla/auth/callback` path is forwarded.
Do not proxy `/localfleet/*`, `/admin/*`, or the complete Logger admin API to
the public Internet. The `/login` helper endpoint is no longer needed: login
starts from the private admin page. Caddy access logging must not record callback
query strings; the candidate Caddyfile does not enable access logging.

Recreate the containers after changing `.env`; restarting does not reload it.
Build/deploy **both** the updated Logger and webserver images: the Compose file's
official `latest` images do not include local source changes automatically.
Keep existing project names, volumes, keys and backups. This implementation does
not deploy images, migrate databases, register partners, configure vehicle
telemetry, or replace a signing key.

## Login and vehicle selection

1. Open **Local Telemetry**, then **Sign in with Tesla**.
2. Grant the app access to the desired vehicles. Tesla sends its authorization
   code to the public callback, which forwards it to the Logger.
3. The Logger exchanges the code, fetches the authorized vehicle list and returns
   the browser to the private admin page. Select a vehicle and save.
4. For a new entry the selected VIN must not exist already. To renew credentials,
   open that entry's Local Telemetry link; its stored VIN must match the selected
   VIN. Other entries and their credentials are not updated.
5. To add another vehicle, start a fresh login with `id=-1`. Each completed
   login can save one vehicle. Tokens from that login are not copied to multiple
   vehicles, avoiding competing refreshes of the same token pair.
   The legacy background auto-add path is disabled for local Fleet/ZMQ, so
   it cannot import unselected vehicles with a shared token pair.

The save writes both tokens encrypted with the existing TeslaLogger encryption
key in one DB transaction and reloads that vehicle. Existing history, VIN,
display name and unrelated settings remain intact. The Free Supercharging
checkbox is initialized from the existing vehicle when renewing credentials.
Back up the existing `data/encryption.txt` with the DB: encrypted tokens need
that key after restore. Missing encryption-key access aborts the write instead
of falling back to plaintext.

Unfinished logins expire after 15 minutes (or sooner if the access token expires)
and are lost on Logger restart. The browser's PHP session owns a random private
handle; the public callback has a different random, single-use state. Neither
code nor tokens are returned in the admin redirect URL. Sessions are protected
with HttpOnly, SameSite=Lax and a CSRF token; HTTPS additionally sets Secure.
The PHP session store must remain available across the login round trip.

Refresh uses Tesla's server token endpoint and writes both rotated tokens
together before updating in-memory credentials. A transaction checks that a
concurrent reauthorization has not replaced the old refresh token. Failures
produce generic messages without token bodies or exception payloads.

## Validation and deployment status

Targeted tests use fake Tesla HTTP responses for login, multiple vehicles,
selection, expiry, state replay, denied consent, failed responses, save retry,
configuration validation and refresh. The optional DB test uses only the
explicit `LOCAL_FLEET_TEST_DB` connection to a disposable `localfleet_test`
database on a non-default loopback port; it never reads application DB settings.
It verifies encrypted pairs, new/existing entries, wrong VIN, duplicate VIN,
stale refresh and rollback on a rejected update.

Run:

```powershell
dotnet test UnitTestsTeslalogger/UnitTestsTeslaloggerNET8.csproj --filter 'FullyQualifiedName~UnitTestLocalFleetOAuth|FullyQualifiedName~UnitTestTelemetryOAuthRouting'
```

Without the explicit disposable DB connection the DB test is skipped. No real
Tesla login, browser round trip, live refresh or vehicle acceptance has been
performed. Complete those with the intended Tesla account after deploying both
updated images and configuring the callback. No running services were switched.

The PHP smoke test lives under `UnitTestsTeslalogger/LocalFleetOAuthPhp`. Run it
in a disposable PHP container with networking disabled, mounting the source
tree at `/src`:

```sh
php /src/UnitTestsTeslalogger/LocalFleetOAuthPhp/php-smoke.php /src/TeslaLogger/www/admin/password_local.php
```

It starts a loopback-only PHP server with a fixture backend and checks new and
existing vehicle pages, session cookies, CSRF, redirects, vehicle selection,
HTML escaping and preservation of the Free Supercharging checkbox.

Protocol reference: [Tesla third-party tokens](https://developer.tesla.com/docs/fleet-api/authentication/third-party-tokens).

Subsequent authorized disposable-VM deployment and end-to-end test results:
[VM test and current deployment state](local-fleet-vm-test.md). The original
validation status above predates that deployment.

Visibility and login feedback: all Local Telemetry entry points are rendered only
for the effective ZMQ process mode. WS/KAFKA hide them, including direct-page
access. Successful Tesla sign-in is displayed separately from successful token
storage. See [UI update and validation](local-fleet-ui-update.md).
