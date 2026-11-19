using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Application.Interfaces;

public interface IEnergySnapshotReader
{
    Task<IReadOnlyList<EnergySnapshotRowDto>> GetRangeAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    /// <summary>
    /// Number of stored telemetry snapshots per clock hour. Used to decide whether a
    /// billing period was actually measured; snapshots are stored for every publish
    /// (including zero-consumption periods), so their density is the honest heartbeat
    /// signal — consumption rows are only written when energy flowed.
    /// </summary>
    Task<IReadOnlyList<SnapshotHourCount>> GetHourlySnapshotCountsAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    /// <summary>
    /// Raw per-phase electrical samples for demand/consistency checks. Demand must be
    /// computed from the actual power series (15-minute averages), never from the
    /// single largest row, otherwise one noisy sample sets the demand charge.
    /// Materialising variant; prefer <see cref="StreamPowerSamplesAsync"/> for long periods.
    /// </summary>
    Task<IReadOnlyList<PowerSampleRowDto>> GetPowerSamplesAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    /// <summary>
    /// Same data as <see cref="GetPowerSamplesAsync"/> but streamed oldest-first and
    /// de-duplicated by timestamp, so billing can fold a year of telemetry into 15-minute
    /// windows with bounded memory.
    /// </summary>
    IAsyncEnumerable<PowerSampleRowDto> StreamPowerSamplesAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    /// <summary>
    /// Power/energy-weighted power factor per phase for the period.
    ///
    /// Weight = active power of the sample (W). Because snapshots are taken at a fixed
    /// cadence, Σ(Pf×P)/Σ(P) is the same as weighting by consumed energy, and it is the
    /// physically correct average (a simple arithmetic mean over samples over-weights
    /// idle periods). Each phase is filtered independently — the previous implementation
    /// required PfA, PfB and PfC to be non-zero on the *same* row, so a single phase with
    /// no load (or a sensor glitch) removed the entire period from the average.
    ///
    /// Returns null when no usable sample exists at all.
    /// </summary>
    Task<WeightedPfSums?> GetWeightedPfAsync(string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);
}

public class EnergySnapshotRowDto
{
    public string DeviceId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
    public decimal DeltaA { get; set; }
    public decimal DeltaB { get; set; }
    public decimal DeltaC { get; set; }
    public decimal PeakPowerA { get; set; }
    public decimal PeakPowerB { get; set; }
    public decimal PeakPowerC { get; set; }
    public decimal TotalPower => PeakPowerA + PeakPowerB + PeakPowerC;
}

/// <summary>
/// One instantaneous electrical sample. Kept per phase so an impossible value
/// (power above V×I) can be discarded before it reaches demand billing.
/// </summary>
public class PowerSampleRowDto
{
    public DateTime Timestamp { get; set; }
    public decimal VoltageA { get; set; }
    public decimal CurrentA { get; set; }
    public decimal PowerA { get; set; }
    public decimal VoltageB { get; set; }
    public decimal CurrentB { get; set; }
    public decimal PowerB { get; set; }
    public decimal VoltageC { get; set; }
    public decimal CurrentC { get; set; }
    public decimal PowerC { get; set; }
}

/// <summary>
/// Raw weighted sums for PF aggregation, so several devices can be combined exactly
/// (Σ(pf×W) and Σ(W) are additive; averages are not).
/// </summary>
public class WeightedPfSums
{
    public decimal WeightedA { get; set; }
    public decimal WeightedB { get; set; }
    public decimal WeightedC { get; set; }

    public decimal WeightA { get; set; }
    public decimal WeightB { get; set; }
    public decimal WeightC { get; set; }

    public decimal? PfA => WeightA > 0 ? WeightedA / WeightA : null;
    public decimal? PfB => WeightB > 0 ? WeightedB / WeightB : null;
    public decimal? PfC => WeightC > 0 ? WeightedC / WeightC : null;

    public void Add(WeightedPfSums other)
    {
        WeightedA += other.WeightedA;
        WeightedB += other.WeightedB;
        WeightedC += other.WeightedC;
        WeightA += other.WeightA;
        WeightB += other.WeightB;
        WeightC += other.WeightC;
    }
}
