using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the cleanup sweep's two safety rules:
///   * an alarm is judged only against its **own** device's newest snapshot (device A's healthy
///     voltage must never resolve device B's over-voltage alarm);
///   * no fresh observation of that device means no decision — the alarm stays open instead of
///     being closed with another device's data or with a missing measurement.
/// </summary>
public class AlarmCleanupSweepTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    public async Task AnotherDevicesHealthySnapshot_DoesNotResolveTheAlarm()
    {
        await using var provider = Provider();

        await SeedAsync(provider, db =>
        {
            db.Devices.AddRange(Device("AYSAD-001"), Device("AYSAD-002"));
            db.DeviceConfigs.AddRange(Config("AYSAD-001"), Config("AYSAD-002"));
            // Only device 002 has a (healthy) measurement; 001 is the one with the alarm.
            db.EnergySnapshots.Add(Snapshot("AYSAD-002", Now, voltage: 230m));
            db.AlarmLogs.Add(OverVoltage("AYSAD-001"));
        });

        var resolved = await Service(provider).SweepAsync();

        Assert.Equal(0, resolved);
        Assert.True(await IsOpenAsync(provider, "AYSAD-001"));
    }

    [Fact]
    public async Task OwnFreshHealthySnapshot_ResolvesTheAlarm()
    {
        await using var provider = Provider();

        await SeedAsync(provider, db =>
        {
            db.Devices.Add(Device("AYSAD-001"));
            db.DeviceConfigs.Add(Config("AYSAD-001"));
            db.EnergySnapshots.Add(Snapshot("AYSAD-001", Now, voltage: 230m));
            db.AlarmLogs.Add(OverVoltage("AYSAD-001"));
        });

        var resolved = await Service(provider).SweepAsync();

        Assert.Equal(1, resolved);
        Assert.False(await IsOpenAsync(provider, "AYSAD-001"));
    }

    [Fact]
    public async Task StaleSnapshotOfTheSameDevice_KeepsTheAlarmOpen()
    {
        await using var provider = Provider();

        await SeedAsync(provider, db =>
        {
            db.Devices.Add(Device("AYSAD-001"));
            db.DeviceConfigs.Add(Config("AYSAD-001"));
            // Older than the sweep's one-hour horizon: the alarm cannot be judged.
            db.EnergySnapshots.Add(Snapshot("AYSAD-001", Now.AddHours(-3), voltage: 230m));
            db.AlarmLogs.Add(OverVoltage("AYSAD-001"));
        });

        var resolved = await Service(provider).SweepAsync();

        Assert.Equal(0, resolved);
        Assert.True(await IsOpenAsync(provider, "AYSAD-001"));
    }

    [Fact]
    public async Task LivenessAlarm_IsNeverResolvedByTheSweep()
    {
        await using var provider = Provider();

        await SeedAsync(provider, db =>
        {
            db.Devices.Add(Device("AYSAD-001"));
            db.DeviceConfigs.Add(Config("AYSAD-001"));
            db.EnergySnapshots.Add(Snapshot("AYSAD-001", Now, voltage: 230m));
            db.AlarmLogs.Add(new AlarmLog
            {
                CenterId = Center,
                DeviceId = "AYSAD-001",
                Severity = "Warning",
                Title = DeviceSilencePolicy.AlarmTitle,
                Message = "هیچ داده‌ای نرسیده است",
                OccurredAt = Now.AddMinutes(-10)
            });
        });

        var resolved = await Service(provider).SweepAsync();

        Assert.Equal(0, resolved);
        Assert.True(await IsOpenAsync(provider, "AYSAD-001"));
    }

    [Fact]
    public async Task UnknownTitle_IsLeftOpen()
    {
        await using var provider = Provider();

        await SeedAsync(provider, db =>
        {
            db.Devices.Add(Device("AYSAD-001"));
            db.DeviceConfigs.Add(Config("AYSAD-001"));
            db.EnergySnapshots.Add(Snapshot("AYSAD-001", Now, voltage: 230m));
            db.AlarmLogs.Add(new AlarmLog
            {
                CenterId = Center,
                DeviceId = "AYSAD-001",
                Severity = "Warning",
                Title = "هشدار نامعلوم",
                Message = "x",
                OccurredAt = Now.AddMinutes(-5)
            });
        });

        var resolved = await Service(provider).SweepAsync();

        Assert.Equal(0, resolved);
        Assert.True(await IsOpenAsync(provider, "AYSAD-001"));
    }

    // -------------------------------------------------------------------------------

    private static readonly Guid Center = Guid.NewGuid();

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        // Name computed once: the options action runs per scope, so a Guid.NewGuid() inside it
        // would give every scope its own empty store.
        var dbName = "alarm-cleanup-" + Guid.NewGuid();
        var root = new InMemoryDatabaseRoot();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName, root));
        return services.BuildServiceProvider();
    }

    private static AlarmCleanupService Service(ServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AlarmCleanupService>.Instance);

    private static async Task SeedAsync(ServiceProvider provider, Action<AppDbContext> seed)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private static async Task<bool> IsOpenAsync(ServiceProvider provider, string deviceId)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AlarmLogs.AsNoTracking()
            .AnyAsync(a => a.DeviceId == deviceId && !a.IsResolved);
    }

    private static DeviceInfo Device(string id) => new()
    {
        DeviceId = id,
        DisplayName = id,
        CenterId = Center,
        IsActive = true,
        PhaseCount = 3
    };

    private static DeviceConfig Config(string id) => new()
    {
        DeviceId = id,
        OverVoltageThreshold = 253m,
        UnderVoltageThreshold = 207m,
        OverCurrentThreshold = 20m,
        HighPowerThreshold = 5000m,
        LowPFThreshold = 0.8m
    };

    private static EnergySnapshot Snapshot(string id, DateTime at, decimal voltage) => new()
    {
        DeviceId = id,
        Timestamp = at,
        VoltageA = voltage,
        VoltageB = voltage,
        VoltageC = voltage,
        CurrentA = 1m,
        CurrentB = 1m,
        CurrentC = 1m,
        PowerA = voltage,
        PowerB = voltage,
        PowerC = voltage,
        PfA = 1m,
        PfB = 1m,
        PfC = 1m,
        Frequency = 50m
    };

    private static AlarmLog OverVoltage(string deviceId) => new()
    {
        CenterId = Center,
        DeviceId = deviceId,
        Severity = "Critical",
        Title = "ولتاژ بالا",
        Phase = "فاز A",
        Message = "ولتاژ فاز A از حد مجاز فراتر رفت",
        OccurredAt = Now.AddMinutes(-5)
    };
}
