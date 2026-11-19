namespace EnergyMonitor.Data;

/// <summary>
/// Append-only record of one retention cut for one device: which row became the first retained
/// row, and which row was the last one removed. Signed with the external anchor key, so after a
/// prune the chain is still provably continuous from the new start and any *further* deletion is
/// still detected (see <c>RetentionRootEngine</c>).
///
/// Rows are never updated or deleted.
/// </summary>
public class EnergySnapshotRetentionRoot
{
    public int Id { get; set; }
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Ticks of the first retained snapshot (= the new start of the chain).</summary>
    public long FirstRetainedTicks { get; set; }

    /// <summary>Record hash of the removed row that preceded the first retained row.</summary>
    public string? FirstRetainedPrevHash { get; set; }

    public int PrunedRows { get; set; }

    /// <summary>Ticks of the newest removed row.</summary>
    public long PrunedThroughTicks { get; set; }

    /// <summary>Record hash of the newest removed row.</summary>
    public string? PrunedThroughHash { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>HMAC-SHA256 over the canonical <c>retention-v1</c> payload.</summary>
    public string Signature { get; set; } = string.Empty;

    public string? Note { get; set; }
}
