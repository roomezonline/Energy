using System.ComponentModel.DataAnnotations.Schema;

namespace EnergyMonitor.Data;

/// <summary>
/// One period whose energy reached the server late: the meter could not publish (no
/// Wi-Fi / no internet / server busy) and the next accepted publish carried a cumulative
/// counter that had advanced over a gap. The energy is recovered from the counter, but it
/// was not seen live, so the operator must be able to see exactly which period it covers.
///
/// One row per recovered gap (not per 15 s window): this is what the dashboard card shows
/// as "بازیابی داده" with a Jalali from/to range and the recovered kWh.
/// </summary>
public class EnergyBackfillEpisode
{
    public int Id { get; set; }
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Timestamp of the last publish the server accepted before the gap.</summary>
    public DateTime FromUtc { get; set; }

    /// <summary>Timestamp of the publish that carried the recovered counter.</summary>
    public DateTime ToUtc { get; set; }

    public decimal KWhA { get; set; }
    public decimal KWhB { get; set; }
    public decimal KWhC { get; set; }

    /// <summary>When the server actually stored the episode (server clock, UTC).</summary>
    public DateTime DetectedAtUtc { get; set; }

    /// <summary>"cumulative" (counter difference) or "firmware" (legacy delta fallback).</summary>
    public string Source { get; set; } = "cumulative";

    [NotMapped]
    public decimal TotalKWh => KWhA + KWhB + KWhC;
}
