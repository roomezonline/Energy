using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Regression tests for the two bugs that made the panel lie about a live meter:
/// a heartbeat-only device was called offline because no snapshot existed, and a
/// valid NTC temperature disappeared because it was stored only inside a snapshot.
/// </summary>
public class DeviceLiveStatePolicyTests
{
    private static readonly DateTime Now = new(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LatestContact_UsesTheNewestSource()
    {
        var seen = Now.AddSeconds(-30);
        var snap = Now.AddSeconds(-10);

        Assert.Equal(snap, DeviceLiveStatePolicy.LatestContact(seen, snap));
        Assert.Equal(seen, DeviceLiveStatePolicy.LatestContact(seen, null));
        Assert.Equal(snap, DeviceLiveStatePolicy.LatestContact(null, snap));
        Assert.Null(DeviceLiveStatePolicy.LatestContact(null, null));
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(119, true)]
    [InlineData(121, false)]
    public void IsOnline_JudgesContactNotSnapshots(int ageSeconds, bool expected)
    {
        Assert.Equal(expected,
            DeviceLiveStatePolicy.IsOnline(Now.AddSeconds(-ageSeconds), Now));
    }

    [Fact]
    public void IsOnline_MissingContactIsOffline()
    {
        Assert.False(DeviceLiveStatePolicy.IsOnline(null, Now));
    }

    [Theory]
    [InlineData(26.5, true)]
    [InlineData(0.0, true)]
    [InlineData(-20.0, true)]
    [InlineData(-127.0, false)]   // firmware "no sensor" sentinel
    [InlineData(150.0, false)]
    [InlineData(double.NaN, false)]
    public void IsPlausibleTemperature_RejectsTheNoSensorSentinel(double value, bool expected)
    {
        Assert.Equal(expected, DeviceLiveStatePolicy.IsPlausibleTemperature(value));
    }

    [Fact]
    public void ResolveAmbientTemperature_WorksWithoutAnySnapshot()
    {
        // The exact reported case: PZEMs unpowered, no snapshot rows, NTC still valid.
        var (value, at) = DeviceLiveStatePolicy.ResolveAmbientTemperature(
            deviceTemperature: 26.5m,
            deviceTemperatureAt: Now.AddSeconds(-10),
            snapshotTemperature: null,
            snapshotAt: null,
            nowUtc: Now);

        Assert.Equal(26.5m, value);
        Assert.Equal(Now.AddSeconds(-10), at);
    }

    [Fact]
    public void ResolveAmbientTemperature_RejectsAStaleDeviceValueAndFallsBack()
    {
        var (value, at) = DeviceLiveStatePolicy.ResolveAmbientTemperature(
            deviceTemperature: 21m,
            deviceTemperatureAt: Now.AddMinutes(-30),
            snapshotTemperature: 27.25m,
            snapshotAt: Now.AddMinutes(-1),
            nowUtc: Now);

        Assert.Equal(27.25m, value);
        Assert.Equal(Now.AddMinutes(-1), at);
    }

    [Fact]
    public void ResolveAmbientTemperature_IgnoresTheLegacyZeroSnapshot()
    {
        // Firmware before the NTC used 0 for "no reading"; it must not look like 0 °C.
        var (value, at) = DeviceLiveStatePolicy.ResolveAmbientTemperature(
            deviceTemperature: null,
            deviceTemperatureAt: null,
            snapshotTemperature: 0m,
            snapshotAt: Now.AddSeconds(-10),
            nowUtc: Now);

        Assert.Null(value);
        Assert.Null(at);
    }

    [Fact]
    public void ResolveAmbientTemperature_RejectsTheNoSensorSentinel()
    {
        var (value, at) = DeviceLiveStatePolicy.ResolveAmbientTemperature(
            deviceTemperature: -127m,
            deviceTemperatureAt: Now.AddSeconds(-10),
            snapshotTemperature: -127m,
            snapshotAt: Now.AddSeconds(-10),
            nowUtc: Now);

        Assert.Null(value);
        Assert.Null(at);
    }
}
