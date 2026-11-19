using System.Globalization;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Result of resolving one measurement into consumption deltas.
/// </summary>
public sealed record EnergyDeltaSet(decimal A, decimal B, decimal C, bool Cumulative, DateTime? GapStart)
{
    public decimal Total => A + B + C;
}

/// <summary>A single consumption row: the energy allocated to one hour (or segment).</summary>
public sealed record EnergyBucket(DateTime Timestamp, decimal A, decimal B, decimal C);

/// <summary>
/// The single source of truth for turning cumulative meter readings into consumption.
///
/// Every consumer (live ingestion, historical reconciliation, tests) must use these
/// functions so the numbers can never disagree:
///
///   * a retry of the same payload produces a delta of 0 (idempotent),
///   * a counter that moves backwards is noise (0), never negative consumption,
///   * an implausible jump is rejected (0) instead of being clamped to a fake value,
///   * a long outage is spread over the real elapsed hours of the Iran-local day.
/// </summary>
public static class EnergyDeltaEngine
{
    /// <summary>
    /// Physical guard rail. A PZEM-004T phase measures at most ~23 kW (230 V × 100 A),
    /// so 50 kWh per phase per hour is already ~2× the hardware maximum. Anything above
    /// that over a known interval is a counter regression / calibration jump, not energy.
    /// </summary>
    public const decimal MaxKwhPerPhasePerHour = 50m;

    /// <summary>PZEM-004T v3 energy register: 32-bit Wh counter → 4,294,967.295 kWh.</summary>
    public const decimal PzemEnergyRegisterMax = 4_294_967.0m;

    /// <summary>Upper bound for inserted hourly buckets for a single catch-up (31 days).</summary>
    public const int MaxCatchUpBuckets = 24 * 31;

    /// <summary>
    /// Sanity bound applied when *reading* stored history (billing, dashboard, reports,
    /// limit monitoring). It must be identical everywhere or the same data would produce
    /// different totals per screen. It is deliberately wider than the 50 kWh/h ingestion
    /// cap so legacy catch-up rows are not silently dropped before a rebuild.
    /// </summary>
    public const decimal MaxStoredRowKWh = 5000m;

    /// <summary>Sanity bound for a stored instantaneous power value, in watts (200 kW).</summary>
    public const decimal MaxStoredRowPowerW = 200_000m;

    /// <summary>
    /// Active power may exceed apparent power (V×I) by this factor before the sample is
    /// treated as impossible. 15% covers CT/PF calibration and PZEM rounding.
    /// </summary>
    public const decimal ApparentPowerTolerance = 1.15m;

    /// <summary>Small no-load margin added to the apparent-power bound, in watts.</summary>
    public const decimal PowerNoiseMarginW = 100m;

    /// <summary>
    /// Active power cannot exceed apparent power (V×I) by more than measurement error.
    /// A sample that violates this is a sensor/telemetry spike, not real load; it must
    /// never reach the demand charge. Returns 0 for an impossible sample.
    /// </summary>
    public static decimal PlausiblePhasePower(decimal voltage, decimal current, decimal power)
    {
        if (power <= 0) return 0m;
        if (voltage <= 0 || current <= 0) return 0m;   // phase off -> no active power
        return power <= voltage * current * ApparentPowerTolerance + PowerNoiseMarginW ? power : 0m;
    }

    /// <summary>
    /// Bounded-memory demand accumulator.
    ///
    /// Samples are folded into local 15-minute windows as they arrive, so a one-year
    /// billing period never materialises millions of rows in memory: only one entry per
    /// window (≈35 000 entries per device for a year) plus a capped list used by the
    /// sparse-data fallback. Everything is computed here, so the streaming caller and
    /// the unit tests can never disagree about the rule.
    /// </summary>
    public sealed class DemandAccumulator
    {
        /// <summary>
        /// Maximum individual values kept for the sparse-data percentile fallback.
        /// 100 000 samples ≈ 17 days of 15-second telemetry or a full year of hourly
        /// data, i.e. any series where the fallback can legitimately decide.
        /// </summary>
        public const int FallbackSampleLimit = 100_000;

        private readonly TimeZoneInfo _tz;
        private readonly int _windowMinutes;
        private readonly Dictionary<long, (decimal Sum, int Count)> _windows = new();
        private readonly List<decimal> _fallback = new();
        private bool _fallbackTruncated;

        public DemandAccumulator(TimeZoneInfo tz, int windowMinutes = 15)
        {
            _tz = tz ?? throw new ArgumentNullException(nameof(tz));
            _windowMinutes = Math.Max(1, windowMinutes);
        }

        /// <summary>Number of samples accepted by the physical bound.</summary>
        public int SampleCount { get; private set; }

        public void Add(DateTime timestampUtc, decimal powerW)
        {
            if (powerW <= 0 || powerW > MaxStoredRowPowerW) return;

            SampleCount++;

            // Align the window to the local clock, not to an arbitrary UTC offset, so a
            // window never straddles a local hour boundary.
            var windowTicks = TimeSpan.FromMinutes(_windowMinutes).Ticks;
            var local = TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(timestampUtc, DateTimeKind.Utc), _tz);
            var localTicks = local.Ticks - (local.Ticks % windowTicks);
            var key = TimeZoneInfo.ConvertTimeToUtc(
                new DateTime(localTicks, DateTimeKind.Unspecified), _tz).Ticks;

            _windows.TryGetValue(key, out var b);
            _windows[key] = (b.Sum + powerW, b.Count + 1);

            if (_fallback.Count < FallbackSampleLimit) _fallback.Add(powerW);
            else _fallbackTruncated = true;
        }

        public void AddRange(IEnumerable<(DateTime TimestampUtc, decimal PowerW)> samples)
        {
            foreach (var (ts, powerW) in samples) Add(ts, powerW);
        }

        public decimal ComputeKW(int minSamplesPerWindow = 2, int fallbackPercentile = 99)
        {
            var maxAvg = 0m;
            foreach (var b in _windows.Values)
            {
                if (b.Count < minSamplesPerWindow) continue;
                var avg = b.Sum / b.Count;
                if (avg > maxAvg) maxAvg = avg;
            }

            if (maxAvg > 0) return Math.Round(maxAvg / 1000m, 3);

            // Sparse data (short period / just reconnected): fall back to a high
            // percentile instead of the absolute maximum, so one bad sample cannot
            // decide the invoice.
            return Math.Round(FallbackSumW(fallbackPercentile) / 1000m, 3);
        }

        // ---- used by AggregateDemandKW ----

        internal bool AddWindowAverages(
            Dictionary<long, decimal> totals, int minSamplesPerWindow)
        {
            var usedWindow = false;
            foreach (var (key, bucket) in _windows)
            {
                if (bucket.Count < minSamplesPerWindow) continue;
                usedWindow = true;
                totals.TryGetValue(key, out var running);
                totals[key] = running + bucket.Sum / bucket.Count;
            }
            return usedWindow;
        }

        internal decimal FallbackSumW(int percentile)
        {
            // A truncated buffer means the series was dense, so the window rule would
            // have decided. If it did not, no demand can be justified; 0 is honest and
            // billing raises a warning, whereas guessing would fabricate a charge.
            if (_fallbackTruncated) return 0m;
            return PercentileOf(_fallback, percentile);
        }
    }

    /// <summary>
    /// Demand (kW) as the maximum average active power over consecutive 15-minute
    /// windows, in the local (Iran) clock. A single noisy sample can raise a window
    /// average by at most sample/15min, and windows with fewer than
    /// <paramref name="minSamplesPerWindow"/> samples are ignored. This is the
    /// standard utility definition and replaces the old "max of one row" which
    /// let a single spike set the demand charge.
    /// </summary>
    public static decimal DemandKW(
        IEnumerable<(DateTime TimestampUtc, decimal PowerW)> samples,
        TimeZoneInfo tz,
        int windowMinutes = 15,
        int minSamplesPerWindow = 2,
        int fallbackPercentile = 99)
    {
        var accumulator = new DemandAccumulator(tz, windowMinutes);
        accumulator.AddRange(samples);
        return accumulator.ComputeKW(minSamplesPerWindow, fallbackPercentile);
    }

    /// <summary>
    /// Demand for a center made of several devices: the 15-minute average of each device
    /// is computed first, then the device averages are summed per window and the maximum
    /// window is returned. Summing per-sample powers would be wrong when devices publish
    /// at different instants (it would average unrelated loads); this keeps each device's
    /// time base intact.
    /// </summary>
    public static decimal AggregateDemandKW(
        IReadOnlyList<DemandAccumulator> perDevice,
        int minSamplesPerWindow = 2,
        int fallbackPercentile = 99)
    {
        var windowTotals = new Dictionary<long, decimal>();
        decimal fallbackTotal = 0m;
        var anyDevice = false;

        foreach (var device in perDevice)
        {
            if (device.SampleCount == 0) continue;
            anyDevice = true;

            if (!device.AddWindowAverages(windowTotals, minSamplesPerWindow))
                fallbackTotal += device.FallbackSumW(fallbackPercentile);
        }

        if (!anyDevice) return 0m;
        if (windowTotals.Count > 0) return Math.Round(windowTotals.Values.Max() / 1000m, 3);
        return Math.Round(fallbackTotal / 1000m, 3);
    }

    /// <summary>Convenience overload for callers that already hold per-device series.</summary>
    public static decimal AggregateDemandKW(
        IReadOnlyList<IReadOnlyList<(DateTime TimestampUtc, decimal PowerW)>> perDeviceSeries,
        TimeZoneInfo tz,
        int windowMinutes = 15,
        int minSamplesPerWindow = 2,
        int fallbackPercentile = 99)
    {
        var accumulators = new List<DemandAccumulator>(perDeviceSeries.Count);
        foreach (var series in perDeviceSeries)
        {
            var accumulator = new DemandAccumulator(tz, windowMinutes);
            accumulator.AddRange(series);
            accumulators.Add(accumulator);
        }
        return AggregateDemandKW(accumulators, minSamplesPerWindow, fallbackPercentile);
    }

    private static decimal PercentileOf(
        IReadOnlyList<decimal> values,
        int percentile,
        int minSamples = 3)
    {
        if (values.Count < minSamples) return 0m;

        var ordered = values.OrderBy(p => p).ToList();

        // With one or two samples there is no statistical basis for a demand figure.
        // Returning 0 (and a warning in billing) is safer than inventing a peak from a
        // single telemetry row, which the system is explicitly forbidden to do.
        var idx = (int)Math.Ceiling((percentile / 100m) * ordered.Count) - 1;
        idx = Math.Clamp(idx, 0, ordered.Count - 1);
        return ordered[idx];
    }

    /// <summary>
    /// Difference between two cumulative meter readings, with rollover detection.
    /// Returns 0 (never a negative or fake value) for unknown/backwards counters.
    /// </summary>
    public static decimal CumulativeDelta(decimal previous, decimal current, decimal meterMax)
    {
        if (previous <= 0) return 0;   // unknown baseline → bootstrap, never a spike
        if (current <= 0) return 0;    // phase unavailable / counter missing
        if (current >= previous) return current - previous;

        // A genuine 32-bit rollover can only happen at the top of the register;
        // anything else is a meter reset / module swap and must not be counted.
        if (previous >= meterMax * 0.9m && current <= meterMax * 0.1m)
            return (meterMax - previous) + current;

        return 0;
    }

    /// <summary>
    /// Largest amount of energy that could physically have been consumed in <paramref name="gap"/>.
    /// The +1 kWh floor also allows a small first delta when the gap is unknown.
    /// </summary>
    public static decimal MaxPlausible(TimeSpan gap, decimal maxKwhPerPhasePerHour = MaxKwhPerPhasePerHour)
    {
        var hours = (decimal)Math.Max(gap.TotalHours, 0);
        return hours * maxKwhPerPhasePerHour + 1.0m;
    }

    /// <summary>True when <paramref name="delta"/> is finite, non-negative and physically possible.</summary>
    public static bool IsPlausible(decimal delta, TimeSpan gap, decimal maxKwhPerPhasePerHour = MaxKwhPerPhasePerHour)
        => delta > 0 && delta <= MaxPlausible(gap, maxKwhPerPhasePerHour);

    /// <summary>
    /// Splits a catch-up delta across the real elapsed interval, bucketed by local hours
    /// so TOU and day boundaries are respected. Amounts are allocated proportionally to
    /// each segment's duration and the last bucket absorbs rounding, so the sum is exact
    /// (to 4 decimals) and no energy is created or lost.
    /// </summary>
    public static IReadOnlyList<EnergyBucket> DistributeByHour(
        DateTime fromUtc, DateTime toUtc, decimal a, decimal b, decimal c,
        TimeZoneInfo tz, int maxBuckets = MaxCatchUpBuckets)
    {
        var result = new List<EnergyBucket>();
        if (toUtc <= fromUtc) return result;

        var segments = BuildSegments(fromUtc, toUtc, tz, maxBuckets);
        if (segments.Count == 0) return result;

        long totalTicks = 0;
        foreach (var s in segments) totalTicks += (s.End - s.Start).Ticks;
        if (totalTicks <= 0) return result;

        // Allocation is done in integer units of the stored precision (4 decimals) so the
        // sum of the inserted rows is EXACTLY the measured delta. Rounding each bucket on
        // its own (the previous approach) drifted by ~0.01 kWh per long catch-up.
        var totalUnitsA = ToUnits(a);
        var totalUnitsB = ToUnits(b);
        var totalUnitsC = ToUnits(c);

        long accUnitsA = 0, accUnitsB = 0, accUnitsC = 0;
        decimal consumedFraction = 0;

        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            var fraction = (decimal)(seg.End - seg.Start).Ticks / totalTicks;
            consumedFraction += fraction;

            var last = i == segments.Count - 1;
            var targetUnitsA = last ? totalUnitsA : ToUnits(a * consumedFraction);
            var targetUnitsB = last ? totalUnitsB : ToUnits(b * consumedFraction);
            var targetUnitsC = last ? totalUnitsC : ToUnits(c * consumedFraction);

            // Cumulative targets are monotonic, but guard against any rounding wobble.
            var daUnits = Math.Max(0, targetUnitsA - accUnitsA);
            var dbUnits = Math.Max(0, targetUnitsB - accUnitsB);
            var dcUnits = Math.Max(0, targetUnitsC - accUnitsC);

            if (daUnits > 0 || dbUnits > 0 || dcUnits > 0)
            {
                var mid = seg.Start + TimeSpan.FromTicks((seg.End - seg.Start).Ticks / 2);
                result.Add(new EnergyBucket(
                    mid,
                    daUnits * StoredPrecision,
                    dbUnits * StoredPrecision,
                    dcUnits * StoredPrecision));
            }

            accUnitsA += daUnits; accUnitsB += dbUnits; accUnitsC += dcUnits;
        }

        return result;
    }

    /// <summary>Stored energy precision: decimal(…,4).</summary>
    public const decimal StoredPrecision = 0.0001m;

    private static long ToUnits(decimal value)
        => (long)Math.Round(value / StoredPrecision, 0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Splits [from,to) into consecutive segments aligned to local hour boundaries.
    /// Falls back to equal-duration buckets for very long gaps or unusual time zones.
    /// </summary>
    public static List<(DateTime Start, DateTime End)> BuildSegments(
        DateTime fromUtc, DateTime toUtc, TimeZoneInfo tz, int maxSegments = MaxCatchUpBuckets)
    {
        var segments = new List<(DateTime Start, DateTime End)>();

        try
        {
            var localFrom = TimeZoneInfo.ConvertTimeFromUtc(fromUtc, tz);
            var localTo = TimeZoneInfo.ConvertTimeFromUtc(toUtc, tz);
            var boundary = new DateTime(localFrom.Year, localFrom.Month, localFrom.Day, localFrom.Hour, 0, 0,
                DateTimeKind.Unspecified).AddHours(1);

            var cursorUtc = fromUtc;
            while (boundary < localTo)
            {
                DateTime boundaryUtc;
                try { boundaryUtc = TimeZoneInfo.ConvertTimeToUtc(boundary, tz); }
                catch (ArgumentException) { break; } // invalid/ambiguous local time

                if (boundaryUtc > cursorUtc && boundaryUtc < toUtc)
                {
                    segments.Add((cursorUtc, boundaryUtc));
                    cursorUtc = boundaryUtc;
                }
                boundary = boundary.AddHours(1);
                if (segments.Count > maxSegments) break;
            }

            if (cursorUtc < toUtc)
                segments.Add((cursorUtc, toUtc));

            if (segments.Count > 0 && segments.Count <= maxSegments)
                return segments;
        }
        catch (Exception)
        {
            // Fall through to equal-duration buckets below.
        }

        var count = Math.Min(maxSegments, Math.Max(1, (int)Math.Ceiling((toUtc - fromUtc).TotalHours)));
        decimal ticksPer = (decimal)(toUtc - fromUtc).Ticks / count;
        segments.Clear();
        var start = fromUtc;
        for (var i = 0; i < count; i++)
        {
            var end = i == count - 1 ? toUtc : fromUtc.AddTicks((long)(ticksPer * (i + 1)));
            segments.Add((start, end));
            start = end;
        }
        return segments;
    }

    /// <summary>Persian "yyyy/MM/dd" for a UTC instant, in the given zone.</summary>
    public static string ToPersianDate(DateTime utc, TimeZoneInfo tz, PersianCalendar? calendar = null)
    {
        var pc = calendar ?? new PersianCalendar();
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        return $"{pc.GetYear(local):D4}/{pc.GetMonth(local):D2}/{pc.GetDayOfMonth(local):D2}";
    }
}
