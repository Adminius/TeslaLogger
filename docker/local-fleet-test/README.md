# Disposable VM test for Local Telemetry

This harness builds the **current source**, not the old tracked DLLs. The Logger
and PHP webserver run with a separate MariaDB, a fake Tesla HTTPS service and a
restricted public-callback Caddy. It does not use real Tesla credentials.

On a disposable Debian VM install Docker Engine, Docker CLI, Compose, Buildx,
Git, OpenSSL and Python 3. Debian 13 packages are `docker.io docker-cli
docker-compose docker-buildx git ca-certificates`. Use a fresh test directory
outside the source checkout:

```sh
TEST_HOST=127.0.0.1 ./prepare-vm.sh /path/to/TeslaLogger /home/user/local-fleet-test
```

Use the private VM address for `TEST_HOST` to access the admin from another
computer. Docker permissions are required; run with an appropriate Docker
account. The first execution needs Internet access to pull images/NuGet packages.
The **running Logger, mock and database** are on an internal Docker network.
Only the PHP and callback containers join the separate frontend network.

The test CA/private key is generated only in the test directory. It is trusted
only by the simulated Logger image. The mock uses Tesla's actual HTTPS hostnames
via container-local DNS overrides; production OAuth code/endpoints stay unchanged.
The optional `Dockerfile.real` builds a runtime from the clean original base,
copying only the compiled application, so the mock CA is not included.

The full HTTP test verifies:

- Real PHP session/CSRF and redirect to the Tesla authorization URL.
- Callback through Caddy; .NET exchanges the code and obtains two vehicles over TLS.
- Adding the selected vehicle, then another through a fresh login.
- Existing-vehicle reauthorization, VIN mismatch, duplicate VIN and failed code.
- Single-use callback state and rejection of public admin routes.
- Encrypted DB pairs, process restart and actual background refresh with a rotated
  pair, while the other vehicle's credentials remain unchanged.

Results: `e2e-result.json`. Runtime logs: `docker compose logs` (fake values only).
The test expects an empty disposable DB. It stops/restarts only its own Logger
to exercise token expiration. To repeat, revert the disposable VM snapshot or
use a fresh test directory/project. Do not run it against an existing deployment.

For the real-account stage, use a **separate project and separate empty DB**,
remove all mock DNS overrides, use a runtime without the mock CA, and import
the existing signing/public key and matching TLS certificate. Store real
environment files/keys with restrictive permissions outside this source tree.
Only one connector for the public hostname may be active at a time. The
user must authorize moving the existing tunnel/proxy and complete Tesla login
in their own browser. Do not export the original user's access/refresh tokens.
