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

    /// <summary>
    /// When the (already issued) key was approved by a SuperAdmin. Null with a non-null
    /// <see cref="ApiKeyHash"/> means "key issued automatically on first contact, awaiting
    /// approval": the device may publish and show live readings, but nothing it sends is
    /// persisted or billed until this is set.
    /// </summary>
    public DateTime? ApiKeyApprovedAt { get; set; }

    /// <summary>
    /// Set by an admin action ("send key to device"). The next publish that proves the
    /// hardware (matching MAC) receives the current key, even if the device lost it.
    /// Cleared once the delivery has been made.
    /// </summary>
    public DateTime? ApiKeyRefreshAt { get; set; }

    /// <summary>When the current key was last included in a publish response.</summary>
    public DateTime? ApiKeyDeliveredAt { get; set; }

    /// <summary>When the device first authenticated with the delivered key.</summary>
    public DateTime? ApiKeyConfirmedAt { get; set; }

    /// <summary>Last key failure reported by the device (missing_api_key / invalid_api_key).</summary>
    public string? ApiKeyLastError { get; set; }

    public Guid CenterId { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public DeviceGroup? DeviceGroup { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }

    /// <summary>Last contact of any kind (including a heartbeat with no phase data).</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>
    /// Newest publish that actually carried a phase measurement. The silence alarm must use
    /// this, not <see cref="LastSeenAt"/>: a meter whose PZEMs stopped answering still
    /// heartbeats every 15 s, so LastSeenAt stays fresh while no billable data arrives — the
    /// exact failure that used to be discovered only when the invoice was refused.
    /// </summary>
    public DateTime? LastMeasurementAt { get; set; }

    /// <summary>
    /// Newest ambient temperature reported by the NTC. Kept separately from the phase
    /// snapshot on purpose: the NTC is wired to the ESP32 and works even when the PZEMs
    /// are unpowered, so a device with no load wiring still has a valid temperature.
    /// Null / stale means "no trustworthy reading".
    /// </summary>
    public decimal? LastTemperatureC { get; set; }
    public DateTime? LastTemperatureAt { get; set; }

    // Last firmware version reported by the meter (see Domain.Entities.Device).
    public string? FirmwareVersion { get; set; }
    public DateTime? FirmwareReportedAt { get; set; }
    public DateTime? FirmwareUpdatedAt { get; set; }

    /// <summary>
    /// Hardware tag reported by the device itself ("d1mini32" for the Wemos D1 mini build,
    /// null for the classic firmware, which predates the field). The firmware page uses it to
    /// pick the right OTA channel: a D1 meter must never be compared against, or sent, the
    /// classic board's image.
    /// </summary>
    public string? HardwareTag { get; set; }

    /// <summary>
    /// Board type assigned to this meter (see Domain.Entities.BoardType). Kept on the old
    /// context too because ingestion — the path that records what the device reports — uses
    /// this context and must be able to heal a missing assignment.
    /// </summary>
    public Guid? BoardTypeId { get; set; }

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

    // -------------------------------------------------------------------------------
    //  Manual multiplicative calibration (the source of truth for every stored value)
    //
    //  The PZEM registers are raw hardware readings. Everything the meter PUBLISHES is
    //  raw × factor, and the server stores/aggregates/bills only those published values.
    //  The raw register is therefore never the basis of a record: it is diagnostics only
    //  (the local page's /api/raw). That is what makes "calibrated number is the truth"
    //  true end-to-end without a second calculation anywhere.
    //
    //  One factor per phase and per parameter:
    //    V  voltage      (rarely needed; the factor is usually 1.000)
    //    I  current      (the operator's clamp-meter comparison, e.g. 1 A shown vs 1.5 A real)
    //    P  active power (must stay equal to E within 3 %)
    //    PF power factor
    //    E  energy       (applied to new increments, never retroactively)
    //    O  current offset in amps, for a fixed clamp bias
    //
    //  A revision counter makes the push idempotent: the device applies a revision once,
    //  stores it in NVS, and reports it on every publish. If the board is replaced or its
    //  NVS is wiped the reported revision drops back and the row is pushed again.
    // -------------------------------------------------------------------------------
    public bool CalEnabled { get; set; } = true;
    public int CalRevision { get; set; } = 1;

    public decimal CalVA { get; set; } = 1m;
    public decimal CalIA { get; set; } = 1m;
    public decimal CalPA { get; set; } = 1m;
    public decimal CalPfA { get; set; } = 1m;
    public decimal CalEA { get; set; } = 1m;
    public decimal CalOA { get; set; } = 0m;

    public decimal CalVB { get; set; } = 1m;
    public decimal CalIB { get; set; } = 1m;
    public decimal CalPB { get; set; } = 1m;
    public decimal CalPfB { get; set; } = 1m;
    public decimal CalEB { get; set; } = 1m;
    public decimal CalOB { get; set; } = 0m;

    public decimal CalVC { get; set; } = 1m;
    public decimal CalIC { get; set; } = 1m;
    public decimal CalPC { get; set; } = 1m;
    public decimal CalPfC { get; set; } = 1m;
    public decimal CalEC { get; set; } = 1m;
    public decimal CalOC { get; set; } = 0m;

    /// <summary>Revision the device last reported as applied. Null until it acks one.</summary>
    public int? CalAppliedRevision { get; set; }
    public DateTime? CalAppliedAt { get; set; }
    public DateTime? CalUpdatedAt { get; set; }
    public string? CalUpdatedBy { get; set; }
    public string? CalNote { get; set; }

    // -------------------------------------------------------------------------------
    //  Alarm revision handshake
    // -------------------------------------------------------------------------------
    /// <summary>Alarm rule revision the device last reported as applied.</summary>
    public int? AlarmAppliedRevision { get; set; }
    public DateTime? AlarmAppliedAt { get; set; }

    /// <summary>
    /// Clear epoch. Incremented when an operator clears alarms on the server; every
    /// device in scope sees the newer number on its next publish, wipes its local
    /// alarm history, and echoes the applied epoch back.
    /// </summary>
    public int AlarmClearEpoch { get; set; }
    public int? AlarmClearApplied { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
