using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the signed-anchor layer: a sealed head must verify, any change to the sealed payload
/// or the key must fail, and a rewritten (re-hashed) history must be reported as a mismatch.
/// </summary>
public class ChainAnchorEngineTests
{
    private static readonly DateTime Created = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Key = "test-anchor-key-0123456789";

    [Fact]
    public void Signature_Verifies()
    {
        var sig = ChainAnchorEngine.Sign("AYSAD-001", new string('A', 64), 638000000000000000, 10, Created, Key);

        Assert.Equal(64, sig.Length);
        Assert.True(ChainAnchorEngine.Verify(
            "AYSAD-001", new string('A', 64), 638000000000000000, 10, Created, sig, Key));
    }

    [Theory]
    [InlineData("AYSAD-002", null, null, null, 0)]      // different device
    [InlineData(null, "BBBBBBBB", null, null, 0)]      // different head hash
    [InlineData(null, null, 638000000000000001, null, 0)] // different head ticks
    [InlineData(null, null, null, 11, 0)]              // different row count
    [InlineData(null, null, null, null, 1)]            // different created time
    public void ChangedPayload_FailsVerification(
        string? device, string? hashPrefix, long? ticks, int? rows, int createdShiftMinutes)
    {
        var signature = ChainAnchorEngine.Sign("AYSAD-001", new string('A', 64), 638000000000000000, 10, Created, Key);

        var verified = ChainAnchorEngine.Verify(
            device ?? "AYSAD-001",
            hashPrefix is null ? new string('A', 64) : hashPrefix.PadRight(64, 'B'),
            ticks ?? 638000000000000000,
            rows ?? 10,
            Created.AddMinutes(createdShiftMinutes),
            signature,
            Key);

        Assert.False(verified);
    }

    [Fact]
    public void WrongKey_FailsVerification()
    {
        var signature = ChainAnchorEngine.Sign("AYSAD-001", new string('A', 64), 1, 1, Created, Key);

        Assert.False(ChainAnchorEngine.Verify(
            "AYSAD-001", new string('A', 64), 1, 1, Created, signature, "another-key"));
    }

    [Fact]
    public void MissingKey_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ChainAnchorEngine.Sign("AYSAD-001", new string('A', 64), 1, 1, Created, ""));
    }

    [Fact]
    public void Payload_IsStable()
    {
        Assert.Equal(
            "anchor-v1|AYSAD-001|" + new string('A', 64) + "|638000000000000000|10|639028656000000000",
            ChainAnchorEngine.BuildPayload("AYSAD-001", new string('A', 64), 638000000000000000, 10, Created));
    }

    // -------------------------------------------------------------------------------
    //  End-to-end: verify → anchor → extend → rewrite
    // -------------------------------------------------------------------------------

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

    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Appends a correctly chained set of snapshot rows.</summary>
    private static List<SnapshotChainNode> AddChain(
        AppDbContext db, string deviceId, DateTime start, int count, decimal energyBase, string? prevHash = null)
    {
        var nodes = new List<SnapshotChainNode>(count);
        var prev = prevHash;

        for (var i = 0; i < count; i++)
        {
            var node = new SnapshotChainNode
            {
                DeviceId = deviceId,
                TimestampTicks = start.AddMinutes(i).Ticks,
                VoltageA = 230.12m, CurrentA = 1.234m, PowerA = 1234.5678m, PfA = 0.95m,
                EnergyA = energyBase + i,
                VoltageB = 230.12m, CurrentB = 1.234m, PowerB = 1234.5678m, PfB = 0.95m,
                EnergyB = energyBase + i,
                VoltageC = 230.12m, CurrentC = 1.234m, PowerC = 1234.5678m, PfC = 0.95m,
                EnergyC = energyBase + i,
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

    [Fact]
    public async Task Anchor_ThenVerify_ReportsMatches()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 5, 100m);
        await db.SaveChangesAsync();

        var service = Service(db);
        var created = await service.AnchorAsync(null);
        Assert.Equal(1, created.AnchorsCreated);

        var report = await service.VerifyAsync(null);
        var device = Assert.Single(report.Devices);

        Assert.Equal(AnchorStatus.Matches, device.AnchorStatus);
        Assert.True(device.AnchorSignatureValid);
        Assert.Equal(device.HeadHash, device.AnchoredHeadHash);
        Assert.Equal(1, report.AnchoredDevices);
        Assert.Equal(0, report.AnchorMismatches);
    }

    [Fact]
    public async Task ChainGrowth_IsReportedAsExtended_NotMismatch()
    {
        var db = NewDb();
        await using var _ = db;
        var first = AddChain(db, "TEST-001", Base, 3, 100m);
        await db.SaveChangesAsync();

        var service = Service(db);
        await service.AnchorAsync(null);

        // Legitimate continuation, linked to the anchored head.
        AddChain(db, "TEST-001", Base.AddMinutes(3), 2, 200m, prevHash: first[^1].RecordHash);
        await db.SaveChangesAsync();

        var report = await service.VerifyAsync(null);
        var device = Assert.Single(report.Devices);

        Assert.Equal(SnapshotChainStatus.Intact, device.Status);
        Assert.Equal(AnchorStatus.Extended, device.AnchorStatus);
        Assert.Equal(0, report.AnchorMismatches);
    }

    [Fact]
    public async Task RewrittenAndRehashedHistory_IsReportedAsMismatch()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 5, 100m);
        await db.SaveChangesAsync();

        var service = Service(db);
        await service.AnchorAsync(null);

        // Attacker deletes everything and rebuilds a self-consistent fake history with the
        // same timestamps and a different head. The chain itself verifies (Intact) — only the
        // signed anchor exposes the rewrite.
        db.EnergySnapshots.RemoveRange(await db.EnergySnapshots.ToListAsync());
        await db.SaveChangesAsync();
        AddChain(db, "TEST-001", Base, 5, 900m);
        await db.SaveChangesAsync();

        var report = await service.VerifyAsync(null);
        var device = Assert.Single(report.Devices);

        Assert.Equal(SnapshotChainStatus.Intact, device.Status);
        Assert.Equal(AnchorStatus.Mismatch, device.AnchorStatus);
        Assert.Equal(1, report.AnchorMismatches);
    }

    [Fact]
    public async Task TamperedAnchorSignature_IsReportedAsInvalid()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 3, 100m);
        await db.SaveChangesAsync();

        var service = Service(db);
        await service.AnchorAsync(null);

        var anchor = await db.EnergyChainAnchors.SingleAsync();
        anchor.Signature = new string('0', 64);
        await db.SaveChangesAsync();

        var report = await service.VerifyAsync(null);
        var device = Assert.Single(report.Devices);

        Assert.Equal(AnchorStatus.InvalidSignature, device.AnchorStatus);
        Assert.False(device.AnchorSignatureValid);
    }

    [Fact]
    public async Task SealedExport_ContainsOneSignedLinePerDevice()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 3, 100m);
        AddChain(db, "TEST-002", Base, 2, 500m);
        await db.SaveChangesAsync();

        var service = Service(db);
        await service.AnchorAsync(null);

        var text = await service.BuildSealedExportAsync(null);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith('#'))
            .ToList();

        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.StartsWith("anchor-v1|", l));
        Assert.All(lines, l => Assert.Equal(7, l.Split('|').Length));
    }

    // -------------------------------------------------------------------------------
    //  Forced re-anchor after a broken seal (no silent laundering)
    // -------------------------------------------------------------------------------

    /// <summary>Seals, then rebuilds a self-consistent fake history (seal becomes Mismatch).</summary>
    private static async Task<AppDbContext> RewrittenHistoryAsync()
    {
        var db = NewDb();
        AddChain(db, "TEST-001", Base, 5, 100m);
        await db.SaveChangesAsync();

        await Service(db).AnchorAsync(null);

        db.EnergySnapshots.RemoveRange(await db.EnergySnapshots.ToListAsync());
        await db.SaveChangesAsync();
        AddChain(db, "TEST-001", Base, 5, 900m);
        await db.SaveChangesAsync();

        return db;
    }

    [Fact]
    public async Task ReAnchorAfterRewrite_IsBlockedWithoutForce()
    {
        var db = await RewrittenHistoryAsync();
        await using var _ = db;
        var service = Service(db);

        var result = await service.AnchorAsync(null);

        Assert.Equal(0, result.AnchorsCreated);
        Assert.Contains("TEST-001", result.Blocked);
        Assert.Equal(1, await db.EnergyChainAnchors.CountAsync());
        Assert.Equal(AnchorStatus.Mismatch, (await service.VerifyAsync(null)).Devices[0].AnchorStatus);
    }

    [Fact]
    public async Task ReAnchorAfterRewrite_RequiresAReason()
    {
        var db = await RewrittenHistoryAsync();
        await using var _ = db;

        var result = await Service(db).AnchorAsync(null, force: true, reason: "   ");

        Assert.Equal(0, result.AnchorsCreated);
        Assert.Contains("TEST-001", result.Blocked);
        Assert.Equal(1, await db.EnergyChainAnchors.CountAsync());
    }

    [Fact]
    public async Task ForcedReAnchor_SealsNewHeadAndKeepsOldSealWithReason()
    {
        var db = await RewrittenHistoryAsync();
        await using var _ = db;
        var service = Service(db);

        var result = await service.AnchorAsync(
            null, force: true, reason: "restored from backup 2026-01-02");

        Assert.Equal(1, result.AnchorsCreated);
        Assert.Empty(result.Blocked);
        Assert.Equal(2, await db.EnergyChainAnchors.CountAsync());

        var newest = await db.EnergyChainAnchors.OrderByDescending(a => a.Id).FirstAsync();
        Assert.NotNull(newest.Note);
        Assert.Contains("restored from backup", newest.Note);
        Assert.Contains("Mismatch", newest.Note);

        // The old seal is untouched, and the new one now matches.
        var report = await service.VerifyAsync(null);
        Assert.Equal(AnchorStatus.Matches, report.Devices[0].AnchorStatus);
        Assert.Equal(0, report.AnchorMismatches);
    }

    [Fact]
    public async Task FailingToAnchorABrokenChain_IsRefused()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 4, 100m);
        await db.SaveChangesAsync();

        // Break the chain by deleting a middle row.
        var middle = await db.EnergySnapshots.OrderBy(s => s.Timestamp).Skip(1).FirstAsync();
        db.EnergySnapshots.Remove(middle);
        await db.SaveChangesAsync();

        var result = await Service(db).AnchorAsync(null);

        Assert.Equal(0, result.AnchorsCreated);
        Assert.Contains("TEST-001", result.Skipped);
        Assert.Equal(0, await db.EnergyChainAnchors.CountAsync());
    }
}
