using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// One stored snapshot expressed as the values that are actually committed to the database.
/// The numeric scales mirror the column definitions exactly (see <c>EnergySnapshots</c>);
/// hashing the rounded-to-column-scale value means the hash computed at ingestion time and
/// the hash recomputed from a later SELECT of the same row are identical.
/// </summary>
public sealed class SnapshotChainNode
{
    public string DeviceId { get; init; } = string.Empty;
    public long TimestampTicks { get; init; }

    public decimal VoltageA { get; init; }
    public decimal CurrentA { get; init; }
    public decimal PowerA { get; init; }
    public decimal PfA { get; init; }
    public decimal EnergyA { get; init; }

    public decimal VoltageB { get; init; }
    public decimal CurrentB { get; init; }
    public decimal PowerB { get; init; }
    public decimal PfB { get; init; }
    public decimal EnergyB { get; init; }

    public decimal VoltageC { get; init; }
    public decimal CurrentC { get; init; }
    public decimal PowerC { get; init; }
    public decimal PfC { get; init; }
    public decimal EnergyC { get; init; }

    public decimal Frequency { get; init; }
    public decimal Temperature { get; init; }
    public decimal TotalPower { get; init; }

    /// <summary>Record hash of the previous row in the chain (null = first row).</summary>
    public string? PrevHash { get; init; }

    /// <summary>Stored record hash, when verifying an existing row.</summary>
    public string? RecordHash { get; init; }
}

/// <summary>
/// Tamper-evident chaining for the raw meter snapshots.
///
/// Why: <c>EnergySnapshots</c> holds the lifetime PZEM counters, which are the only
/// authoritative source of billed energy. Without a chain, anyone with write access to the
/// database can silently rewrite a counter and every downstream number (consumption,
/// invoices) follows along. Chaining makes that detectable: each row commits to its own
/// measurements and to the hash of the previous row of the same device, so an edit,
/// deletion or insertion breaks the chain at exactly the first affected row.
///
/// Honest limitation: this detects tampering, it does not prevent it. A determined attacker
/// who can recompute the whole chain (and every anchor) after editing old rows can still
/// produce a self-consistent fake history. Preventing that requires exporting/sealing the
/// head hash outside this database (signed export, external timestamp authority, WORM
/// storage). What this guarantees is that ordinary edits, partial deletes, replication
/// drift and accidental corruption are all caught rather than silently billed.
/// </summary>
public static class SnapshotChainEngine
{
    public const int HashLength = 64;

    // Column scales in EnergySnapshots. If a column scale ever changes, verification
    // fails loudly — which is the correct behaviour for a sealed history.
    private const int ScaleVoltage = 2;
    private const int ScaleCurrent = 3;
    private const int ScalePower = 4;
    private const int ScalePf = 3;
    private const int ScaleEnergy = 4;
    private const int ScaleFrequency = 3;
    private const int ScaleTemperature = 2;

    /// <summary>
    /// Canonical byte representation. Deliberately boring: fixed field order, invariant
    /// culture, fixed decimal places, no optional whitespace. Any change here is a format
    /// version change and must bump <see cref="FormatVersion"/>.
    /// </summary>
    public const string FormatVersion = "snap-v1";

    public static string ComputeRecordHash(SnapshotChainNode node)
    {
        var canonical = BuildCanonical(node);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes);
    }

    /// <summary>
    /// Returns the exact string that is hashed. Exposed so break reports can be reasoned
    /// about and diffed without reimplementing the format.
    /// </summary>
    public static string BuildCanonical(SnapshotChainNode node)
    {
        var sb = new StringBuilder(320);
        sb.Append(FormatVersion).Append('|');
        sb.Append(node.DeviceId).Append('|');
        sb.Append(node.TimestampTicks.ToString(CultureInfo.InvariantCulture));

        Append(sb, node.VoltageA, ScaleVoltage);
        Append(sb, node.CurrentA, ScaleCurrent);
        Append(sb, node.PowerA, ScalePower);
        Append(sb, node.PfA, ScalePf);
        Append(sb, node.EnergyA, ScaleEnergy);

        Append(sb, node.VoltageB, ScaleVoltage);
        Append(sb, node.CurrentB, ScaleCurrent);
        Append(sb, node.PowerB, ScalePower);
        Append(sb, node.PfB, ScalePf);
        Append(sb, node.EnergyB, ScaleEnergy);

        Append(sb, node.VoltageC, ScaleVoltage);
        Append(sb, node.CurrentC, ScaleCurrent);
        Append(sb, node.PowerC, ScalePower);
        Append(sb, node.PfC, ScalePf);
        Append(sb, node.EnergyC, ScaleEnergy);

        Append(sb, node.Frequency, ScaleFrequency);
        Append(sb, node.Temperature, ScaleTemperature);
        Append(sb, node.TotalPower, ScalePower);

        sb.Append('|').Append(node.PrevHash ?? "-");
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, decimal value, int scale)
    {
        // SQL Server rounds decimal conversions away from zero; match it so the in-memory
        // value and the persisted value hash identically.
        var rounded = Math.Round(value, scale, MidpointRounding.AwayFromZero);

        // decimal keeps a sign bit for negative zero; normalize so -0.0000 and 0.0000
        // cannot produce two different hashes for the same stored value.
        if (rounded == 0m) rounded = 0m;

        sb.Append('|').Append(rounded.ToString("F" + scale, CultureInfo.InvariantCulture));
    }
}

public enum SnapshotChainStatus
{
    /// <summary>No chained rows for this device (data written before chaining existed).</summary>
    Unchained,

    Intact,

    Broken
}

public sealed class SnapshotChainVerification
{
    public string DeviceId { get; init; } = string.Empty;
    public int TotalRows { get; set; }
    public int ChainedRows { get; set; }

    /// <summary>Rows before the first chained row: written by an older build, not forged.</summary>
    public int LegacyRows { get; set; }

    public SnapshotChainStatus Status { get; set; } = SnapshotChainStatus.Unchained;

    public bool IsIntact => Status == SnapshotChainStatus.Intact;

    public string? HeadHash { get; set; }
    public long? HeadTicks { get; set; }

    public int? FirstBreakRow { get; set; }
    public long? FirstBreakTicks { get; set; }
    public string? BreakReason { get; set; }
    public string? BreakExpected { get; set; }
    public string? BreakActual { get; set; }

    // ---- External anchor comparison (see ChainAnchorEngine) ----
    public AnchorStatus AnchorStatus { get; set; } = AnchorStatus.None;
    public string? AnchoredHeadHash { get; set; }
    public long? AnchoredHeadTicks { get; set; }
    public DateTime? AnchoredAtUtc { get; set; }
    public int? AnchoredRowCount { get; set; }
    public bool AnchorSignatureValid { get; set; }

    /// <summary>Set only for a forced re-anchor after a broken seal (acknowledged rewrite).</summary>
    public string? AnchorNote { get; set; }

    // ---- Retention root (see RetentionRootEngine) ----

    /// <summary>
    /// Start of the chain as actually observed. Compared with the signed retention root to prove
    /// that a pruned history was cut by this system, not by an attacker.
    /// </summary>
    public long? FirstSeenTicks { get; set; }
    public string? FirstSeenPrevHash { get; set; }

    public RetentionRootStatus RetentionStatus { get; set; } = RetentionRootStatus.None;
    public int? RetentionPrunedRows { get; set; }
    public long? RetentionFirstRetainedTicks { get; set; }
    public DateTime? RetentionAtUtc { get; set; }
    public string? RetentionNote { get; set; }
    public bool RetentionSignatureValid { get; set; }
}

/// <summary>
/// Streaming verifier: constant memory regardless of how many rows the device produced.
/// Feed rows in strictly ascending <c>Timestamp</c> order (the ingestion contract).
/// </summary>
public sealed class SnapshotChainVerifier
{
    private readonly SnapshotChainVerification _result;
    private readonly bool _allowUnknownFirstLink;
    private bool _started;
    private bool _broken;
    private string? _expectedPrev;

    /// <param name="allowUnknownFirstLink">
    /// True when the first fed row is not the first row of the device (windowed verification):
    /// its <c>PrevHash</c> points outside the window, so it cannot be checked. Every following
    /// row is still checked against its predecessor, so edits/deletes inside the window are
    /// caught; edits strictly before the window are the whole-history check's job.
    /// </param>
    public SnapshotChainVerifier(string deviceId, bool allowUnknownFirstLink = false)
    {
        _result = new SnapshotChainVerification { DeviceId = deviceId };
        _allowUnknownFirstLink = allowUnknownFirstLink;
    }

    public void Feed(SnapshotChainNode node)
    {
        _result.TotalRows++;

        if (_broken) return;

        if (string.IsNullOrEmpty(node.RecordHash))
        {
            if (!_started)
            {
                // Pre-chain history: recorded honestly as legacy, not as a violation.
                _result.LegacyRows++;
                return;
            }

            Break(node, "missing_hash", _expectedPrev, null);
            return;
        }

        if (!_started)
        {
            _started = true;
            // Full history: the first row must not claim a predecessor (a non-null PrevHash
            // means earlier rows were deleted). Windowed: seed with the observed link.
            _expectedPrev = _allowUnknownFirstLink ? node.PrevHash : null;

            // Recorded for the retention-root comparison in the caller.
            _result.FirstSeenTicks = node.TimestampTicks;
            _result.FirstSeenPrevHash = node.PrevHash;
        }

        if (!string.Equals(node.PrevHash, _expectedPrev, StringComparison.Ordinal))
        {
            Break(node, "prev_mismatch", _expectedPrev, node.PrevHash);
            return;
        }

        var computed = SnapshotChainEngine.ComputeRecordHash(node);
        if (!string.Equals(computed, node.RecordHash, StringComparison.Ordinal))
        {
            Break(node, "hash_mismatch", computed, node.RecordHash);
            return;
        }

        _result.ChainedRows++;
        _expectedPrev = node.RecordHash;
        _result.HeadHash = node.RecordHash;
        _result.HeadTicks = node.TimestampTicks;
    }

    private void Break(SnapshotChainNode node, string reason, string? expected, string? actual)
    {
        _broken = true;
        _result.FirstBreakRow = _result.TotalRows;
        _result.FirstBreakTicks = node.TimestampTicks;
        _result.BreakReason = reason;
        _result.BreakExpected = expected;
        _result.BreakActual = actual;
    }

    public SnapshotChainVerification Complete()
    {
        _result.Status = _broken
            ? SnapshotChainStatus.Broken
            : _started
                ? SnapshotChainStatus.Intact
                : SnapshotChainStatus.Unchained;

        return _result;
    }
}
