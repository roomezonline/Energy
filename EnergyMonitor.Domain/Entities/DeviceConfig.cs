namespace EnergyMonitor.Domain.Entities;

public class DeviceConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DeviceId { get; set; } = string.Empty;
    // Wide tolerance band for real Iranian LV feeders (nominal 220-230 V, but
    // sites routinely sit at 240+ V or sag well below 200 V). 260/195 still
    // catches genuine faults (loose neutral, phase loss) without crying wolf.
    public decimal OverVoltageThreshold { get; set; } = 260;
    public decimal UnderVoltageThreshold { get; set; } = 195;
    public decimal OverCurrentThreshold { get; set; } = 20;
    public decimal PhaseImbalanceThreshold { get; set; } = 15;
    public decimal LowPFThreshold { get; set; } = 0.80m;
    public decimal FreqMinThreshold { get; set; } = 49.5m;
    public decimal FreqMaxThreshold { get; set; } = 50.5m;
    public decimal HighPowerThreshold { get; set; } = 5000;
    public int PublishIntervalMs { get; set; } = 15000;
    public bool IsSavingEnabled { get; set; } = true;

    /// <summary>NTC temperature offset in °C (server-owned; pushed to the device).</summary>
    public decimal TempOffsetC { get; set; } = 0;

    // Server-owned per-alarm switches (see the runtime DeviceConfig note).
    public bool AlarmOverVoltageEnabled { get; set; } = true;
    public bool AlarmUnderVoltageEnabled { get; set; } = true;
    public bool AlarmOverCurrentEnabled { get; set; } = true;
    public bool AlarmPhaseImbalanceEnabled { get; set; } = true;
    public bool AlarmLowPfEnabled { get; set; } = true;
    public bool AlarmFrequencyEnabled { get; set; } = true;
    public bool AlarmHighPowerEnabled { get; set; } = true;
    public bool AlarmTemperatureEnabled { get; set; } = true;
    public bool AlarmPhaseLossEnabled { get; set; } = true;
    public int AlarmRevision { get; set; } = 1;

    public bool AlarmSoundEnabled { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
