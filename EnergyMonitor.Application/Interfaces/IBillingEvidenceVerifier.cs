namespace EnergyMonitor.Application.Interfaces;

/// <summary>
/// One reason the evidence behind a billed period is not trustworthy.
/// </summary>
public sealed class BillingEvidenceIssue
{
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>"chain" = raw snapshot history edited/broken, "anchor" = sealed head missing/invalid.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>Human-readable (Persian) explanation, safe to show to an operator.</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// Verifies that the raw rows a bill is about to be computed from are still the rows that were
/// written, and still match the externally sealed head.
///
/// This is deliberately not a "repair" service: it only reports. Billing decides what to do with
/// the report, and the default decision is to refuse.
/// </summary>
public interface IBillingEvidenceVerifier
{
    /// <summary>
    /// Verifies the snapshot window [fromUtc, toUtc] of one device, including the baseline row
    /// immediately at/before <paramref name="fromUtc"/> (the row the first billed delta depends
    /// on), and compares the device's latest signed anchor with the stored history.
    /// </summary>
    Task<IReadOnlyList<BillingEvidenceIssue>> VerifyAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);
}
