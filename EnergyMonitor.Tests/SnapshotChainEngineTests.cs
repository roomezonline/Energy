using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the tamper-evident snapshot chain.
///
/// The value under test is a security property, not a convenience: if the canonical format
/// ever drifts, every previously stored hash silently stops verifying, so the golden test
/// below is intentional and must only change together with a FormatVersion bump.
/// </summary>
public class SnapshotChainEngineTests
{
    private const string Device = "AYSAD-001";
    private const long Ticks = 638000000000000000;

    private static SnapshotChainNode Node(
        decimal energyA = 100.1234m,
        decimal voltageA = 230.12m,
        long ticks = Ticks,
        string device = Device,
        string? prev = null)
        => new()
        {
            DeviceId = device,
            TimestampTicks = ticks,
            VoltageA = voltageA,
            CurrentA = 1.234m,
            PowerA = 1234.5678m,
            PfA = 0.95m,
            EnergyA = energyA,
            VoltageB = 230.12m,
            CurrentB = 1.234m,
            PowerB = 1234.5678m,
            PfB = 0.95m,
            EnergyB = 100.1234m,
            VoltageC = 230.12m,
            CurrentC = 1.234m,
            PowerC = 1234.5678m,
            PfC = 0.95m,
            EnergyC = 100.1234m,
            Frequency = 50m,
            Temperature = 25.5m,
            TotalPower = 3703.7034m,
            PrevHash = prev
        };

    [Fact]
    public void CanonicalForm_IsStable()
    {
        Assert.Equal(
            "snap-v1|AYSAD-001|638000000000000000|230.12|1.234|1234.5678|0.950|100.1234|" +
            "230.12|1.234|1234.5678|0.950|100.1234|" +
            "230.12|1.234|1234.5678|0.950|100.1234|" +
            "50.000|25.50|3703.7034|-",
            SnapshotChainEngine.BuildCanonical(Node()));
    }

    [Fact]
    public void GoldenHash_IsStable()
    {
        Assert.Equal(
            "5890036DA5E7FA0271C155168DCDA77374A58066B0BEDF98E321E11BC0C56009",
            SnapshotChainEngine.ComputeRecordHash(Node()));
        Assert.Equal(SnapshotChainEngine.HashLength, SnapshotChainEngine.ComputeRecordHash(Node()).Length);
    }

    [Fact]
    public void Hash_ChangesWhenAnyMeasurementChanges()
    {
        var baseline = SnapshotChainEngine.ComputeRecordHash(Node());
        Assert.NotEqual(baseline, SnapshotChainEngine.ComputeRecordHash(Node(energyA: 100.1235m)));
        Assert.NotEqual(baseline, SnapshotChainEngine.ComputeRecordHash(Node(voltageA: 230.13m)));
        Assert.NotEqual(baseline, SnapshotChainEngine.ComputeRecordHash(Node(ticks: Ticks + 1)));
        Assert.NotEqual(baseline, SnapshotChainEngine.ComputeRecordHash(Node(device: "AYSAD-002")));
        Assert.NotEqual(baseline, SnapshotChainEngine.ComputeRecordHash(Node(prev: new string('A', 64))));
    }

    [Theory]
    [InlineData(230.12345, 230.12)]   // unrounded ingest value == value SQL stores at scale 2
    [InlineData(230.121, 230.12)]
    [InlineData(230.125, 230.13)]     // SQL rounds away from zero
    [InlineData(230.1299, 230.13)]
    public void Hash_UsesColumnScale_NotRawValue(decimal ingested, decimal stored)
    {
        // Ingestion hashes the in-memory value; verification hashes the value read back from
        // decimal(10,2). Both must produce the same digest.
        Assert.Equal(
            SnapshotChainEngine.ComputeRecordHash(Node(voltageA: ingested)),
            SnapshotChainEngine.ComputeRecordHash(Node(voltageA: stored)));
    }

    [Theory]
    [InlineData(0.00001)]
    [InlineData(-0.00001)]
    public void NegativeZero_DoesNotProduceADistinctHash(decimal tiny)
    {
        Assert.Equal(
            SnapshotChainEngine.ComputeRecordHash(Node(energyA: 100.1234m)),
            SnapshotChainEngine.ComputeRecordHash(Node(energyA: 100.1234m + tiny)));
    }

    // -------------------------------------------------------------------------------
    //  Verifier
    // -------------------------------------------------------------------------------

    private static List<SnapshotChainNode> Chain(int count)
    {
        var list = new List<SnapshotChainNode>(count);
        string? prev = null;
        for (var i = 0; i < count; i++)
        {
            var node = Node(energyA: 100m + i, ticks: Ticks + i * TimeSpan.TicksPerSecond, prev: prev);
            var sealedNode = Clone(node, overrideRecord: true, recordHash: SnapshotChainEngine.ComputeRecordHash(node));
            list.Add(sealedNode);
            prev = sealedNode.RecordHash;
        }
        return list;
    }

    private static SnapshotChainVerification Verify(IEnumerable<SnapshotChainNode> nodes)
    {
        var verifier = new SnapshotChainVerifier(Device);
        foreach (var node in nodes) verifier.Feed(node);
        return verifier.Complete();
    }

    [Fact]
    public void IntactChain_Verifies()
    {
        var result = Verify(Chain(5));

        Assert.Equal(SnapshotChainStatus.Intact, result.Status);
        Assert.Equal(5, result.ChainedRows);
        Assert.Equal(5, result.TotalRows);
        Assert.Equal(0, result.LegacyRows);
        Assert.NotNull(result.HeadHash);
        Assert.Null(result.BreakReason);
    }

    [Fact]
    public void EmptyHistory_IsUnchained_NotIntact()
    {
        var result = Verify(Array.Empty<SnapshotChainNode>());

        Assert.Equal(SnapshotChainStatus.Unchained, result.Status);
        Assert.False(result.IsIntact);
        Assert.Equal(0, result.TotalRows);
    }

    [Fact]
    public void EditedMeasurement_BreaksAtThatRow()
    {
        var chain = Chain(4);
        // Simulate an attacker editing a stored counter but leaving the stored hash alone.
        chain[2] = Clone(chain[2], energyA: chain[2].EnergyA + 500m);

        var result = Verify(chain);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal(3, result.FirstBreakRow);
        Assert.Equal("hash_mismatch", result.BreakReason);
    }

    [Fact]
    public void DeletedRow_BreaksLinkageAtTheNextRow()
    {
        var chain = Chain(4);
        chain.RemoveAt(1);

        var result = Verify(chain);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal(2, result.FirstBreakRow);
        Assert.Equal("prev_mismatch", result.BreakReason);
    }

    [Fact]
    public void AppendedForgedRow_BreaksLinkage()
    {
        var chain = Chain(3);
        var forgedBase = Node(energyA: 999m, ticks: Ticks + 10 * TimeSpan.TicksPerSecond, prev: null);
        var forged = Clone(forgedBase,
            overrideRecord: true, recordHash: SnapshotChainEngine.ComputeRecordHash(forgedBase));
        chain.Add(forged);

        var result = Verify(chain);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal("prev_mismatch", result.BreakReason);
    }

    [Fact]
    public void LegacyPrefix_IsReportedButDoesNotBreakTheChain()
    {
        var chained = Chain(3);
        var legacy = new List<SnapshotChainNode>
        {
            Clone(chained[0], ticks: Ticks - 2 * TimeSpan.TicksPerSecond, overrideRecord: true, recordHash: null),
            Clone(chained[0], ticks: Ticks - TimeSpan.TicksPerSecond, overrideRecord: true, recordHash: null)
        };
        legacy.AddRange(chained);

        var result = Verify(legacy);

        Assert.Equal(SnapshotChainStatus.Intact, result.Status);
        Assert.Equal(2, result.LegacyRows);
        Assert.Equal(3, result.ChainedRows);
        Assert.Equal(5, result.TotalRows);
    }

    [Fact]
    public void MissingHashAfterChainStart_IsABreak()
    {
        var chain = Chain(3);
        chain[1] = Clone(chain[1], overrideRecord: true, recordHash: null);

        var result = Verify(chain);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal(2, result.FirstBreakRow);
        Assert.Equal("missing_hash", result.BreakReason);
    }

    [Fact]
    public void RowsAfterTheFirstBreak_AreNotCounted()
    {
        var chain = Chain(5);
        chain[1] = Clone(chain[1], energyA: chain[1].EnergyA + 1m);

        var result = Verify(chain);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal(1, result.ChainedRows);
        Assert.Equal(5, result.TotalRows);
        Assert.Equal(2, result.FirstBreakRow);
    }

    private static SnapshotChainNode Clone(
        SnapshotChainNode source,
        decimal? energyA = null,
        long? ticks = null,
        bool overridePrev = false,
        string? prevHash = null,
        bool overrideRecord = false,
        string? recordHash = null)
        => new()
        {
            DeviceId = source.DeviceId,
            TimestampTicks = ticks ?? source.TimestampTicks,
            VoltageA = source.VoltageA,
            CurrentA = source.CurrentA,
            PowerA = source.PowerA,
            PfA = source.PfA,
            EnergyA = energyA ?? source.EnergyA,
            VoltageB = source.VoltageB,
            CurrentB = source.CurrentB,
            PowerB = source.PowerB,
            PfB = source.PfB,
            EnergyB = source.EnergyB,
            VoltageC = source.VoltageC,
            CurrentC = source.CurrentC,
            PowerC = source.PowerC,
            PfC = source.PfC,
            EnergyC = source.EnergyC,
            Frequency = source.Frequency,
            Temperature = source.Temperature,
            TotalPower = source.TotalPower,
            PrevHash = overridePrev ? prevHash : source.PrevHash,
            RecordHash = overrideRecord ? recordHash : source.RecordHash
        };
}
