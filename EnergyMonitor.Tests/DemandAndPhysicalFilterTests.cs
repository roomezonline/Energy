using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

public class DemandAndPhysicalFilterTests
{
    private static readonly TimeZoneInfo Iran =
        TimeZoneInfo.CreateCustomTimeZone("Iran Test", TimeSpan.FromMinutes(210), "Iran", "Iran");

    private static IReadOnlyList<(DateTime, decimal)> Series(
        DateTime startUtc, int count, int secondsStep, decimal powerW)
        => Enumerable.Range(0, count)
            .Select(i => (startUtc.AddSeconds(i * (double)secondsStep), powerW))
            .ToList();

    [Fact]
    public void PlausiblePhasePower_AcceptsRealLoad_RejectsAboveApparentPower()
    {
        // 230 V x 10 A = 2.3 kW apparent; 2.2 kW active is normal.
        Assert.Equal(2200m, EnergyDeltaEngine.PlausiblePhasePower(230m, 10m, 2200m));

        // Active power above apparent power by more than measurement error is impossible.
        Assert.Equal(0m, EnergyDeltaEngine.PlausiblePhasePower(230m, 10m, 5000m));

        // A phase with no voltage/current cannot produce active power.
        Assert.Equal(0m, EnergyDeltaEngine.PlausiblePhasePower(0m, 10m, 2200m));
        Assert.Equal(0m, EnergyDeltaEngine.PlausiblePhasePower(230m, 0m, 2200m));
        Assert.Equal(0m, EnergyDeltaEngine.PlausiblePhasePower(230m, 10m, -5m));
    }

    [Fact]
    public void Demand_UsesFifteenMinuteAverage_NotTheLargestRow()
    {
        // One full 15-minute window, one sample every 15 s at a steady 10 kW.
        var start = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var steady = Series(start, 60, 15, 10_000m);

        var demand = EnergyDeltaEngine.DemandKW(steady, Iran);
        Assert.Equal(10m, demand);
    }

    [Fact]
    public void Demand_OneSpikeCannotSetTheWholeCharge()
    {
        var start = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var samples = Series(start, 60, 15, 10_000m).ToList();

        // A single 100 kW telemetry spike in the same window.
        samples[30] = (samples[30].Item1, 100_000m);

        var demand = EnergyDeltaEngine.DemandKW(samples, Iran);

        // 10 kW + 90 kW / 60 samples = 11.5 kW, not 100 kW.
        Assert.Equal(11.5m, demand);
    }

    [Fact]
    public void Demand_IgnoresWindowsWithTooFewSamples()
    {
        var start = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);

        // One isolated 80 kW sample must not become the demand on its own.
        var samples = new List<(DateTime, decimal)> { (start, 80_000m) };

        // Fallback percentile of a single sample would still be 80 kW; add a normal
        // window so the real 15-minute definition wins.
        samples.AddRange(Series(start.AddMinutes(20), 60, 15, 5_000m));

        var demand = EnergyDeltaEngine.DemandKW(samples, Iran);
        Assert.Equal(5m, demand);
    }

    [Fact]
    public void Demand_SingleIsolatedSampleYieldsZero()
    {
        var start = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);

        // One 80 kW row is neither a 15-minute average nor a statistical basis for a
        // demand charge. Inventing a peak from a single telemetry row is forbidden.
        var single = new List<(DateTime, decimal)> { (start, 80_000m) };
        Assert.Equal(0m, EnergyDeltaEngine.DemandKW(single, Iran));

        // Two samples in different windows are still not enough.
        var two = new List<(DateTime, decimal)>
        {
            (start, 60_000m),
            (start.AddMinutes(30), 61_000m)
        };
        Assert.Equal(0m, EnergyDeltaEngine.DemandKW(two, Iran));
    }

    [Fact]
    public void AggregateDemand_SumsPerDeviceWindows()
    {
        var start = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var deviceA = Series(start, 60, 15, 4_000m);
        var deviceB = Series(start, 60, 15, 6_000m);

        var demand = EnergyDeltaEngine.AggregateDemandKW(new[] { deviceA, deviceB }, Iran);
        Assert.Equal(10m, demand);
    }

    [Fact]
    public void Demand_ClampsRowAboveStoredPowerBound()
    {
        var start = new DateTime(2024, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var samples = Series(start, 60, 15, 10_000m).ToList();
        samples[10] = (samples[10].Item1, 999_999_999m); // absurd / corrupt row

        var demand = EnergyDeltaEngine.DemandKW(samples, Iran);

        // The corrupt row is dropped entirely, so demand stays exactly 10 kW.
        Assert.Equal(10m, demand);
    }
}
