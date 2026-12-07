# Execution plan — review hardening

Status is updated as each task lands. No SignalR (mobile constraint): the live view keeps
polling + caching.

Legend: `[x]` done in code · `[~]` done in code, operator action still required · `[ ]` not started

## A. Security

- [x] **A1 — Ingestion rate limiting + enrolment write throttling**
  Two layers. Per-IP fixed window (300/min) on `/api/ingestion` via `GlobalLimiter`
  (`EnergyMonitor/Program.cs`), and a per-device token bucket (60/min) after authentication
  inside `IngestionController` (`EnergyMonitor/Services/DeviceRateLimiter.cs`) so the bucket
  keys are bounded by real devices. Authentication-failure writes are throttled to one per
  device per 2 minutes in `EnergyMonitor/Services/DeviceAuthService.cs`.
- [~] **A2 — CORS allow-list, forwarded headers, HTTPS/HSTS, bind**
  CORS is an explicit allow-list with policy `Panel` (`Program.cs`); forwarded headers are
  configured and *trusting an upstream proxy is opt-in* (`Security:TrustForwardedHeaders`);
  `Security:RequireHttps` (default off) enables HSTS + redirect and must only be turned on
  after confirming the proxy forwards `X-Forwarded-Proto`. Listening address stays
  `0.0.0.0:5204` because the site is served directly; the DB port 1453 restriction is a
  host-firewall action (see B below).
- [x] **A3 — Secret hygiene: example config, leaked-secret check, docs**
  `EnergyMonitor/appsettings.Production.example.json`, `EnergyMonitor/Security/SecretHygiene.cs`
  (detects leaked values by SHA-256 fingerprint only — no secret in the repo), `GET /health`
  reports `secrets.knownExposedConfigured` and a `degraded` status, and
  `docs/secrets-rotation.md` records the rotation order.
- [x] **A4 — OTA: SHA-256 verification + certificate validation (firmware)**
  `arduino/energy_monitor/ota_updater.h`: digest is mandatory (server command or
  `<image>.sha256` for the boot-check path), hashed while writing to the inactive slot, and
  `Update.end()` runs only on a match. TLS uses the built-in CA bundle; the unverified
  fallback is allowed only when the clock is invalid, and the hash stays mandatory.
  `FirmwareController.ActivateAsync` now re-verifies and writes the `.sha256` sidecar, so
  activation can never leave the boot path without a digest.

## B. Accuracy / reliability

- [x] **B1 — EnergyTracker NVS write order (no double count after power loss)**
  `arduino/energy_monitor/energy_tracker.h`: the entire counter state is one versioned,
  magic-checked blob written in a single `putBytes`, with range validation on load and a
  one-time migration from the old per-key layout.
- [x] **B1b — Monotonic published counter across a power cut (firmware 9.8)**
  The PZEM modules are powered from the board, so a power cut clears their Wh registers.
  The old 15-minute NVS interval plus a "meter reset" test that only fired on drops larger
  than 1 kWh let the published counter jump backwards (0.035 -> 0.001 kWh observed on
  AYSAD-002) while the server kept its monotonic sum, so the device and the dashboard
  disagreed. Now the state is saved every 2 minutes, and any backward step that lands near
  zero or exceeds 50 Wh is treated as a meter reset: only `_raw` is rebased, `_pub` never
  moves backwards, and the new baseline is persisted immediately. One-Wh noise ticks are
  still ignored.
- [x] **B1c — PF is measured, not derived; raw PZEM view (firmware 9.9)**
  `phase_a/b/c.h` overwrote the module's PF register with `P/(V·I)` after scaling current
  and power by independent factors (2.05 / 2.10), so the displayed PF was a fabricated
  number and `cal.pf` was dead config. The module's own PF is now kept and only `cal.pf`
  is applied (clamped to 1). `GET /api/raw` exposes the untouched per-phase V/I/P/PF/E
  registers plus `S`, `P/(V·I)`, `Q`, read age and the applied factors, and the device page
  has a collapsible "PZEM RAW" panel. This separates a real measurement from a derived one:
  a phase showing ~5 A with ~35 W and PF ~0.03 *in the raw view* is a module/CT problem, not
  firmware arithmetic. Reactive power stays derived (`√(S²−P²)`) because the PZEM has no Q
  register.
- [x] **B1d — Long-run stability: NVS wear, HTTP timeouts, dashboard polling (firmware 9.10)**
  `AlarmManager::_extractStr()` returned values with a trailing quote (`Low PF"`), so
  `_findUnresolved()` never matched and `checkAlarms()` rewrote all three Low-PF alarms to
  NVS every second (~260k writes/day). NVS filled (`176/630` free), `wificfg` read-backs
  failed, the namespace was wiped, the device key could not be saved and flash GC stalls
  froze the board — the reported "hang every one or two minutes". Fixed by stopping the
  parser at the closing quote, a 60 s per-title+phase wear guard, and dropping malformed
  legacy slots at boot. Also: `_handleClient()` now bounds every connection (400 ms for a
  silent preconnect, 1.5 s for a partial request, 4 KB cap, no busy-spin), refuses to write
  to a peer that left, and cannot re-enter itself during a WiFi scan (`_inHttp`);
  `ChunkedSink` aborts a page the browser abandoned instead of waiting up to 10 s per chunk;
  `_persistNetworks()` no longer deletes a good network list when only an ordering hint
  fails; and the dashboard stores/clears every interval, is idempotent, skips polling in a
  hidden tab and polls logs every 5 s instead of 2 s.
- [x] **B2 — `connected` inference + reject payloads with no phase objects**
  `IngestionController` treats voltage presence as connectivity (`bool?`), and a payload
  whose phases are all absent is rejected instead of stored as a zero reading.
- [x] **B3 — Constraint-aware duplicate-key handling**
  Duplicate detection is keyed on the unique index name and SQL error 2601/2627, not on a
  bare "duplicate anywhere" catch.
- [x] **B4 — Billing: streaming consumption aggregation**
  `IEnergySnapshotReader.StreamRangeAsync` + `EnergySnapshotReader`, consumed with
  `await foreach` in `BillingService`; memory is bounded regardless of range size.
- [x] **B5 — Silence alarm based on last measurement**
  `DeviceSilencePolicy` / `DeviceSilenceMonitor` use `Devices.LastMeasurementAt`
  (schema v4 with backfill); the message says when the device is only sending heartbeats.
- [x] **B6 — Outage buffer: device accumulation + server merge**
  `phase_combiner.h` exposes one-shot window completion; `energy_monitor.ino` accumulates
  completed windows while the server is unreachable, attaches them on the catch-up publish,
  and clears them on confirmation. `IngestionController.MergeOutagePeaks` folds the buffered
  peaks into the gap rows and answers `outageAccepted`.
- [x] **B7 — Panel liveness + phase-independent temperature**
  `DeviceLiveStatePolicy` measures liveness from the newest contact (`LastSeenAt` or a
  snapshot, whichever is newer) instead of "a snapshot exists", so a heartbeat-only meter is
  no longer called offline while the footer says "16 seconds ago". Temperature is written to
  `Devices.LastTemperatureC/LastTemperatureAt` (schema v5 with backfill) on every accepted
  publish, independently of the phase connection state, and surfaces as
  `DashboardDataDto.AmbientTemperature`. The client keeps `deviceOnline` (status/banner)
  separate from `isOnline` (electrical gauges that need a snapshot).

## C. Performance / data

- [x] **C1 — Merge prev/latest query + cache device config per publish**
  Ingestion reads the newest snapshot once and reuses it as both duplicate guard and delta
  base; `DeviceConfigCache` keeps a detached snapshot for 60 s and both config write
  endpoints invalidate it, so a saved threshold applies to the very next publish.
- [x] **C2 — `PersianTimestamp` width + covering index**
  Schema v2 narrows the column to `nvarchar(32)` (no `nvarchar(max)` index penalty);
  schema v3 adds `IX_EnergySnapshots_Device_Range` with the voltage/current/power/PF
  columns included, covering the report and demand queries.
- [x] **C3 — Versioned schema upgrade runner**
  `EnergyMonitor/Data/SchemaUpgradeRunner.cs` + `dbo.SchemaVersions`: the idempotent baseline
  stays, every new change is a numbered, recorded step (v2–v5), failures are logged and
  retried, and the current version is printed at startup and exposed by `/health`.
  Each step is executed as a list of separate batches: SQL Server compiles a batch as a unit,
  so `ALTER TABLE … ADD` and the first `UPDATE` that reads the new column must not share one.
  Steps 2, 4 and 5 originally violated that and silently failed in production, leaving
  `Devices` without the new columns and every `/api/v2/devices*` call at 500. Step 2 also has
  to drop the column's `DEFAULT` constraint (looked up by name) before `ALTER COLUMN` and put
  it back afterwards. The live database is now at v5, and a read-only post-check logs
  `LogCritical` when the schema is behind the code.

## D. Operations

- [x] **D1 — Rolling file log + `/health` + ingestion metrics**
  `EnergyMonitor/Logging/FileLoggerProvider.cs` (daily files, retention), `/health` with
  database/schema/secrets/ingestion blocks, and `IngestionMetrics` counters exposed there.
- [x] **D2 — Tests, build, publish, firmware build**
  235 tests pass; `dotnet build` clean (pre-existing warnings only); Release publish and the
  publish archive are produced under `deploy/`; firmware builds with arduino-cli
  (`min_spiffs`, ~1.40 MB / 71 %, RAM 19 %). The `.sha256` sidecar is generated next to the
  image. Firmware 9.11 fixes the misleading cumulative `NVS write failures` log line
  (consecutive counter, recovery line, 15 s retry) and keeps the server-only reset in
  lock-step with the meter; 9.10 fixes the alarm NVS-write storm and hardens the HTTP
  server and the dashboard timers (B1d), stores the device-measured S/Q/PF as the single
  source of truth, wires peak current/power into the payload, and adds the total
  day/month/year consumption card. Firmware 9.9 stops overwriting the measured PF with
  `P/(V·I)` and adds the raw
  PZEM view (B1c); 9.8 keeps the published energy counter monotonic across a power cut (the
  PZEM Wh registers are lost with the board's supply, so the state is now saved every
  2 minutes and a meter reset only rebases the raw baseline), and 9.7 fixes the device Log
  tab (fills the page, newest line at the bottom, no inner scrollbar), trims the device log
  buffer to 40 lines, and replaces the NTC topology switch plus resistance-gain calibration
  with a build-time divider constant (`NTC_SENSOR_TO_VCC 1` in `global.h`) and a single
  temperature offset. The switch had never been saved: its markup was a `<div>` so the
  slider could not toggle the input, and once that was fixed the 5 s poll repainted the
  checkbox from the stored value. The device therefore kept the wrong (NTC-to-GND) formula,
  which is why warming the sensor lowered the reading.

## Operator actions (not code)

- [ ] Rotate the SQL password, `Jwt:SecretKey`, `Integrity:AnchorSigningKey`, and
  `Ingestion:EnrollmentSecret` — in that order, enrolment last (`docs/secrets-rotation.md`).
- [ ] Restrict the DB port (1453) to the web server's IP at the host firewall.
- [ ] Confirm the proxy forwards `X-Forwarded-Proto`, then set `Security:RequireHttps=true`.
- [ ] Flash firmware 9.11 over USB once (partition scheme `Minimal SPIFFS`) — afterwards
  OTA keeps the fleet current. Then, on the device page → Temperature, enter the
  reference
  thermometer reading to calibrate the NTC (stored in NVS, survives updates).
- [ ] Remove the old `appsettings.Production.json` from any published archive/shared folder.
