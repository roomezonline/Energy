namespace EnergyMonitor.Application.Energy;

/// <summary>One hour of telemetry, as counted by the database.</summary>
public sealed record SnapshotHourCount(DateTime HourUtc, int Count);

/// <summary>
/// Thresholds for deciding whether a billing period was actually measured.
///
/// Calibration answers "does this meter count correctly?". These thresholds answer a
/// different question: "was the meter actually reporting for this period?". A perfectly
/// calibrated meter that was offline for a week must not produce a final invoice for that
/// week, because the missing energy is silently unbilled.
///
/// Defaults are conservative on purpose:
///  - 95 % of the period's hours must carry data (a month may lose ~36 h),
///  - no continuous gap longer than 2 h,
///  - at least 4 samples in every covered hour (one per 15 min). The device publishes
///    every 15 s by default, so healthy hours have ~240 samples; 4 is only a floor to
///    reject "one lone reading per hour" which cannot support TOU/demand billing.
/// </summary>
public sealed class DataCompletenessThresholds
{
    public decimal MinCoveragePercent { get; init; } = 95m;
    public decimal MaxGapHours { get; init; } = 2m;
    public int MinSamplesPerHour { get; init; } = 4;
}

/// <summary>
/// Result of the period-completeness check for one device.
///
/// Coverage is measured hour by hour, not by "first sample .. last sample": a device that
/// reported on day 1 and day 30 would otherwise look 100 % covered while three weeks in
/// the middle are missing.
/// </summary>
public sealed class DataCompletenessResult
{
    public string DeviceId { get; init; } = string.Empty;
    public decimal PeriodHours { get; init; }
    public decimal CoveredHours { get; init; }
    public decimal CoveragePercent { get; init; }
    public decimal MaxGapHours { get; init; }
    public int MissingHours { get; init; }
    public int SampleCount { get; init; }
    public bool IsComplete { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Period completeness for energy billing. Pure and deterministic so the preview, the
/// invoice gate and the tests all agree on what "complete" means.
/// </summary>
public static class DataCompletenessEngine
{
    public static DataCompletenessResult Evaluate(
        string deviceId,
        IReadOnlyList<SnapshotHourCount> hours,
        DateTime fromUtc,
        DateTime toUtc,
        DataCompletenessThresholds? thresholds = null)
    {
        var t = thresholds ?? new DataCompletenessThresholds();

        if (toUtc <= fromUtc)
        {
            return new DataCompletenessResult
            {
                DeviceId = deviceId,
                IsComplete = false,
                Issues = new[] { "بازهٔ صورتحساب نامعتبر است" }
            };
        }

        var periodHours = (decimal)(toUtc - fromUtc).TotalHours;

        // Normalise the database buckets into hour -> sample count. Anything outside the
        // requested period is ignored so a caller cannot inflate coverage.
        var counts = new Dictionary<DateTime, int>();
        foreach (var h in hours)
        {
            var key = FloorHour(h.HourUtc);
            if (key < FloorHour(fromUtc) || key >= toUtc) continue;
            counts.TryGetValue(key, out var current);
            counts[key] = current + Math.Max(0, h.Count);
        }

        decimal coveredHours = 0m;
        decimal maxGap = 0m;
        decimal currentGap = 0m;
        decimal missingHours = 0m;
        var totalSamples = counts.Values.Sum();

        // Walk every clock hour that overlaps the period. A boundary hour contributes only
        // its overlapping fraction, so a period that starts at 20:30 is not punished for
        // the first half hour it never claimed.
        for (var slot = FloorHour(fromUtc); slot < toUtc; slot = slot.AddHours(1))
        {
            var slotStart = slot < fromUtc ? fromUtc : slot;
            var slotEnd = slot.AddHours(1) > toUtc ? toUtc : slot.AddHours(1);
            var weight = (decimal)(slotEnd - slotStart).TotalHours;
            if (weight <= 0) continue;

            counts.TryGetValue(slot, out var sampleCount);
            var covered = sampleCount >= t.MinSamplesPerHour;

            if (covered)
            {
                coveredHours += weight;
                currentGap = 0;
            }
            else
            {
                missingHours += weight;
                currentGap += weight;
                if (currentGap > maxGap) maxGap = currentGap;
            }
        }

        var coveragePercent = Math.Round(coveredHours / periodHours * 100m, 2);
        var hasAnyData = totalSamples > 0;

        var issues = new List<string>(3);
        if (!hasAnyData)
            issues.Add("در این دوره هیچ داده‌ای ثبت نشده است");
        else
        {
            if (coveragePercent < t.MinCoveragePercent)
                issues.Add($"پوشش داده {coveragePercent:0.#}٪ است؛ حداقل {t.MinCoveragePercent:0}٪ لازم است");
            if (maxGap > t.MaxGapHours)
                issues.Add($"بزرگ‌ترین شکاف داده {maxGap:0.##} ساعت است؛ حداکثر مجاز {t.MaxGapHours:0.##} ساعت");
        }

        return new DataCompletenessResult
        {
            DeviceId = deviceId,
            PeriodHours = Math.Round(periodHours, 2),
            CoveredHours = Math.Round(coveredHours, 2),
            CoveragePercent = coveragePercent,
            MaxGapHours = Math.Round(maxGap, 2),
            MissingHours = (int)Math.Round(missingHours),
            SampleCount = totalSamples,
            IsComplete = hasAnyData && coveragePercent >= t.MinCoveragePercent && maxGap <= t.MaxGapHours,
            Issues = issues
        };
    }

    private static DateTime FloorHour(DateTime value) => new(
        value.Year, value.Month, value.Day, value.Hour, 0, 0, DateTimeKind.Utc);
}
