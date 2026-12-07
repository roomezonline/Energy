using System.Runtime.CompilerServices;
using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

public class EnergySnapshotReader : IEnergySnapshotReader
{
    private readonly AppDbContext _db;

    public EnergySnapshotReader(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<EnergySnapshotRowDto>> GetRangeAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        // Same sanity bounds as billing/dashboard/reports (shared constant).
        var rows = await _db.EnergyConsumptions
            .Where(c => c.DeviceId == deviceId && c.Timestamp >= fromUtc && c.Timestamp < toUtc
                        && c.DeltaA >= 0 && c.DeltaA <= EnergyDeltaEngine.MaxStoredRowKWh
                        && c.DeltaB >= 0 && c.DeltaB <= EnergyDeltaEngine.MaxStoredRowKWh
                        && c.DeltaC >= 0 && c.DeltaC <= EnergyDeltaEngine.MaxStoredRowKWh)
            .OrderBy(c => c.Timestamp)
            .Select(c => new EnergySnapshotRowDto
            {
                DeviceId = c.DeviceId,
                Timestamp = c.Timestamp,
                DeltaA = c.DeltaA,
                DeltaB = c.DeltaB,
                DeltaC = c.DeltaC,
                PeakPowerA = c.PeakPowerA,
                PeakPowerB = c.PeakPowerB,
                PeakPowerC = c.PeakPowerC
            })
            .AsNoTracking()
            .ToListAsync(ct);

        // Legacy databases may contain duplicate rows for the same (device, timestamp)
        // because the identical retry was inserted twice. Each row represents the same
        // interval, so counting both would double the bill. Collapse them before any
        // aggregation; new writes are protected by the ingestion gate + unique path.
        return rows
            .GroupBy(r => (r.DeviceId, r.Timestamp))
            .Select(g => g.First())
            .OrderBy(r => r.Timestamp)
            .ToList();
    }

    public async IAsyncEnumerable<EnergySnapshotRowDto> StreamRangeAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var query = _db.EnergyConsumptions
            .AsNoTracking()
            .Where(c => c.DeviceId == deviceId && c.Timestamp >= fromUtc && c.Timestamp < toUtc
                        && c.DeltaA >= 0 && c.DeltaA <= EnergyDeltaEngine.MaxStoredRowKWh
                        && c.DeltaB >= 0 && c.DeltaB <= EnergyDeltaEngine.MaxStoredRowKWh
                        && c.DeltaC >= 0 && c.DeltaC <= EnergyDeltaEngine.MaxStoredRowKWh)
            .OrderBy(c => c.Timestamp)
            .Select(c => new EnergySnapshotRowDto
            {
                DeviceId = c.DeviceId,
                Timestamp = c.Timestamp,
                DeltaA = c.DeltaA,
                DeltaB = c.DeltaB,
                DeltaC = c.DeltaC,
                PeakPowerA = c.PeakPowerA,
                PeakPowerB = c.PeakPowerB,
                PeakPowerC = c.PeakPowerC
            });

        DateTime? lastTimestamp = null;
        await foreach (var row in query.AsAsyncEnumerable().WithCancellation(ct))
        {
            // ORDER BY Timestamp makes equal timestamps adjacent; a legacy retry pair describes
            // one interval, so keeping one of them is what prevents a double bill.
            if (lastTimestamp.HasValue && row.Timestamp == lastTimestamp.Value) continue;
            lastTimestamp = row.Timestamp;
            yield return row;
        }
    }

    public async Task<IReadOnlyList<SnapshotHourCount>> GetHourlySnapshotCountsAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        // Group in SQL: a month is ~720 rows per device instead of ~172 800 timestamps.
        // This runs on the (DeviceId, Timestamp) index that ingestion maintains.
        var rows = await _db.EnergySnapshots
            .AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Timestamp >= fromUtc && s.Timestamp < toUtc)
            .GroupBy(s => new { s.Timestamp.Year, s.Timestamp.Month, s.Timestamp.Day, s.Timestamp.Hour })
            .Select(g => new { g.Key.Year, g.Key.Month, g.Key.Day, g.Key.Hour, Count = g.Count() })
            .ToListAsync(ct);

        return rows
            .Select(r => new SnapshotHourCount(
                new DateTime(r.Year, r.Month, r.Day, r.Hour, 0, 0, DateTimeKind.Utc), r.Count))
            .OrderBy(r => r.HourUtc)
            .ToList();
    }

    public async Task<IReadOnlyList<RecoveredPeriod>> GetRecoveredPeriodsAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        // Overlap, not containment: an outage that started before the billing window and
        // ended inside it still covers the hours this period is missing.
        var rows = await _db.EnergyBackfillEpisodes
            .AsNoTracking()
            .Where(e => e.DeviceId == deviceId && e.ToUtc > fromUtc && e.FromUtc < toUtc)
            .Select(e => new { e.FromUtc, e.ToUtc, e.KWhA, e.KWhB, e.KWhC })
            .ToListAsync(ct);

        return rows
            .Select(r => new RecoveredPeriod(r.FromUtc, r.ToUtc, r.KWhA + r.KWhB + r.KWhC))
            .OrderBy(r => r.FromUtc)
            .ToList();
    }

    public async Task<ConsumptionTotals> GetDedupedTotalsAsync(
        IReadOnlyCollection<string> deviceIds, DateTime fromUtc, DateTime toUtc,
        CancellationToken ct = default)
    {
        var totals = new ConsumptionTotals();
        if (deviceIds.Count == 0) return totals;

        // SUM over a derived table that first collapses equal timestamps. Written as SQL
        // because EF cannot translate "SUM(MAX(x) GROUP BY t)" and materialising a month of
        // 15-second rows (~172 800/device) just to add three numbers would be wasteful.
        var ids = deviceIds.Distinct().ToList();
        var values = new List<(string Name, object Value)>(ids.Count + 3);
        var names = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "@d" + i;
            names.Add(name);
            values.Add((name, ids[i]));
        }
        values.Add(("@from", fromUtc));
        values.Add(("@to", toUtc));
        values.Add(("@max", EnergyDeltaEngine.MaxStoredRowKWh));

        var sql = $@"
SELECT ISNULL(SUM(t.A), 0) AS A, ISNULL(SUM(t.B), 0) AS B, ISNULL(SUM(t.C), 0) AS C
FROM (
    SELECT [Timestamp], DeviceId,
           MAX(DeltaA) AS A, MAX(DeltaB) AS B, MAX(DeltaC) AS C
    FROM dbo.EnergyConsumptions
    WHERE DeviceId IN ({string.Join(", ", names)})
      AND [Timestamp] >= @from AND [Timestamp] < @to
      AND DeltaA >= 0 AND DeltaA <= @max
      AND DeltaB >= 0 AND DeltaB <= @max
      AND DeltaC >= 0 AND DeltaC <= @max
    GROUP BY [Timestamp], DeviceId
) t;";

        var conn = _db.Database.GetDbConnection();
        var opened = false;
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
            opened = true;
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value;
                cmd.Parameters.Add(p);
            }
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                totals.A = reader.IsDBNull(0) ? 0 : Convert.ToDecimal(reader.GetValue(0));
                totals.B = reader.IsDBNull(1) ? 0 : Convert.ToDecimal(reader.GetValue(1));
                totals.C = reader.IsDBNull(2) ? 0 : Convert.ToDecimal(reader.GetValue(2));
            }
        }
        finally
        {
            if (opened) await conn.CloseAsync();
        }

        return totals;
    }

    public async Task<IReadOnlyList<PowerSampleRowDto>> GetPowerSamplesAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var rows = new List<PowerSampleRowDto>();
        await foreach (var row in StreamPowerSamplesAsync(deviceId, fromUtc, toUtc, ct))
            rows.Add(row);
        return rows;
    }

    /// <summary>
    /// Streams raw electrical samples oldest-first without materialising the whole
    /// period. A year of 15-second telemetry is ~2.1 million rows per device; loading
    /// them into a list can exhaust memory and take the whole server down mid-billing.
    /// Rows sharing one timestamp are exact legacy retries and are collapsed here, so
    /// every consumer sees each interval once.
    /// </summary>
    public async IAsyncEnumerable<PowerSampleRowDto> StreamPowerSamplesAsync(
        string deviceId,
        DateTime fromUtc,
        DateTime toUtc,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var query = _db.EnergySnapshots
            .AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Timestamp >= fromUtc && s.Timestamp < toUtc)
            .OrderBy(s => s.Timestamp)
            .Select(s => new PowerSampleRowDto
            {
                Timestamp = s.Timestamp,
                VoltageA = s.VoltageA,
                CurrentA = s.CurrentA,
                PowerA = s.PowerA,
                VoltageB = s.VoltageB,
                CurrentB = s.CurrentB,
                PowerB = s.PowerB,
                VoltageC = s.VoltageC,
                CurrentC = s.CurrentC,
                PowerC = s.PowerC
            });

        DateTime? lastTimestamp = null;
        await foreach (var row in query.AsAsyncEnumerable().WithCancellation(ct))
        {
            // ORDER BY Timestamp guarantees equal timestamps are adjacent.
            if (lastTimestamp.HasValue && row.Timestamp == lastTimestamp.Value) continue;
            lastTimestamp = row.Timestamp;
            yield return row;
        }
    }

    public async Task<WeightedPfSums?> GetWeightedPfAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var sums = await _db.EnergySnapshots
            .Where(s => s.DeviceId == deviceId && s.Timestamp >= fromUtc && s.Timestamp < toUtc)
            .GroupBy(_ => 1)
            .Select(g => new WeightedPfSums
            {
                WeightedA = g.Sum(s => s.PfA > 0 && s.PfA <= 1 && s.PowerA > 0 ? s.PfA * s.PowerA : 0m),
                WeightA = g.Sum(s => s.PfA > 0 && s.PfA <= 1 && s.PowerA > 0 ? s.PowerA : 0m),

                WeightedB = g.Sum(s => s.PfB > 0 && s.PfB <= 1 && s.PowerB > 0 ? s.PfB * s.PowerB : 0m),
                WeightB = g.Sum(s => s.PfB > 0 && s.PfB <= 1 && s.PowerB > 0 ? s.PowerB : 0m),

                WeightedC = g.Sum(s => s.PfC > 0 && s.PfC <= 1 && s.PowerC > 0 ? s.PfC * s.PowerC : 0m),
                WeightC = g.Sum(s => s.PfC > 0 && s.PfC <= 1 && s.PowerC > 0 ? s.PowerC : 0m)
            })
            .FirstOrDefaultAsync(ct);

        if (sums is null) return null;
        if (sums.WeightA <= 0 && sums.WeightB <= 0 && sums.WeightC <= 0) return null;
        return sums;
    }
}
