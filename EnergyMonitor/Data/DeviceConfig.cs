namespace EnergyMonitor.Data;

public class DeviceConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DeviceId { get; set; } = string.Empty;

    // Wide tolerance band for real Iranian LV feeders (see Domain entity note).
    public decimal OverVoltageThreshold { get; set; } = 260.0M;
    public decimal UnderVoltageThreshold { get; set; } = 195.0M;
    public decimal OverCurrentThreshold { get; set; } = 20.0M;
    public decimal PhaseImbalanceThreshold { get; set; } = 15.0M;
    public decimal LowPFThreshold { get; set; } = 0.80M;
    public decimal FreqMinThreshold { get; set; } = 49.5M;
    public decimal FreqMaxThreshold { get; set; } = 50.5M;
    public decimal HighPowerThreshold { get; set; } = 5000.0M;
    public decimal TemperatureThreshold { get; set; } = 40.0M;

    /// <summary>
    /// NTC temperature offset in °C, applied by the device to the raw sensor reading.
    /// It describes this meter's own sensor/divider, but the SERVER owns it now: the
    /// value is pushed with every publish response and the local page only displays it.
    /// </summary>
    public decimal TempOffsetC { get; set; } = 0.0M;

    // -------------------------------------------------------------------------------
    //  Per-alarm enable switches. The SERVER is the single source of truth: the local
    //  Arduino page is display-only for alarms, and the device applies exactly these
    //  flags (pushed on every publish and persisted in NVS). A disabled alarm is never
    //  raised — server-side or on the meter — and an open alarm of that type is resolved.
    // -------------------------------------------------------------------------------
    public bool AlarmOverVoltageEnabled { get; set; } = true;
    public bool AlarmUnderVoltageEnabled { get; set; } = true;
    public bool AlarmOverCurrentEnabled { get; set; } = true;
    public bool AlarmPhaseImbalanceEnabled { get; set; } = true;
    public bool AlarmLowPfEnabled { get; set; } = true;
    public bool AlarmFrequencyEnabled { get; set; } = true;
    public bool AlarmHighPowerEnabled { get; set; } = true;
    public bool AlarmTemperatureEnabled { get; set; } = true;
    public bool AlarmPhaseLossEnabled { get; set; } = true;

    /// <summary>
    /// Monotonic revision of the alarm rule set (flags + ranges). The device echoes the
    /// revision it has actually applied, so the push is idempotent and a replaced/wiped
    /// board (revision 0) restores itself on its next publish.
    /// </summary>
    public int AlarmRevision { get; set; } = 1;

    public bool AlarmSoundEnabled { get; set; } = true;

    public int PublishIntervalMs { get; set; } = 15000;
    public bool IsSavingEnabled { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Detached copy for caching. The cache must never hand out an instance that a DbContext
    /// could start tracking (or that a caller could mutate and silently change the cache).
    /// </summary>
    public DeviceConfig Clone() => (DeviceConfig)MemberwiseClone();
}
