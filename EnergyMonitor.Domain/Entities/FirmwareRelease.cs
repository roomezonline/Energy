namespace EnergyMonitor.Domain.Entities;

/// <summary>
/// One uploaded firmware image. Releases are global (a binary is the same for every
/// centre); access to them is what the firmware.* permissions control.
/// </summary>
public class FirmwareRelease
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Board type this image belongs to. Null only on rows that predate board types; the
    /// migration fills it from <see cref="Model"/>.
    /// </summary>
    public Guid? BoardTypeId { get; set; }
    public BoardType? BoardType { get; set; }

    /// <summary>
    /// Board code the image belongs to, e.g. <c>energy_monitor</c>. Kept in sync with
    /// <see cref="BoardTypeId"/> and still the OTA channel key for legacy rows.
    /// </summary>
    public string Model { get; set; } = "energy_monitor";

    /// <summary>The version string compiled into the image (<c>CURRENT_VERSION</c>).</summary>
    public string Version { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    /// <summary>Web-relative path, e.g. <c>/firmware/energy_monitor/8.1/energy_monitor.ino.bin</c>.</summary>
    public string FilePath { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    /// <summary>Lower-case hex SHA-256 of the stored file (audit / integrity display).</summary>
    public string Sha256 { get; set; } = string.Empty;

    public string? ReleaseNotes { get; set; }

    /// <summary>
    /// The version the "update" buttons target. At most one active release exists per
    /// model, and activating one also refreshes the legacy boot-check files.
    /// </summary>
    public bool IsActive { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public DateTime? ActivatedAt { get; set; }
}
