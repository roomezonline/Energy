namespace EnergyMonitor.Data;

public class DeviceInfo
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DeviceId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApiKeyHash { get; set; }
    public DateTime? ApiKeyIssuedAt { get; set; }
    public Guid CenterId { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public DeviceGroup? DeviceGroup { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public bool PhaseAConnected { get; set; } = true;
    public bool PhaseBConnected { get; set; } = true;
    public bool PhaseCConnected { get; set; } = true;
    public int PhaseCount { get; set; } = 3;
    public bool ResetPending { get; set; }
    public DateTime? ResetRequestedAt { get; set; }

    // Calibration gate: only a device whose calibration has been verified against a
    // reference measurement may produce billable data.
    public bool IsCalibrated { get; set; }
    public DateTime? CalibratedAt { get; set; }

    /// <summary>
    /// Calibration expiry. Billing is allowed only while this is in the future.
    /// </summary>
    public DateTime? CalibrationValidUntil { get; set; }

    public string? CalibrationNote { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
