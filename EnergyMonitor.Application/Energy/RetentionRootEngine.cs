using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Signs the boundary of a pruned snapshot history.
///
/// Why this exists: pruning old rows must not look like tampering, and must not be usable to
/// hide tampering. The chain is a forward hash chain, so deleting a prefix leaves the surviving
/// first row with a <c>PrevHash</c> that points at a row which no longer exists — exactly the
/// signature of an attack ("someone deleted earlier rows"). A retention root distinguishes the
/// two cases: it is a signed statement, made at prune time, that says
/// "the row with these ticks and this PrevHash is the legitimate start of the retained history,
///  and the last removed row was this one".
///
/// The root is sealed with the same externally-held key as the anchors, recorded once per prune
/// (append-only), and verified on every integrity check. Consequences:
///   * a legitimate prune keeps the device <c>Intact</c> and the anchor still matches its head;
///   * deleting even one more row after the root breaks verification
///     (<c>retention_root_mismatch</c>);
///   * deleting *all* rows of a device that has a root is reported as <c>history_truncated</c>;
///   * rewriting the root row itself invalidates its signature.
/// </summary>
public static class RetentionRootEngine
{
    public const string FormatVersion = "retention-v1";

    /// <summary>Canonical payload. Field order and formatting are a contract: never change without a version bump.</summary>
    public static string BuildPayload(
        string deviceId,
        long firstRetainedTicks,
        string? firstRetainedPrevHash,
        int prunedRows,
        long prunedThroughTicks,
        string? prunedThroughHash,
        DateTime createdAtUtc)
    {
        var sb = new StringBuilder(256);
        sb.Append(FormatVersion).Append('|');
        sb.Append(deviceId).Append('|');
        sb.Append(firstRetainedTicks.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(firstRetainedPrevHash ?? "-").Append('|');
        sb.Append(prunedRows.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(prunedThroughTicks.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(prunedThroughHash ?? "-").Append('|');
        // Stored UTC wall-clock ticks. A value read back from SQL has Kind=Unspecified, while the
        // value at prune time has Kind=Utc; both must hash identically. ToUniversalTime() would
        // shift the Unspecified value by the server's local offset and break every verification.
        var createdTicks = createdAtUtc.Kind == DateTimeKind.Local
            ? createdAtUtc.ToUniversalTime().Ticks
            : createdAtUtc.Ticks;
        sb.Append(createdTicks.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    public static string Sign(
        string deviceId,
        long firstRetainedTicks,
        string? firstRetainedPrevHash,
        int prunedRows,
        long prunedThroughTicks,
        string? prunedThroughHash,
        DateTime createdAtUtc,
        string key)
    {
        var payload = BuildPayload(
            deviceId, firstRetainedTicks, firstRetainedPrevHash, prunedRows,
            prunedThroughTicks, prunedThroughHash, createdAtUtc);
        return ChainAnchorEngine.HmacHex(payload, key);
    }

    public static bool Verify(
        string deviceId,
        long firstRetainedTicks,
        string? firstRetainedPrevHash,
        int prunedRows,
        long prunedThroughTicks,
        string? prunedThroughHash,
        DateTime createdAtUtc,
        string signature,
        string key)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(signature)) return false;

        var payload = BuildPayload(
            deviceId, firstRetainedTicks, firstRetainedPrevHash, prunedRows,
            prunedThroughTicks, prunedThroughHash, createdAtUtc);
        var expected = ChainAnchorEngine.HmacHex(payload, key);

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(signature.ToUpperInvariant()));
    }
}

public enum RetentionRootStatus
{
    /// <summary>The device's history has never been pruned.</summary>
    None,

    /// <summary>Root signature valid and the retained history starts exactly where it says.</summary>
    Verified,

    /// <summary>Retained history does not start at the signed boundary (deleted or inserted prefix).</summary>
    Mismatch,

    /// <summary>Root row itself was altered, or the signing key changed.</summary>
    InvalidSignature
}
