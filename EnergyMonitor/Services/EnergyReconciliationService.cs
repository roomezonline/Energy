using System.Globalization;
using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Regenerates <c>EnergyConsumptions</c> from <c>EnergySnapshots</c>.
///
/// Why this exists: the snapshots store the PZEM lifetime energy counter (the raw truth),
/// while the consumption rows are *derived*. Any historical bug (retry double-counting,
/// the old 1 kWh firmware cap, hourly catch-up misattribution, calibration applied to a
/// cumulative counter) only corrupted the derived rows. Because the cumulative counters
/// were still stored, the derived rows can be rebuilt exactly with the current rules.
///
/// The dry run compares the stored total with the recomputed total, which also answers
/// "how much fake energy was added and on which day".
/// </summary>
public class EnergyReconciliationService : IEnergyReconciliationService
{
    private static readonly TimeZoneInfo IranTz =
        TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");

    private readonly AppDbContext _db;
    private readonly IEnergySnapshotReader _snapshotReader;
    private readonly ILogger<EnergyReconciliationService> _log;

    public EnergyReconciliationService(AppDbContext db, IEnergySnapshotReader snapshotReader, ILogger<EnergyReconciliationService> log)
    {
        _db = db;
        _snapshotReader = snapshotReader;
        _log = log;
    }

    public async Task<EnergyRebuildResult> RebuildAsync(EnergyRebuildRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceId))
            throw new InvalidOperationException("شناسه دستگاه الزامی است");

        var deviceId = request.DeviceId.Trim();

        var (fromUtc, toUtc) = ResolveRange(request);
        if (toUtc <= fromUtc)
            throw new InvalidOperationException("بازه تاریخ نامعتبر است");

        var result = new EnergyRebuildResult
        {
            DeviceId = deviceId,
            FromUtc = fromUtc,
            ToUtc = toUtc
        };

        // Baseline: the last cumulative reading BEFORE the range. Without it the first
        // in-range gap cannot be computed and we would have to discard its energy.
        var baseline = await _db.EnergySnapshots.AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Timestamp < fromUtc)
            .OrderByDescending(s => s.Timestamp)
            .Select(s => new Baseline(s.Timestamp, s.EnergyA, s.EnergyB, s.EnergyC))
            .FirstOrDefaultAsync(ct);

        var snapshots = await _db.EnergySnapshots.AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Timestamp >= fromUtc && s.Timestamp < toUtc)
            .OrderBy(s => s.Timestamp)
            .ThenBy(s => s.Id)
            .Select(s => new Reading(s.Timestamp, s.EnergyA, s.EnergyB, s.EnergyC))
            .ToListAsync(ct);

        result.SnapshotsRead = snapshots.Count;

        var planned = new List<EnergyConsumption>();

        Reading? prev = baseline is null
            ? null
            : new Reading(baseline.Timestamp, baseline.EnergyA, baseline.EnergyB, baseline.EnergyC);

        decimal plannedKWh = 0;

        foreach (var current in snapshots)
        {
            if (prev is null)
            {
                // No usable baseline at all: the first reading can only seed it.
                prev = current;
                result.SnapshotsWithoutCounter++;
                continue;
            }

            var gap = current.Timestamp - prev.Timestamp;
            if (gap <= TimeSpan.Zero)
            {
                // Duplicate timestamp (legacy retries). Keep the most advanced meter state
                // as the baseline: adopting a stale lower reading would turn the next
                // delta into fake energy.
                if (current.Total > prev.Total) prev = current;
                continue;
            }

            var hasCounter = (prev.EnergyA > 0 || prev.EnergyB > 0 || prev.EnergyC > 0)
                          && (current.EnergyA > 0 || current.EnergyB > 0 || current.EnergyC > 0);

            if (!hasCounter)
            {
                result.SnapshotsWithoutCounter++;
                prev = current;
                continue;
            }

            var a = EnergyDeltaEngine.CumulativeDelta(prev.EnergyA, current.EnergyA, EnergyDeltaEngine.PzemEnergyRegisterMax);
            var b = EnergyDeltaEngine.CumulativeDelta(prev.EnergyB, current.EnergyB, EnergyDeltaEngine.PzemEnergyRegisterMax);
            var c = EnergyDeltaEngine.CumulativeDelta(prev.EnergyC, current.EnergyC, EnergyDeltaEngine.PzemEnergyRegisterMax);

            var maxPlausible = EnergyDeltaEngine.MaxPlausible(gap);
            if (a > maxPlausible || b > maxPlausible || c > maxPlausible)
            {
                result.RejectedJumps++;
                result.Warnings.Add(
                    $"پرش غیرممکن در {prev.Timestamp:o} → {current.Timestamp:o} رد شد " +
                    $"(A={a:F3}, B={b:F3}, C={c:F3} kWh در {gap.TotalHours:F2} ساعت)");

                // Same rule as live ingestion: only the impossible phase is dropped. The
                // phases that are physically possible describe real energy, and rejecting
                // the whole interval here used to make a rebuild disagree with what the
                // live path had already counted (and to block billing on a single glitch).
                if (a > maxPlausible) a = 0;
                if (b > maxPlausible) b = 0;
                if (c > maxPlausible) c = 0;
            }

            if (a <= 0 && b <= 0 && c <= 0)
            {
                prev = current;
                continue;
            }

            // When the baseline lies before the requested range, allocate only the part of
            // the delta that belongs to the range; the earlier part is already stored by
            // live ingestion and must not be duplicated.
            var effectiveFrom = prev.Timestamp < fromUtc ? fromUtc : prev.Timestamp;
            var share = 1m;
            if (effectiveFrom > prev.Timestamp)
            {
                var totalTicks = (current.Timestamp - prev.Timestamp).Ticks;
                var usedTicks = (current.Timestamp - effectiveFrom).Ticks;
                share = totalTicks > 0 ? (decimal)usedTicks / totalTicks : 0m;
                a *= share; b *= share; c *= share;
            }

            if (a <= 0 && b <= 0 && c <= 0)
            {
                prev = current;
                continue;
            }

            if (current.Timestamp - effectiveFrom >= TimeSpan.FromHours(1))
            {
                var buckets = EnergyDeltaEngine.DistributeByHour(
                    effectiveFrom, current.Timestamp, a, b, c, IranTz);
                foreach (var bucket in buckets)
                {
                    planned.Add(new EnergyConsumption
                    {
                        DeviceId = deviceId,
                        Timestamp = bucket.Timestamp,
                        PersianTimestamp = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(bucket.Timestamp),
                        DeltaA = bucket.A,
                        DeltaB = bucket.B,
                        DeltaC = bucket.C
                    });
                }
            }
            else
            {
                planned.Add(new EnergyConsumption
                {
                    DeviceId = deviceId,
                    Timestamp = current.Timestamp,
                    PersianTimestamp = JalaliDateTimeHelper.ToPersianDateTimeStringFromUtc(current.Timestamp),
                    DeltaA = Math.Round(a, 4),
                    DeltaB = Math.Round(b, 4),
                    DeltaC = Math.Round(c, 4)
                });
            }

            plannedKWh += a + b + c;
            prev = current;
        }

        result.PlannedRows = planned.Count;
        result.PlannedKWh = Math.Round(plannedKWh, 4);

        var existing = await _db.EnergyConsumptions.AsNoTracking()
            .Where(c => c.DeviceId == deviceId && c.Timestamp >= fromUtc && c.Timestamp < toUtc)
            .Select(c => new { c.DeltaA, c.DeltaB, c.DeltaC })
            .ToListAsync(ct);

        result.ExistingRows = existing.Count;
        result.ExistingKWh = Math.Round(existing.Sum(r => r.DeltaA + r.DeltaB + r.DeltaC), 4);

        if (request.DryRun)
        {
            result.Applied = false;
            return result;
        }

        // Write phase. Deleting by range is deliberate: the old rows are exactly what we
        // are replacing, and the rebuilt rows are derived from immutable raw snapshots.
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        if (request.ReplaceExisting)
        {
            result.RowsDeleted = await _db.EnergyConsumptions
                .Where(c => c.DeviceId == deviceId && c.Timestamp >= fromUtc && c.Timestamp < toUtc)
                .ExecuteDeleteAsync(ct);
        }

        const int batchSize = 1000;
        for (var i = 0; i < planned.Count; i += batchSize)
        {
            var batch = planned.Skip(i).Take(batchSize).ToList();
            _db.EnergyConsumptions.AddRange(batch);
            await _db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);

        result.RowsCreated = planned.Count;
        result.Applied = true;

        _log.LogInformation(
            "Energy rebuild for {Device} {From:o}..{To:o}: deleted {Deleted}, created {Created}, {KWh:F3} kWh (was {Old:F3})",
            deviceId, fromUtc, toUtc, result.RowsDeleted, result.RowsCreated, result.PlannedKWh, result.ExistingKWh);

        return result;
    }

    public async Task<CounterEnergyAudit> AuditCountersAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new InvalidOperationException("شناسه دستگاه الزامی است");
        if (toUtc <= fromUtc)
            throw new InvalidOperationException("بازه تاریخ نامعتبر است");

        var id = deviceId.Trim();

        var audit = new CounterEnergyAudit
        {
            DeviceId = id,
            FromUtc = fromUtc,
            ToUtc = toUtc
        };

        // Baseline: the last cumulative reading before the period. Exactly the same rule
        // live ingestion and the rebuild use, so a clean history matches to the last 0.0001.
        var baseline = await _db.EnergySnapshots.AsNoTracking()
            .Where(s => s.DeviceId == id && s.Timestamp < fromUtc)
            .OrderByDescending(s => s.Timestamp)
            .Select(s => new Baseline(s.Timestamp, s.EnergyA, s.EnergyB, s.EnergyC))
            .FirstOrDefaultAsync(ct);

        audit.HasBaseline = baseline is not null;

        Reading? prev = baseline is null
            ? null
            : new Reading(baseline.Timestamp, baseline.EnergyA, baseline.EnergyB, baseline.EnergyC);

        decimal counterKWh = 0m;

        var query = _db.EnergySnapshots.AsNoTracking()
            .Where(s => s.DeviceId == id && s.Timestamp >= fromUtc && s.Timestamp < toUtc)
            .OrderBy(s => s.Timestamp)
            .ThenBy(s => s.Id)
            .Select(s => new Reading(s.Timestamp, s.EnergyA, s.EnergyB, s.EnergyC));

        // Streamed, not materialised: a year of 15-second telemetry is millions of rows.
        await foreach (var current in query.AsAsyncEnumerable().WithCancellation(ct))
        {
            audit.SnapshotsRead++;

            if (prev is null)
            {
                prev = current;
                continue;
            }

            var gap = current.Timestamp - prev.Timestamp;
            if (gap <= TimeSpan.Zero)
            {
                if (current.Total > prev.Total) prev = current;
                continue;
            }

            var hasCounter = (prev.EnergyA > 0 || prev.EnergyB > 0 || prev.EnergyC > 0)
                          && (current.EnergyA > 0 || current.EnergyB > 0 || current.EnergyC > 0);
            if (!hasCounter)
            {
                prev = current;
                continue;
            }

            var a = EnergyDeltaEngine.CumulativeDelta(prev.EnergyA, current.EnergyA, EnergyDeltaEngine.PzemEnergyRegisterMax);
            var b = EnergyDeltaEngine.CumulativeDelta(prev.EnergyB, current.EnergyB, EnergyDeltaEngine.PzemEnergyRegisterMax);
            var c = EnergyDeltaEngine.CumulativeDelta(prev.EnergyC, current.EnergyC, EnergyDeltaEngine.PzemEnergyRegisterMax);

            var maxPlausible = EnergyDeltaEngine.MaxPlausible(gap);
            if (a > maxPlausible || b > maxPlausible || c > maxPlausible)
            {
                // Same rule as ingestion and the rebuild: drop only the impossible phase.
                // Dropping the whole interval made this audit disagree with the live path
                // and under-report the counter total.
                if (a > maxPlausible) a = 0;
                if (b > maxPlausible) b = 0;
                if (c > maxPlausible) c = 0;
            }

            // Attribution must mirror ingestion exactly, otherwise a correct history would
            // look inconsistent:
            //   - a gap shorter than one hour is stored as ONE row stamped at the interval
            //     END (energy accrued over [prev, current] is attributed to current), so the
            //     whole delta counts iff current is inside the window;
            //   - a longer gap is spread over local-hour buckets stamped at each bucket's
            //     midpoint (DistributeByHour), so a bucket counts iff its midpoint is inside.
            if (gap >= TimeSpan.FromHours(1))
            {
                var buckets = EnergyDeltaEngine.DistributeByHour(
                    prev.Timestamp, current.Timestamp, a, b, c, IranTz);
                foreach (var bucket in buckets)
                {
                    if (bucket.Timestamp >= fromUtc && bucket.Timestamp < toUtc)
                        counterKWh += bucket.A + bucket.B + bucket.C;
                }
            }
            else if (current.Timestamp >= fromUtc && current.Timestamp < toUtc)
            {
                counterKWh += a + b + c;
            }

            prev = current;
        }

        audit.CounterKWh = Math.Round(counterKWh, 4);

        // The billing path's own view: same reader, same filters, same deduplication.
        var billedRows = await _snapshotReader.GetRangeAsync(id, fromUtc, toUtc, ct);
        audit.ConsumptionRows = billedRows.Count;
        audit.BilledKWh = Math.Round(billedRows.Sum(r => r.DeltaA + r.DeltaB + r.DeltaC), 4);

        audit.IsConsistent = ConsumptionIntegrityPolicy.IsConsistent(audit.CounterKWh, audit.BilledKWh);

        if (!audit.IsConsistent)
        {
            _log.LogError(
                "Counter/consumption divergence for {Device} {From:o}..{To:o}: counters={Counter:F3} kWh, billed={Billed:F3} kWh, diff={Diff:F3} kWh",
                id, fromUtc, toUtc, audit.CounterKWh, audit.BilledKWh, audit.DifferenceKWh);
        }

        return audit;
    }

    private static (DateTime fromUtc, DateTime toUtc) ResolveRange(EnergyRebuildRequest request)
    {
        var pc = new PersianCalendar();

        DateTime? fromLocal = null, toLocalExclusive = null;

        if (!string.IsNullOrWhiteSpace(request.FromDate))
            fromLocal = ParsePersian(request.FromDate, pc);
        if (!string.IsNullOrWhiteSpace(request.ToDate))
            toLocalExclusive = ParsePersian(request.ToDate, pc).AddDays(1);

        // Defaults: the last 31 days when no range is given (bounded work), or the
        // snapshots' own extent when only one side is provided.
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, IranTz);
        fromLocal ??= nowLocal.Date.AddDays(-31);
        toLocalExclusive ??= nowLocal.Date.AddDays(1);

        if ((toLocalExclusive.Value - fromLocal.Value).TotalDays > 400)
            throw new InvalidOperationException("بازه بازسازی بیش از ۴۰۰ روز است");

        return (TimeZoneInfo.ConvertTimeToUtc(fromLocal.Value, IranTz),
                TimeZoneInfo.ConvertTimeToUtc(toLocalExclusive.Value, IranTz));
    }

    private static DateTime ParsePersian(string value, PersianCalendar pc)
    {
        var parts = value.Trim().Split('/');
        if (parts.Length != 3
            || !int.TryParse(parts[0], out var y)
            || !int.TryParse(parts[1], out var m)
            || !int.TryParse(parts[2], out var d))
            throw new InvalidOperationException($"تاریخ شمسی نامعتبر است: {value}");

        try { return pc.ToDateTime(y, m, d, 0, 0, 0, 0); }
        catch (ArgumentOutOfRangeException) { throw new InvalidOperationException($"تاریخ شمسی نامعتبر است: {value}"); }
    }

    private sealed record Baseline(DateTime Timestamp, decimal EnergyA, decimal EnergyB, decimal EnergyC);
    private sealed record Reading(DateTime Timestamp, decimal EnergyA, decimal EnergyB, decimal EnergyC)
    {
        public decimal Total => EnergyA + EnergyB + EnergyC;
    }
}
