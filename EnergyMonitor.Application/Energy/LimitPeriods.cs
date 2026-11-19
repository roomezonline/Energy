using System.Globalization;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Period boundaries and percentages for consumption limits.
///
/// Shared by the background monitor (which raises the alarms) and the API that
/// renders the same limits, so the percentage shown on screen is exactly the one
/// the alarm was evaluated with. The Iranian week starts on Saturday and the
/// monthly/bimonthly periods follow the Persian calendar.
/// </summary>
public static class LimitPeriods
{
    public const string Daily = "Daily";
    public const string Weekly = "Weekly";
    public const string Monthly = "Monthly";
    public const string Bimonthly = "Bimonthly";

    /// <summary>
    /// Start of the current limit period as a UTC instant, or null for an unknown period.
    /// </summary>
    public static DateTime? StartUtc(string? periodType, DateTime iranNow, TimeZoneInfo iranTz,
        PersianCalendar? calendar = null)
    {
        var pc = calendar ?? new PersianCalendar();
        DateTime localStart;

        switch (periodType)
        {
            case Daily:
                localStart = iranNow.Date;
                break;

            case Weekly:
                // Saturday is day 6 in .NET (Sunday = 0), so this yields 0 on Saturday.
                var daysSinceSaturday = ((int)iranNow.DayOfWeek + 1) % 7;
                localStart = iranNow.Date.AddDays(-daysSinceSaturday);
                break;

            case Monthly:
                localStart = pc.ToDateTime(pc.GetYear(iranNow), pc.GetMonth(iranNow), 1, 0, 0, 0, 0);
                break;

            case Bimonthly:
                var persianMonth = pc.GetMonth(iranNow);
                localStart = pc.ToDateTime(pc.GetYear(iranNow), (persianMonth - 1) / 2 * 2 + 1, 1, 0, 0, 0, 0);
                break;

            default:
                return null;
        }

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localStart, DateTimeKind.Unspecified), iranTz);
    }

    /// <summary>Usage percentage, rounded to one decimal, safe for a zero limit.</summary>
    public static decimal UsagePercent(decimal value, decimal maxValue)
        => maxValue <= 0 ? 0m : Math.Round(value / maxValue * 100m, 1);
}
