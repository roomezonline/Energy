using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the silence rules: warning/critical boundaries, never-report handling, inactive and
/// unprovisioned devices, and the "clock in the future" data-loss mode.
/// </summary>
public class DeviceSilencePolicyTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Warning = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Critical = TimeSpan.FromMinutes(30);

    private static SilenceAssessment Assess(
        TimeSpan? ago, bool isActive = true, bool provisioned = true)
    {
        var lastSeen = ago is null ? (DateTime?)null : Now - ago.Value;
        return DeviceSilencePolicy.Assess(Now, lastSeen, isActive, provisioned, Warning, Critical);
    }

    [Fact]
    public void RecentData_IsOk()
    {
        var a = Assess(TimeSpan.FromSeconds(15));

        Assert.Equal(SilenceState.Ok, a.State);
        Assert.False(DeviceSilencePolicy.NeedsAlarm(a.State));
    }

    [Fact]
    public void JustUnderWarning_IsStillOk()
    {
        var a = Assess(Warning - TimeSpan.FromSeconds(1));

        Assert.Equal(SilenceState.Ok, a.State);
        Assert.False(DeviceSilencePolicy.NeedsAlarm(a.State));
    }

    [Fact]
    public void ExactlyAtWarning_Alarms()
    {
        var a = Assess(Warning);

        Assert.Equal(SilenceState.Warning, a.State);
        Assert.True(DeviceSilencePolicy.NeedsAlarm(a.State));
        Assert.Equal("Warning", DeviceSilencePolicy.SeverityFor(a.State));
    }

    [Fact]
    public void ExactlyAtCritical_Escalates()
    {
        var a = Assess(Critical);

        Assert.Equal(SilenceState.Critical, a.State);
        Assert.Equal("Critical", DeviceSilencePolicy.SeverityFor(a.State));
        Assert.NotNull(a.Silence);
    }

    [Fact]
    public void InactiveDevice_IsNotMonitored()
    {
        var a = Assess(TimeSpan.FromDays(30), isActive: false);

        Assert.Equal(SilenceState.Ok, a.State);
        Assert.False(DeviceSilencePolicy.NeedsAlarm(a.State));
    }

    [Fact]
    public void NeverSeenButUnprovisioned_IsNotSilence()
    {
        var a = Assess(null, provisioned: false);

        Assert.Equal(SilenceState.Ok, a.State);
        Assert.False(DeviceSilencePolicy.NeedsAlarm(a.State));
    }

    [Fact]
    public void NeverSeenButProvisioned_Alarms()
    {
        var a = Assess(null, provisioned: true);

        Assert.Equal(SilenceState.NeverReported, a.State);
        Assert.True(DeviceSilencePolicy.NeedsAlarm(a.State));
    }

    [Fact]
    public void FutureClock_IsReportedEvenWhenRecent()
    {
        // Device clock 2 hours ahead: new rows would all be "older" than LastSeenAt and be
        // dropped by the monotonic ingestion gate.
        var a = Assess(TimeSpan.FromHours(-2));

        Assert.Equal(SilenceState.ClockAhead, a.State);
        Assert.True(DeviceSilencePolicy.NeedsAlarm(a.State));
    }

    [Fact]
    public void SmallFutureSkew_IsTolerated()
    {
        var a = Assess(TimeSpan.FromMinutes(-2));

        Assert.Equal(SilenceState.Ok, a.State);
    }

    [Fact]
    public void CriticalThresholdBelowWarning_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => DeviceSilencePolicy.Assess(
            Now, Now, isActive: true, isProvisioned: true,
            warningAfter: TimeSpan.FromMinutes(30), criticalAfter: TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void AlarmTitleIsStable()
    {
        // The title is the dedupe key in AlarmLogs; changing it would duplicate every alarm.
        Assert.Equal("قطع ارسال داده", DeviceSilencePolicy.AlarmTitle);
    }
}
