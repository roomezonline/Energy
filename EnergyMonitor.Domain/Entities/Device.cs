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

    /// <summary>
    /// When a SuperAdmin approved the key. Null with a non-null hash means the key was
    /// issued automatically on first contact and the meter is still pending review.
    /// </summary>
    public DateTime? ApiKeyApprovedAt { get; set; }

    /// <summary>
    /// Admin requested that the current key be re-sent to the meter. The next publish that
    /// proves the hardware (matching MAC) receives it; cleared once delivered.
    /// </summary>
    public DateTime? ApiKeyRefreshAt { get; set; }

    /// <summary>When the current key was last put into a publish response.</summary>
    public DateTime? ApiKeyDeliveredAt { get; set; }

    /// <summary>When the device first authenticated with the delivered key.</summary>
    public DateTime? ApiKeyConfirmedAt { get; set; }

    /// <summary>Last key failure reported by the device (missing_api_key / invalid_api_key).</summary>
    public string? ApiKeyLastError { get; set; }

    /// <summary>
    /// The board type this meter was built with, chosen by an admin at creation. Firmware
    /// updates are only ever delivered to a device whose board matches the release. Null on
    /// rows that predate board types until the migration backfills them.
    /// </summary>
    public Guid? BoardTypeId { get; set; }
    public BoardType? BoardType { get; set; }

    public Guid CenterId { get; set; }
    public Center? Center { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public DeviceGroup? DeviceGroup { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }
    public DateTime? LastSeenAt { get; set; }

    /// <summary>Newest publish that carried a phase measurement (not a heartbeat).</summary>
    public DateTime? LastMeasurementAt { get; set; }

    /// <summary>
    /// Newest ambient temperature reported by the NTC. Independent of the PZEM phases,
    /// so a meter with no load wiring can still show a temperature in the panel.
    /// </summary>
    public decimal? LastTemperatureC { get; set; }
    public DateTime? LastTemperatureAt { get; set; }

    // Last firmware version the meter reported about itself. Null means "never reported"
    // (an old image that predates version reporting).
    public string? FirmwareVersion { get; set; }
    public DateTime? FirmwareReportedAt { get; set; }

    /// <summary>
    /// Hardware tag reported by the firmware ("d1mini32", "esp32", …). It is the evidence
    /// that the assigned <see cref="BoardTypeId"/> matches the real board; the firmware page
    /// flags a mismatch and refuses to push an image until it is corrected.
    /// </summary>
    public string? HardwareTag { get; set; }

    /// <summary>When the reported version last changed (i.e. when the last update landed).</summary>
    public DateTime? FirmwareUpdatedAt { get; set; }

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
