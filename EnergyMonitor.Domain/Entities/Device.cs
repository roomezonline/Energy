namespace EnergyMonitor.Domain.Entities;

public class Device
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DeviceId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? MacAddress { get; set; }

    /// <summary>
    /// SHA-256 of the device's provisioning key. Never serialized to clients: even a hash
    /// of a secret does not belong in a list payload, and the plaintext only ever leaves
    /// the server once, at issuance.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApiKeyHash { get; set; }

    /// <summary>When the current key was issued (null when the device has no key).</summary>
    public DateTime? ApiKeyIssuedAt { get; set; }
    public Guid CenterId { get; set; }
    public Center? Center { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public DeviceGroup? DeviceGroup { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public bool PhaseAConnected { get; set; } = true;
    public bool PhaseBConnected { get; set; } = true;
    public bool PhaseCConnected { get; set; } = true;
    public int PhaseCount { get; set; } = 3;

    // Calibration gate: only a device whose calibration has been verified against a
    // reference measurement may produce billable data.
    public bool IsCalibrated { get; set; }
    public DateTime? CalibratedAt { get; set; }

    /// <summary>
    /// Calibration certificate expiry. A meter is billable only while this is in the
    /// future; after that the invoice gate forces re-verification (drift, CT ageing,
    /// firmware/CT replacement and tampering all invalidate an old calibration).
    /// </summary>
    public DateTime? CalibrationValidUntil { get; set; }

    public string? CalibrationNote { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
