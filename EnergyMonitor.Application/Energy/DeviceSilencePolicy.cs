namespace EnergyMonitor.Application.Energy;

/// <summary>Liveness classification of one device at one instant.</summary>
public enum SilenceState
{
    /// <summary>Reporting normally (or intentionally not monitored).</summary>
    Ok,

    /// <summary>Active and provisioned, but never delivered a single measurement.</summary>
    NeverReported,

    /// <summary>No measurement for longer than the warning threshold.</summary>
    Warning,

    /// <summary>No measurement for longer than the critical threshold.</summary>
    Critical,

    /// <summary>The device clock is ahead of the server, which makes new rows be skipped as out-of-order.</summary>
    ClockAhead
}

public sealed record SilenceAssessment(SilenceState State, TimeSpan? Silence, string Detail);

/// <summary>
/// Decides whether a device is still delivering measurements.
///
/// Why this exists: the billing completeness gate (§۵.۲) only refuses an invoice *after* the
/// period has already been lost. A meter that dies on day 3 of a 30-day period is discovered on
/// day 30 — the energy of 27 days is simply gone. Silence must be an operational alarm within
/// minutes, not an accounting surprise at invoice time.
///
/// The signal is <c>Devices.LastSeenAt</c>: the newest *accepted measurement timestamp* of the
/// device. Using the measurement time rather than the HTTP arrival time is deliberate:
///   * a device that keeps retrying the same old packet is not "alive" in any useful sense;
///   * saving can be disabled while the device is still reachable, which must not look like a
///     dead meter — that case advances LastSeenAt without storing rows.
///
/// This is a pure decision function so the exact thresholds are unit-tested instead of being
/// buried in a background loop.
/// </summary>
public static class DeviceSilencePolicy
{
    /// <summary>Fixed alarm title; acts as the dedupe key together with the device.</summary>
    public const string AlarmTitle = "قطع ارسال داده";

    public static readonly TimeSpan DefaultWarningAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultCriticalAfter = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultMaxClockAhead = TimeSpan.FromMinutes(15);

    public static SilenceAssessment Assess(
        DateTime nowUtc,
        DateTime? lastSeenUtc,
        bool isActive,
        bool isProvisioned,
        TimeSpan? warningAfter = null,
        TimeSpan? criticalAfter = null,
        TimeSpan? maxClockAhead = null,
        DateTime? lastMeasurementUtc = null)
    {
        var warning = warningAfter ?? DefaultWarningAfter;
        var critical = criticalAfter ?? DefaultCriticalAfter;
        var clockAhead = maxClockAhead ?? DefaultMaxClockAhead;

        if (critical < warning)
            throw new ArgumentException("آستانهٔ بحرانی نمی‌تواند کمتر از آستانهٔ هشدار باشد");

        // Inactive devices are intentionally out of service; alarming on them is noise that
        // trains operators to ignore the alarm list.
        if (!isActive)
            return new SilenceAssessment(SilenceState.Ok, null, "دستگاه غیرفعال است");

        // No key means it cannot authenticate at all: a provisioning problem, not silence.
        // Reporting it as silence would hide the real issue behind a misleading alarm.
        if (lastSeenUtc is null && !isProvisioned)
            return new SilenceAssessment(SilenceState.Ok, null, "کلید دستگاه صادر نشده است");

        if (lastSeenUtc is null)
            return new SilenceAssessment(SilenceState.NeverReported, null, "دستگاه هرگز داده‌ای نفرستاده است");

        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var lastContact = DateTime.SpecifyKind(lastSeenUtc.Value, DateTimeKind.Utc);

        // A device clock in the future would make every later, correct row look "old" and be
        // dropped by the monotonic ingestion gate. That is a silent data-loss mode, so it is
        // surfaced explicitly instead of being reported as "not silent" forever.
        var contactSilence = nowUtc - lastContact;
        if (-contactSilence > clockAhead)
        {
            return new SilenceAssessment(
                SilenceState.ClockAhead,
                TimeSpan.Zero,
                $"ساعت دستگاه {FormatSpan(-contactSilence)} جلوتر از سرور است");
        }

        // Silence is measured from the last *measurement*, not the last publish. A meter whose
        // sensors died keeps heartbeating (LastSeenAt fresh) while storing nothing; measuring
        // from the heartbeat made that case invisible until the invoice was refused.
        bool heartbeatOnly = lastMeasurementUtc is null;
        var last = lastMeasurementUtc is { } measured
            ? DateTime.SpecifyKind(measured, DateTimeKind.Utc)
            : lastContact;
        var silence = nowUtc - last;

        if (silence < TimeSpan.Zero) silence = TimeSpan.Zero;

        if (silence >= critical)
        {
            return new SilenceAssessment(SilenceState.Critical, silence,
                heartbeatOnly
                    ? $"دستگاه در ارتباط است اما هیچ اندازه‌گیری معتبری در {FormatSpan(silence)} گذشته نفرستاده است"
                    : $"هیچ داده‌ای در {FormatSpan(silence)} گذشته نرسیده است");
        }

        if (silence >= warning)
        {
            return new SilenceAssessment(SilenceState.Warning, silence,
                heartbeatOnly
                    ? $"دستگاه در ارتباط است اما هیچ اندازه‌گیری معتبری در {FormatSpan(silence)} گذشته نفرستاده است"
                    : $"هیچ داده‌ای در {FormatSpan(silence)} گذشته نرسیده است");
        }

        return new SilenceAssessment(SilenceState.Ok, silence, "داده‌رسانی عادی است");
    }

    /// <summary>
    /// True when the alarm title belongs to this monitor and nobody else may create or resolve it.
    ///
    /// This is not cosmetic. Two other components resolve alarms by title:
    ///   * <c>AlarmService.ProcessAlarms</c> resolves every open alarm of a center that the
    ///     current publish did not trigger, i.e. it would resolve the silence alarm on the very
    ///     next publish of any device of that center;
    ///   * <c>AlarmCleanupService</c> resolves every open alarm older than 30 s whose title it
    ///     does not recognise (<c>_ =&gt; false</c>), i.e. it would resolve the alarm 30 s after
    ///     the monitor created it.
    ///
    /// Both together turned one continuing silence into a create/resolve cycle every sweep
    /// (193 rows in 3.5 minutes on the test fleet). The silence episode must stay a single row
    /// from the moment it starts until data really arrives again, so
    /// <see cref="DeviceSilenceMonitor"/> is the only writer of this title.
    /// </summary>
    public static bool IsOwnedByMonitor(string? title) =>
        string.Equals(title, AlarmTitle, StringComparison.Ordinal);

    /// <summary>
    /// Whether a generic sweep (one that resolves anything it does not recognise) may decide
    /// the fate of an alarm with this title. The answer must stay false for liveness alarms:
    /// otherwise the sweep silently erases the signal and the monitor re-raises it every cycle.
    /// </summary>
    public static bool MayBeResolvedBySweep(string? title) => !IsOwnedByMonitor(title);

    /// <summary>True when the classification must produce an open alarm.</summary>
    public static bool NeedsAlarm(SilenceState state) =>
        state is SilenceState.NeverReported or SilenceState.Warning
            or SilenceState.Critical or SilenceState.ClockAhead;

    public static string SeverityFor(SilenceState state) => state switch
    {
        SilenceState.Critical => "Critical",
        SilenceState.NeverReported => "Warning",
        SilenceState.ClockAhead => "Warning",
        SilenceState.Warning => "Warning",
        _ => "Info"
    };

    private static string FormatSpan(TimeSpan span)
    {
        if (span.TotalDays >= 1)
            return $"{span.TotalDays:0.#} روز";
        if (span.TotalHours >= 1)
            return $"{span.TotalHours:0.#} ساعت";
        return $"{span.TotalMinutes:0} دقیقه";
    }
}
