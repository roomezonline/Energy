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
    private static readonly SemaphoreSlim[] DeviceGates =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GateFor(string deviceId)
        => DeviceGates[(uint)StringComparer.Ordinal.GetHashCode(deviceId) % (uint)DeviceGates.Length];

    private readonly AppDbContext _db;
    private readonly ILogger<IngestionController> _log;
    private readonly AlarmService _alarmService;
    private readonly DeviceAuthService _deviceAuth;

    public IngestionController(AppDbContext db, ILogger<IngestionController> log, AlarmService alarmService, DeviceAuthService deviceAuth)
    {
        _db = db;
        _log = log;
        _alarmService = alarmService;
        _deviceAuth = deviceAuth;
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
            data.DeviceId, ExtractApiKey(), HttpContext.RequestAborted);
        if (!auth.Allowed)
        {
            _log.LogWarning("Ingestion rejected for {Device}: {Code}", data.DeviceId, auth.ErrorCode);
            return StatusCode(StatusCodes.Status401Unauthorized, new
            {
                error = "Device is not authorized to publish",
                code = auth.ErrorCode,
                serverTime = DateTime.UtcNow.ToString("o")
            });
        }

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

            var cfg = await _db.DeviceConfigs.FirstOrDefaultAsync(c => c.DeviceId == data.DeviceId);
            bool savingEnabled = cfg?.IsSavingEnabled ?? true;

            var device = auth.Device;
            DateTime? prevLastSeen = device?.LastSeenAt;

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

                device.PhaseAConnected = m.PhaseAConnected;
                device.PhaseBConnected = m.PhaseBConnected;
                device.PhaseCConnected = m.PhaseCConnected;

                center = await _db.Centers.FirstOrDefaultAsync(c => c.Id == device.CenterId);
            }

            if (savingEnabled)
            {
                // Reject stale / duplicate payloads. A retry that reaches us after the first
                // attempt was persisted must never be counted twice. Because the retry carries
                // the same cumulative counter, keeping only monotonic timestamps is safe.
                var latestTs = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => s.DeviceId == data.DeviceId)
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => (DateTime?)s.Timestamp)
                    .FirstOrDefaultAsync();

                if (latestTs.HasValue && timestamp <= latestTs.Value)
                {
                    _log.LogWarning(
                        "Ingestion duplicate/out-of-order skipped: {Device} ts={Ts:o} latest={Latest:o}",
                        data.DeviceId, timestamp, latestTs.Value);

                    await _db.SaveChangesAsync();
                    return Ok(BuildResponse(data, device, cfg, m, savingEnabled: true, duplicate: true));
                }

                var prev = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => s.DeviceId == data.DeviceId && s.Timestamp < timestamp)
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => new PreviousSnapshot(s.Timestamp, s.EnergyA, s.EnergyB, s.EnergyC, s.RecordHash))
                    .FirstOrDefaultAsync();

                var deltas = ResolveDeltas(prev, m, timestamp, prevLastSeen, cfg, data.DeviceId);

                var persianTs = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(timestamp);

                var snap = new EnergySnapshot
                {
                    DeviceId = data.DeviceId,
                    Timestamp = timestamp,
                    PersianTimestamp = persianTs,
                    VoltageA = m.VoltageA,
                    CurrentA = m.CurrentA,
                    PowerA = m.PowerA,
                    PfA = m.PfA,
                    EnergyA = m.EnergyA,
                    VoltageB = m.VoltageB,
                    CurrentB = m.CurrentB,
                    PowerB = m.PowerB,
                    PfB = m.PfB,
                    EnergyB = m.EnergyB,
                    VoltageC = m.VoltageC,
                    CurrentC = m.CurrentC,
                    PowerC = m.PowerC,
                    PfC = m.PfC,
                    EnergyC = m.EnergyC,
                    Frequency = m.Frequency,
                    Temperature = m.Temperature,
                    TotalPower = m.TotalPower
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

                AddConsumptionRows(data.DeviceId, timestamp, prev, deltas, m, persianTs);
            }

            // Persist measurements first; alarms are a separate concern and must never
            // be committed before the data they describe (and never fail ingestion).
            await _db.SaveChangesAsync();

            // The energy data is committed, so the cross-process critical section is over.
            // Release it now instead of at the end of the request: alarm processing can be
            // slow, and holding the lock would make the next publish of this device wait
            // (and possibly return 503) for no integrity benefit.
            if (dbLock is not null)
            {
                try { await dbLock.DisposeAsync(); } catch { }
                dbLock = null;
            }

            if (cfg is not null && center is not null)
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

            WriteConsoleLine(data.DeviceId, m, savingEnabled);

            return Ok(BuildResponse(data, device, cfg, m, savingEnabled, duplicate: false));
        }
        catch (DbUpdateException ex) when (IsDuplicateKey(ex))
        {
            // Concurrent publish for the same (DeviceId, Timestamp). The other request owns
            // the row; treating this as success prevents an endless device retry loop.
            _log.LogWarning(ex, "Ingestion duplicate key race for {Device} at {Ts:o}", data.DeviceId, data.Timestamp);
            return Ok(new
            {
                ok = true,
                device = data.DeviceId,
                duplicate = true,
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
            cmd.Parameters.AddWithValue("@LockTimeout", 20_000);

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

        if (ts < now.AddDays(-1) || ts > now.AddHours(1))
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

    private void AddConsumptionRows(string deviceId, DateTime timestamp, PreviousSnapshot? prev,
        DeltaSet d, Measurements m, string persianTs)
    {
        if (d.A <= 0 && d.B <= 0 && d.C <= 0) return;

        var gap = prev is not null ? timestamp - prev.Timestamp : TimeSpan.Zero;
        if (gap < TimeSpan.Zero) gap = TimeSpan.Zero;

        if (d.Cumulative && gap >= TimeSpan.FromHours(1))
        {
            var buckets = EnergyDeltaEngine.DistributeByHour(
                prev!.Timestamp, timestamp, d.A, d.B, d.C, IranTz, MaxCatchUpBuckets);
            _log.LogInformation(
                "Outage catch-up: {Device} gap={Hours:F2}h, {KWh:F3} kWh distributed over {Buckets} buckets",
                deviceId, gap.TotalHours, d.A + d.B + d.C, buckets.Count);

            foreach (var bucket in buckets)
            {
                _db.EnergyConsumptions.Add(new EnergyConsumption
                {
                    DeviceId = deviceId,
                    Timestamp = bucket.Timestamp,
                    PersianTimestamp = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(bucket.Timestamp),
                    DeltaA = bucket.A,
                    DeltaB = bucket.B,
                    DeltaC = bucket.C
                });
            }
            return;
        }

        _db.EnergyConsumptions.Add(new EnergyConsumption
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
            PeakPowerC = m.PeakPowerC
        });
    }

    // -------------------------------------------------------------------------------
    //  Responses / logging
    // -------------------------------------------------------------------------------

    private object BuildResponse(EnergyDataDto data, DeviceInfo? device, DeviceConfig? cfg,
        Measurements m, bool savingEnabled, bool duplicate)
    {
        var utc = DateTime.UtcNow;
        var nowIran = TimeZoneInfo.ConvertTimeFromUtc(utc, IranTz);

        return new
        {
            ok = true,
            device = data.DeviceId,
            power = m.TotalPower,
            energy = m.TotalEnergy,
            duplicate,
            savingEnabled,
            calibrated = device?.IsCalibrated ?? false,
            resetData = device?.ResetPending ?? false,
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
                    temperatureThreshold = cfg.TemperatureThreshold
                }
            }
        };
    }

    private void WriteConsoleLine(string deviceId, Measurements m, bool savingEnabled)
    {
        try
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.Write($"  [{DateTime.Now:HH:mm:ss}] ");
            Console.ForegroundColor = savingEnabled ? ConsoleColor.Green : ConsoleColor.DarkYellow;
            Console.Write($"{(savingEnabled ? "✓" : "○")} {deviceId} ");
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.Write($"│ {m.TotalPower:F1}W │ {m.TotalEnergy:F2}kWh │ {m.Frequency:F0}Hz");
            if (!savingEnabled) Console.Write("  [display only]");
            Console.WriteLine();
        }
        finally
        {
            Console.ResetColor();
        }

        _log.LogInformation("Ingested: {Device} | {Power:F2}W | {Energy:F2}kWh",
            deviceId, m.TotalPower, m.TotalEnergy);
    }

    private static bool IsDuplicateKey(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
            || message.Contains("IX_EnergySnapshots", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Cannot insert duplicate", StringComparison.OrdinalIgnoreCase);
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
        public decimal Frequency, Temperature;
        public decimal PeakCurrentA, PeakPowerA, PeakCurrentB, PeakPowerB, PeakCurrentC, PeakPowerC;

        public bool PhaseAConnected, PhaseBConnected, PhaseCConnected;

        public decimal TotalPower => PowerA + PowerB + PowerC;
        public decimal TotalEnergy => EnergyA + EnergyB + EnergyC;

        public static Measurements From(EnergyDataDto d)
        {
            var m = new Measurements
            {
                VoltageA = Voltage(d.PhaseA?.Voltage),
                CurrentA = Current(d.PhaseA?.Current),
                PowerA = Power(d.PhaseA?.Power),
                PfA = Pf(d.PhaseA?.Pf),
                EnergyA = Energy(d.PhaseA?.Energy),
                DeltaA = Raw(d.PhaseA?.Delta ?? 0, 0, 1_000_000),

                VoltageB = Voltage(d.PhaseB?.Voltage),
                CurrentB = Current(d.PhaseB?.Current),
                PowerB = Power(d.PhaseB?.Power),
                PfB = Pf(d.PhaseB?.Pf),
                EnergyB = Energy(d.PhaseB?.Energy),
                DeltaB = Raw(d.PhaseB?.Delta ?? 0, 0, 1_000_000),

                VoltageC = Voltage(d.PhaseC?.Voltage),
                CurrentC = Current(d.PhaseC?.Current),
                PowerC = Power(d.PhaseC?.Power),
                PfC = Pf(d.PhaseC?.Pf),
                EnergyC = Energy(d.PhaseC?.Energy),
                DeltaC = Raw(d.PhaseC?.Delta ?? 0, 0, 1_000_000),

                Frequency = Raw(d.Frequency, 0, 100),
                Temperature = Raw(d.Temperature, -50, 150),

                PhaseAConnected = d.PhaseA?.Connected ?? true,
                PhaseBConnected = d.PhaseB?.Connected ?? true,
                PhaseCConnected = d.PhaseC?.Connected ?? true,

                PeakCurrentA = Current(d.PhaseAWin?.MxA),
                PeakPowerA = Power(d.PhaseAWin?.MxW),
                PeakCurrentB = Current(d.PhaseBWin?.MxA),
                PeakPowerB = Power(d.PhaseBWin?.MxW),
                PeakCurrentC = Current(d.PhaseCWin?.MxA),
                PeakPowerC = Power(d.PhaseCWin?.MxW)
            };
            return m;
        }

        private static decimal Raw(double value, decimal min, decimal max)
        {
            if (!double.IsFinite(value)) return 0;
            var v = (decimal)value;
            return v < min || v > max ? 0 : v;
        }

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
    [JsonPropertyName("resetAck")]
    public bool ResetAck { get; set; }
}

public class PhaseDataDto
{
    public double Voltage { get; set; }
    public double Current { get; set; }
    public double Power { get; set; }
    public double Pf { get; set; }
    public double Energy { get; set; }
    [JsonPropertyName("delta")]
    public double Delta { get; set; }
    public bool Connected { get; set; } = true;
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
