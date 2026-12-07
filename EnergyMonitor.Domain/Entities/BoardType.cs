namespace EnergyMonitor.Domain.Entities;

/// <summary>
/// A board type the fleet can contain (classic ESP32, Wemos D1 mini ESP32, …). The
/// SuperAdmin defines these once in "اطلاعات پایه"; device creation picks one and every
/// firmware release is bound to one.
///
/// <para>
/// <see cref="Code"/> is the value stored in <see cref="FirmwareRelease.Model"/>. It is the
/// join key the OTA channel has always used, so keeping it preserves the existing unique
/// index on (Model, Version) and every release row that predates this table.
/// </para>
/// <para>
/// <see cref="HardwareTag"/> is the tag the meter itself reports in each publish
/// (<c>HW_TAG</c> in the sketch). It is the evidence used to verify that an uploaded image
/// really belongs to the selected board, and to detect a device that was assigned the
/// wrong board.
/// </para>
/// </summary>
public class BoardType
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Immutable after creation: it is <see cref="FirmwareRelease.Model"/> and the folder
    /// key for the release files. Lower-case ASCII, e.g. <c>energy_monitor_d1</c>.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Human label shown in every selector, e.g. «Wemos D1 mini ESP32».</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Value reported by the firmware as <c>HW_TAG</c>, e.g. <c>d1mini32</c>.</summary>
    public string HardwareTag { get; set; } = string.Empty;

    /// <summary>
    /// Name of the boot-check version file inside <c>/firmware/energy_monitor/</c>.
    /// The firmware hard-codes this name (<c>OTA_VERSION_URL</c>), so it must match the
    /// build exactly.
    /// </summary>
    public string VersionFile { get; set; } = string.Empty;

    /// <summary>
    /// Name of the stable image inside <c>/firmware/energy_monitor/</c>.
    /// The firmware hard-codes this name (<c>OTA_FIRMWARE_FILENAME</c>).
    /// </summary>
    public string StableBin { get; set; } = string.Empty;

    /// <summary>Pre-fills the phase selector when a device of this board is created.</summary>
    public int DefaultPhaseCount { get; set; } = 3;

    /// <summary>Inactive boards disappear from the create form; existing devices keep them.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Display order in selectors (ascending).</summary>
    public int SortOrder { get; set; }

    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
}
