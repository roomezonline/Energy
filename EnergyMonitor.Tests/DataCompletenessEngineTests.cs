using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// The billing-period completeness gate. Calibration proves the meter counts correctly;
/// these tests pin the second, independent question — was the meter actually reporting for
/// the whole period? A silent week of missing telemetry must not become a silent week of
/// unbilled energy on a "final" invoice.
/// </summary>
public class DataCompletenessEngineTests
{
    private static readonly DateTime Start = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<SnapshotHourCount> Hours(int count, int samplesPerHour = 240, int skipFrom = -1, int skipTo = -1)
    {
        var list = new List<SnapshotHourCount>();
        for (var i = 0; i < count; i++)
        {
            if (skipFrom >= 0 && i >= skipFrom && i <= skipTo) continue;
            list.Add(new SnapshotHourCount(Start.AddHours(i), samplesPerHour));
        }
        return list;
    }

    [Fact]
    public void FullyCoveredDay_IsComplete()
    {
        var r = DataCompletenessEngine.Evaluate("D1", Hours(24), Start, Start.AddHours(24));

        Assert.True(r.IsComplete);
        Assert.Equal(100m, r.CoveragePercent);
        Assert.Equal(0m, r.MaxGapHours);
        Assert.Equal(0, r.MissingHours);
        Assert.Empty(r.Issues);
        Assert.Equal(24 * 240, r.SampleCount);
    }

    [Fact]
    public void OneMissingHour_StillPassesTheMonthlyTolerance()
    {
        // 23/24 h = 95.83 % coverage, gap 1 h < 2 h. A single dropped hour must not block
        // a month, otherwise the gate would be unusable in the field.
        var r = DataCompletenessEngine.Evaluate("D1", Hours(24, skipFrom: 10, skipTo: 10), Start, Start.AddHours(24));

        Assert.True(r.IsComplete);
        Assert.Equal(1, r.MissingHours);
        Assert.Equal(1m, r.MaxGapHours);
        Assert.True(r.CoveragePercent >= 95m);
    }

    [Fact]
    public void ThreeConsecutiveMissingHours_BlockTheInvoice()
    {
        // 21/24 h = 87.5 % and a 3 h continuous gap: both thresholds fail.
        var r = DataCompletenessEngine.Evaluate("D1", Hours(24, skipFrom: 5, skipTo: 7), Start, Start.AddHours(24));

        Assert.False(r.IsComplete);
        Assert.Equal(3m, r.MaxGapHours);
        Assert.Contains(r.Issues, i => i.Contains("شکاف"));
        Assert.Contains(r.Issues, i => i.Contains("پوشش"));
    }

    [Fact]
    public void NoDataAtAll_IsIncompleteWithAnExplicitReason()
    {
        var r = DataCompletenessEngine.Evaluate("D1", Array.Empty<SnapshotHourCount>(), Start, Start.AddHours(24));

        Assert.False(r.IsComplete);
        Assert.Equal(0, r.SampleCount);
        Assert.Equal(0m, r.CoveragePercent);
        Assert.Single(r.Issues);
        Assert.Contains("هیچ داده", r.Issues[0]);
    }

    [Fact]
    public void OneLoneSamplePerHour_IsNotTreatedAsHealthyTelemetry()
    {
        // Present every hour, but only one reading: not enough to support TOU/demand.
        var r = DataCompletenessEngine.Evaluate("D1", Hours(24, samplesPerHour: 1), Start, Start.AddHours(24));

        Assert.False(r.IsComplete);
        Assert.Equal(0m, r.CoveragePercent);
        Assert.Equal(24, r.MissingHours);
    }

    [Fact]
    public void PartialBoundaryHours_AreWeighedByTheirRealOverlap()
    {
        // A 30-minute period (e.g. a UTC hour boundary at :30) with a healthy bucket.
        var r = DataCompletenessEngine.Evaluate("D1", Hours(1), Start, Start.AddMinutes(30));

        Assert.True(r.IsComplete);
        Assert.Equal(100m, r.CoveragePercent);
        Assert.Equal(0.5m, r.PeriodHours);
        Assert.Equal(0.5m, r.CoveredHours);
    }

    [Fact]
    public void BucketsOutsideThePeriodCannotInflateCoverage()
    {
        var rows = new List<SnapshotHourCount>
        {
            new(Start.AddHours(-3), 240),
            new(Start, 240),
            new(Start.AddHours(5), 240)
        };

        var r = DataCompletenessEngine.Evaluate("D1", rows, Start, Start.AddHours(1));

        Assert.Equal(240, r.SampleCount);
        Assert.Equal(100m, r.CoveragePercent);
    }

    [Fact]
    public void InvertedRange_IsRejected()
    {
        var r = DataCompletenessEngine.Evaluate("D1", Hours(1), Start.AddHours(1), Start);

        Assert.False(r.IsComplete);
        Assert.Single(r.Issues);
    }

    [Fact]
    public void ACalibratedMeterThatWasOffline_IsStillIncomplete()
    {
        // The engine has no notion of calibration; this test documents that completeness
        // is an independent gate and cannot be satisfied by calibration alone.
        var r = DataCompletenessEngine.Evaluate("D1", Hours(24, skipFrom: 0, skipTo: 23),
            Start, Start.AddHours(24));

        Assert.False(r.IsComplete);
    }
}
