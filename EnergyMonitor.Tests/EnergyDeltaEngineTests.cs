using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// The correctness contract of the collection pipeline.
///
/// These tests target <see cref="EnergyDeltaEngine"/> because live ingestion,
/// historical reconciliation and every report now share that one implementation.
/// If these pass, a retried payload cannot inflate consumption, a counter reset
/// cannot create energy, and an outage cannot lose or misdate consumption.
/// </summary>
public class EnergyDeltaEngineTests
{
    private const decimal MeterMax = EnergyDeltaEngine.PzemEnergyRegisterMax;

    /// <summary>Iran is UTC+03:30 with no DST; a custom zone keeps tests OS-independent.</summary>
    private static readonly TimeZoneInfo Iran =
        TimeZoneInfo.CreateCustomTimeZone("Iran Test", TimeSpan.FromMinutes(210), "Iran", "Iran");

    // ── Cumulative counter ──────────────────────────────────────────────────────

    [Fact]
    public void RetriedPayload_ProducesZeroConsumption()
    {
        // The device re-sends the exact same cumulative reading (network retry).
        Assert.Equal(0m, EnergyDeltaEngine.CumulativeDelta(100.5m, 100.5m, MeterMax));
    }

    [Fact]
    public void NormalAdvance_ReturnsTheDifference()
    {
        Assert.Equal(2.25m, EnergyDeltaEngine.CumulativeDelta(100.50m, 102.75m, MeterMax));
    }

    [Fact]
    public void UnknownBaseline_IsIgnoredInsteadOfCreatingASpike()
    {
        Assert.Equal(0m, EnergyDeltaEngine.CumulativeDelta(0m, 1234.5m, MeterMax));
    }

    [Fact]
    public void MissingCurrentReading_IsIgnored()
    {
        Assert.Equal(0m, EnergyDeltaEngine.CumulativeDelta(1234.5m, 0m, MeterMax));
    }

    [Fact]
    public void CounterRegression_IsNotCountedAsNegativeEnergy()
    {
        Assert.Equal(0m, EnergyDeltaEngine.CumulativeDelta(500m, 400m, MeterMax));
    }

    [Fact]
    public void Genuine32BitRollover_IsHandled()
    {
        // 90 % → 10 % of the register is the only acceptable wrap point.
        var previous = MeterMax * 0.95m;
        var current = MeterMax * 0.05m;

        var delta = EnergyDeltaEngine.CumulativeDelta(previous, current, MeterMax);

        Assert.Equal((MeterMax - previous) + current, delta);
        Assert.True(delta > 0m);
    }

    [Fact]
    public void ImplausibleRollover_IsRejected()
    {
        // Mid-range backwards jump = meter swap / calibration jump, not a wrap.
        Assert.Equal(0m, EnergyDeltaEngine.CumulativeDelta(MeterMax * 0.5m, MeterMax * 0.45m, MeterMax));
    }

    // ── Plausibility ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, 1.0)]      // unknown gap → only the +1 kWh bootstrap allowance
    [InlineData(1, 51.0)]     // 50 kWh/h × 1 h + 1 kWh
    [InlineData(4, 201.0)]    // outage of 4 h → 200 kWh allowed
    public void MaxPlausible_ScalesWithTheRealGap(double gapHours, double expected)
    {
        Assert.Equal((decimal)expected, EnergyDeltaEngine.MaxPlausible(TimeSpan.FromHours(gapHours)));
    }

    [Fact]
    public void DeltaAbovePhysicalLimit_IsImplausible()
    {
        Assert.False(EnergyDeltaEngine.IsPlausible(60m, TimeSpan.FromHours(1)));
        Assert.True(EnergyDeltaEngine.IsPlausible(50m, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void OutageConsumption_IsAcceptedWhenTheGapExplainsIt()
    {
        // 8 hours offline, 80 kWh really consumed → must NOT be dropped.
        Assert.True(EnergyDeltaEngine.IsPlausible(80m, TimeSpan.FromHours(8)));
    }

    [Fact]
    public void ZeroOrNegativeDelta_IsNeverPlausible()
    {
        Assert.False(EnergyDeltaEngine.IsPlausible(0m, TimeSpan.FromHours(1)));
        Assert.False(EnergyDeltaEngine.IsPlausible(-1m, TimeSpan.FromHours(1)));
    }

    // ── Hourly distribution (catch-up) ─────────────────────────────────────────

    [Fact]
    public void CatchUp_ConservesAllEnergy()
    {
        var from = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var to = from.AddHours(10);

        var buckets = EnergyDeltaEngine.DistributeByHour(from, to, 21.5m, 18.25m, 30.75m, Iran);

        Assert.Equal(70.5m, buckets.Sum(b => b.A + b.B + b.C), 3);
        Assert.Equal(21.5m, buckets.Sum(b => b.A), 3);
        Assert.Equal(18.25m, buckets.Sum(b => b.B), 3);
        Assert.Equal(30.75m, buckets.Sum(b => b.C), 3);
    }

    [Fact]
    public void CatchUp_IsSplitIntoRealLocalHours()
    {
        // 8:00 UTC = 11:30 Iran. Three hours → 11:30-12:00, 12:00-13:00,
        // 13:00-14:00, 14:00-14:30 (the boundaries are real local hours).
        var from = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var to = from.AddHours(3);

        var buckets = EnergyDeltaEngine.DistributeByHour(from, to, 3m, 0m, 0m, Iran);

        Assert.Equal(4, buckets.Count);
        var localHours = buckets.Select(b => TimeZoneInfo.ConvertTimeFromUtc(b.Timestamp, Iran).Hour).ToList();
        Assert.Equal(new[] { 11, 12, 13, 14 }, localHours);

        Assert.Equal(3m, buckets.Sum(b => b.A), 3);
    }

    [Fact]
    public void CatchUpAcrossMidnight_IsAttributedToTheCorrectDay()
    {
        // 23:30 → 00:30 Iran local (20:00 → 21:00 UTC in June).
        var from = new DateTime(2024, 6, 1, 20, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2024, 6, 1, 21, 0, 0, DateTimeKind.Utc);

        var buckets = EnergyDeltaEngine.DistributeByHour(from, to, 1m, 0m, 0m, Iran);

        Assert.Equal(2, buckets.Count);
        var days = buckets
            .Select(b => TimeZoneInfo.ConvertTimeFromUtc(b.Timestamp, Iran).Date)
            .OrderBy(d => d)
            .ToList();
        Assert.Equal(new DateTime(2024, 6, 1), days[0]);
        Assert.Equal(new DateTime(2024, 6, 2), days[1]);

        // Half the energy on each side of midnight.
        Assert.Equal(0.5m, buckets[0].A, 3);
        Assert.Equal(0.5m, buckets[1].A, 3);
    }

    [Fact]
    public void FullIranianDay_Has24HourBuckets_NoDstGap()
    {
        // 2024-06-01 00:00 local = 2024-05-31 20:30 UTC.
        var from = new DateTime(2024, 5, 31, 20, 30, 0, DateTimeKind.Utc);
        var to = from.AddDays(1);

        var buckets = EnergyDeltaEngine.DistributeByHour(from, to, 24m, 0m, 0m, Iran);

        Assert.Equal(24, buckets.Count);
        Assert.Equal(24m, buckets.Sum(b => b.A), 3);
    }

    [Fact]
    public void ThirtyOneDayGap_StaysWithinTheBucketBudgetAndConservesEnergy()
    {
        var from = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(31);

        var buckets = EnergyDeltaEngine.DistributeByHour(from, to, 1000m, 0m, 0m, Iran);

        Assert.True(buckets.Count <= EnergyDeltaEngine.MaxCatchUpBuckets);
        Assert.Equal(1000m, buckets.Sum(b => b.A), 2);
    }

    [Fact]
    public void ZeroLengthOrInvertedGap_ProducesNoBuckets()
    {
        var t = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Empty(EnergyDeltaEngine.DistributeByHour(t, t, 5m, 0m, 0m, Iran));
        Assert.Empty(EnergyDeltaEngine.DistributeByHour(t, t.AddHours(-1), 5m, 0m, 0m, Iran));
    }

    [Fact]
    public void Segments_AreContiguousAndCoverTheWholeInterval()
    {
        var from = new DateTime(2024, 6, 1, 7, 17, 0, DateTimeKind.Utc);
        var to = from.AddHours(5);

        var segments = EnergyDeltaEngine.BuildSegments(from, to, Iran);

        Assert.NotEmpty(segments);
        Assert.Equal(from, segments[0].Start);
        Assert.Equal(to, segments[^1].End);
        for (var i = 1; i < segments.Count; i++)
            Assert.Equal(segments[i - 1].End, segments[i].Start);
    }

    [Fact]
    public void BucketAmounts_AreNeverNegative()
    {
        var from = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var buckets = EnergyDeltaEngine.DistributeByHour(from, from.AddHours(7), 10m, 0.001m, 0m, Iran);

        Assert.All(buckets, b => Assert.True(b.A >= 0 && b.B >= 0 && b.C >= 0));
        Assert.Equal(10m, buckets.Sum(b => b.A), 3);
    }

    // ── Persian date formatting ────────────────────────────────────────────────

    [Fact]
    public void PersianDate_UsesTheLocalDay_NotUtc()
    {
        // 2024-03-20 12:00 UTC = 15:30 local = Nowruz 1403-01-01.
        Assert.Equal("1403/01/01", EnergyDeltaEngine.ToPersianDate(
            new DateTime(2024, 3, 20, 12, 0, 0, DateTimeKind.Utc), Iran));
    }

    [Fact]
    public void PersianDate_LateUtcEvening_RollsToNextLocalDay()
    {
        // 2024-06-01 21:00 UTC = 2024-06-02 00:30 local.
        Assert.Equal("1403/03/13", EnergyDeltaEngine.ToPersianDate(
            new DateTime(2024, 6, 1, 21, 0, 0, DateTimeKind.Utc), Iran));
    }
}
