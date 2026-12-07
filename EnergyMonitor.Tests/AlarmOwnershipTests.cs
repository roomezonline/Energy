using EnergyMonitor.Application.Energy;
using EnergyMonitor.Controllers;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins who is allowed to resolve the device-liveness alarm.
///
/// History: <c>AlarmService.ProcessAlarms</c> resolves every open alarm of a center that the
/// current publish did not trigger, and <c>AlarmCleanupService</c> resolves every open alarm it
/// does not recognise. Together they resolved the silence alarm seconds after
/// <see cref="DeviceSilenceMonitor"/> created it, which produced 193 rows for one continuing
/// silence in 3.5 minutes. These tests make that regression impossible to reintroduce quietly.
/// </summary>
public class AlarmOwnershipTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LivenessTitle_IsOwnedByTheMonitorOnly()
    {
        Assert.True(DeviceSilencePolicy.IsOwnedByMonitor(DeviceSilencePolicy.AlarmTitle));
        Assert.False(DeviceSilencePolicy.MayBeResolvedBySweep(DeviceSilencePolicy.AlarmTitle));

        // Everything else keeps the old behaviour: the sweep may decide about it.
        Assert.False(DeviceSilencePolicy.IsOwnedByMonitor("قطع فاز"));
        Assert.False(DeviceSilencePolicy.IsOwnedByMonitor("ولتاژ بالا"));
        Assert.False(DeviceSilencePolicy.IsOwnedByMonitor(null));
        Assert.True(DeviceSilencePolicy.MayBeResolvedBySweep("قطع فاز"));
    }

    /// <summary>
    /// A publish that triggers no alarm must close the stale voltage alarm of the center but
    /// must leave the continuing silence alarm open and untouched.
    /// </summary>
    [Fact]
    public async Task PublishPath_ResolvesElectricalAlarms_ButNeverTheSilenceAlarm()
    {
        var center = Guid.NewGuid();

        var services = new ServiceCollection();
        // The database name must be computed once: the options action runs per scope, so a
        // Guid.NewGuid() inside it would give every scope (and AlarmService) its own empty store.
        // One explicit root keeps all of them on the same data.
        var dbName = "alarm-ownership-" + Guid.NewGuid();
        var root = new InMemoryDatabaseRoot();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName, root));
        await using var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AlarmLogs.AddRange(
                new AlarmLog
                {
                    CenterId = center,
                    DeviceId = "AYSAD-002",
                    Severity = "Warning",
                    Title = DeviceSilencePolicy.AlarmTitle,
                    Message = "هیچ داده‌ای در ۱۲ دقیقه گذشته نرسیده است",
                    Value = 12m,
                    OccurredAt = Now.AddMinutes(-12)
                },
                new AlarmLog
                {
                    CenterId = center,
                    DeviceId = "AYSAD-002",
                    Severity = "Critical",
                    Title = "ولتاژ بالا",
                    Phase = "فاز A",
                    Message = "ولتاژ فاز A از حد مجاز فراتر رفت",
                    OccurredAt = Now.AddMinutes(-3)
                });
            await db.SaveChangesAsync();
        }

        var alarmService = new AlarmService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AlarmService>.Instance);

        await alarmService.ProcessAlarms(
            new DeviceConfig(), HealthyData(), center, "AYSAD-002", phaseCount: 3);

        await using var check = provider.CreateAsyncScope();
        var stored = await check.ServiceProvider.GetRequiredService<AppDbContext>()
            .AlarmLogs.AsNoTracking().ToListAsync();

        var silence = Assert.Single(stored, a => a.Title == DeviceSilencePolicy.AlarmTitle);
        Assert.False(silence.IsResolved);
        Assert.Null(silence.ResolvedAt);
        Assert.Equal(Now.AddMinutes(-12), silence.OccurredAt);

        var voltage = Assert.Single(stored, a => a.Title == "ولتاژ بالا");
        Assert.True(voltage.IsResolved);
        Assert.NotNull(voltage.ResolvedAt);
    }

    private static EnergyDataDto HealthyData()
    {
        static PhaseDataDto Phase(double v) => new()
        {
            Voltage = v,
            Current = 1.0,
            Power = v,
            Pf = 1.0,
            Energy = 100.0,
            Connected = true
        };

        return new EnergyDataDto
        {
            DeviceId = "AYSAD-002",
            Timestamp = Now,
            Frequency = 50.0,
            PhaseA = Phase(230.1),
            PhaseB = Phase(230.0),
            PhaseC = Phase(229.9)
        };
    }

    /// <summary>
    /// Alarms are per device. A healthy publish of device A must not close device B's
    /// over-voltage alarm, and device B's open alarm must not suppress device A's real one
    /// through the (title, phase) dedupe key.
    /// </summary>
    [Fact]
    public async Task PublishPath_JudgesOnlyThePublishingDevicesAlarms()
    {
        const string A = "AYSAD-001";
        const string B = "AYSAD-002";
        var center = Guid.NewGuid();

        var services = new ServiceCollection();
        var dbName = "alarm-ownership-" + Guid.NewGuid();
        var root = new InMemoryDatabaseRoot();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName, root));
        await using var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AlarmLogs.Add(new AlarmLog
            {
                CenterId = center,
                DeviceId = B,
                Severity = "Critical",
                Title = "ولتاژ بالا",
                Phase = "فاز A",
                Message = "ولتاژ فاز A از حد مجاز فراتر رفت",
                OccurredAt = Now.AddMinutes(-3)
            });
            await db.SaveChangesAsync();
        }

        var alarmService = new AlarmService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AlarmService>.Instance);

        // Device A publishes an over-voltage condition of its own (above the 260 V band).
        var data = HealthyData();
        data.DeviceId = A;
        data.PhaseA!.Voltage = 265.0;
        data.PhaseA.Power = 265.0;

        await alarmService.ProcessAlarms(new DeviceConfig(), data, center, A, phaseCount: 3);

        await using var check = provider.CreateAsyncScope();
        var stored = await check.ServiceProvider.GetRequiredService<AppDbContext>()
            .AlarmLogs.AsNoTracking().ToListAsync();

        var forB = Assert.Single(stored, a => a.DeviceId == B);
        Assert.False(forB.IsResolved);

        var forA = Assert.Single(stored, a => a.DeviceId == A && a.Title == "ولتاژ بالا");
        Assert.Equal("فاز A", forA.Phase);
        Assert.False(forA.IsResolved);
    }

    /// <summary>
    /// The NTC is the only ambient measurement the meter has, so an over-temperature publish
    /// must open an alarm, while the firmware's "no sensor" sentinel (-127) must not.
    /// </summary>
    [Fact]
    public async Task PublishPath_RaisesHighTemperature_ButIgnoresTheNoSensorSentinel()
    {
        const string device = "AYSAD-002";
        var center = Guid.NewGuid();

        var services = new ServiceCollection();
        var dbName = "alarm-temperature-" + Guid.NewGuid();
        var root = new InMemoryDatabaseRoot();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName, root));
        await using var provider = services.BuildServiceProvider();

        var alarmService = new AlarmService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AlarmService>.Instance);

        var hot = HealthyData();
        hot.DeviceId = device;
        hot.Temperature = 55.0;                       // default threshold is 40 °C
        await alarmService.ProcessAlarms(new DeviceConfig(), hot, center, device, phaseCount: 3);

        await using (var check = provider.CreateAsyncScope())
        {
            var stored = await check.ServiceProvider.GetRequiredService<AppDbContext>()
                .AlarmLogs.AsNoTracking().ToListAsync();
            var alarm = Assert.Single(stored, a => a.Title == "دمای بالا");
            Assert.Equal("Critical", alarm.Severity);
            Assert.False(alarm.IsResolved);
        }

        // A disconnected probe reports -127; that is not a heat wave, and it must also
        // close the alarm the previous publish opened.
        var missing = HealthyData();
        missing.DeviceId = device;
        missing.Temperature = -127.0;
        await alarmService.ProcessAlarms(new DeviceConfig(), missing, center, device, phaseCount: 3);

        await using var after = provider.CreateAsyncScope();
        var logs = await after.ServiceProvider.GetRequiredService<AppDbContext>()
            .AlarmLogs.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(logs, a => a.Title == "دمای بالا" && !a.IsResolved);
    }
}
