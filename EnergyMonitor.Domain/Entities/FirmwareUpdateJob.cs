using EnergyMonitor.Domain.Enums;

namespace EnergyMonitor.Domain.Entities;

/// <summary>
/// A firmware update request for a single meter. The command travels to the device in
/// the publish response (the meter is behind NAT and has no inbound port), and the
/// outcome comes back in the next publish: <see cref="Status"/> tracks the whole round
/// trip, including the version the device had before and after.
/// </summary>
public class FirmwareUpdateJob
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Devices.Id (the device row), used for centre scoping and joins.</summary>
    public Guid DeviceGuid { get; set; }

    /// <summary>Meter number (<c>AYSAD-001</c>). Telemetry and the device payload use this.</summary>
    public string DeviceId { get; set; } = string.Empty;

    public Guid CenterId { get; set; }
    public Guid ReleaseId { get; set; }

    /// <summary>Version the meter reported when the job was queued (may be empty).</summary>
    public string FromVersion { get; set; } = string.Empty;
    public string TargetVersion { get; set; } = string.Empty;

    public FirmwareUpdateStatus Status { get; set; } = FirmwareUpdateStatus.Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? LastReportAt { get; set; }

    /// <summary>How many publish responses carried the command (retries included).</summary>
    public int Attempts { get; set; }

    /// <summary>Device-reported error, or the server-side timeout reason.</summary>
    public string? Error { get; set; }

    /// <summary>Free-form progress note (e.g. "downloading", "reboot detected").</summary>
    public string? Message { get; set; }
}
