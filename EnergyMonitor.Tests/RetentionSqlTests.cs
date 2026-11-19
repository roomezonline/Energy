using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using City = EnergyMonitor.Domain.Entities.City;
using Center = EnergyMonitor.Domain.Entities.Center;
using EnergySnapshot = EnergyMonitor.Data.EnergySnapshot;
using Province = EnergyMonitor.Domain.Entities.Province;
using Region = EnergyMonitor.Domain.Entities.Region;

namespace EnergyMonitor.Tests;

/// <summary>
/// Opt-in integration test for the one thing unit tests cannot cover: the real destructive path
/// (<c>ExecuteDeleteAsync</c> inside a transaction, with SQL Server's retrying execution strategy).
///
/// It runs only when <c>ENERGYCAL_TEST_SQL</c> holds a connection string whose login may create
/// databases; otherwise the test returns immediately and the normal suite stays database-free.
/// It creates a uniquely named scratch database, builds the schema with <c>EnsureCreated</c>,
/// and drops it in <c>finally</c> — it never touches an existing database.
///
/// CI enables it with: ENERGYCAL_TEST_SQL="Server=localhost,1433;Database=EnergyCalScratch;User Id=sa;Password=..."
/// </summary>
public class RetentionSqlTests
{
    private const string Key = "sql-test-anchor-key-0123456789";
    private const string Device = "SQL-TEST-001";

    [Fact]
    [Trait("Category", "Sql")]
    public async Task Preview_Prune_And_Tamper_OnRealSqlServer()
    {
        var template = Environment.GetEnvironmentVariable("ENERGYCAL_TEST_SQL");
        if (string.IsNullOrWhiteSpace(template)) return; // opt-in only

        var dbName = "EnergyCalTest_" + Guid.NewGuid().ToString("N")[..12];
        var adminBuilder = new SqlConnectionStringBuilder(template) { InitialCatalog = "master" };

        await ExecuteAsync(adminBuilder.ConnectionString, $"CREATE DATABASE [{dbName}];");

        try
        {
            var target = new SqlConnectionStringBuilder(template) { InitialCatalog = dbName }.ConnectionString;

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlServer(target, o => o.EnableRetryOnFailure())
                .Options;

            await using var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync();

            var centerId = await SeedCenterAsync(db);
            var chain = await SeedChainAsync(db, centerId);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Integrity:AnchorSigningKey"] = Key,
                    ["Retention:AllowPrune"] = "true",
                    ["Retention:MinRetentionDays"] = "30"
                })
                .Build();

            var integrity = new SnapshotIntegrityService(
                db, config, NullLogger<SnapshotIntegrityService>.Instance);
            var retention = new SnapshotRetentionService(
                db, integrity, config, NullLogger<SnapshotRetentionService>.Instance);

            await integrity.AnchorAsync(Device);

            var preview = await retention.PreviewAsync(Device, null);
            Assert.True(preview.Allowed);
            Assert.Equal(3, preview.TotalRowsToPrune);

            var pruned = await retention.PruneAsync(Device, null, 3, "sql integration test", default);
            Assert.Equal(3, pruned.TotalRowsPruned);

            var report = await integrity.VerifyAsync(Device);
            var device = Assert.Single(report.Devices);
            Assert.Equal(SnapshotChainStatus.Intact, device.Status);
            Assert.Equal(RetentionRootStatus.Verified, device.RetentionStatus);
            Assert.True(device.RetentionSignatureValid);
            Assert.Equal(AnchorStatus.Matches, device.AnchorStatus);

            // One more deletion after the signed root must still be caught.
            var firstRetained = await db.EnergySnapshots
                .Where(s => s.DeviceId == Device)
                .OrderBy(s => s.Timestamp)
                .FirstAsync();
            db.EnergySnapshots.Remove(firstRetained);
            await db.SaveChangesAsync();

            var after = await integrity.VerifyAsync(Device);
            Assert.Equal(SnapshotChainStatus.Broken, Assert.Single(after.Devices).Status);
            Assert.Equal("retention_root_mismatch", after.Devices[0].BreakReason);
            Assert.Equal(chain[3].TimestampTicks, device.RetentionFirstRetainedTicks);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try
            {
                await ExecuteAsync(
                    adminBuilder.ConnectionString,
                    $"IF DB_ID('{dbName}') IS NOT NULL BEGIN ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}]; END");
            }
            catch
            {
                // Leaving a scratch database behind must not hide the real test result.
            }
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> SeedCenterAsync(AppDbContext db)
    {
        var region = new Region { Name = "SQL test region", Code = "SQLR" };
        var province = new Province { Name = "SQL test province", Code = "SQLP", RegionId = region.Id };
        var city = new City { Name = "SQL test city", Code = "SQLC", ProvinceId = province.Id };
        var center = new Center { Name = "SQL test center", Code = "SQLCENTER", CityId = city.Id };

        db.AddRange(region, province, city, center);
        await db.SaveChangesAsync();

        return center.Id;
    }

    private static async Task<List<SnapshotChainNode>> SeedChainAsync(AppDbContext db, Guid centerId)
    {
        db.Devices.Add(new DeviceInfo
        {
            DeviceId = Device,
            DisplayName = "SQL retention test",
            CenterId = centerId
        });

        // 3 rows outside the 30-day window, 2 rows inside it, one continuous chain.
        var now = DateTime.UtcNow;
        var times = new[]
        {
            now.AddDays(-45),
            now.AddDays(-45).AddMinutes(1),
            now.AddDays(-45).AddMinutes(2),
            now.AddDays(-1),
            now.AddDays(-1).AddMinutes(1)
        };

        var nodes = new List<SnapshotChainNode>();
        string? prev = null;

        foreach (var time in times)
        {
            var node = new SnapshotChainNode
            {
                DeviceId = Device,
                TimestampTicks = time.Ticks,
                VoltageA = 230.12m, CurrentA = 1.234m, PowerA = 1234.5678m, PfA = 0.95m,
                EnergyA = 100m + nodes.Count,
                VoltageB = 230.12m, CurrentB = 1.234m, PowerB = 1234.5678m, PfB = 0.95m,
                EnergyB = 100m + nodes.Count,
                VoltageC = 230.12m, CurrentC = 1.234m, PowerC = 1234.5678m, PfC = 0.95m,
                EnergyC = 100m + nodes.Count,
                Frequency = 50m,
                Temperature = 25.5m,
                TotalPower = 3703.7034m,
                PrevHash = prev
            };

            var hash = SnapshotChainEngine.ComputeRecordHash(node);

            db.EnergySnapshots.Add(new EnergySnapshot
            {
                DeviceId = Device,
                Timestamp = time,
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
                PrevHash = prev,
                RecordHash = hash
            });

            nodes.Add(new SnapshotChainNode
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
                PrevHash = prev,
                RecordHash = hash
            });

            prev = hash;
        }

        await db.SaveChangesAsync();
        return nodes;
    }
}
