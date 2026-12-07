using System.Collections.Concurrent;
using System.Data;
using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using EnergyMonitor.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers;

[ApiController]
[Route("api/dashboard")]
[Authorize(Policy = PermissionCodes.MonitorView)]
public class DashboardController : ControllerBase
{
    // PZEM-004T v3 Wh register wrap point (same bound as ingestion).
    private const decimal PzemEnergyMax = 4_294_967.0m;

    // A device's history is scanned at most once per day, and only when its page is
    // opened. Episodes written live by ingestion are always preferred; this lazy scan
    // exists so outages that happened *before* the feature was deployed still show up.
    private static readonly ConcurrentDictionary<string, DateTime> HistoryScannedUtc =
        new(StringComparer.Ordinal);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICenterAccess _access;
    private readonly IConfiguration _config;
    private readonly ILogger<DashboardController> _log;
    private readonly IEnergySnapshotReader _snapshotReader;

    public DashboardController(IServiceScopeFactory scopeFactory, ICenterAccess access,
        IConfiguration config, ILogger<DashboardController> log,
        IEnergySnapshotReader snapshotReader)
    {
        _scopeFactory = scopeFactory;
        _access = access;
        _config = config;
        _log = log;
        _snapshotReader = snapshotReader;
    }

    [HttpGet("fulldata/{deviceId}")]
    public async Task<IActionResult> GetFullData(string deviceId)
    {
        // The live page passes a device id from the (already scoped) device list, but the
        // id is still caller-supplied: another centre's meter must answer 403, not data.
        if (!await _access.CanAccessDeviceAsync(deviceId)) return Forbid();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.DeviceId == deviceId);
        if (device is null)
            return Ok(new DashboardDataDto());

        var chartSnaps = await db.EnergySnapshots
            .Where(s => s.DeviceId == deviceId)
            .OrderByDescending(s => s.Timestamp)
            .Take(300)
            .OrderBy(s => s.Timestamp)
            .ToListAsync();
        var snap = chartSnaps.LastOrDefault();

        // The device switcher may only offer meters of centres this account can see.
        var allowed = await _access.AllowedCenterIdsAsync();
        var allDevicesQuery = db.Devices.AsNoTracking().Where(d => d.IsActive);
        if (allowed is not null)
            allDevicesQuery = allDevicesQuery.Where(d => allowed.Contains(d.CenterId));
        var allDevices = await allDevicesQuery
            .OrderBy(d => d.DisplayName)
            .ToListAsync();

        var center = await db.Centers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == device.CenterId);

        var nowUtc = DateTime.UtcNow;
        // A stored row is a fact; a *live* gauge needs a fresh one. The meter publishes a
        // heartbeat even with no PZEM answering, and a heartbeat writes no snapshot, so the
        // newest row can be days old. Returning it as "current" is what showed 240 V on an
        // unwired board. Returning null instead makes every client (including versions
        // already deployed) render its own "no reading" state, and LastSnapshotAt still
        // lets the page say when the last real reading was.
        var snapshotFresh = DeviceLiveStatePolicy.IsSnapshotFresh(snap?.Timestamp, nowUtc);
        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var iranNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, iranTz);
        var todayStart = TimeZoneInfo.ConvertTimeToUtc(iranNow.Date, iranTz);
        // Persian (Jalali) month start — NOT the Gregorian month boundary
        var monthStart = JalaliDateTimeHelper.PersianMonthStartUtc(nowUtc);

        // Consumption totals come from the same deduplicated query billing uses: legacy
        // duplicate rows (same device + timestamp) count once, so the live screen can never
        // show more energy than the invoice. Bounds come from the shared engine constant.
        var today = await _snapshotReader.GetDedupedTotalsAsync(
            new[] { deviceId }, todayStart, nowUtc, HttpContext.RequestAborted);
        var month = await _snapshotReader.GetDedupedTotalsAsync(
            new[] { deviceId }, monthStart, nowUtc, HttpContext.RequestAborted);
        var todayKWh = today.Total;
        var monthKWh = month.Total;

        // Peaks from EnergyConsumptions
        var todayPeak = await db.EnergyConsumptions.Where(e => e.DeviceId == deviceId && e.Timestamp >= todayStart)
            .GroupBy(e => 1)
            .Select(g => new
            {
                peakA = g.Max(e => e.PeakCurrentA),
                peakB = g.Max(e => e.PeakCurrentB),
                peakC = g.Max(e => e.PeakCurrentC),
                peakWA = g.Max(e => e.PeakPowerA),
                peakWB = g.Max(e => e.PeakPowerB),
                peakWC = g.Max(e => e.PeakPowerC)
            }).FirstOrDefaultAsync();

        var devCfg = await db.DeviceConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.DeviceId == deviceId);

        // Recovered-data card: periods that arrived late (outage / no internet) and whose
        // energy was rebuilt from the meter's cumulative counter.
        var backfill = await LoadBackfillAsync(db, deviceId, nowUtc, HttpContext.RequestAborted);

        decimal Sanitize(decimal val, decimal max) => val > max || val < 0 ? 0 : val;
        var peakCA = Sanitize(todayPeak?.peakA ?? 0, 100);
        var peakCB = Sanitize(todayPeak?.peakB ?? 0, 100);
        var peakCC = Sanitize(todayPeak?.peakC ?? 0, 100);
        // PZEM-004T: 230 V × 100 A ≈ 23 kW per phase. 25 kW leaves headroom without
        // hiding a real peak (the old 20 kW bound did).
        var peakWA = Sanitize(todayPeak?.peakWA ?? 0, 25_000);
        var peakWB = Sanitize(todayPeak?.peakWB ?? 0, 25_000);
        var peakWC = Sanitize(todayPeak?.peakWC ?? 0, 25_000);

        var resolvedThreshold = nowUtc.AddSeconds(-60);
        // Include center-wide alarms (DeviceId null), otherwise a limit configured for
        // the whole center never shows on any device dashboard.
        var allActiveAlarms = center != null
            ? await db.AlarmLogs.Where(a => !a.IsResolved
                    && (a.DeviceId == deviceId || (a.DeviceId == null && a.CenterId == center.Id)))
                .ToListAsync()
            : new List<AlarmLog>();
        var recentResolved = center != null
            ? await db.AlarmLogs.Where(a => a.IsResolved && a.ResolvedAt >= resolvedThreshold
                    && (a.DeviceId == deviceId || (a.DeviceId == null && a.CenterId == center.Id)))
                .OrderByDescending(a => a.ResolvedAt).Take(5).ToListAsync()
            : new List<AlarmLog>();

        // Liveness is "the meter talked to us", not "a phase snapshot exists". A meter
        // whose PZEMs are unpowered still publishes a heartbeat every 15 s, and the old
        // snapshot-only test marked it offline while the footer simultaneously showed
        // "16 seconds ago" from LastSeenAt.
        var lastContactAt = DeviceLiveStatePolicy.LatestContact(device.LastSeenAt, snap?.Timestamp);

        bool connected = DeviceLiveStatePolicy.IsOnline(lastContactAt, nowUtc);
        string lastUpdateText = "بدون داده";
        if (lastContactAt.HasValue)
        {
            var diff = nowUtc - lastContactAt.Value;
            if (diff < TimeSpan.Zero) diff = TimeSpan.Zero;
            lastUpdateText = FormatTimeDiff(diff);
        }

        // Ambient temperature has its own, phase-independent source. Prefer the value the
        // ingestion path stores on every publish; fall back to a recent snapshot for
        // databases that have not received an NTC report since the v5 upgrade.
        var (ambientTemp, ambientTempAt) = DeviceLiveStatePolicy.ResolveAmbientTemperature(
            device.LastTemperatureC, device.LastTemperatureAt,
            snap?.Temperature, snap?.Timestamp, nowUtc);

        return Ok(new DashboardDataDto
        {
            Center = center != null ? new CenterInfoDto
            {
                Id = center.Id, Name = center.Name, Code = center.Code,
                ImageFileName = center.ImageFileName,
                TariffId = center.TariffId
            } : null,
            SelectedDevice = new DeviceInfoDto
            {
                DeviceId = device.DeviceId, DisplayName = device.DisplayName,
                MacAddress = device.MacAddress, Location = device.Location,
                CenterId = device.CenterId, IsActive = device.IsActive,
                LastSeenAt = device.LastSeenAt,
                FirmwareVersion = device.FirmwareVersion,
                FirmwareReportedAt = device.FirmwareReportedAt,
                PhaseAConnected = device.PhaseAConnected,
                PhaseBConnected = device.PhaseBConnected,
                PhaseCConnected = device.PhaseCConnected,
                PhaseCount = device.PhaseCount
            },
            Devices = allDevices.Select(d => new DeviceInfoDto
            {
                DeviceId = d.DeviceId, DisplayName = d.DisplayName,
                MacAddress = d.MacAddress, Location = d.Location,
                CenterId = d.CenterId, IsActive = d.IsActive,
                LastSeenAt = d.LastSeenAt,
                FirmwareVersion = d.FirmwareVersion,
                FirmwareReportedAt = d.FirmwareReportedAt,
                PhaseAConnected = d.PhaseAConnected,
                PhaseBConnected = d.PhaseBConnected,
                PhaseCConnected = d.PhaseCConnected,
                PhaseCount = d.PhaseCount
            }).ToList(),
            LatestSnapshot = snap is not null && snapshotFresh ? new SnapshotDto
            {
                Timestamp = snap.Timestamp,
                VoltageA = snap.VoltageA, CurrentA = snap.CurrentA,
                PowerA = snap.PowerA, ApparentA = snap.ApparentA, ReactiveA = snap.ReactiveA,
                PfA = snap.PfA, EnergyA = snap.EnergyA,
                VoltageB = snap.VoltageB, CurrentB = snap.CurrentB,
                PowerB = snap.PowerB, ApparentB = snap.ApparentB, ReactiveB = snap.ReactiveB,
                PfB = snap.PfB, EnergyB = snap.EnergyB,
                VoltageC = snap.VoltageC, CurrentC = snap.CurrentC,
                PowerC = snap.PowerC, ApparentC = snap.ApparentC, ReactiveC = snap.ReactiveC,
                PfC = snap.PfC, EnergyC = snap.EnergyC,
                Frequency = snap.Frequency, Temperature = snap.Temperature,
                TotalPower = snap.TotalPower,
                ApparentTotal = snap.ApparentTotal, ReactiveTotal = snap.ReactiveTotal,
                PfTotal = snap.PfTotal
            } : null,
            LastSnapshotAt = snap?.Timestamp,
            ChartSnapshots = chartSnaps.Select(s => new SnapshotDto
            {
                Timestamp = s.Timestamp,
                VoltageA = s.VoltageA, CurrentA = s.CurrentA, PowerA = s.PowerA,
                ApparentA = s.ApparentA, ReactiveA = s.ReactiveA, PfA = s.PfA,
                VoltageB = s.VoltageB, CurrentB = s.CurrentB, PowerB = s.PowerB,
                ApparentB = s.ApparentB, ReactiveB = s.ReactiveB, PfB = s.PfB,
                VoltageC = s.VoltageC, CurrentC = s.CurrentC, PowerC = s.PowerC,
                ApparentC = s.ApparentC, ReactiveC = s.ReactiveC, PfC = s.PfC,
                TotalPower = s.TotalPower, ApparentTotal = s.ApparentTotal,
                ReactiveTotal = s.ReactiveTotal, PfTotal = s.PfTotal
            }).ToList(),
            ActiveAlarms = allActiveAlarms.Select(a => new AlarmItemDto
            {
                Id = a.Id, Title = a.Title, Message = a.Message,
                Severity = a.Severity, Phase = a.Phase, Value = a.Value,
                OccurredAt = a.OccurredAt, IsResolved = a.IsResolved,
                DeviceId = a.DeviceId
            }).ToList(),
            RecentResolvedAlarms = recentResolved.Select(a => new AlarmItemDto
            {
                Id = a.Id, Title = a.Title, Message = a.Message,
                Severity = a.Severity, Phase = a.Phase, Value = a.Value,
                OccurredAt = a.OccurredAt, IsResolved = a.IsResolved,
                ResolvedAt = a.ResolvedAt, DeviceId = a.DeviceId
            }).ToList(),
            Consumption = new ConsumptionDto
            {
                TodayKWh = todayKWh, MonthKWh = monthKWh,
                PeakCurrentA = peakCA, PeakCurrentB = peakCB, PeakCurrentC = peakCC,
                PeakPowerA = peakWA, PeakPowerB = peakWB, PeakPowerC = peakWC,
                HasBackfill = backfill.Count > 0,
                LastBackfillTime = backfill.Count > 0 ? backfill[0].ToPersian : null,
                LastBackfillKWh = backfill.Count > 0 ? backfill[0].KWh : 0,
                Backfill = backfill,
                BackfillTotalKWh = backfill.Sum(x => x.KWh)
            },
            DeviceConfig = new ConfigDto { AlarmSoundEnabled = devCfg?.AlarmSoundEnabled ?? true },
            Connected = connected,
            LastUpdateText = lastUpdateText,
            LastContactAt = lastContactAt,
            LastMeasurementAt = device.LastMeasurementAt,
            AmbientTemperature = ambientTemp,
            AmbientTemperatureAt = ambientTempAt
        });
    }

    private async Task<List<BackfillEpisodeDto>> LoadBackfillAsync(
        AppDbContext db, string deviceId, DateTime nowUtc, CancellationToken ct)
    {
        var days = Math.Clamp(_config.GetValue("Dashboard:BackfillDays", 30), 1, 180);
        var minGapSeconds = Math.Clamp(
            _config.GetValue("Ingestion:BackfillGapSeconds", 300), 60, 86_400);
        var fromUtc = nowUtc.AddDays(-days);

        // Historical scan: once per device per day, so an outage that happened before this
        // feature was deployed still appears. Live episodes are written by ingestion and do
        // not need this path.
        var lastScan = HistoryScannedUtc.GetValueOrDefault(deviceId);
        if (lastScan == default || nowUtc - lastScan > TimeSpan.FromHours(24))
        {
            if (HistoryScannedUtc.Count > 10_000)
            {
                foreach (var kv in HistoryScannedUtc)
                    if (nowUtc - kv.Value > TimeSpan.FromDays(7))
                        HistoryScannedUtc.TryRemove(kv.Key, out _);
            }
            HistoryScannedUtc[deviceId] = nowUtc;
            try
            {
                await ScanHistoryAsync(db, deviceId, fromUtc, minGapSeconds, ct);
            }
            catch (Exception ex)
            {
                // The live page must never fail because the optional history scan did.
                _log.LogWarning(ex, "Backfill history scan failed for {Device}", deviceId);
            }
        }

        var rows = await db.EnergyBackfillEpisodes.AsNoTracking()
            .Where(e => e.DeviceId == deviceId && e.ToUtc >= fromUtc)
            .OrderByDescending(e => e.ToUtc)
            .Take(60)
            .ToListAsync(ct);

        return rows.Select(e => new BackfillEpisodeDto
        {
            FromUtc = e.FromUtc,
            ToUtc = e.ToUtc,
            FromPersian = PersianMinute(e.FromUtc),
            ToPersian = PersianMinute(e.ToUtc),
            DurationMinutes = Math.Max(0, (e.ToUtc - e.FromUtc).TotalMinutes),
            KWhA = e.KWhA,
            KWhB = e.KWhB,
            KWhC = e.KWhC,
            KWh = e.KWhA + e.KWhB + e.KWhC,
            DetectedAtUtc = e.DetectedAtUtc,
            Source = e.Source
        }).ToList();
    }

    /// <summary>Jalali date + HH:mm (the seconds are noise on an outage card).</summary>
    private static string PersianMinute(DateTime utc)
    {
        var s = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(utc);
        return s.Length >= 16 ? s[..16] : s;
    }

    /// <summary>
    /// Rebuilds episodes from the snapshot table for the given window. Only gaps whose
    /// counter difference is positive become episodes: a device that was silent while no
    /// load was connected has no recovered energy to report.
    /// </summary>
    private static async Task ScanHistoryAsync(AppDbContext db, string deviceId,
        DateTime fromUtc, int minGapSeconds, CancellationToken ct)
    {
        // Bound the work: a very dense window (or a huge retention) is left to the live
        // ingestion path instead of making the first page load slow.
        var count = await db.EnergySnapshots.AsNoTracking()
            .CountAsync(s => s.DeviceId == deviceId && s.Timestamp >= fromUtc, ct);
        if (count < 2 || count > 250_000) return;

        var gaps = await QueryGapsAsync(db, deviceId, fromUtc, minGapSeconds, ct);
        if (gaps.Count == 0) return;

        var existing = await db.EnergyBackfillEpisodes.AsNoTracking()
            .Where(e => e.DeviceId == deviceId && e.ToUtc >= fromUtc)
            .Select(e => e.ToUtc)
            .ToListAsync(ct);
        var known = existing.ToHashSet();

        var added = 0;
        foreach (var g in gaps)
        {
            if (!known.Add(g.ToTs)) continue;

            var a = CounterDelta(g.PrevEA, g.EnergyA);
            var b = CounterDelta(g.PrevEB, g.EnergyB);
            var c = CounterDelta(g.PrevEC, g.EnergyC);
            if (a + b + c <= 0) continue;

            db.EnergyBackfillEpisodes.Add(new EnergyBackfillEpisode
            {
                DeviceId = deviceId,
                FromUtc = g.PrevTs,
                ToUtc = g.ToTs,
                KWhA = a,
                KWhB = b,
                KWhC = c,
                // We did not record the arrival moment for historical rows; the gap end is
                // the honest approximation and keeps the list ordered.
                DetectedAtUtc = g.ToTs,
                Source = "cumulative"
            });
            added++;
        }

        if (added > 0)
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A publish that landed while this scan was running wrote the same gap end;
                // the unique (DeviceId, ToUtc) index rejected our copy. Drop the batch and
                // let the live row stand — the card only needs one row per gap.
                db.ChangeTracker.Clear();
            }
        }
    }

    private static async Task<List<GapRow>> QueryGapsAsync(AppDbContext db, string deviceId,
        DateTime fromUtc, int minGapSeconds, CancellationToken ct)
    {
        var result = new List<GapRow>();
        var conn = db.Database.GetDbConnection();
        var opened = false;
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
            opened = true;
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
WITH s AS (
    SELECT [Timestamp], EnergyA, EnergyB, EnergyC,
           LAG([Timestamp]) OVER (ORDER BY [Timestamp]) AS PrevTs,
           LAG(EnergyA) OVER (ORDER BY [Timestamp]) AS PrevEA,
           LAG(EnergyB) OVER (ORDER BY [Timestamp]) AS PrevEB,
           LAG(EnergyC) OVER (ORDER BY [Timestamp]) AS PrevEC
    FROM dbo.EnergySnapshots
    WHERE DeviceId = @device AND [Timestamp] >= @from
)
SELECT PrevTs, [Timestamp] AS ToTs, PrevEA, PrevEB, PrevEC, EnergyA, EnergyB, EnergyC
FROM s
WHERE PrevTs IS NOT NULL
  AND DATEDIFF(SECOND, PrevTs, [Timestamp]) >= @minGap
ORDER BY [Timestamp] DESC;";

            var pDevice = cmd.CreateParameter();
            pDevice.ParameterName = "@device";
            pDevice.Value = deviceId;
            cmd.Parameters.Add(pDevice);

            var pFrom = cmd.CreateParameter();
            pFrom.ParameterName = "@from";
            pFrom.Value = fromUtc;
            cmd.Parameters.Add(pFrom);

            var pGap = cmd.CreateParameter();
            pGap.ParameterName = "@minGap";
            pGap.Value = minGapSeconds;
            cmd.Parameters.Add(pGap);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result.Add(new GapRow
                {
                    PrevTs = reader.GetDateTime(0),
                    ToTs = reader.GetDateTime(1),
                    PrevEA = reader.GetDecimal(2),
                    PrevEB = reader.GetDecimal(3),
                    PrevEC = reader.GetDecimal(4),
                    EnergyA = reader.GetDecimal(5),
                    EnergyB = reader.GetDecimal(6),
                    EnergyC = reader.GetDecimal(7)
                });
            }
        }
        finally
        {
            if (opened) await conn.CloseAsync();
        }

        return result;
    }

    private static decimal CounterDelta(decimal previous, decimal current)
    {
        if (previous <= 0 || current <= 0) return 0;
        if (current >= previous) return current - previous;
        // 32-bit Wh register wrap.
        if (previous >= PzemEnergyMax * 0.9m && current <= PzemEnergyMax * 0.1m)
            return (PzemEnergyMax - previous) + current;
        return 0;
    }

    private sealed class GapRow
    {
        public DateTime PrevTs { get; set; }
        public DateTime ToTs { get; set; }
        public decimal PrevEA { get; set; }
        public decimal PrevEB { get; set; }
        public decimal PrevEC { get; set; }
        public decimal EnergyA { get; set; }
        public decimal EnergyB { get; set; }
        public decimal EnergyC { get; set; }
    }

    private static string FormatTimeDiff(TimeSpan diff)
    {
        if (diff.TotalSeconds < 10) return "همین الان";
        var parts = new List<string>();
        int totalSeconds = (int)diff.TotalSeconds;
        int days = totalSeconds / 86400;
        int hours = (totalSeconds % 86400) / 3600;
        int minutes = (totalSeconds % 3600) / 60;
        int seconds = totalSeconds % 60;
        if (days > 0) parts.Add($"{days} روز");
        if (hours > 0) parts.Add($"{hours} ساعت");
        if (minutes > 0) parts.Add($"{minutes} دقیقه");
        if (seconds > 0 && days == 0) parts.Add($"{seconds} ثانیه");
        return parts.Count > 0 ? string.Join(" ", parts) : "همین الان";
    }
}
