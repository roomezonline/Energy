namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Decides whether a meter is "online" and what ambient temperature to show.
///
/// These two questions are deliberately separate:
/// <list type="bullet">
///   <item>Liveness is contact of any kind. A meter whose PZEMs are unpowered still
///   publishes a heartbeat every 15 s; judging it by the newest snapshot marked it
///   offline while the footer said "16 seconds ago", which is both wrong and alarming.</item>
///   <item>Temperature comes from the NTC on the ESP32, not from a PZEM. It is valid
///   even when no phase is connected, and it must not disappear just because no
///   snapshot was written.</item>
/// </list>
/// </summary>
public static class DeviceLiveStatePolicy
{
    /// <summary>Publishes arrive every 15 s; 120 s tolerates eight lost frames.</summary>
    public const double OfflineAfterSeconds = 120;

    /// <summary>An NTC reading older than this is history, not a live value.</summary>
    public const double TemperatureMaxAgeMinutes = 5;

    /// <summary>
    /// A snapshot older than this is history, not a live reading.
    ///
    /// A row is written only when a PZEM actually answered. A board that is powered but has
    /// no phase connected therefore keeps publishing heartbeats while its newest snapshot
    /// stays frozen — for days. Rendering that row as "the current voltage/current" is what
    /// made an unwired meter show 240 V and 0.66 A. The gauges, like the warning banner,
    /// must require a fresh row; the same 3 minutes is used on both sides so they cannot
    /// disagree.
    /// </summary>
    public const double SnapshotMaxAgeMinutes = 3;

    /// <summary>True when this snapshot is recent enough to be shown as a live value.</summary>
    public static bool IsSnapshotFresh(DateTime? snapshotAt, DateTime nowUtc)
        => snapshotAt is DateTime t && (nowUtc - t).TotalMinutes <= SnapshotMaxAgeMinutes;

    /// <summary>Physical window for an indoor ambient sensor (°C).</summary>
    public const double TemperatureMinC = -50;
    public const double TemperatureMaxC = 100;

    /// <summary>The newest of "device talked" and "a snapshot exists".</summary>
    public static DateTime? LatestContact(DateTime? lastSeenAt, DateTime? snapshotAt)
    {
        if (lastSeenAt is null) return snapshotAt;
        if (snapshotAt is null) return lastSeenAt;
        return snapshotAt > lastSeenAt ? snapshotAt : lastSeenAt;
    }

    public static bool IsOnline(
        DateTime? lastContactAt,
        DateTime nowUtc,
        double maxAgeSeconds = OfflineAfterSeconds)
        => lastContactAt is DateTime t && (nowUtc - t).TotalSeconds < maxAgeSeconds;

    public static bool IsPlausibleTemperature(double celsius)
        => double.IsFinite(celsius)
           && celsius > TemperatureMinC
           && celsius < TemperatureMaxC;

    /// <summary>
    /// Prefer the phase-independent value stored on the device row; fall back to a
    /// recent snapshot for databases that have not seen an NTC report since v5.
    /// A snapshot temperature of exactly 0 is rejected in the fallback because older
    /// firmware used 0 for "not read", while the device-row value is only written
    /// for a real report (0 °C is a legitimate reading there).
    /// </summary>
    public static (decimal? Value, DateTime? At) ResolveAmbientTemperature(
        decimal? deviceTemperature,
        DateTime? deviceTemperatureAt,
        decimal? snapshotTemperature,
        DateTime? snapshotAt,
        DateTime nowUtc)
    {
        if (deviceTemperature is decimal d
            && IsPlausibleTemperature((double)d)
            && deviceTemperatureAt is DateTime da
            && (nowUtc - da).TotalMinutes <= TemperatureMaxAgeMinutes)
            return (d, da);

        if (snapshotTemperature is decimal s && s != 0
            && IsPlausibleTemperature((double)s)
            && snapshotAt is DateTime sa
            && (nowUtc - sa).TotalMinutes <= TemperatureMaxAgeMinutes)
            return (s, sa);

        return (null, null);
    }
}
