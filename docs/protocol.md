# EU IoV evidence and validation boundary

These are unofficial community observations, not a Mazda specification. The bridge has been tested against offline fixtures only.

| Source inspected | Evidence used |
| --- | --- |
| [fano0001 at bdc65dd](https://github.com/fano0001/home-assistant-mazda-6e/tree/bdc65ddd6b7dd1b7602b0b1b547e0e1ecf3169a0/custom_components/mazda_6e) | EU gateway and device onboarding, condition criteria including location, shared maximum charge setting. The tracker explicitly describes coordinate names as unconfirmed. |
| [ghostsailorgit at 585239a](https://github.com/ghostsailorgit/mazda6e_homeassistant/tree/585239ad4d92ed4daf9c8438ea301cfed9c4aa8c/custom_components/mazda6e) | api.py for headers, authenticated requests, control payloads and result polling, crypto.py for app public key and wire encoding, models.py for telemetry, climate.py and number.py for control ranges. |
| [mazda-go at ffa897a](https://github.com/tah78/mazda-go/tree/ffa897a684b6c117291fb83c1b63d145d280e575) and [evcc PR 35096](https://github.com/evcc-io/evcc/pull/35096) | Read-only cross-check of 6e/CX-6e auth, numeric and string IDs, token rotation, session displacement and charging status. |

## REST and authentication

JSON POST under `https://cma-m.iov.changanauto.com.de/cma-app-gw/`. Per request the client sends a persistent UUID as `deviceid`, `appid=cma`, `apptype=IOS`, `devicetype=iPhone`, `appversion=V1.2.3`, `language=en_US`, `accept-language=en-US;q=1.0`, `accept=*/*` and the overseas 1.2.3 iOS 18 Alamofire user agent from ghostsailorgit. mazda-go reports a different iOS version. The host selects Europe. The raw token goes in `authorization` after login. The reference uses `X-Tsp-User-Token` only on the separate Asia CA gateway. There is no verified EU REST X-Tsp header.

| Route | Request and response |
| --- | --- |
| cma-app-auth/api/login/email-pass-in/v2 | Unix seconds string loginTime, encrypted email/password and pubKey. Require success, token, refreshToken and boolean emailVerify. |
| cma-app-user/api/send-email/device-login/send | Provisional authorization, encrypted email, deviceName Home Assistant, loginTime and type 1 as a string. |
| cma-app-user/api/login-device/email-verify | Provisional authorization, encrypted email, authCode, deviceName and deviceModel Home Assistant, lastLoginTime and type 3 as a string. Require data true before saving credentials. |
| cma-app-auth/api/auth/refresh-token | Old authorization and refreshToken. Rotate both tokens atomically. No reliable expiry is known, so sessionExpiresAt stays null. |
| cma-app-user/api/vehicle/vehicles | Empty object. Fall back to cma-app-user/api/car/vehicles on empty or missing route. Prefer carId, then vehicleId. Persist a random UUID per remote ID. |
| cma-app-car-condition/api/vehicle/condition/v2 | vehicleId and the literal misspelling vechileCriteria with string flags. This reads cached data. |

The client serializes account operations. APP_1_1_02_004 or HTTP 401/403 permits one rotation and a single retry for reads. APP_1_1_02_005 means displacement. A rejected refresh permits a password login with the stored device ID and public key if both credentials are configured. The bridge persists a ten-minute cooldown before the attempt. Only an explicit false emailVerify and a valid token pair allow renewal. Displacement bypasses this fallback. Only manual bootstrap sends OTP email. Expired sessions remain expired across restarts. Writes are never replayed. Transport failures and 5xx back off. HTTP 429 blocks the entire account until Retry-After or a local 15-minute fallback. The worker retries failed or empty discovery after 10, 20, 40 and then 60 minutes plus up to one minute of jitter. It keeps retrying. Two successful empty lists retire all vehicles, clear retained state and availability, and leave readiness at 503 until discovery finds a vehicle. An empty fallback after a missing or malformed primary response cannot confirm retirement. OTP expiry, resend delay, refresh cooldown and the 30-minute freshness threshold are local policy.

## Telemetry

The parser preserves nulls and numeric zero where valid. vehicleStatus carries soc, drvMileage in km, totalMileage in km and connectStatus. chargeStatus 6 means charging, 0/4/7 mean inactive, complete or paused. Codes 4/6/7 imply plugged in even if chargeConStatus lags. remainChargeTime is minutes with 8191 as unknown. maxSocPercent is the shared ceiling. Door lock flags use zero for locked and one for unlocked. Door arrays start with the front pair, windows with the rear pair, left before right. HVAC insideTemp and remoteTemp use tenths of a degree and zero means unreported. acStatus and defrostStatus are flags. Tire pressure is kPa divided by 100 for bar. lastUpdatedAt is Unix milliseconds.

Discovery is safe to run on the secondary account after login. Confirm the actual field set, sleep behavior, charge status, model permissions, active target temperature and update timestamps on the CX-6e. Compare HA readings to the car. The tracker requires valid location.latitude and location.longitude. No raw fields, coordinates or values appear in discovery. Charging power, ambient temperature, auxiliary battery, pack temperatures, low tire pressure warning, charge flap and sunroof remain unknown without verified mappings. The HA integration understands these fields when advertised. Climate controls require an observed target in range, which may be absent with HVAC off.

## Signing and commands

Credentials and PIN use the app's RSA-2048 public key, PKCS#1 v1.5 encryption and UTF-8 chunks of at most 245 bytes. The device generates a separate RSA-2048 key pair, registers DER SubjectPublicKeyInfo and keeps PKCS#8 private material locally. Wire Base64 uses 76-column LF wrapping and a final LF.

Routes below are relative to `cma-app-car-control/api/`. Only door controls exchange the encrypted safeCode via security-code/check-code after security-code/get-status reports remaining attempts. They include the returned rcToken. Every command uses a new serial-no/get request with string type 1, or 2 for charge percentage. Decrypt the serial with the device private key and include it as `seriralNo` together with vehicleId. Sort fields ordinally, exclude sign, command and class, join key=value pairs with ampersands and lowercase booleans. Sign UTF-8 with SHA-256 and RSA PKCS#1 v1.5.

| Route | Payload before common fields |
| --- | --- |
| control/doors | command lock, open true for unlock and false for lock, rcToken |
| control/air-conditioner | command air, enabled, targetTemp in tenths from 16 to 30 °C, runTime 15 minutes |
| control/defrost | command defrost and enabled, separately signed after air when changing preset |
| control/condition-inquiry | command COMMAND_GET_NEW_CONDITION, explicit wake only |
| charge/percentage | command charge_max and integer chargePercentageMax from 60 to 100 |

The signed charge variant follows ghostsailorgit. fano0001 shows a different submission. The console/HA name acChargeLimitPercent exposes the shared ceiling. **AC-only scope is unconfirmed and the change may affect DC charging.** No source above establishes an immediate EU charging start/stop payload. These names exist in the synthetic HA contract only and are never advertised by the live adapter. Discovery cannot prove control permissions or unobserved write payloads. Validate commands individually with the vehicle present and consent before relying on them.

Submission must yield commandId. Poll control/control-result with commandId and vehicleId every three seconds while pending (-100). Codes 0, 1201 and 1015 indicate completion or already done. The overall command deadline is 90 seconds. No submission is replayed. A multi-step climate request can partially complete. Check the car after a failure or unknown outcome.

## MQTT v1

The retained manifest at `mazda/v1/bridges/{bridgeId}/manifest` declares schemaVersion 1, vehicle IDs, state fields, supported commands and bounds. Bridge availability uses retained online/offline and a last will. Each `mazda/v1/{vehicleId}/` prefix has retained state and availability, non-retained command/{command} and command-result. The latter two use QoS 1 and a canonical nonempty UUID in commandId. Climate start accepts temperatureCelsius and optional defrost. Charge limit accepts acPercent. Other actions take only commandId. The command journal saves a fingerprint and pending marker before dispatch, converts interrupted actions to unknown-outcome failures and retains 2048 terminal results in FIFO order. Never reuse command IDs. See [synthetic examples](../contract/examples) for the full HA capability surface.

The bridge requests QoS 1 for commands and requires a matching grant before going online. On a failed publish it requests delivery of the retained offline will. The private retained-fleet.json index tracks active IDs and pending deletions. A retired vehicle stays pending until the broker acknowledges both empty retained publications, including across restart. Keep this file with the session and journal.

Losing the session during polling or a command revokes control capabilities and marks vehicle availability stale. Successful login requires fresh discovery before commands can resume. A partial observation withdraws controls whose required fields are missing. Later observations can restore only previously discovered capabilities.
