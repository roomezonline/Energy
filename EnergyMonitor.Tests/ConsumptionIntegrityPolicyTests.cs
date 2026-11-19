using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnergyMonitor.Tests;

/// <summary>
/// The invoice gate that compares the billed consumption rows against the energy implied by
/// the immutable cumulative counters. These tests pin both halves of the guarantee:
/// a clean, ingestion-shaped history must verify, and any edit/removal in the derived rows
/// must be detected rather than silently billed.
/// </summary>
public class ConsumptionIntegrityPolicyTests
{
    // -------------------------------------------------------------------------------
    //  Pure policy
    // -------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.04, 0)]          // below the absolute floor
    [InlineData(10, 10)]
    public void SmallRoundingNoise_IsAccepted(decimal counter, decimal billed)
    {
        Assert.True(ConsumptionIntegrityPolicy.IsConsistent(counter, billed));
    }

    [Fact]
    public void AbsoluteFloor_IsUsedForSmallPeriods()
    {
        // 0.05 kWh floor: anything under it cannot be distinguished from rounding.
        Assert.True(ConsumptionIntegrityPolicy.IsConsistent(1.000m, 1.040m));
        Assert.False(ConsumptionIntegrityPolicy.IsConsistent(1.000m, 1.060m));
    }

    [Fact]
    public void RelativeTolerance_ScalesWithVolume()
    {
        // 100 000 kWh → 100 kWh tolerance (0.1%).
        Assert.Equal(100m, ConsumptionIntegrityPolicy.ToleranceFor(100_000m));
        Assert.True(ConsumptionIntegrityPolicy.IsConsistent(100_000m, 100_090m));
        Assert.False(ConsumptionIntegrityPolicy.IsConsistent(100_000m, 100_150m));
    }

    [Fact]
    public void Tolerance_IsSymmetric()
    {
        Assert.True(ConsumptionIntegrityPolicy.IsConsistent(10m, 9.96m));
        Assert.False(ConsumptionIntegrityPolicy.IsConsistent(10m, 8m));
        Assert.True(ConsumptionIntegrityPolicy.IsConsistent(9.96m, 10m));
        Assert.False(ConsumptionIntegrityPolicy.IsConsistent(8m, 10m));
    }

    // -------------------------------------------------------------------------------
    //  Audit against the real reader + EF context
    // -------------------------------------------------------------------------------

    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static EnergySnapshot Snapshot(DateTime ts, decimal a, decimal b, decimal c) => new()
    {
        DeviceId = "TEST-001",
        Timestamp = ts,
        EnergyA = a,
        EnergyB = b,
        EnergyC = c,
        PersianTimestamp = ""
    };

    private static EnergyConsumption Row(DateTime ts, decimal a, decimal b, decimal c) => new()
    {
        DeviceId = "TEST-001",
        Timestamp = ts,
        DeltaA = a,
        DeltaB = b,
        DeltaC = c,
        PersianTimestamp = ""
    };

    private static EnergyReconciliationService Service(AppDbContext db)
        => new(db, new EnergySnapshotReader(db), NullLogger<EnergyReconciliationService>.Instance);

    /// <summary>
    /// Baseline before the window + three 15-minute intervals, mirrored exactly the way
    /// ingestion writes them (one row stamped at the interval end).
    /// </summary>
    private static (AppDbContext Db, DateTime From, DateTime To) CleanHistory()
    {
        var db = NewDb();

        // Baseline: 10 minutes before the window, counters non-zero.
        db.EnergySnapshots.Add(Snapshot(T0, 100m, 100m, 100m));

        // In-window snapshots every 15 minutes; +0.25 kWh on every phase per interval.
        for (var i = 1; i <= 3; i++)
        {
            var ts = T0.AddMinutes(15 * i);
            db.EnergySnapshots.Add(Snapshot(ts, 100m + 0.25m * i, 100m + 0.25m * i, 100m + 0.25m * i));
            db.EnergyConsumptions.Add(Row(ts, 0.25m, 0.25m, 0.25m));
        }

        db.SaveChanges();

        // Window starts 10 minutes after the baseline, ends before the next interval.
        return (db, T0.AddMinutes(10), T0.AddMinutes(55));
    }

    [Fact]
    public async Task CleanHistory_IsConsistent()
    {
        var (db, from, to) = CleanHistory();
        await using var _ = db;

        var audit = await Service(db).AuditCountersAsync("TEST-001", from, to);

        Assert.True(audit.HasBaseline);
        Assert.Equal(3, audit.ConsumptionRows);
        Assert.Equal(2.25m, audit.CounterKWh);   // 3 intervals × (0.25 × 3 phases)
        Assert.Equal(2.25m, audit.BilledKWh);
        Assert.Equal(0m, audit.DifferenceKWh);
        Assert.True(audit.IsConsistent);
    }

    [Fact]
    public async Task InflatedDerivedRow_IsDetected()
    {
        var (db, from, to) = CleanHistory();
        await using var _ = db;

        var row = await db.EnergyConsumptions.OrderBy(c => c.Timestamp).Skip(1).FirstAsync();
        row.DeltaA += 5m; // fabricated energy that the counters never saw
        await db.SaveChangesAsync();

        var audit = await Service(db).AuditCountersAsync("TEST-001", from, to);

        Assert.Equal(2.25m, audit.CounterKWh);
        Assert.Equal(7.25m, audit.BilledKWh);
        Assert.Equal(-5m, audit.DifferenceKWh);
        Assert.False(audit.IsConsistent);
    }

    [Fact]
    public async Task DeletedDerivedRow_IsDetected()
    {
        var (db, from, to) = CleanHistory();
        await using var _ = db;

        db.EnergyConsumptions.RemoveRange(await db.EnergyConsumptions.ToListAsync());
        await db.SaveChangesAsync();

        var audit = await Service(db).AuditCountersAsync("TEST-001", from, to);

        Assert.Equal(2.25m, audit.CounterKWh);
        Assert.Equal(0m, audit.BilledKWh);
        Assert.False(audit.IsConsistent);
    }

    [Fact]
    public async Task MissingCounterIdentity_IsReportedAsNoBaseline()
    {
        var db = NewDb();
        await using var _ = db;

        // Only an in-window snapshot: no baseline, so nothing can be proven.
        db.EnergySnapshots.Add(Snapshot(T0.AddHours(1), 100m, 100m, 100m));
        db.EnergyConsumptions.Add(Row(T0.AddHours(1), 0.5m, 0.5m, 0.5m));
        await db.SaveChangesAsync();

        var audit = await Service(db).AuditCountersAsync("TEST-001", T0, T0.AddHours(2));

        Assert.False(audit.HasBaseline);
        Assert.Equal(0m, audit.CounterKWh);
        Assert.False(audit.IsConsistent);
    }

    private static readonly TimeZoneInfo IranTz =
        TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");

    /// <summary>
    /// Baseline + one snapshot 2 hours later (4 kWh/phase). Derived rows are generated by the
    /// same DistributeByHour the ingestion uses, so they mirror a real outage catch-up.
    /// </summary>
    private static (AppDbContext Db, DateTime From, DateTime To) LongGapHistory()
    {
        var db = NewDb();
        db.EnergySnapshots.Add(Snapshot(T0, 100m, 100m, 100m));
        db.EnergySnapshots.Add(Snapshot(T0.AddHours(2), 104m, 104m, 104m));

        foreach (var b in EnergyDeltaEngine.DistributeByHour(T0, T0.AddHours(2), 4m, 4m, 4m, IranTz))
            db.EnergyConsumptions.Add(Row(b.Timestamp, b.A, b.B, b.C));

        db.SaveChanges();
        return (db, T0.AddHours(1), T0.AddHours(3));
    }

    [Fact]
    public async Task LongGap_BucketsAreAttributedByMidpoint()
    {
        var (db, from, to) = LongGapHistory();
        await using var _ = db;

        var audit = await Service(db).AuditCountersAsync("TEST-001", from, to);

        // Only buckets whose midpoint falls inside the window are billed, and the audit
        // derives exactly the same set from the counters.
        Assert.True(audit.CounterKWh > 0);
        Assert.Equal(audit.CounterKWh, audit.BilledKWh);
        Assert.Equal(2, audit.ConsumptionRows);
        Assert.True(audit.IsConsistent);
    }

    [Fact]
    public async Task LongGap_WithFabricatedBucket_IsDetected()
    {
        var (db, from, to) = LongGapHistory();
        await using var _ = db;

        // Extra energy-stamped row inside the window that no counter interval produced.
        db.EnergyConsumptions.Add(Row(T0.AddMinutes(100), 3m, 0m, 0m));
        await db.SaveChangesAsync();

        var audit = await Service(db).AuditCountersAsync("TEST-001", from, to);

        Assert.Equal(3m, audit.BilledKWh - audit.CounterKWh);
        Assert.False(audit.IsConsistent);
    }

    [Fact]
    public async Task OutOfRangeDerivedRows_DoNotAffectThePeriod()
    {
        var (db, from, to) = CleanHistory();
        await using var _ = db;

        // A row before the window and one after: both outside the billed period.
        db.EnergyConsumptions.Add(Row(T0, 50m, 50m, 50m));
        db.EnergyConsumptions.Add(Row(T0.AddHours(5), 50m, 50m, 50m));
        await db.SaveChangesAsync();

        var audit = await Service(db).AuditCountersAsync("TEST-001", from, to);

        Assert.Equal(2.25m, audit.CounterKWh);
        Assert.Equal(2.25m, audit.BilledKWh);
        Assert.True(audit.IsConsistent);
    }
}
