namespace EnergyMonitor.Data;

/// <summary>
/// A signed record of one device's chain head at a point in time.
///
/// The hash chain makes edits detectable *inside* the database. It cannot stop someone with
/// full write access from re-hashing the whole history. Anchors close that gap: the head hash
/// is copied out and signed with a key that is not stored in the database, so a rewritten
/// history no longer matches the anchored head and the signature proves the anchor itself was
/// not altered.
/// </summary>
public class EnergyChainAnchor
{
    public int Id { get; set; }
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Record hash of the last chained snapshot at anchoring time.</summary>
    public string HeadHash { get; set; } = string.Empty;

    /// <summary>UTC ticks of that snapshot's timestamp.</summary>
    public long HeadTicks { get; set; }

    /// <summary>Number of chained rows the device had when anchored.</summary>
    public int RowCount { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>HMAC-SHA256 over the canonical anchor payload (key held outside the DB).</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>
    /// Why this seal was created when the previous seal was already broken (forced re-anchor).
    /// Null for normal seals. This is context, not part of the signed payload, so a rewritten
    /// note cannot forge a seal — it only documents the acknowledgment.
    /// </summary>
    public string? Note { get; set; }
}
