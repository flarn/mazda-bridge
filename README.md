# Mazda Bridge

Unofficial .NET 11 service and native Home Assistant integration for the European Mazda 6e and CX-6e. It uses cached cloud observations every 15 minutes. No hardware or live account has been tested. See [the protocol evidence and limitations](docs/protocol.md).

**Use a separate, secondary Mazda account with the vehicle shared to it.** Mazda permits one active session per account. Keep your primary account on the phone. Avoid signing in to the bridge account from another device or another integration. When both `MAZDA_EMAIL` and `MAZDA_PASSWORD` are configured, a rejected refresh can trigger one trusted-device login per ten minutes. This works even with HTTP onboarding disabled. A displaced login, rejected credentials or a new verification challenge requires manual sign-in. The bridge never sends OTP emails automatically.

## Start with read-only telemetry

1. Set up an MQTT 5 broker and configure Home Assistant's MQTT integration. Use unique credentials, TLS and ACLs. Anyone allowed to publish to vehicle command topics can trigger enabled remote actions. Retained state can include precise coordinates when supplied by the car. Restrict read access and broker backups accordingly.
2. Copy `.env.example` to `.env`, restrict it to the owner, and configure the broker host, port, TLS, credentials and a unique stable bridge ID. The broker host must resolve inside the container. Use a dedicated persistent volume for each account.
3. Run the following in the repository. Login reads email, password and, if requested, an email code from a hidden terminal or separate stdin lines. Never put secrets in command arguments. Only one process can own the data volume, so stop the service before running either CLI command.

```sh
docker compose build
docker compose run --rm mazda-bridge --login
docker compose run --rm mazda-bridge --discover
docker compose up -d
curl -fsS http://127.0.0.1:8079/api/status
```

Discovery reads the fleet and cached conditions and prints normalized field names and capability bounds only. It never submits a remote command. If the service reports `session_expired`, check account sharing, stop the service, then repeat login and discovery. Keep the volume private. It contains tokens, the device key, opaque vehicle mappings and the command journal. Deleting it also destroys deduplication history and HA identity. If the journal is damaged, restore a trusted backup and reconcile outstanding actions before re-enabling controls.

4. Copy `custom_components/mazda_bridge` into Home Assistant's `custom_components` folder, or add this repository as a custom integration in HACS. Restart HA and confirm MQTT discovery or add **Mazda Bridge** manually with the same bridge ID. The primary battery sensor reports percent with the battery device class. Commands and sensors depend on advertised capabilities.

### Optional controls and OTP

Set `MAZDA_CONTROL_ENABLED=true` and provide a six-digit `MAZDA_CONTROL_PASSCODE` only after checking telemetry and ACLs. Recreate the service to apply changes. Lock/unlock, climate, defrost, a shared maximum charge percentage and explicit wake/refresh have community implementations. Verify the percentage's AC/DC scope before use. Immediate charging start/stop is unavailable in the EU adapter. Refresh has a persistent ten-minute per-car cooldown. If an action times out, check the car before issuing another command.

MQTT username/password, Mazda email/password and passcode support a `_FILE` suffix pointing to a mounted readable secret file instead of the corresponding value. The CLI works without stored email/password. For console onboarding only, set `MAZDA_ALLOW_HTTP_OTP_BOOTSTRAP=true` and supply `MAZDA_EMAIL` and `MAZDA_PASSWORD`. Both OTP routes require an application/json object. Send an empty object to request a code. Browser requests must be same-origin. The JSON routes have no built-in authentication. Keep the loopback binding and restrict access from other containers. Disable onboarding afterwards. Remove the login secrets too if you want to disable trusted-device renewal.

- `GET /health/live` reports process liveness. `GET /health/ready` requires a usable session, discovery and published MQTT cache, otherwise it returns 503 with a reason.
- `GET /api/status` returns the console schema, without credentials, GPS, raw vehicle IDs or upstream messages.
- `POST /api/auth/request-otp` starts explicit login. A known device can authenticate immediately. Otherwise verify via `POST /api/auth/verify-otp` with a JSON string field named `code` (4–12 characters after trimming). Both return 403 when disabled. Challenges live in memory for up to ten minutes with a one-minute resend interval.

## Offline verification

Use the pinned .NET 11 SDK, Linux or macOS and Python 3.14.2+ in a virtual environment. The test broker must be disposable and isolated. Tests write synthetic retained messages. Run suites sequentially.

```sh
python -m pip install -r requirements-test.txt
docker run --rm -d --name mazda-test-mqtt -p 127.0.0.1:23876:1883 \
  -v "$PWD/tests/ha/mosquitto.conf:/mosquitto/config/mosquitto.conf:ro" eclipse-mosquitto:2
export MAZDA_TEST_MQTT_PORT=23876
dotnet build -c Release
dotnet test -c Release
pytest -q
ruff check
git diff --check
docker stop mazda-test-mqtt
```

The standalone xUnit run skips the HA round-trip helper. Pytest launches it against Mosquitto and verifies observation, unlock transition, acceptance and completion. Without the broker environment variable, broker tests skip. No Mazda credentials are used.
