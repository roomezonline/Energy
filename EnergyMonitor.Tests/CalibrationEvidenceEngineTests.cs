using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;

namespace EnergyMonitor.Tests;

/// <summary>
/// The evidence gate decides whether a calibration window is trustworthy enough to
/// certify a meter for billing. These tests pin the rule itself (length, coverage,
/// sample count, and that coverage is span-based rather than row-count-based) so a
/// preview can never claim "eligible" while validation would refuse — or vice versa.
/// </summary>
public class CalibrationEvidenceEngineTests
{
    private static readonly DateTime From = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<EnergySnapshotRowDto> Dense(DateTime from, TimeSpan duration, TimeSpan step)
    {
        var rows = new List<EnergySnapshotRowDto>();
        for (var t = TimeSpan.Zero; t < duration; t += step)
        {
            rows.Add(new EnergySnapshotRowDto
            {
                Timestamp = from + t,
                DeltaA = 0.01m,
                DeltaB = 0.01m,
                DeltaC = 0.01m
            });
        }
        return rows;
    }

    [Fact]
    public void DenseFullHour_Passes()
    {
        var rows = Dense(From, TimeSpan.FromHours(1), TimeSpan.FromSeconds(15));

        var e = CalibrationEvidenceEngine.Evaluate(rows, From, From.AddHours(1));

        Assert.True(e.IsSufficient);
        Assert.Empty(e.Issues());
    }

    [Fact]
    public void ShortWindow_IsRejected_EvenWhenPerfectlyDense()
    {
        // 45 minutes of flawless 15 s telemetry: numerically convincing, evidentially not.
        var rows = Dense(From, TimeSpan.FromMinutes(45), TimeSpan.FromSeconds(15));

        var e = CalibrationEvidenceEngine.Evaluate(rows, From, From.AddMinutes(45));

        Assert.False(e.IsSufficient);
        Assert.False(e.HasMinimumWindow);
        Assert.Single(e.Issues());
    }

    [Fact]
    public void TooFewSamples_IsRejected()
    {
        // A long window with only 5 readings (device offline most of the day).
        var rows = Dense(From, TimeSpan.FromHours(4), TimeSpan.FromHours(1)); // 4 rows

        var e = CalibrationEvidenceEngine.Evaluate(rows, From, From.AddHours(4));

        Assert.False(e.IsSufficient);
        Assert.False(e.HasMinimumSamples);
        Assert.Contains(e.Issues(), i => i.Contains("نمونه"));
    }

    [Fact]
    public void CoverageIsSpanBased_NotRowCountBased()
    {
        // 500 samples inside a single hour of a 30-day window: high row count, 0.1 % coverage.
        var rows = Dense(From, TimeSpan.FromHours(1), TimeSpan.FromSeconds(7.2));
        Assert.True(rows.Count >= 400);

        var e = CalibrationEvidenceEngine.Evaluate(rows, From, From.AddDays(30));

        Assert.False(e.IsSufficient);
        Assert.True(e.SampleCount >= CalibrationEvidenceEngine.MinSamples);
        Assert.True(e.CoveragePercent < CalibrationEvidenceEngine.MinCoveragePercent);
    }

    [Fact]
    public void RightAtTheThresholds_Passes()
    {
        // Exactly 1 hour, exactly 12 samples, essentially full span coverage.
        var rows = Dense(From, TimeSpan.FromHours(1), TimeSpan.FromMinutes(5)); // 12 rows, last at +55m
        // Make the covered span end at the window end so coverage is 100 %.
        rows[^1].Timestamp = From.AddHours(1).AddSeconds(-1);
        Assert.Equal(CalibrationEvidenceEngine.MinSamples, rows.Count);

        var e = CalibrationEvidenceEngine.Evaluate(rows, From, From.AddHours(1));

        Assert.True(e.IsSufficient, $"issues: {string.Join(" | ", e.Issues())}");
        Assert.Equal(100m, e.CoveragePercent);
    }

    [Fact]
    public void EmptyWindow_IsRejectedWithAllReasons()
    {
        var e = CalibrationEvidenceEngine.Evaluate(Array.Empty<EnergySnapshotRowDto>(), From, From.AddDays(7));

        Assert.False(e.IsSufficient);
        Assert.Equal(0, e.SampleCount);
        // The window itself is long enough, so exactly coverage and sample-count fail.
        Assert.Equal(2, e.Issues().Count);
        Assert.True(e.HasMinimumWindow);
        Assert.False(e.HasMinimumCoverage);
        Assert.False(e.HasMinimumSamples);
    }

    [Fact]
    public void InvertedTimestamps_CannotProduceNegativeCoverage()
    {
        var rows = new List<EnergySnapshotRowDto>
        {
            new() { Timestamp = From.AddHours(2) },
            new() { Timestamp = From.AddHours(1) }
        };

        var e = CalibrationEvidenceEngine.Evaluate(rows, From, From.AddHours(3));

        Assert.Equal(0m, e.CoveredHours);
        Assert.Equal(0m, e.CoveragePercent);
    }
}
