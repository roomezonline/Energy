using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the billing evidence gate: the raw window a bill reads must still be the raw window
/// that was written, and must still contain the externally sealed head.
/// </summary>
public class BillingEvidenceVerifierTests
{
    private const string Key = "test-anchor-key-0123456789";
    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static IConfiguration Config() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrity:AnchorSigningKey"] = Key
            })
            .Build();

    private static BillingEvidenceVerifier Verifier(AppDbContext db) =>
        new(db, Config(), NullLogger<BillingEvidenceVerifier>.Instance);

    private static SnapshotIntegrityService Integrity(AppDbContext db) =>
        new(db, Config(), NullLogger<SnapshotIntegrityService>.Instance);

    /// <summary>Appends a correctly chained block of rows, linked to <paramref name="prevHash"/>.</summary>
    private static string AddChain(
        AppDbContext db, string deviceId, DateTime start, int count, decimal energyBase, string? prevHash = null)
    {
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

            prev = hash;
        }

        return prev!;
    }

    [Fact]
    public async Task CleanWindow_ReportsNothing()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        Assert.Empty(issues);
    }

    [Fact]
    public async Task EditedRow_InsideWindow_IsReported()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        // Change a channel value without re-hashing: exactly what a database edit looks like.
        var row = await db.EnergySnapshots.OrderBy(s => s.Timestamp).Skip(5).FirstAsync();
        row.VoltageA = 400m;
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        var issue = Assert.Single(issues);
        Assert.Equal("chain", issue.Kind);
        Assert.Contains("نمی‌خواند", issue.Detail);
    }

    [Fact]
    public async Task DeletedRow_InsideWindow_IsReported()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        var row = await db.EnergySnapshots.OrderBy(s => s.Timestamp).Skip(5).FirstAsync();
        db.EnergySnapshots.Remove(row);
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        var issue = Assert.Single(issues);
        Assert.Equal("chain", issue.Kind);
        Assert.Contains("قطع", issue.Detail);
    }

    [Fact]
    public async Task EditedBaselineRow_IsReported()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        // The row exactly at period start is the reference for the first billed delta.
        var baseline = await db.EnergySnapshots.OrderBy(s => s.Timestamp).Skip(3).FirstAsync();
        Assert.Equal(Base.AddMinutes(3), baseline.Timestamp);
        baseline.EnergyA = 999m;
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        Assert.Single(issues);
    }

    [Fact]
    public async Task EditedRow_BeforeWindow_IsOutOfScope()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        // Strictly before the baseline: this window does not bill from it. Whole-history
        // verification (/integrity) covers it; the billing gate deliberately does not.
        var early = await db.EnergySnapshots.OrderBy(s => s.Timestamp).FirstAsync();
        early.VoltageA = 400m;
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        Assert.Empty(issues);
    }

    [Fact]
    public async Task RewrittenRehashedHistory_IsReportedByAnchorEvenWhenChainIsIntact()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        var created = await Integrity(db).AnchorAsync(null);
        Assert.Equal(1, created.AnchorsCreated);

        // Attacker deletes everything and rebuilds a self-consistent chain with different
        // counters. Row hashes and prev links all verify; only the seal exposes the rewrite.
        db.EnergySnapshots.RemoveRange(await db.EnergySnapshots.ToListAsync());
        await db.SaveChangesAsync();
        AddChain(db, "TEST-001", Base, 10, 900m);
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        var issue = Assert.Single(issues);
        Assert.Equal("anchor", issue.Kind);
        Assert.Contains("مهرشده", issue.Detail);
    }

    [Fact]
    public async Task TamperedAnchorSignature_IsReported()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 10, 100m);
        await db.SaveChangesAsync();

        await Integrity(db).AnchorAsync(null);

        var anchor = await db.EnergyChainAnchors.SingleAsync();
        anchor.Signature = new string('0', 64);
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base.AddMinutes(3), Base.AddMinutes(9));

        var issue = Assert.Single(issues);
        Assert.Equal("anchor", issue.Kind);
        Assert.Contains("امضا", issue.Detail);
    }

    [Fact]
    public async Task UnanchoredDevice_IsNotTreatedAsTampered()
    {
        var db = NewDb();
        await using var _ = db;
        AddChain(db, "TEST-001", Base, 5, 100m);
        await db.SaveChangesAsync();

        var issues = await Verifier(db).VerifyAsync("TEST-001", Base, Base.AddMinutes(30));

        Assert.Empty(issues);
        Assert.Equal(0, await db.EnergyChainAnchors.CountAsync());
    }
}
