using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the retention layer: pruning raw snapshots must be impossible by accident, must leave a
/// signed root that keeps the remaining chain verifiable, and must still expose any *further*
/// deletion (or a forged root) as a break.
/// </summary>
public class RetentionTests
{
    private const string Device = "TEST-001";
    private const string Key = "test-anchor-key-0123456789";
    private static readonly DateTime Created = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    // -------------------------------------------------------------------------------
    //  Policy: the destructive decision is pure and testable
    // -------------------------------------------------------------------------------

    [Fact]
    public void PruningOff_DeniesEverything()
    {
        var decision = SnapshotRetentionPolicy.Decide(
            DateTime.UtcNow, DateTime.UtcNow.AddYears(-10), 400, pruningEnabled: false);

        Assert.False(decision.Allowed);
        Assert.Contains("AllowPrune", decision.Reason);
    }

    [Fact]
    public void NullCutoff_UsesTheConfiguredWindow()
    {
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var decision = SnapshotRetentionPolicy.Decide(now, null, 400, pruningEnabled: true);

        Assert.True(decision.Allowed);
        Assert.Equal(now.AddDays(-400), decision.CutoffUtc);
    }

    [Fact]
    public void ConfiguredBellowHardFloor_IsClampedToHardFloor()
    {
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var decision = SnapshotRetentionPolicy.Decide(now, null, 1, pruningEnabled: true);

        Assert.True(decision.Allowed);
        Assert.Equal(now.AddDays(-SnapshotRetentionPolicy.HardFloorDays), decision.CutoffUtc);
    }

    [Fact]
    public void CutoffInsideTheRetentionWindow_IsDenied()
    {
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var decision = SnapshotRetentionPolicy.Decide(
            now, now.AddDays(-10), 400, pruningEnabled: true);

        Assert.False(decision.Allowed);
        Assert.Contains("400", decision.Reason);
    }

    [Fact]
    public void CutoffOlderThanTheWindow_IsAllowedAsRequested()
    {
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var requested = now.AddDays(-800);

        var decision = SnapshotRetentionPolicy.Decide(now, requested, 400, pruningEnabled: true);

        Assert.True(decision.Allowed);
        Assert.Equal(requested, decision.CutoffUtc);
    }

    // -------------------------------------------------------------------------------
    //  Root seal
    // -------------------------------------------------------------------------------

    private static string SignedRoot(
        string device = Device,
        long firstRetainedTicks = 638000000000000000,
        string? firstRetainedPrevHash = "AAAAAAAA",
        int prunedRows = 5,
        long prunedThroughTicks = 637000000000000000,
        string? prunedThroughHash = "BBBBBBBB",
        string key = Key)
        => RetentionRootEngine.Sign(
            device, firstRetainedTicks, firstRetainedPrevHash,
            prunedRows, prunedThroughTicks, prunedThroughHash, Created, key);

    [Fact]
    public void RootSignature_Verifies()
    {
        var signature = SignedRoot();

        Assert.Equal(64, signature.Length);
        Assert.True(RetentionRootEngine.Verify(
            Device, 638000000000000000, "AAAAAAAA", 5, 637000000000000000, "BBBBBBBB",
            Created, signature, Key));
    }

    [Fact]
    public void RootPayload_IsStable()
    {
        Assert.Equal(
            "retention-v1|TEST-001|638000000000000000|AAAAAAAA|5|637000000000000000|BBBBBBBB|639028656000000000",
            RetentionRootEngine.BuildPayload(
                Device, 638000000000000000, "AAAAAAAA", 5, 637000000000000000, "BBBBBBBB", Created));
    }

    [Theory]
    [InlineData("TEST-002", null, null, null, null, null, null)]      // device
    [InlineData(null, 638000000000000001L, null, null, null, null, null)] // first retained ticks
    [InlineData(null, null, "CCCCCCCC", null, null, null, null)]      // first PrevHash
    [InlineData(null, null, null, 6, null, null, null)]               // pruned count
    [InlineData(null, null, null, null, 637000000000000001L, null, null)] // pruned through ticks
    [InlineData(null, null, null, null, null, "DDDDDDDD", null)]      // pruned through hash
    [InlineData(null, null, null, null, null, null, 1)]               // created time
    public void ChangedRootPayload_FailsVerification(
        string? device, long? firstRetainedTicks, string? firstRetainedPrevHash,
        int? prunedRows, long? prunedThroughTicks, string? prunedThroughHash, int? createdShiftMinutes)
    {
        var signature = SignedRoot();

        Assert.False(RetentionRootEngine.Verify(
            device ?? Device,
            firstRetainedTicks ?? 638000000000000000,
            firstRetainedPrevHash ?? "AAAAAAAA",
            prunedRows ?? 5,
            prunedThroughTicks ?? 637000000000000000,
            prunedThroughHash ?? "BBBBBBBB",
            Created.AddMinutes(createdShiftMinutes ?? 0),
            signature,
            Key));
    }

    [Fact]
    public void RootSignature_WrongKeyFails()
    {
        var signature = SignedRoot();

        Assert.False(RetentionRootEngine.Verify(
            Device, 638000000000000000, "AAAAAAAA", 5, 637000000000000000, "BBBBBBBB",
            Created, signature, "another-key"));
    }

    [Fact]
    public void RootSignature_SurvivesSqlRoundTrip_KindIsLost()
    {
        // A DateTime read back from SQL has Kind=Unspecified with the same wall-clock value.
        // It must verify against a signature made with the original UTC value.
        var signature = SignedRoot();
        var fromSql = DateTime.SpecifyKind(Created, DateTimeKind.Unspecified);

        Assert.True(RetentionRootEngine.Verify(
            Device, 638000000000000000, "AAAAAAAA", 5, 637000000000000000, "BBBBBBBB",
            fromSql, signature, Key));
    }

    // -------------------------------------------------------------------------------
    //  Verification with a signed root
    // -------------------------------------------------------------------------------

    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static SnapshotIntegrityService Service(AppDbContext db) =>
        new(db,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Integrity:AnchorSigningKey"] = Key
                })
                .Build(),
            NullLogger<SnapshotIntegrityService>.Instance);

    /// <summary>Appends a correctly chained set of snapshot rows and returns them.</summary>
    private static List<SnapshotChainNode> AddChain(AppDbContext db, string deviceId, DateTime start, int count)
    {
        var nodes = new List<SnapshotChainNode>(count);
        string? prev = null;

        for (var i = 0; i < count; i++)
        {
            var node = new SnapshotChainNode
            {
                DeviceId = deviceId,
                TimestampTicks = start.AddMinutes(i).Ticks,
                VoltageA = 230.12m, CurrentA = 1.234m, PowerA = 1234.5678m, PfA = 0.95m,
                EnergyA = 100m + i,
                VoltageB = 230.12m, CurrentB = 1.234m, PowerB = 1234.5678m, PfB = 0.95m,
                EnergyB = 100m + i,
                VoltageC = 230.12m, CurrentC = 1.234m, PowerC = 1234.5678m, PfC = 0.95m,
                EnergyC = 100m + i,
                Frequency = 50m,
                Temperature = 25.5m,
                TotalPower = 3703.7034m,
                PrevHash = prev
            };

            var hash = SnapshotChainEngine.ComputeRecordHash(node);

            db.EnergySnapshots.Add(new EnergySnapshot
            {
                DeviceId = deviceId,
                Timestamp = new DateTime(node.TimestampTicks, DateTimeKind.Utc),
                PersianTimestamp = "",
                VoltageA = node.VoltageA, CurrentA = node.CurrentA, PowerA = node.PowerA, PfA = node.PfA,
                EnergyA = node.EnergyA,
                VoltageB = node.VoltageB, CurrentB = node.CurrentB, PowerB = node.PowerB, PfB = node.PfB,
                EnergyB = node.EnergyB,
                VoltageC = node.VoltageC, CurrentC = node.CurrentC, PowerC = node.PowerC, PfC = node.PfC,
                EnergyC = node.EnergyC,
                Frequency = node.Frequency,
                Temperature = node.Temperature,
                TotalPower = node.TotalPower,
                PrevHash = node.PrevHash,
                RecordHash = hash
            });

            nodes.Add(new SnapshotChainNode
            {
                DeviceId = node.DeviceId,
                TimestampTicks = node.TimestampTicks,
                VoltageA = node.VoltageA, CurrentA = node.CurrentA, PowerA = node.PowerA, PfA = node.PfA,
                EnergyA = node.EnergyA,
                VoltageB = node.VoltageB, CurrentB = node.CurrentB, PowerB = node.PowerB, PfB = node.PfB,
                EnergyB = node.EnergyB,
                VoltageC = node.VoltageC, CurrentC = node.CurrentC, PowerC = node.PowerC, PfC = node.PfC,
                EnergyC = node.EnergyC,
                Frequency = node.Frequency,
                Temperature = node.Temperature,
                TotalPower = node.TotalPower,
                PrevHash = node.PrevHash,
                RecordHash = hash
            });

            prev = hash;
        }

        return nodes;
    }

    /// <summary>
    /// Reproduces exactly the state <c>SnapshotRetentionService</c> leaves behind: the first N
    /// rows are gone, and a signed root names the row that is now first.
    /// </summary>
    private static async Task PrunePrefixAsync(AppDbContext db, List<SnapshotChainNode> chain, int pruneCount)
    {
        var removed = await db.EnergySnapshots.OrderBy(s => s.Timestamp).Take(pruneCount).ToListAsync();
        db.EnergySnapshots.RemoveRange(removed);

        var firstRetained = chain[pruneCount];
        var lastPruned = chain[pruneCount - 1];
        var createdAt = DateTime.UtcNow;

        db.EnergySnapshotRetentionRoots.Add(new EnergySnapshotRetentionRoot
        {
            DeviceId = Device,
            FirstRetainedTicks = firstRetained.TimestampTicks,
            FirstRetainedPrevHash = firstRetained.PrevHash,
            PrunedRows = pruneCount,
            PrunedThroughTicks = lastPruned.TimestampTicks,
            PrunedThroughHash = lastPruned.RecordHash,
            CreatedAtUtc = createdAt,
            Signature = RetentionRootEngine.Sign(
                Device, firstRetained.TimestampTicks, firstRetained.PrevHash, pruneCount,
                lastPruned.TimestampTicks, lastPruned.RecordHash, createdAt, Key)
        });

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task PrunedPrefix_WithoutRoot_IsReportedAsBroken()
    {
        // Baseline: this is what an attacker's deletion looks like. The root exists precisely
        // to make the next test distinguishable from this one.
        var db = NewDb();
        await using var _ = db;
        var chain = AddChain(db, Device, Base, 5);
        await db.SaveChangesAsync();

        db.EnergySnapshots.RemoveRange(await db.EnergySnapshots.OrderBy(s => s.Timestamp).Take(2).ToListAsync());
        await db.SaveChangesAsync();

        var result = Assert.Single((await Service(db).VerifyAsync(null)).Devices);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal("prev_mismatch", result.BreakReason);
    }

    [Fact]
    public async Task PrunedPrefix_WithSignedRoot_StaysIntact_AndAnchorStillMatches()
    {
        var db = NewDb();
        await using var _ = db;
        var chain = AddChain(db, Device, Base, 5);
        await db.SaveChangesAsync();

        var service = Service(db);
        await service.AnchorAsync(null);           // seal the head before pruning
        await PrunePrefixAsync(db, chain, 2);      // legitimate retention cut

        var report = await service.VerifyAsync(null);
        var result = Assert.Single(report.Devices);

        Assert.Equal(SnapshotChainStatus.Intact, result.Status);
        Assert.Equal(RetentionRootStatus.Verified, result.RetentionStatus);
        Assert.True(result.RetentionSignatureValid);
        Assert.Equal(2, result.RetentionPrunedRows);
        Assert.Equal(chain[2].TimestampTicks, result.RetentionFirstRetainedTicks);

        // The head was never touched, so the external seal still matches.
        Assert.Equal(AnchorStatus.Matches, result.AnchorStatus);
        Assert.Equal(1, report.RetentionRootDevices);
        Assert.Equal(0, report.RetentionMismatches);
    }

    [Fact]
    public async Task DeletingOneMoreRowAfterTheRoot_IsDetected()
    {
        var db = NewDb();
        await using var _ = db;
        var chain = AddChain(db, Device, Base, 5);
        await db.SaveChangesAsync();

        var service = Service(db);
        await service.AnchorAsync(null);
        await PrunePrefixAsync(db, chain, 2);

        // The attacker removes the row the signed root names as the new start.
        var firstRetained = await db.EnergySnapshots.OrderBy(s => s.Timestamp).FirstAsync();
        db.EnergySnapshots.Remove(firstRetained);
        await db.SaveChangesAsync();

        var result = Assert.Single((await service.VerifyAsync(null)).Devices);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal("retention_root_mismatch", result.BreakReason);
        Assert.Equal(RetentionRootStatus.Mismatch, result.RetentionStatus);
    }

    [Fact]
    public async Task ForgedRootSignature_IsReportedAsInvalid()
    {
        var db = NewDb();
        await using var _ = db;
        var chain = AddChain(db, Device, Base, 5);
        await db.SaveChangesAsync();

        await PrunePrefixAsync(db, chain, 2);

        var root = await db.EnergySnapshotRetentionRoots.SingleAsync();
        root.Signature = new string('0', 64);
        await db.SaveChangesAsync();

        var result = Assert.Single((await Service(db).VerifyAsync(null)).Devices);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal("retention_root_invalid_signature", result.BreakReason);
        Assert.Equal(RetentionRootStatus.InvalidSignature, result.RetentionStatus);
    }

    [Fact]
    public async Task DeletingAllRows_AfterRoot_IsHistoryTruncated_NotUnchained()
    {
        var db = NewDb();
        await using var _ = db;
        var chain = AddChain(db, Device, Base, 5);
        db.Devices.Add(new DeviceInfo { DeviceId = Device, DisplayName = Device });
        await db.SaveChangesAsync();

        await PrunePrefixAsync(db, chain, 2);

        db.EnergySnapshots.RemoveRange(await db.EnergySnapshots.ToListAsync());
        await db.SaveChangesAsync();

        var result = Assert.Single((await Service(db).VerifyAsync(null)).Devices);

        Assert.Equal(SnapshotChainStatus.Broken, result.Status);
        Assert.Equal("history_truncated", result.BreakReason);
    }

    // -------------------------------------------------------------------------------
    //  Preview: the operator sees exactly what would be deleted before anything is
    // -------------------------------------------------------------------------------

    private static SnapshotRetentionService Retention(
        AppDbContext db, bool allowPrune = true, int retentionDays = 400) =>
        new(db,
            Service(db),
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Integrity:AnchorSigningKey"] = Key,
                    ["Retention:AllowPrune"] = allowPrune ? "true" : "false",
                    ["Retention:MinRetentionDays"] = retentionDays.ToString()
                })
                .Build(),
            NullLogger<SnapshotRetentionService>.Instance);

    private static async Task<(AppDbContext Db, List<SnapshotChainNode> Old, List<SnapshotChainNode> Recent)>
        TwoChainsAsync()
    {
        var db = NewDb();
        db.Devices.Add(new DeviceInfo { DeviceId = Device, DisplayName = Device });

        // One continuous chain: 3 rows well outside the 400-day window, then 2 recent rows.
        var times = new[]
        {
            DateTime.UtcNow.AddDays(-500),
            DateTime.UtcNow.AddDays(-500).AddMinutes(1),
            DateTime.UtcNow.AddDays(-500).AddMinutes(2),
            DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow.AddDays(-1).AddMinutes(1)
        };

        var all = new List<SnapshotChainNode>();
        string? prev = null;

        for (var i = 0; i < times.Length; i++)
        {
            var node = new SnapshotChainNode
            {
                DeviceId = Device,
                TimestampTicks = times[i].Ticks,
                VoltageA = 230.12m, CurrentA = 1.234m, PowerA = 1234.5678m, PfA = 0.95m,
                EnergyA = 100m + i,
                VoltageB = 230.12m, CurrentB = 1.234m, PowerB = 1234.5678m, PfB = 0.95m,
                EnergyB = 100m + i,
                VoltageC = 230.12m, CurrentC = 1.234m, PowerC = 1234.5678m, PfC = 0.95m,
                EnergyC = 100m + i,
                Frequency = 50m,
                Temperature = 25.5m,
                TotalPower = 3703.7034m,
                PrevHash = prev
            };

            var hash = SnapshotChainEngine.ComputeRecordHash(node);

            db.EnergySnapshots.Add(new EnergySnapshot
            {
                DeviceId = Device,
                Timestamp = new DateTime(node.TimestampTicks, DateTimeKind.Utc),
                PersianTimestamp = "",
                VoltageA = node.VoltageA, CurrentA = node.CurrentA, PowerA = node.PowerA, PfA = node.PfA,
                EnergyA = node.EnergyA,
                VoltageB = node.VoltageB, CurrentB = node.CurrentB, PowerB = node.PowerB, PfB = node.PfB,
                EnergyB = node.EnergyB,
                VoltageC = node.VoltageC, CurrentC = node.CurrentC, PowerC = node.PowerC, PfC = node.PfC,
                EnergyC = node.EnergyC,
                Frequency = node.Frequency,
                Temperature = node.Temperature,
                TotalPower = node.TotalPower,
                PrevHash = node.PrevHash,
                RecordHash = hash
            });

            all.Add(new SnapshotChainNode
            {
                DeviceId = Device,
                TimestampTicks = node.TimestampTicks,
                VoltageA = node.VoltageA, CurrentA = node.CurrentA, PowerA = node.PowerA, PfA = node.PfA,
                EnergyA = node.EnergyA,
                VoltageB = node.VoltageB, CurrentB = node.CurrentB, PowerB = node.PowerB, PfB = node.PfB,
                EnergyB = node.EnergyB,
                VoltageC = node.VoltageC, CurrentC = node.CurrentC, PowerC = node.PowerC, PfC = node.PfC,
                EnergyC = node.EnergyC,
                Frequency = node.Frequency,
                Temperature = node.Temperature,
                TotalPower = node.TotalPower,
                PrevHash = node.PrevHash,
                RecordHash = hash
            });

            prev = hash;
        }

        await db.SaveChangesAsync();
        return (db, all.Take(3).ToList(), all.Skip(3).ToList());
    }

    [Fact]
    public async Task Preview_WhenDisabled_IsNotAllowed()
    {
        var db = NewDb();
        await using var _ = db;

        var preview = await Retention(db, allowPrune: false).PreviewAsync(null, null);

        Assert.False(preview.Allowed);
        Assert.False(preview.PruningEnabled);
        Assert.Equal(0, preview.TotalRowsToPrune);
    }

    [Fact]
    public async Task Preview_CountsOnlyRowsOlderThanTheWindow_AndNamesTheNewStart()
    {
        var (db, _, recent) = await TwoChainsAsync();
        await using var _ = db;

        var preview = await Retention(db).PreviewAsync(null, null);

        Assert.True(preview.Allowed);
        Assert.Equal(3, preview.TotalRowsToPrune);

        var device = Assert.Single(preview.Devices);
        Assert.Null(device.Blocked);
        Assert.Equal(recent[0].TimestampTicks, device.FirstRetainedTicks);
        Assert.Equal(RetentionRootStatus.None.ToString(), device.RetentionStatus);
    }

    [Fact]
    public async Task Preview_SkipsDevicesWithABrokenChain()
    {
        var (db, _, _) = await TwoChainsAsync();
        await using var _ = db;

        // Break the chain inside the prefix that would otherwise be deleted.
        db.ChangeTracker.Clear();
        var row = await db.EnergySnapshots.OrderBy(s => s.Timestamp).FirstAsync();
        row.EnergyA += 500m;
        await db.SaveChangesAsync();

        var preview = await Retention(db).PreviewAsync(null, null);

        Assert.True(preview.Allowed);
        Assert.Equal(0, preview.TotalRowsToPrune);
        Assert.NotNull(Assert.Single(preview.Devices).Blocked);
    }
}
