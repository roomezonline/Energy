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
