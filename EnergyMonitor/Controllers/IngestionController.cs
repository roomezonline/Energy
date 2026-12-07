using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Text.Json.Serialization;
using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers;

/// <summary>
/// Device ingestion endpoint.
///
/// Accuracy model (authoritative):
///   The device publishes the PZEM *cumulative* energy counter (EnergyA/B/C). The server
///   derives consumption as the difference between the current and the previous stored
///   snapshot. This makes retries idempotent (a re-sent payload carries the same cumulative
///   value, so its delta is zero) and removes all dependence on the firmware's volatile
///   "delta" field, which used to be re-sent on every failed HTTP attempt and therefore
///   inflated daily totals by multiples of the real consumption.
///
///   The firmware "delta" field is still accepted as a bootstrap/fallback path for devices
///   that do not yet report a usable cumulative counter.
///
///   Long gaps (outage / connectivity loss) are distributed across the *actual* elapsed
///   interval in Iran-local hour buckets, so a 3-day catch-up no longer lands entirely on
///   the day the device reconnects (the classic "60 kWh yesterday, 400 kWh today" spike).
/// </summary>
[ApiController]
[Route("api/ingestion")]
public class IngestionController : ControllerBase
{
    // Physical guard rails. A PZEM-004T phase measures at most ~23 kW (230 V x 100 A),
    // so 50 kWh per phase per hour is already ~2x the hardware maximum. Anything above
    // that over a known interval is a counter regression/calibration jump, not energy.
    private const decimal MaxKwhPerPhasePerHour = 50.0m;

    // PZEM-004T v3 energy register is a 32-bit Wh counter -> 4,294,967.295 kWh.
    private const decimal PzemEnergyMax = 4_294_967.0m;

    // Upper bound for inserted hourly buckets for a single catch-up (31 days).
    private const int MaxCatchUpBuckets = 24 * 31;

    // Per-publish (firmware fallback) sanity bound.
    private const decimal MaxDeltaPerPhasePerMessage = 5000.0m;

    private static readonly TimeZoneInfo IranTz =
        TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");

    // Serialises ingestion per device (striped, so memory stays bounded even for unknown
    // device ids posted to this unauthenticated endpoint). Without it, two concurrent
    // publishes could both read the same previous snapshot and count the same energy twice.
    //
    // 1024 stripes instead of 64: the stripe is keyed by device id, so two *different*
    // devices that happen to land on the same stripe wait for each other for no reason.
    // With 64 stripes and a few hundred meters that false contention became visible; 1024
    // costs ~40 KB and makes it negligible while still bounding memory.
    private static readonly SemaphoreSlim[] DeviceGates =
        Enumerable.Range(0, 1024).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GateFor(string deviceId)
        => DeviceGates[(uint)StringComparer.Ordinal.GetHashCode(deviceId) % (uint)DeviceGates.Length];

    private readonly AppDbContext _db;
    private readonly ILogger<IngestionController> _log;
    private readonly AlarmService _alarmService;
    private readonly DeviceAuthService _deviceAuth;
    private readonly FirmwareService _firmware;
    private readonly DeviceRateLimiter _rateLimiter;
    private readonly DeviceConfigCache _configCache;
    private readonly IngestionMetrics _metrics;

    // Per-publish console/log output. Both were unconditional, which is fine for one bench
    // meter and a bottleneck for a fleet: at 500 meters x 4 publishes/min that is ~33
    // coloured Console writes and ~33 log lines per second, and Console is a process-wide
    // lock. Off by default; the counters at /health answer "is the fleet reporting?".
    private readonly bool _consoleEcho;
    private readonly bool _logEachPublish;

    // Cross-instance ingestion lock (SQL Server sp_getapplock on a dedicated connection).
    // Required when two app instances share the database; unnecessary for the normal
    // single-instance deployment, where it costs one extra pooled connection per publish.
    private readonly bool _crossInstanceLock;
    private readonly int _lockTimeoutMs;

    // A gap at least this long is treated as "the server did not see this period live".
    // The normal cadence is 15 s, so 5 min tolerates a few failed retries while still
    // catching every real outage without filling the card with 30-second blips.
    private readonly TimeSpan _backfillGap;

    public IngestionController(AppDbContext db, ILogger<IngestionController> log, AlarmService alarmService,
        DeviceAuthService deviceAuth, FirmwareService firmware, DeviceRateLimiter rateLimiter,
        DeviceConfigCache configCache, IngestionMetrics metrics, IConfiguration config)
    {
        _db = db;
        _log = log;
        _alarmService = alarmService;
        _deviceAuth = deviceAuth;
        _firmware = firmware;
        _rateLimiter = rateLimiter;
        _configCache = configCache;
        _metrics = metrics;
        _consoleEcho = config.GetValue("Ingestion:ConsoleEcho", false);
        _logEachPublish = config.GetValue("Ingestion:LogEachPublish", false);
        _crossInstanceLock = config.GetValue("Ingestion:CrossInstanceLock", true);
        _lockTimeoutMs = Math.Clamp(config.GetValue("Ingestion:LockTimeoutSeconds", 5), 1, 60) * 1000;
        _backfillGap = TimeSpan.FromSeconds(
            Math.Clamp(config.GetValue("Ingestion:BackfillGapSeconds", 300), 60, 86_400));
    }

    [HttpPost("publish")]
    public async Task<IActionResult> Publish([FromBody] EnergyDataDto data)
    {
        if (data is null) return BadRequest(new { error = "Empty payload" });
        if (string.IsNullOrWhiteSpace(data.DeviceId)) return BadRequest(new { error = "DeviceId is required" });
        if (data.DeviceId.Length > 100) return BadRequest(new { error = "DeviceId is too long" });

        // Authenticate before anything is written. Unknown devices and devices with a
        // provisioned key must prove their identity; otherwise anyone could inject
        // consumption that later becomes a bill.
        var auth = await _deviceAuth.AuthenticateAsync(
            data.DeviceId, ExtractApiKey(), data.Mac, enrollToken: null, HttpContext.RequestAborted);
        if (!auth.Allowed)
        {
            _log.LogWarning("Ingestion rejected for {Device}: {Code}", data.DeviceId, auth.ErrorCode);
            _metrics.Rejected(data.DeviceId, auth.ErrorCode);
            return StatusCode(StatusCodes.Status401Unauthorized, new
            {
                error = "Device is not authorized to publish",
                code = auth.ErrorCode,
                serverTime = DateTime.UtcNow.ToString("o")
            });
        }

        // A payload with no phase object at all is not a heartbeat: it carries no reading
        // and must not become a stored 0 W / 0 kWh sample. Heartbeats always name their
        // phases (with connected=false) so the panel and the silence monitor stay honest.
        if (data.PhaseA is null && data.PhaseB is null && data.PhaseC is null)
        {
            _log.LogWarning("Ingestion rejected for {Device}: payload has no phase data", data.DeviceId);
            _metrics.Rejected(data.DeviceId, "no_phases");
            return BadRequest(new
            {
                error = "No phase data in payload",
                code = "no_phases",
                serverTime = DateTime.UtcNow.ToString("o")
            });
        }

        // Per-device budget (60/min vs. the 4/min real cadence). Applied after
        // authentication so the limiter only ever holds known device ids. A rejected
        // publish is answered exactly like a busy device: the retry carries the same
        // cumulative counter, so nothing is counted twice.
        if (!_rateLimiter.TryAcquire(data.DeviceId))
        {
            _log.LogWarning("Ingestion rate limit hit for {Device}", data.DeviceId);
            _metrics.Busy(data.DeviceId);
            HttpContext.Response.Headers.RetryAfter = "15";
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                error = "Busy",
                code = "rate_limited",
                retryAfterSeconds = 15
            });
        }

        // First enrolment step: this publish issued a pending key (returned in the body).
        // Record only the diagnostic sample; no snapshot or consumption row is written
        // until a SuperAdmin approves (quarantine is enforced below).
        bool quarantined = auth.AwaitingApproval;

        var gate = GateFor(data.DeviceId);
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(20)))
        {
            // Another publish for this device is still being processed. Ask the device to
            // retry (it re-sends the same cumulative counter, so a retry cannot double count).
            _log.LogWarning("Ingestion busy for {Device}; returning 503", data.DeviceId);
            return StatusCode(503, new { error = "Busy", retryAfterSeconds = 3 });
        }

        // Cross-process mutex: the in-process semaphore above protects one server
        // instance only. Two instances sharing this database could both read the same
        // previous snapshot and count the same energy twice. A session-scoped SQL Server
        // application lock serializes ingestion for this device across all instances.
        var (dbLock, dbBusy) = await AcquireDbLockAsync(data.DeviceId, HttpContext.RequestAborted);
        if (dbBusy)
        {
            gate.Release();
            _log.LogWarning("Ingestion DB lock busy for {Device}; returning 503", data.DeviceId);
            return StatusCode(503, new { error = "Busy", retryAfterSeconds = 3 });
        }

        try
        {
            var now = DateTime.UtcNow;
            var timestamp = NormalizeTimestamp(data.Timestamp, now, data.DeviceId);

            var m = Measurements.From(data);

            var cfgLookup = await _configCache.GetAsync(_db, data.DeviceId, now, HttpContext.RequestAborted);
            var cfg = cfgLookup.Config;
            bool cfgIsNew = !cfgLookup.Existed;
            if (cfgIsNew)
            {
                // A device without a config row gets no thresholds in the publish response,
                // and EvaluateConditions would throw (silently killing every alarm). Create
                // the default row on first contact; the per-device gate plus the SQL applock
                // acquired above serialise this, so it cannot race into a duplicate.
                _db.DeviceConfigs.Add(cfg);
            }
            bool savingEnabled = cfg.IsSavingEnabled;
            // A meter can be alive with no sensor link: powered over USB while the PZEMs
            // are still being wired, or a phase reader that stopped answering. That
            // publish is a heartbeat, not a measurement — writing a 0 W / 0 kWh snapshot
            // for it would look like "no load" in reports and bills, i.e. fabricated data.
            // Liveness (LastSeenAt + phase flags) is still recorded below, so the panel
            // keeps showing the device as online and remote commands still flow.
            bool anyPhaseConnected = m.PhaseAConnected || m.PhaseBConnected || m.PhaseCConnected;
            // The NTC is wired to the ESP32, not to a PZEM, so its reading stays valid
            // when the meter is powered over USB and no phase is connected. Keeping it
            // only in a snapshot (which a phase-less publish never writes) is why the
            // panel showed "—" while the device page showed a real temperature.
            // -127 is the firmware's "sensor missing" sentinel; anything outside the
            // physical window is not a measurement and must not replace the last value.
            bool tempValid = double.IsFinite(data.Temperature)
                             && data.Temperature > -50 && data.Temperature < 150;
            // Pending enrolment: the device is authentic but not approved. Nothing it
            // sends may reach the billing chain, so all persistence below is skipped.
            bool persisting = savingEnabled && !quarantined && anyPhaseConnected;

            var device = auth.Device;
            DateTime? prevLastSeen = device?.LastSeenAt;

            // Calibration ack. The meter echoes the revision it is actually applying, so a
            // "applied" state is evidence, not an assumption: the panel can show a green
            // tick only after the device has confirmed it. The transition is recorded once.
            if (device is not null && device.CalRevision > 0)
            {
                if (data.CalibrationRevision == device.CalRevision)
                {
                    if (device.CalAppliedRevision != device.CalRevision)
                    {
                        device.CalAppliedRevision = device.CalRevision;
                        device.CalAppliedAt = now;
                        _log.LogInformation(
                            "Calibration rev {Rev} confirmed by {Device}", device.CalRevision, data.DeviceId);
                    }
                }
                else if (data.CalibrationRevision <= 0 && device.CalAppliedRevision is not null)
                {
                    // The meter no longer reports this revision: NVS was wiped, the board was
                    // swapped, or the factors were edited on the device page. Stop claiming
                    // "applied" — the next publish re-sends the set and the meter re-acks.
                    device.CalAppliedRevision = null;
                    device.CalAppliedAt = null;
                    _log.LogWarning(
                        "Calibration rev {Rev} no longer reported by {Device}; marked not applied",
                        device.CalRevision, data.DeviceId);
                }
            }

            // Alarm revision ack. Same evidence-based rule as calibration: the panel may
            // only claim "applied" after the meter echoes the revision it is really using.
            if (device is not null && cfg is not null && cfg.AlarmRevision > 0)
            {
                if (data.AlarmRevision == cfg.AlarmRevision)
                {
                    if (device.AlarmAppliedRevision != cfg.AlarmRevision)
                    {
                        device.AlarmAppliedRevision = cfg.AlarmRevision;
                        device.AlarmAppliedAt = now;
                        _log.LogInformation(
                            "Alarm rev {Rev} confirmed by {Device}", cfg.AlarmRevision, data.DeviceId);
                    }
                }
                else if (data.AlarmRevision <= 0 && device.AlarmAppliedRevision is not null)
                {
                    // NVS wiped / board swapped: stop claiming "applied" and let the next
                    // publish re-send the whole rule set.
                    device.AlarmAppliedRevision = null;
                    device.AlarmAppliedAt = null;
                    _log.LogWarning(
                        "Alarm rev {Rev} no longer reported by {Device}; marked not applied",
                        cfg.AlarmRevision, data.DeviceId);
                }
            }

            // Clear epoch ack: a device that has seen the newest epoch has wiped its local
            // alarm history, so the server can record that the reset really happened.
            if (device is not null
                && data.AlarmClearRevision >= device.AlarmClearEpoch
                && device.AlarmClearApplied != device.AlarmClearEpoch)
            {
                device.AlarmClearApplied = device.AlarmClearEpoch;
            }

            // --- Server-only reset window -------------------------------------------------
            // /reset-data already deleted this device's history and armed ResetPending. The
            // meter has not zeroed its own counters yet (it does that only when it receives
            // resetData:true and acks), so everything it reports now still belongs to the
            // previous period. Persisting it would drop a pre-reset delta into the fresh
            // period, and the two sides would no longer start from the same instant.
            //   * armed, not acked  -> heartbeat only (liveness still recorded below);
            //   * the ack publish   -> becomes the NEW BASELINE: snapshot yes, consumption no.
            // That is what makes "server data and Arduino counters zeroed together" true.
            bool resetArmed = device is not null && device.ResetPending;
            bool resetAck = resetArmed && data.ResetAck;
            // A handshake that never completes (meter unplugged, or it could not read the
            // command) must not silence a meter forever: after 15 minutes persistence
            // resumes so no real consumption is lost, while resetData keeps being sent
            // until the device acknowledges.
            bool resetStale = resetArmed && device!.ResetRequestedAt.HasValue
                              && now - device.ResetRequestedAt.Value > TimeSpan.FromMinutes(15);
            if (resetStale)
            {
                _log.LogWarning(
                    "Reset for {Device} still unacknowledged after {Minutes:F0} min; resuming persistence",
                    data.DeviceId, (now - device!.ResetRequestedAt!.Value).TotalMinutes);
            }
            if (resetArmed && !resetAck && !resetStale) persisting = false;

            if (device is not null && device.ResetPending && data.ResetAck)
            {
                _log.LogInformation("Device {Device} confirmed data reset (ack) - clearing pending flag", data.DeviceId);
                device.ResetPending = false;
                device.ResetRequestedAt = null;
            }

            Center? center = null;
            if (device is not null)
            {
                if (!device.LastSeenAt.HasValue || timestamp > device.LastSeenAt.Value)
                    device.LastSeenAt = timestamp;

                // Only a real measurement advances this; a heartbeat must not hide dead
                // sensors from the silence alarm.
                if (anyPhaseConnected && !quarantined &&
                    (!device.LastMeasurementAt.HasValue || timestamp > device.LastMeasurementAt.Value))
                    device.LastMeasurementAt = timestamp;

                // Temperature is independent of the phase connection state. Persist it on
                // every accepted publish so the live panel can show it even when no
                // snapshot is written; the freshness check in the dashboard keeps a stale
                // value from being presented as current.
                if (tempValid && !quarantined)
                {
                    device.LastTemperatureC = m.Temperature;
                    device.LastTemperatureAt = timestamp;
                }

                device.PhaseAConnected = m.PhaseAConnected;
                device.PhaseBConnected = m.PhaseBConnected;
                device.PhaseCConnected = m.PhaseCConnected;

                center = await _db.Centers.FirstOrDefaultAsync(c => c.Id == device.CenterId);
            }

            // Firmware OTA handshake: record the version the meter just reported, settle
            // the job it was working on, and pick up the next command (if any) for the
            // response. Quarantined metres are skipped — an unapproved device must not
            // be flashed before somebody has confirmed it is genuine.
            //
            // Never let this break telemetry: a firmware problem (e.g. the release tables
            // not being available yet on a fresh database) must degrade to "no command",
            // not to a rejected publish.
            FirmwareCommand? firmwareCommand = null;
            if (device is not null && !quarantined)
            {
                try
                {
                    firmwareCommand = await _firmware.ApplyDeviceReportAsync(
                        device, data.FirmwareVersion, data.HardwareTag, data.OtaJobId, data.OtaStatus, data.OtaError,
                        now, HttpContext.RequestAborted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Firmware handshake failed for {Device}; continuing without OTA", data.DeviceId);
                    firmwareCommand = null;
                }
            }

            // Refresh (or create) the enrolment record: this is what the SuperAdmin sees
            // when deciding whether the meter is genuine and correctly wired.
            if (quarantined)
            {
                var enrollment = auth.EnrollmentRequest
                    ?? await _db.DeviceEnrollmentRequests
                        .FirstOrDefaultAsync(r => r.DeviceId == data.DeviceId);
                if (enrollment is null)
                {
                    enrollment = new DeviceEnrollmentRequest
                    {
                        DeviceId = data.DeviceId,
                        MacAddress = device?.MacAddress,
                        RequestedAt = now,
                        Status = EnrollmentStatus.Pending
                    };
                    _db.DeviceEnrollmentRequests.Add(enrollment);
                }

                var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
                if (string.IsNullOrWhiteSpace(enrollment.RequestedIp)) enrollment.RequestedIp = ip;
                enrollment.LastIp = ip;
                enrollment.LastSeenAt = now;
                enrollment.PublishCount++;
                enrollment.VoltageA = (double)m.VoltageA;
                enrollment.CurrentA = (double)m.CurrentA;
                enrollment.PowerA = (double)m.PowerA;
                enrollment.VoltageB = (double)m.VoltageB;
                enrollment.CurrentB = (double)m.CurrentB;
                enrollment.PowerB = (double)m.PowerB;
                enrollment.VoltageC = (double)m.VoltageC;
                enrollment.CurrentC = (double)m.CurrentC;
                enrollment.PowerC = (double)m.PowerC;
                enrollment.Frequency = (double)m.Frequency;
                enrollment.Temperature = (double)m.Temperature;
                enrollment.TotalPower = (double)m.TotalPower;
            }

            bool outageMerged = false;
            if (persisting)
            {
                // Reject stale / duplicate payloads. A retry that reaches us after the first
                // attempt was persisted must never be counted twice. Because the retry carries
                // the same cumulative counter, keeping only monotonic timestamps is safe.
                // One round trip instead of three: the newest stored row is both the
                // duplicate/stale guard and — because an accepted payload must be newer than
                // it — the previous snapshot the delta is derived from.
                var latest = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => s.DeviceId == data.DeviceId)
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => new PreviousSnapshot(s.Timestamp, s.EnergyA, s.EnergyB, s.EnergyC, s.RecordHash))
                    .FirstOrDefaultAsync();

                if (latest is not null && timestamp <= latest.Timestamp)
                {
                    _log.LogWarning(
                        "Ingestion duplicate/out-of-order skipped: {Device} ts={Ts:o} latest={Latest:o}",
                        data.DeviceId, timestamp, latest.Timestamp);

                    _metrics.Duplicate(data.DeviceId);
                    await _db.SaveChangesAsync();
                    if (cfgIsNew) _configCache.Set(cfg);
                    // A duplicate publish still carries the local clear request; process it
                    // before the early return so the meter gets its alarmClearAck.
                    if (data.AlarmClearRequest)
                        await ProcessDeviceAlarmClearAsync(device, data.DeviceId, HttpContext.RequestAborted);
                    return Ok(await BuildResponseAsync(data, device, cfg, m, savingEnabled: !quarantined,
                        duplicate: true, auth.IssuedApiKey, quarantined, firmwareCommand));
                }

                var prev = latest;

                // The ack publish is the first reading of the fresh period. It is stored as
                // the baseline snapshot, but it must not create a consumption row: its
                // "delta" is whatever the device had accumulated before the reset, and
                // billing it would credit the new period with the old one's energy.
                var deltas = resetAck
                    ? new DeltaSet(0, 0, 0, Cumulative: true, null)
                    : ResolveDeltas(prev, m, timestamp, prevLastSeen, cfg, data.DeviceId);

                var persianTs = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(timestamp);

                var snap = new EnergySnapshot
                {
                    DeviceId = data.DeviceId,
                    Timestamp = timestamp,
                    PersianTimestamp = persianTs,
                    VoltageA = m.VoltageA,
                    CurrentA = m.CurrentA,
                    PowerA = m.PowerA,
                    ApparentA = m.ApparentA,
                    ReactiveA = m.ReactiveA,
                    PfA = m.PfA,
                    EnergyA = m.EnergyA,
                    VoltageB = m.VoltageB,
                    CurrentB = m.CurrentB,
                    PowerB = m.PowerB,
                    ApparentB = m.ApparentB,
                    ReactiveB = m.ReactiveB,
                    PfB = m.PfB,
                    EnergyB = m.EnergyB,
                    VoltageC = m.VoltageC,
                    CurrentC = m.CurrentC,
                    PowerC = m.PowerC,
                    ApparentC = m.ApparentC,
                    ReactiveC = m.ReactiveC,
                    PfC = m.PfC,
                    EnergyC = m.EnergyC,
                    Frequency = m.Frequency,
                    Temperature = m.Temperature,
                    TotalPower = m.TotalPower,
                    ApparentTotal = m.ApparentTotal,
                    ReactiveTotal = m.ReactiveTotal,
                    PfTotal = m.PfTotal
                };

                // Tamper-evident chain: commit to this row's values AND the previous row's
                // hash before writing. Because the values hashed are exactly the values
                // persisted (same column scales), recomputing the hash from a later SELECT
                // reproduces it; any edit/delete/insert then shows up as a chain break.
                var chainNode = new SnapshotChainNode
                {
                    DeviceId = snap.DeviceId,
                    TimestampTicks = snap.Timestamp.Ticks,
                    VoltageA = snap.VoltageA,
                    CurrentA = snap.CurrentA,
                    PowerA = snap.PowerA,
                    PfA = snap.PfA,
                    EnergyA = snap.EnergyA,
                    VoltageB = snap.VoltageB,
                    CurrentB = snap.CurrentB,
                    PowerB = snap.PowerB,
                    PfB = snap.PfB,
                    EnergyB = snap.EnergyB,
                    VoltageC = snap.VoltageC,
                    CurrentC = snap.CurrentC,
                    PowerC = snap.PowerC,
                    PfC = snap.PfC,
                    EnergyC = snap.EnergyC,
                    Frequency = snap.Frequency,
                    Temperature = snap.Temperature,
                    TotalPower = snap.TotalPower,
                    PrevHash = prev?.RecordHash
                };
                snap.PrevHash = chainNode.PrevHash;
                snap.RecordHash = SnapshotChainEngine.ComputeRecordHash(chainNode);

                _db.EnergySnapshots.Add(snap);

                var consumptionRows = AddConsumptionRows(data.DeviceId, timestamp, prev, deltas, m, persianTs);
                outageMerged = MergeOutagePeaks(data.Outage, consumptionRows, timestamp, data.DeviceId);
            }

            // Persist measurements first; alarms are a separate concern and must never
            // be committed before the data they describe (and never fail ingestion).
            await _db.SaveChangesAsync();

            _metrics.Accepted(data.DeviceId, persisting);
            if (outageMerged) _metrics.OutageMerged();
            if (cfgIsNew) _configCache.Set(cfg);

            // The energy data is committed, so the cross-process critical section is over.
            // Release it now instead of at the end of the request: alarm processing can be
            // slow, and holding the lock would make the next publish of this device wait
            // (and possibly return 503) for no integrity benefit.
            if (dbLock is not null)
            {
                try { await dbLock.DisposeAsync(); } catch { }
                dbLock = null;
            }

            if (!quarantined && cfg is not null && center is not null)
            {
                try
                {
                    await _alarmService.ProcessAlarms(cfg, data, center.Id, device?.DeviceId, device?.PhaseCount ?? 3);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Alarm processing failed for {Device} (ingestion data already saved)", data.DeviceId);
                }
            }

            // A clear pressed on the meter's own page. Done after ProcessAlarms so the
            // clear wins over alarms raised by this reading; an active fault re-raises on
            // the next publish. The response carries the new epoch and the ack.
            if (data.AlarmClearRequest)
                await ProcessDeviceAlarmClearAsync(device, data.DeviceId, HttpContext.RequestAborted);

            WriteConsoleLine(data.DeviceId, m, persisting);

            return Ok(await BuildResponseAsync(data, device, cfg, m, persisting, duplicate: false,
                auth.IssuedApiKey, quarantined, firmwareCommand));
        }
        catch (DbUpdateException ex) when (IsDuplicateKey(ex))
        {
            // Concurrent publish for the same (DeviceId, Timestamp). The other request owns
            // the row; treating this as success prevents an endless device retry loop.
            _log.LogWarning(ex, "Ingestion duplicate key race for {Device} at {Ts:o}", data.DeviceId, data.Timestamp);
            _metrics.Duplicate(data.DeviceId);
            return Ok(new
            {
                ok = true,
                apiKey = auth.IssuedApiKey,
                device = data.DeviceId,
                duplicate = true,
                outageAccepted = data.Outage is not null,
                serverTime = DateTime.UtcNow.ToString("o")
            });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ingestion failed for {Device}", data.DeviceId);
            return StatusCode(500, new { error = "Internal server error" });
        }
        finally
        {
            if (dbLock is not null)
            {
                // Closing the dedicated connection releases the session application lock.
                try { await dbLock.DisposeAsync(); } catch { }
            }
            gate.Release();
        }
    }

    // -------------------------------------------------------------------------------
    //  Timestamp handling
    // -------------------------------------------------------------------------------

    /// <summary>
    /// Serializes ingestion for one device across every server instance sharing this
    /// database. Returns a dedicated open connection that holds a session-scoped
    /// application lock; disposing it releases the lock.
    /// </summary>
    private async Task<(SqlConnection? Lock, bool Busy)> AcquireDbLockAsync(string deviceId, CancellationToken ct)
    {
        if (!_crossInstanceLock) return (null, false);
        if (!_db.Database.IsSqlServer()) return (null, false);

        SqlConnection? conn = null;
        try
        {
            conn = new SqlConnection(_db.Database.GetConnectionString());
            await conn.OpenAsync(ct);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "sp_getapplock";
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.Parameters.AddWithValue("@Resource", "ingestion:" + deviceId);
            cmd.Parameters.AddWithValue("@LockMode", "Exclusive");
            cmd.Parameters.AddWithValue("@LockOwner", "Session");
            cmd.Parameters.AddWithValue("@LockTimeout", _lockTimeoutMs);

            var returnCode = cmd.Parameters.Add("@rc", SqlDbType.Int);
            returnCode.Direction = ParameterDirection.ReturnValue;

            await cmd.ExecuteNonQueryAsync(ct);
            var code = returnCode.Value is int value ? value : -999;

            if (code >= 0) return (conn, false);

            await conn.DisposeAsync();
            conn = null;

            // -1 timeout, -2 canceled, -3 deadlock victim: another instance is writing
            // this device. The device retries; its cumulative counter makes that safe.
            if (code is -1 or -2 or -3) return (null, true);

            _log.LogWarning(
                "DB ingestion lock error for {Device}: rc={Code}; falling back to in-process guard",
                deviceId, code);
            return (null, false);
        }
        catch (Exception ex)
        {
            // A missing permission must not stop metering; the in-process gate still
            // protects a single instance and the risk is visible in the log.
            _log.LogWarning(ex, "DB ingestion lock unavailable for {Device}; single-instance guard only", deviceId);
            if (conn is not null)
            {
                try { await conn.DisposeAsync(); } catch { }
            }
            return (null, false);
        }
    }

    private string? ExtractApiKey()
    {
        if (Request.Headers.TryGetValue("X-Api-Key", out var header))
        {
            var value = header.ToString().Trim();
            if (value.Length > 0) return value;
        }

        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return authorization["Bearer ".Length..].Trim();

        return null;
    }

    private DateTime NormalizeTimestamp(DateTime ts, DateTime now, string deviceId)
    {
        if (ts.Kind == DateTimeKind.Local)
            ts = ts.ToUniversalTime();
        else if (ts.Kind == DateTimeKind.Unspecified)
            ts = DateTime.SpecifyKind(ts, DateTimeKind.Utc);

        // A device clock that runs fast must never place consumption in the future:
        // future rows corrupt "today/this hour" totals and the billing coverage window.
        // The firmware disciplines its clock from the server on every publish, so a
        // genuine skew is at most the HTTP round-trip plus one interval (seconds).
        if (ts < now.AddDays(-1) || ts > now.AddMinutes(10))
        {
            _log.LogWarning("Ingestion: bad timestamp from {Device} ({Ts:o}), using server time", deviceId, ts);
            return now;
        }

        return ts;
    }

    // -------------------------------------------------------------------------------
    //  Delta resolution: cumulative (authoritative) or firmware fallback
    // -------------------------------------------------------------------------------

    private DeltaSet ResolveDeltas(PreviousSnapshot? prev, Measurements m, DateTime timestamp,
        DateTime? prevLastSeen, DeviceConfig? cfg, string deviceId)
    {
        bool cumulativeAvailable = prev is not null
            && (prev.EnergyA > 0 || prev.EnergyB > 0 || prev.EnergyC > 0)
            && (m.EnergyA > 0 || m.EnergyB > 0 || m.EnergyC > 0);

        if (cumulativeAvailable)
        {
            var gap = timestamp - prev!.Timestamp;
            if (gap < TimeSpan.Zero) gap = TimeSpan.Zero;

            decimal maxPerPhase = MaxPlausible(gap);

            decimal a = CumulativeDelta(prev.EnergyA, m.EnergyA, PzemEnergyMax);
            decimal b = CumulativeDelta(prev.EnergyB, m.EnergyB, PzemEnergyMax);
            decimal c = CumulativeDelta(prev.EnergyC, m.EnergyC, PzemEnergyMax);

            a = RejectImplausible(a, maxPerPhase, "A", deviceId, gap, prev.Timestamp, timestamp);
            b = RejectImplausible(b, maxPerPhase, "B", deviceId, gap, prev.Timestamp, timestamp);
            c = RejectImplausible(c, maxPerPhase, "C", deviceId, gap, prev.Timestamp, timestamp);

            return new DeltaSet(a, b, c, Cumulative: true, prev.Timestamp);
        }

        // Fallback: firmware-reported delta (bootstrap / legacy firmware).
        var fallbackGap = timestamp - (prevLastSeen ?? timestamp.AddMilliseconds(-(cfg?.PublishIntervalMs ?? 15000)));
        if (fallbackGap < TimeSpan.FromSeconds(1)) fallbackGap = TimeSpan.FromSeconds(15);
        decimal fallbackMax = MaxPlausible(fallbackGap);

        decimal fa = SanitizeFirmwareDelta((decimal)m.DeltaA, MaxDeltaPerPhasePerMessage, "A", deviceId);
        decimal fb = SanitizeFirmwareDelta((decimal)m.DeltaB, MaxDeltaPerPhasePerMessage, "B", deviceId);
        decimal fc = SanitizeFirmwareDelta((decimal)m.DeltaC, MaxDeltaPerPhasePerMessage, "C", deviceId);

        fa = RejectImplausible(fa, fallbackMax, "A", deviceId, fallbackGap, prevLastSeen, timestamp, firmware: true);
        fb = RejectImplausible(fb, fallbackMax, "B", deviceId, fallbackGap, prevLastSeen, timestamp, firmware: true);
        fc = RejectImplausible(fc, fallbackMax, "C", deviceId, fallbackGap, prevLastSeen, timestamp, firmware: true);

        return new DeltaSet(fa, fb, fc, Cumulative: false, prevLastSeen);
    }

    private static decimal CumulativeDelta(decimal previous, decimal current, decimal meterMax)
        => EnergyDeltaEngine.CumulativeDelta(previous, current, meterMax);

    private static decimal SanitizeFirmwareDelta(decimal delta, decimal max, string phase, string deviceId)
    {
        if (delta <= 0) return 0;
        return delta > max ? 0 : delta;
    }

    private static decimal MaxPlausible(TimeSpan gap)
        => EnergyDeltaEngine.MaxPlausible(gap, MaxKwhPerPhasePerHour);

    private decimal RejectImplausible(decimal delta, decimal max, string phase, string deviceId,
        TimeSpan gap, DateTime? from, DateTime? to, bool firmware = false)
    {
        if (delta <= 0) return 0;
        if (delta <= max) return delta;

        _log.LogWarning(
            "Ingestion: implausible {Kind} delta {Phase}={Delta:F3} kWh over {Gap:F2}h " +
            "({From:o} -> {To:o}) for {Device}; max plausible {Max:F3} kWh - rejected",
            firmware ? "firmware" : "cumulative", phase, delta, gap.TotalHours, from, to, deviceId, max);
        return 0;
    }

    // -------------------------------------------------------------------------------
    //  Consumption rows (single record, or hour-distributed catch-up)
    // -------------------------------------------------------------------------------

    /// <summary>
    /// Adds consumption rows and returns the ones added, so a reported outage can merge its
    /// peaks into the catch-up buckets. Energy is never taken from the outage block: the
    /// cumulative counter already accounts for it, and adding both would double the bill.
    /// </summary>
    private List<EnergyConsumption> AddConsumptionRows(string deviceId, DateTime timestamp, PreviousSnapshot? prev,
        DeltaSet d, Measurements m, string persianTs)
    {
        var added = new List<EnergyConsumption>();
        if (d.A <= 0 && d.B <= 0 && d.C <= 0) return added;

        var gap = prev is not null ? timestamp - prev.Timestamp : TimeSpan.Zero;
        if (gap < TimeSpan.Zero) gap = TimeSpan.Zero;

        // Did this publish cover a period the server never saw live? The cumulative
        // counter is authoritative, so the energy is real; the flag and the episode row
        // only tell the operator that it arrived late. A reset ack has zero deltas and
        // therefore never lands here.
        bool recovered = prev is not null && gap >= _backfillGap;
        if (recovered)
        {
            var from = d.GapStart ?? prev!.Timestamp;
            _db.EnergyBackfillEpisodes.Add(new EnergyBackfillEpisode
            {
                DeviceId = deviceId,
                FromUtc = from,
                ToUtc = timestamp,
                KWhA = d.A,
                KWhB = d.B,
                KWhC = d.C,
                DetectedAtUtc = DateTime.UtcNow,
                Source = d.Cumulative ? "cumulative" : "firmware"
            });
            _log.LogInformation(
                "Recovered data: {Device} {From:o} -> {To:o} ({Hours:F2}h), {KWh:F3} kWh",
                deviceId, from, timestamp, gap.TotalHours, d.A + d.B + d.C);
        }

        if (d.Cumulative && gap >= TimeSpan.FromHours(1))
        {
            var buckets = EnergyDeltaEngine.DistributeByHour(
                prev!.Timestamp, timestamp, d.A, d.B, d.C, IranTz, MaxCatchUpBuckets);
            _log.LogInformation(
                "Outage catch-up: {Device} gap={Hours:F2}h, {KWh:F3} kWh distributed over {Buckets} buckets",
                deviceId, gap.TotalHours, d.A + d.B + d.C, buckets.Count);

            foreach (var bucket in buckets)
            {
                var row = new EnergyConsumption
                {
                    DeviceId = deviceId,
                    Timestamp = bucket.Timestamp,
                    PersianTimestamp = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(bucket.Timestamp),
                    DeltaA = bucket.A,
                    DeltaB = bucket.B,
                    DeltaC = bucket.C,
                    IsBackfill = recovered
                };
                _db.EnergyConsumptions.Add(row);
                added.Add(row);
            }
            return added;
        }

        var single = new EnergyConsumption
        {
            DeviceId = deviceId,
            Timestamp = timestamp,
            PersianTimestamp = persianTs,
            DeltaA = d.A,
            PeakCurrentA = m.PeakCurrentA,
            PeakPowerA = m.PeakPowerA,
            DeltaB = d.B,
            PeakCurrentB = m.PeakCurrentB,
            PeakPowerB = m.PeakPowerB,
            DeltaC = d.C,
            PeakCurrentC = m.PeakCurrentC,
            PeakPowerC = m.PeakPowerC,
            IsBackfill = recovered
        };
        _db.EnergyConsumptions.Add(single);
        added.Add(single);
        return added;
    }

    /// <summary>
    /// Merges the peaks the device buffered while it could not reach the server into the
    /// rows written for that gap. Demand is billed from the peak power/current of each
    /// interval; without this, a blackout of several hours reports the demand of the single
    /// moment the connection returned, which under-counts the real peak.
    ///
    /// Returns true when a plausible outage block was applied.
    /// </summary>
    private bool MergeOutagePeaks(OutageDataDto? outage, IReadOnlyList<EnergyConsumption> rows,
        DateTime timestamp, string deviceId)
    {
        if (outage is null || rows.Count == 0) return false;

        // The start epoch is the device's clock. Reject anything outside the gap the server
        // just filled: a wrong clock must not write peaks into yesterday's rows.
        if (outage.Sd <= 0) return false;
        DateTime startUtc;
        try
        {
            startUtc = DateTimeOffset.FromUnixTimeSeconds(outage.Sd).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        var oldest = rows.Min(r => r.Timestamp);
        if (startUtc < oldest.AddDays(-1) || startUtc > timestamp.AddMinutes(10))
        {
            _log.LogWarning(
                "Ingestion: outage start {Start:o} is outside the catch-up window for {Device}; peaks ignored",
                startUtc, deviceId);
            return false;
        }

        // Same physical envelope used for live samples: a corrupt float must not become a
        // demand figure on a bill.
        static decimal Clamp(double value, decimal max)
            => double.IsFinite(value) && value > 0 && (decimal)value <= max ? (decimal)value : 0m;

        var a = (PeakCurrent: Clamp(outage.MaxA, 100_000), PeakPower: Clamp(outage.MwA, 200_000));
        var b = (PeakCurrent: Clamp(outage.MaxB, 100_000), PeakPower: Clamp(outage.MwB, 200_000));
        var c = (PeakCurrent: Clamp(outage.MaxC, 100_000), PeakPower: Clamp(outage.MwC, 200_000));

        if (a.PeakPower == 0 && b.PeakPower == 0 && c.PeakPower == 0 &&
            a.PeakCurrent == 0 && b.PeakCurrent == 0 && c.PeakCurrent == 0)
            return false;

        foreach (var row in rows)
        {
            if (a.PeakCurrent > row.PeakCurrentA) row.PeakCurrentA = a.PeakCurrent;
            if (a.PeakPower > row.PeakPowerA) row.PeakPowerA = a.PeakPower;
            if (b.PeakCurrent > row.PeakCurrentB) row.PeakCurrentB = b.PeakCurrent;
            if (b.PeakPower > row.PeakPowerB) row.PeakPowerB = b.PeakPower;
            if (c.PeakCurrent > row.PeakCurrentC) row.PeakCurrentC = c.PeakCurrent;
            if (c.PeakPower > row.PeakPowerC) row.PeakPowerC = c.PeakPower;
        }

        _log.LogInformation(
            "Ingestion: outage peaks merged into {Rows} row(s) for {Device} (start {Start:o})",
            rows.Count, deviceId, startUtc);
        return true;
    }

    // -------------------------------------------------------------------------------
    //  Responses / logging
    // -------------------------------------------------------------------------------

    private async Task<object> BuildResponseAsync(EnergyDataDto data, DeviceInfo? device, DeviceConfig? cfg,
        Measurements m, bool savingEnabled, bool duplicate, string? issuedApiKey = null,
        bool pendingApproval = false, FirmwareCommand? firmwareCommand = null, bool outageAccepted = false)
    {
        var utc = DateTime.UtcNow;

        // The .NET server is the only alarm engine. The meter evaluates no rule at all:
        // it renders these three counts on its RGB LED and on its local page, so the board
        // and the dashboard can never disagree. ProcessAlarms() has already run for this
        // reading, and a clear processed above is reflected too.
        var openAlarmCounts = await _db.AlarmLogs.AsNoTracking()
            .Where(a => a.DeviceId == data.DeviceId && !a.IsResolved)
            .GroupBy(a => a.Severity)
            .Select(g => new { Severity = g.Key, Count = g.Count() })
            .ToListAsync(HttpContext.RequestAborted);
        int alarmCritical = openAlarmCounts.FirstOrDefault(x => x.Severity == "Critical")?.Count ?? 0;
        int alarmWarning = openAlarmCounts.FirstOrDefault(x => x.Severity == "Warning")?.Count ?? 0;
        int alarmTotal = openAlarmCounts.Sum(x => x.Count);
        var nowIran = TimeZoneInfo.ConvertTimeFromUtc(utc, IranTz);

        // Push the factor set only until the meter confirms it. A device that already
        // reports this revision gets no payload, so the steady-state response stays small
        // (a 50k-meter fleet publishes ~3.3k times a second; 200 extra bytes each would be
        // a pointless 650 KB/s). A wiped/replaced board reports 0 and is restored at once.
        bool pushesCalibration = device is not null
            && device.CalRevision > 0
            && data.CalibrationRevision != device.CalRevision;

        // Alarm rules are pushed only until the meter echoes the current revision; the
        // epoch is always present (a few bytes) and the device acts only on a newer one.
        bool pushesAlarms = cfg is not null && data.AlarmRevision != cfg.AlarmRevision;

        return new
        {
            ok = true,
            // Only ever non-null on the single response that provisions the device.
            apiKey = issuedApiKey,
            // True while the key exists but no SuperAdmin has approved the meter: the
            // device is talking normally, but nothing is being stored or billed.
            pendingApproval,
            keyApproved = device?.ApiKeyApprovedAt is not null,
            device = data.DeviceId,
            power = m.TotalPower,
            energy = m.TotalEnergy,
            duplicate,
            // The outage block has been processed (applied or deliberately rejected):
            // the device may drop it instead of resending it on every publish.
            outageAccepted = outageAccepted || data.Outage is not null,
            savingEnabled,
            calibrated = device?.IsCalibrated ?? false,
            // Manual multiplicative calibration (per phase). The firmware applies these to
            // the raw PZEM registers before publishing, so every value the server stores is
            // already calibrated — there is no second, server-side factor to disagree with.
            cal = pushesCalibration ? new
            {
                // Keys match the firmware parser and the local page exactly. calRev is
                // what the device echoes back; calEnabled flips the whole set on/off.
                calRev = device!.CalRevision,
                calEnabled = device.CalEnabled,
                calVA = device.CalVA, calIA = device.CalIA, calPA = device.CalPA,
                calPfA = device.CalPfA, calEA = device.CalEA, calOA = device.CalOA,
                calVB = device.CalVB, calIB = device.CalIB, calPB = device.CalPB,
                calPfB = device.CalPfB, calEB = device.CalEB, calOB = device.CalOB,
                calVC = device.CalVC, calIC = device.CalIC, calPC = device.CalPC,
                calPfC = device.CalPfC, calEC = device.CalEC, calOC = device.CalOC
            } : null,
            resetData = device?.ResetPending ?? false,
            // Acknowledgement of a clear the meter requested from its own page. It is
            // sent only when the request arrived, so a meter can drop the queued flag.
            // 1/0 (not true/false): the firmware's flat integer scanner reads this field.
            alarmClearAck = data.AlarmClearRequest ? 1 : 0,
            // Alarm state, decided here and only here. Flat integer keys because the
            // firmware scans them without a JSON library; the device never evaluates.
            alarmTotal,
            alarmCritical,
            alarmWarning,
            // Firmware OTA. "reported" echoes what the server just recorded (so the local
            // web UI can show it); the command block appears only when there is work.
            firmware = new
            {
                reported = device?.FirmwareVersion,
                updatedAt = device?.FirmwareUpdatedAt,
                jobId = firmwareCommand?.JobId,
                target = firmwareCommand?.Version,
                url = firmwareCommand?.Url,
                sha256 = firmwareCommand?.Sha256,
                size = firmwareCommand?.SizeBytes ?? 0
            },
            serverTime = utc.ToString("o"),
            persianTime = JalaliDateTimeHelper.ToPersianDateTimeString(nowIran),
            phaseCount = device?.PhaseCount ?? 3,
            config = cfg is null ? null : new
            {
                publishIntervalMs = cfg.PublishIntervalMs,
                thresholds = new
                {
                    overVoltage = cfg.OverVoltageThreshold,
                    underVoltage = cfg.UnderVoltageThreshold,
                    overCurrent = cfg.OverCurrentThreshold,
                    phaseImbalance = cfg.PhaseImbalanceThreshold,
                    lowPF = cfg.LowPFThreshold,
                    freqMin = cfg.FreqMinThreshold,
                    freqMax = cfg.FreqMaxThreshold,
                    highPower = cfg.HighPowerThreshold,
                    temperatureThreshold = cfg.TemperatureThreshold,
                    // NTC trim for this meter's own sensor/divider. Server-owned and sent
                    // with every publish (a few bytes), so the device never needs a local
                    // calibration field.
                    tempOffsetC = cfg.TempOffsetC
                },
                // Alarm rule revision (echoed by the meter) and the server-side clear epoch.
                alarmRev = cfg.AlarmRevision,
                alarmClearRev = device?.AlarmClearEpoch ?? 0,
                // Sent only while the meter has not confirmed this revision. Keys are
                // deliberately distinct from the threshold names above so the firmware's
                // flat key scanner cannot read a threshold as an enable flag.
                alarmEnabled = pushesAlarms ? new
                {
                    alarmOverVoltage = cfg.AlarmOverVoltageEnabled ? 1 : 0,
                    alarmUnderVoltage = cfg.AlarmUnderVoltageEnabled ? 1 : 0,
                    alarmOverCurrent = cfg.AlarmOverCurrentEnabled ? 1 : 0,
                    alarmPhaseImbalance = cfg.AlarmPhaseImbalanceEnabled ? 1 : 0,
                    alarmLowPf = cfg.AlarmLowPfEnabled ? 1 : 0,
                    alarmFrequency = cfg.AlarmFrequencyEnabled ? 1 : 0,
                    alarmHighPower = cfg.AlarmHighPowerEnabled ? 1 : 0,
                    alarmTemperature = cfg.AlarmTemperatureEnabled ? 1 : 0,
                    alarmPhaseLoss = cfg.AlarmPhaseLossEnabled ? 1 : 0
                } : null
            }
        };
    }

    /// <summary>
    /// Handles a clear that was pressed on the meter's local page. The meter has already
    /// wiped its own history; this resolves the server's open alarms for that device and
    /// advances its clear epoch. The epoch is returned in the same publish response, so
    /// the meter confirms the reset and stops sending the request.
    ///
    /// Called after ProcessAlarms so the operator's clear wins over alarms raised by this
    /// same reading; if the fault is still active, the next publish re-raises it.
    /// </summary>
    private async Task ProcessDeviceAlarmClearAsync(DeviceInfo? device, string deviceId, CancellationToken ct)
    {
        var open = await _db.AlarmLogs
            .Where(a => a.DeviceId == deviceId && !a.IsResolved)
            .ToListAsync(ct);

        var clearedAt = DateTime.UtcNow;
        foreach (var alarm in open)
        {
            alarm.IsResolved = true;
            alarm.ResolvedAt = clearedAt;
        }

        if (device is not null)
        {
            device.AlarmClearEpoch = device.AlarmClearEpoch is < 0 or int.MaxValue
                ? 1
                : device.AlarmClearEpoch + 1;
        }

        await _db.SaveChangesAsync(ct);

        _log.LogInformation(
            "Alarm clear requested by {Device}: {Count} resolved, epoch {Epoch}",
            deviceId, open.Count, device?.AlarmClearEpoch ?? 0);
    }

    private void WriteConsoleLine(string deviceId, Measurements m, bool savingEnabled)
    {
        // Per-publish console/log output. Both used to be unconditional, which is fine for
        // one bench meter and a bottleneck for a fleet: 500 meters x 4 publishes/min is ~33
        // coloured Console writes (a process-wide lock) and ~33 log lines per second.
        // Off by default; the counters at /health answer "is the fleet reporting?".
        if (!_consoleEcho && !_logEachPublish) return;

        if (_consoleEcho)
        {
            try
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.Write($"  [{DateTime.Now:HH:mm:ss}] ");
                Console.ForegroundColor = savingEnabled ? ConsoleColor.Green : ConsoleColor.DarkYellow;
                Console.Write($"{(savingEnabled ? "*" : "-")} {deviceId} ");
                Console.ForegroundColor = ConsoleColor.Gray;
                Console.Write($"| {m.TotalPower:F1}W | {m.TotalEnergy:F2}kWh | {m.Frequency:F0}Hz");
                if (!savingEnabled) Console.Write("  [display only]");
                Console.WriteLine();
            }
            finally
            {
                Console.ResetColor();
            }
        }

        // Debug by default: the file logger only writes it when the level is raised, so a
        // large fleet does not turn every publish into a disk line. LogEachPublish=true
        // restores the old behaviour for a single-device investigation.
        if (_logEachPublish)
            _log.LogInformation("Ingested: {Device} | {Power:F2}W | {Energy:F2}kWh",
                deviceId, m.TotalPower, m.TotalEnergy);
        else
            _log.LogDebug("Ingested: {Device} | {Power:F2}W | {Energy:F2}kWh",
                deviceId, m.TotalPower, m.TotalEnergy);
    }

    /// <summary>
    /// Indexes whose uniqueness is an expected publish race: two attempts for the same
    /// (DeviceId, Timestamp) arriving at once. Any other unique violation is a real defect
    /// and must not be reported to the device as "ok, duplicate".
    /// </summary>
    private static readonly string[] ExpectedDuplicateIndexes =
    {
        "IX_EnergySnapshots_DeviceId_Timestamp",
        "IX_EnergyConsumptions_DeviceId_Timestamp"
    };

    private static bool IsDuplicateKey(DbUpdateException ex)
    {
        if (ex.InnerException is not SqlException sql) return false;
        // 2601 = duplicate key row in a unique index, 2627 = unique constraint violation.
        if (sql.Number is not (2601 or 2627)) return false;

        foreach (var name in ExpectedDuplicateIndexes)
        {
            if (sql.Message.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    // -------------------------------------------------------------------------------
    //  Small value types / sanitisation
    // -------------------------------------------------------------------------------

    private sealed record PreviousSnapshot(DateTime Timestamp, decimal EnergyA, decimal EnergyB, decimal EnergyC, string? RecordHash);

    private sealed record DeltaSet(decimal A, decimal B, decimal C, bool Cumulative, DateTime? GapStart);

    /// <summary>
    /// Validated, finite measurements. Anything outside the physical envelope of a PZEM-004T
    /// is discarded (zeroed) instead of being stored and later skewing alarms or billing.
    /// </summary>
    private sealed class Measurements
    {
        public decimal VoltageA, CurrentA, PowerA, PfA, EnergyA, DeltaA;
        public decimal VoltageB, CurrentB, PowerB, PfB, EnergyB, DeltaB;
        public decimal VoltageC, CurrentC, PowerC, PfC, EnergyC, DeltaC;
        // Stored exactly as the device measured them. The dashboard must never
        // rebuild these from V/I/P (that produced the fake PF / dual numbers).
        public decimal ApparentA, ReactiveA, ApparentB, ReactiveB, ApparentC, ReactiveC;
        public decimal ApparentTotal, ReactiveTotal, PfTotal;
        public decimal Frequency, Temperature;
        public decimal PeakCurrentA, PeakPowerA, PeakCurrentB, PeakPowerB, PeakCurrentC, PeakPowerC;

        public bool PhaseAConnected, PhaseBConnected, PhaseCConnected;

        public decimal TotalPower => PowerA + PowerB + PowerC;
        public decimal TotalEnergy => EnergyA + EnergyB + EnergyC;

        public static Measurements From(EnergyDataDto d)
        {
            var vA = Voltage(d.PhaseA?.Voltage);
            var iA = Current(d.PhaseA?.Current);
            var pA = Power(d.PhaseA?.Power);
            var vB = Voltage(d.PhaseB?.Voltage);
            var iB = Current(d.PhaseB?.Current);
            var pB = Power(d.PhaseB?.Power);
            var vC = Voltage(d.PhaseC?.Voltage);
            var iC = Current(d.PhaseC?.Current);
            var pC = Power(d.PhaseC?.Power);

            // Firmware 9.10+ sends S and Q. The fallback below exists only for
            // older firmware: it runs once at ingestion and is stored, so every
            // reader (dashboard, PDF, mobile) sees the same single number.
            var sA = Apparent(d.PhaseA?.Apparent, vA, iA);
            var sB = Apparent(d.PhaseB?.Apparent, vB, iB);
            var sC = Apparent(d.PhaseC?.Apparent, vC, iC);
            var qA = Reactive(d.PhaseA?.Reactive, sA, pA);
            var qB = Reactive(d.PhaseB?.Reactive, sB, pB);
            var qC = Reactive(d.PhaseC?.Reactive, sC, pC);

            var m = new Measurements
            {
                VoltageA = vA,
                CurrentA = iA,
                PowerA = pA,
                ApparentA = sA,
                ReactiveA = qA,
                PfA = Pf(d.PhaseA?.Pf),
                EnergyA = Energy(d.PhaseA?.Energy),
                DeltaA = Raw(d.PhaseA?.Delta ?? 0, 0, 1_000_000),

                VoltageB = vB,
                CurrentB = iB,
                PowerB = pB,
                ApparentB = sB,
                ReactiveB = qB,
                PfB = Pf(d.PhaseB?.Pf),
                EnergyB = Energy(d.PhaseB?.Energy),
                DeltaB = Raw(d.PhaseB?.Delta ?? 0, 0, 1_000_000),

                VoltageC = vC,
                CurrentC = iC,
                PowerC = pC,
                ApparentC = sC,
                ReactiveC = qC,
                PfC = Pf(d.PhaseC?.Pf),
                EnergyC = Energy(d.PhaseC?.Energy),
                DeltaC = Raw(d.PhaseC?.Delta ?? 0, 0, 1_000_000),

                Frequency = Raw(d.Frequency, 0, 100),
                Temperature = Raw(d.Temperature, -50, 150),

                PhaseAConnected = Connected(d.PhaseA),
                PhaseBConnected = Connected(d.PhaseB),
                PhaseCConnected = Connected(d.PhaseC),

                PeakCurrentA = Current(d.PhaseAWin?.MxA),
                PeakPowerA = Power(d.PhaseAWin?.MxW),
                PeakCurrentB = Current(d.PhaseBWin?.MxA),
                PeakPowerB = Power(d.PhaseBWin?.MxW),
                PeakCurrentC = Current(d.PhaseCWin?.MxA),
                PeakPowerC = Power(d.PhaseCWin?.MxW)
            };

            var tS = sA + sB + sC;
            var tQ = qA + qB + qC;
            var sentS = d.Total?.Apparent ?? 0;
            var sentQ = d.Total?.Reactive ?? 0;
            var sentPf = d.Total?.Pf ?? 0;
            m.ApparentTotal = sentS > 0 ? Raw(sentS, 0, 1_000_000) : tS;
            m.ReactiveTotal = sentQ > 0 ? Raw(sentQ, 0, 1_000_000) : tQ;
            m.PfTotal = sentPf > 0
                ? Raw(sentPf, 0, 1)
                : (tS > 0 ? Math.Clamp(m.TotalPower / tS, 0, 1) : 0);

            return m;
        }

        private static decimal Apparent(double? sent, decimal voltage, decimal current)
            => sent is > 0 ? Raw(sent.Value, 0, 1_000_000) : voltage * current;

        private static decimal Reactive(double? sent, decimal apparent, decimal power)
        {
            if (sent is > 0) return Raw(sent.Value, 0, 1_000_000);
            var q2 = apparent * apparent - power * power;
            return q2 > 0 ? (decimal)Math.Sqrt((double)q2) : 0;
        }

        private static decimal Raw(double value, decimal min, decimal max)
        {
            if (!double.IsFinite(value)) return 0;
            var v = (decimal)value;
            return v < min || v > max ? 0 : v;
        }

        /// <summary>
        /// A missing phase object means "not reported", never "connected". The old default
        /// of <c>true</c> turned an empty payload into a stored 0 W / 0 kWh measurement;
        /// when the flag is absent, a phase with no voltage is treated as disconnected.
        /// An explicit flag always wins (the firmware sends one).
        /// </summary>
        private static bool Connected(PhaseDataDto? phase)
            => phase is not null && (phase.Connected ?? phase.Voltage > 0);

        // PZEM-004T physical envelope (with margin for CT/calibration scaling).
        private static decimal Voltage(double? v) => Raw(v ?? 0, 0, 1000);
        private static decimal Current(double? v) => Raw(v ?? 0, 0, 100_000);
        private static decimal Power(double? v) => Raw(v ?? 0, 0, 200_000);
        private static decimal Pf(double? v) => Raw(v ?? 0, 0, 1);
        private static decimal Energy(double? v) => Raw(v ?? 0, 0, PzemEnergyMax);
    }
}

public class EnergyDataDto
{
    // -------------------------------------------------------------------------------
    public string DeviceId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public PhaseDataDto? PhaseA { get; set; }
    public PhaseDataDto? PhaseB { get; set; }
    public PhaseDataDto? PhaseC { get; set; }
    public double Frequency { get; set; }
    [JsonPropertyName("temp")]
    public double Temperature { get; set; }
    public WindowDataDto? PhaseAWin { get; set; }
    public WindowDataDto? PhaseBWin { get; set; }
    public WindowDataDto? PhaseCWin { get; set; }
    public OutageDataDto? Outage { get; set; }

    /// <summary>
    /// Three-phase totals computed by the device. Null for firmware &lt; 9.10, in which
    /// case ingestion derives them once and stores the result.
    /// </summary>
    public TotalDataDto? Total { get; set; }
    [JsonPropertyName("resetAck")]
    public bool ResetAck { get; set; }

    /// <summary>Device Wi-Fi MAC, used only for first-time key enrolment.</summary>
    public string? Mac { get; set; }

    // ---- Firmware OTA handshake ------------------------------------------------
    /// <summary>The version compiled into the image that is running now.</summary>
    [JsonPropertyName("firmwareVersion")]
    public string? FirmwareVersion { get; set; }

    /// <summary>The job this report belongs to (echoed from the command).</summary>
    [JsonPropertyName("otaJobId")]
    public string? OtaJobId { get; set; }

    /// <summary>
    /// Hardware tag of the running image ("d1mini32", "esp32", ...). Used to pick the right
    /// OTA channel per device; classic firmware that predates the field sends nothing.
    /// </summary>
    [JsonPropertyName("hardwareTag")]
    public string? HardwareTag { get; set; }

    /// <summary>"success" / "failed" / empty.</summary>
    [JsonPropertyName("otaStatus")]
    public string? OtaStatus { get; set; }

    [JsonPropertyName("otaError")]
    public string? OtaError { get; set; }

    /// <summary>
    /// Calibration revision the meter is currently applying. The server pushes a factor
    /// set only when this differs from <c>DeviceInfo.CalRevision</c>, and marks the row
    /// applied once the meter echoes the new revision — so a push is idempotent and a
    /// board swap / NVS wipe restores itself on the next publish. Firmware that predates
    /// the field sends 0, which simply means "never applied anything".
    /// </summary>
    [JsonPropertyName("calRev")]
    public int CalibrationRevision { get; set; }

    /// <summary>
    /// Alarm rule revision the meter is currently applying. The server pushes the flags
    /// only when this differs from <c>DeviceConfig.AlarmRevision</c>; 0 means "never
    /// received a rule set" (fresh board / wiped NVS), which triggers a full push.
    /// </summary>
    [JsonPropertyName("alarmRev")]
    public int AlarmRevision { get; set; }

    /// <summary>
    /// Highest server clear epoch the meter has applied. A newer epoch tells the meter to
    /// wipe its local alarm history; the echo is the server's proof that it happened.
    /// </summary>
    [JsonPropertyName("alarmClearRev")]
    public int AlarmClearRevision { get; set; }

    /// <summary>
    /// Set by a meter whose local page cleared its alarm history and is asking the server
    /// to clear its open alarms too. The server resolves them, advances the device's clear
    /// epoch, and answers <c>alarmClearAck</c> so the meter can stop sending the request.
    /// </summary>
    [JsonPropertyName("alarmClearRequest")]
    public bool AlarmClearRequest { get; set; }
}

public class PhaseDataDto
{
    public double Voltage { get; set; }
    public double Current { get; set; }
    public double Power { get; set; }
    /// <summary>Apparent power S (VA) as measured/derived by the device.</summary>
    public double? Apparent { get; set; }
    /// <summary>Reactive power Q (VAr) as derived by the device.</summary>
    public double? Reactive { get; set; }
    public double Pf { get; set; }
    public double Energy { get; set; }
    [JsonPropertyName("delta")]
    public double Delta { get; set; }
    [JsonPropertyName("peakCurrent")]
    public double? PeakCurrent { get; set; }
    [JsonPropertyName("peakPower")]
    public double? PeakPower { get; set; }
    /// <summary>
    /// Null when the sender did not say. Inferring from voltage is the caller's job — a
    /// default of <c>true</c> fabricated measurements from payloads that carried no flags.
    /// </summary>
    public bool? Connected { get; set; }
}

public class TotalDataDto
{
    public double? Power { get; set; }
    public double? Apparent { get; set; }
    public double? Reactive { get; set; }
    public double? Pf { get; set; }
}

public class WindowDataDto
{
    public double MnV { get; set; }
    public double MxV { get; set; }
    public double MnA { get; set; }
    public double MxA { get; set; }
    public double MnW { get; set; }
    public double MxW { get; set; }
    public double AV { get; set; }
    public double AA { get; set; }
    public double AW { get; set; }
    public double DE { get; set; }
}

public class OutageDataDto
{
    public long Sd { get; set; }
    public double DA { get; set; }
    public double DB { get; set; }
    public double DC { get; set; }
    public double MaxA { get; set; }
    public double MaxB { get; set; }
    public double MaxC { get; set; }
    public double MwA { get; set; }
    public double MwB { get; set; }
    public double MwC { get; set; }
}
