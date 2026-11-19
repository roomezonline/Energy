namespace EnergyMonitor.Application.Interfaces;

/// <summary>
/// Rebuilds derived consumption rows from the authoritative cumulative meter snapshots.
/// The snapshots are the only raw source of truth (they hold the PZEM lifetime counters),
/// so a corrupted/duplicated history can always be regenerated deterministically.
/// </summary>
public class EnergyRebuildRequest
{
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Persian "yyyy/MM/dd" (inclusive). Null = from the first stored snapshot.</summary>
    public string? FromDate { get; set; }

    /// <summary>Persian "yyyy/MM/dd" (inclusive). Null = up to now.</summary>
    public string? ToDate { get; set; }

    /// <summary>When true (default) nothing is written and only the comparison is returned.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>Delete the existing consumption rows in the range before inserting the rebuilt ones.</summary>
    public bool ReplaceExisting { get; set; } = true;
}

public class EnergyRebuildResult
{
    public string DeviceId { get; set; } = string.Empty;
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }

    public int SnapshotsRead { get; set; }
    public int SnapshotsWithoutCounter { get; set; }
    public int RejectedJumps { get; set; }

    public int ExistingRows { get; set; }
    public decimal ExistingKWh { get; set; }

    public int PlannedRows { get; set; }
    public decimal PlannedKWh { get; set; }
    public decimal DifferenceKWh => PlannedKWh - ExistingKWh;

    public int RowsDeleted { get; set; }
    public int RowsCreated { get; set; }
    public bool Applied { get; set; }

    public List<string> Warnings { get; set; } = new();
}

public interface IEnergyReconciliationService
{
    Task<EnergyRebuildResult> RebuildAsync(EnergyRebuildRequest request, CancellationToken ct = default);

    /// <summary>
    /// Read-only, memory-constant comparison for an exact UTC period: the energy implied by
    /// the cumulative counters in <c>EnergySnapshots</c> versus the energy the billing path
    /// would read from <c>EnergyConsumptions</c>. Used as a billing gate so an edited derived
    /// row cannot silently change an invoice.
    /// </summary>
    Task<CounterEnergyAudit> AuditCountersAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);
}

public sealed class CounterEnergyAudit
{
    public string DeviceId { get; set; } = string.Empty;
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }

    /// <summary>Energy derived from the authoritative cumulative counters.</summary>
    public decimal CounterKWh { get; set; }

    /// <summary>Energy the billing path reads from the derived consumption rows.</summary>
    public decimal BilledKWh { get; set; }

    public decimal DifferenceKWh => Math.Round(CounterKWh - BilledKWh, 4);

    public long SnapshotsRead { get; set; }
    public int ConsumptionRows { get; set; }

    /// <summary>
    /// True when a snapshot exists before the period, so the first in-period interval can be
    /// measured. False means the counter total is necessarily a lower bound.
    /// </summary>
    public bool HasBaseline { get; set; }

    /// <summary>True when the two totals agree within the materiality tolerance.</summary>
    public bool IsConsistent { get; set; }
}
