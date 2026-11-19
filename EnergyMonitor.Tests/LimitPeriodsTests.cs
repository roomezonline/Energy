using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Limit periods must match the Iranian calendar exactly; the monitoring screen and
/// the background alarm evaluator both call this class.
/// </summary>
public class LimitPeriodsTests
{
    private static readonly TimeZoneInfo Iran =
        TimeZoneInfo.CreateCustomTimeZone("Iran Test", TimeSpan.FromMinutes(210), "Iran", "Iran");

    private static DateTime IranLocal(int y, int m, int d, int h = 12)
        => new(y, m, d, h, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void WeeklyPeriod_StartsOnSaturday()
    {
        // 2024-06-02 is a Sunday; the Iranian week started on Saturday 2024-06-01.
        var start = LimitPeriods.StartUtc(LimitPeriods.Weekly, IranLocal(2024, 6, 2), Iran);

        Assert.Equal(new DateTime(2024, 5, 31, 20, 30, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public void WeeklyPeriod_OnSaturday_StartsToday()
    {
        // 2024-06-01 is a Saturday.
        var start = LimitPeriods.StartUtc(LimitPeriods.Weekly, IranLocal(2024, 6, 1), Iran);

        Assert.Equal(new DateTime(2024, 5, 31, 20, 30, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public void DailyPeriod_StartsAtLocalMidnight()
    {
        var start = LimitPeriods.StartUtc(LimitPeriods.Daily, IranLocal(2024, 6, 2, 23), Iran);

        Assert.Equal(new DateTime(2024, 6, 1, 20, 30, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public void MonthlyPeriod_UsesThePersianMonth()
    {
        // 2024-06-02 = 1403/03/13, so the month starts 1403/03/01 = 2024-05-21 local.
        var start = LimitPeriods.StartUtc(LimitPeriods.Monthly, IranLocal(2024, 6, 2), Iran);

        Assert.Equal(new DateTime(2024, 5, 20, 20, 30, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public void BimonthlyPeriod_StartsOnAnOddPersianMonth()
    {
        // Month 3 (Khordad) is the first month of its pair (3,4).
        var start = LimitPeriods.StartUtc(LimitPeriods.Bimonthly, IranLocal(2024, 6, 2), Iran);

        Assert.Equal(new DateTime(2024, 5, 20, 20, 30, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public void UnknownPeriod_ReturnsNull()
    {
        Assert.Null(LimitPeriods.StartUtc("Hourly", IranLocal(2024, 6, 2), Iran));
        Assert.Null(LimitPeriods.StartUtc(null, IranLocal(2024, 6, 2), Iran));
    }

    [Theory]
    [InlineData(80, 100, 80)]
    [InlineData(0, 0, 0)]
    [InlineData(1, 3, 33.3)]
    public void UsagePercent_IsRoundedAndZeroSafe(double value, double max, double expected)
    {
        Assert.Equal((decimal)expected, LimitPeriods.UsagePercent((decimal)value, (decimal)max));
    }
}
