using EnergyMonitor.Application.Interfaces;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// The "is this comparison worth anything?" gate for meter calibration.
///
/// A validated calibration certifies a meter for years of billing, so the comparison must
/// be based on enough evidence. A 45-minute window with four samples can agree by rounding
/// alone and would then authorise invoices the meter never earned. The thresholds below
/// are deliberately far looser than the normal publish cadence (one sample every 15 s):
/// they only exclude windows that are short or mostly empty.
///
/// This lives in the application layer (not in the controller) so the exact same rule is
/// unit-testable and can never drift between preview and validation.
/// </summary>
public static class CalibrationEvidenceEngine
{
    /// <summary>Shortest honest comparison window.</summary>
    public static readonly TimeSpan MinWindow = TimeSpan.FromHours(1);

    /// <summary>Minimum share of the window that must actually contain samples.</summary>
    public const decimal MinCoveragePercent = 90m;

    /// <summary>Minimum number of stored samples inside the window.</summary>
    public const int MinSamples = 12;

    public static CalibrationEvidence Evaluate(
        IReadOnlyList<EnergySnapshotRowDto> rows, DateTime fromUtc, DateTime toUtc)
    {
        var intervalHours = (decimal)(toUtc - fromUtc).TotalHours;

        // Coverage is measured from the span actually covered by samples, not from the
        // row count: 500 samples squeezed into one hour of a 30-day window still cover
        // only ~0.1 % of the window.
        var coveredHours = rows.Count > 1
            ? (decimal)(rows[^1].Timestamp - rows[0].Timestamp).TotalHours
            : 0m;

        if (coveredHours < 0) coveredHours = 0m; // rows should be sorted; never trust input

        var coveragePercent = intervalHours > 0
            ? Math.Round(Math.Min(100m, coveredHours / intervalHours * 100m), 1)
            : 0m;

        return new CalibrationEvidence(
            SampleCount: rows.Count,
            IntervalHours: Math.Round(intervalHours, 2),
            CoveredHours: Math.Round(coveredHours, 2),
            CoveragePercent: coveragePercent,
            HasMinimumWindow: intervalHours >= (decimal)MinWindow.TotalHours,
            HasMinimumCoverage: coveragePercent >= MinCoveragePercent,
            HasMinimumSamples: rows.Count >= MinSamples);
    }
}

/// <summary>
/// Quantity-of-evidence result. Kept separate from the numerical comparison so a caller
/// can show exactly *why* a window is not yet usable instead of a generic failure.
/// </summary>
public sealed record CalibrationEvidence(
    int SampleCount,
    decimal IntervalHours,
    decimal CoveredHours,
    decimal CoveragePercent,
    bool HasMinimumWindow,
    bool HasMinimumCoverage,
    bool HasMinimumSamples)
{
    public bool IsSufficient => HasMinimumWindow && HasMinimumCoverage && HasMinimumSamples;

    public IReadOnlyList<string> Issues()
    {
        var issues = new List<string>(3);
        if (!HasMinimumWindow)
            issues.Add($"بازهٔ مقایسه باید حداقل {CalibrationEvidenceEngine.MinWindow.TotalHours:0} ساعت باشد (بازه {IntervalHours:0.##} ساعت است)");
        if (!HasMinimumCoverage)
            issues.Add($"پوشش داده {CoveragePercent:0.#}٪ است؛ حداقل {CalibrationEvidenceEngine.MinCoveragePercent:0}٪ لازم است");
        if (!HasMinimumSamples)
            issues.Add($"تعداد نمونهٔ ثبت‌شده {SampleCount} است؛ حداقل {CalibrationEvidenceEngine.MinSamples} نمونه لازم است");
        return issues;
    }
}
