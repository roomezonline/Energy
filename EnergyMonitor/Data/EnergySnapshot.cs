namespace EnergyMonitor.Data;

public class EnergySnapshot
{
    public int Id { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
    public string PersianTimestamp { get; set; } = "";
    public decimal VoltageA { get; set; }
    public decimal CurrentA { get; set; }
    public decimal PowerA { get; set; }
    public decimal PfA { get; set; }
    public decimal EnergyA { get; set; }
    public decimal VoltageB { get; set; }
    public decimal CurrentB { get; set; }
    public decimal PowerB { get; set; }
    public decimal PfB { get; set; }
    public decimal EnergyB { get; set; }
    public decimal VoltageC { get; set; }
    public decimal CurrentC { get; set; }
    public decimal PowerC { get; set; }
    public decimal PfC { get; set; }
    public decimal EnergyC { get; set; }
    public decimal Frequency { get; set; }
    public decimal Temperature { get; set; }
    public decimal TotalPower { get; set; }

    /// <summary>
    /// Hash of the previous accepted snapshot of the same device (null for the first one).
    /// Together with <see cref="RecordHash"/> this forms a per-device chain: changing,
    /// deleting or inserting any stored reading breaks the chain at that point.
    /// Legacy rows written before chaining existed are null and are reported as such.
    /// </summary>
    public string? PrevHash { get; set; }

    /// <summary>
    /// SHA-256 over the canonical form of this row's measured values plus
    /// <see cref="PrevHash"/>. See <c>SnapshotChainEngine</c>.
    /// </summary>
    public string? RecordHash { get; set; }
}
