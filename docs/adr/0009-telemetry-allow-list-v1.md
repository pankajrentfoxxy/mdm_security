# ADR-0009: Telemetry allow-list v1

Status: accepted for build (extended by ADR-0018, inventory v2; ADR-0025 supersedes "never collected" for installed apps, by opt-in, and location, in Lost mode only); **privacy review sign-off required before pilot** (owner: RentFoxxy privacy/legal)

## Decision
The only telemetry RDC accepts is defined by two JSON Schemas (draft 2020-12, `additionalProperties: false` everywhere):
`shared/telemetry/heartbeat.v1.schema.json` and `shared/telemetry/inventory.v1.schema.json`.
- The backend embeds the same files and rejects any payload that does not validate: unknown field → 400 `unknown_field`,
  wrong type/value → 400 `invalid_telemetry`. Error messages name the location, never echo values. Nothing invalid is stored.
- The agent's unit tests validate the payloads it builds against the same files, so drift fails CI on both sides.
- Heartbeat: agent version, OS edition/build, uptime, power source and battery %, network **type** only, service health,
  applied policy version, agent clock.
- Inventory: manufacturer, model, serial, BIOS vendor/version, TPM presence/version, Secure Boot state, CPU, RAM, disk model/size,
  BitLocker protection per fixed volume (read-only), domain/Entra join, MDM enrollment present (yes/no), user signed in (yes/no).
- Never collected: IP geolocation, SSIDs, MAC addresses, user names, installed apps, files, browser data, screenshots, keystrokes,
  clipboard, location.
- Inventory snapshots are stored only when the canonical (RFC 8785) hash changes.
- Queued heartbeats (≤ 24 h, flushed after reconnect) are stored at the agent's clock clamped to the last 24 h and never change presence.

## Change process
Any change = new schema version file + ADR + privacy sign-off. v1 files are never edited in place after pilot.
