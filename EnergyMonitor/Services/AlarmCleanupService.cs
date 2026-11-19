using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Second-chance cleanup for electrical alarms whose condition is no longer visible in the
/// device's own latest measurements (for example a legacy row, or a condition that disappeared
/// while the publish path was failing).
///
/// Two rules make this sweep safe:
///   * an alarm is judged **only** against the same device's newest snapshot. Using the center's
///     most recent device was wrong: device A's healthy voltage used to resolve device B's
///     over-voltage alarm, i.e. it fabricated a "resolved" state;
///   * anything this sweep cannot see (no device row, no config, no snapshot in the last hour,
///     unknown title) is left untouched. A missing observation is not evidence that the
///     condition is over.
///
/// Device liveness (<see cref="DeviceSilencePolicy.AlarmTitle"/>) is never touched here: it is
/// owned by <see cref="DeviceSilenceMonitor"/>.
/// </summary>
public class AlarmCleanupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AlarmCleanupService> _log;

    public AlarmCleanupService(IServiceScopeFactory scopeFactory, ILogger<AlarmCleanupService> log)
    {
        _scopeFactory = scopeFactory;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Alarm cleanup failed");
            }

            try
            {
                await Task.Delay(15000, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// One sweep. Public so it can be exercised against a real database in tests instead of
    /// only through a 15-second timer. Returns the number of alarms resolved.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;

        var activeAlarms = await db.AlarmLogs
            .Where(a => !a.IsResolved && a.OccurredAt < now.AddSeconds(-30)
                        // Alarms without an attributable device cannot be verified.
                        && a.DeviceId != null
                        // Liveness is owned by DeviceSilenceMonitor; this sweep's unknown-title
                        // default must never erase it.
                        && a.Title != DeviceSilencePolicy.AlarmTitle)
            .ToListAsync(ct);

        if (activeAlarms.Count == 0) return 0;

        var deviceIds = activeAlarms.Select(a => a.DeviceId!).Distinct().ToList();

        var devices = await db.Devices.AsNoTracking()
            .Where(d => deviceIds.Contains(d.DeviceId))
            .ToDictionaryAsync(d => d.DeviceId, ct);

        var configs = await db.DeviceConfigs.AsNoTracking()
            .Where(c => deviceIds.Contains(c.DeviceId))
            .ToDictionaryAsync(c => c.DeviceId, ct);

        var latestSnaps = await db.EnergySnapshots.AsNoTracking()
            .Where(s => s.Timestamp >= now.AddHours(-1) && deviceIds.Contains(s.DeviceId))
            .GroupBy(s => s.DeviceId)
            .Select(g => g.OrderByDescending(s => s.Timestamp).First())
            .ToListAsync(ct);

        var snapByDevice = latestSnaps.ToDictionary(s => s.DeviceId, StringComparer.Ordinal);

        var resolved = 0;

        foreach (var alarm in activeAlarms)
        {
            // Defence in depth: never let an unknown-title default resolve a liveness alarm.
            if (!DeviceSilencePolicy.MayBeResolvedBySweep(alarm.Title))
                continue;

            var deviceId = alarm.DeviceId!;

            // No current view of this very device = no basis to declare the condition over.
            if (!devices.TryGetValue(deviceId, out var device)) continue;
            if (!configs.TryGetValue(deviceId, out var cfg)) continue;
            if (!snapByDevice.TryGetValue(deviceId, out var snap)) continue;

            if (IsStillTriggered(alarm, snap, device, cfg)) continue;

            alarm.IsResolved = true;
            alarm.ResolvedAt = now;
            resolved++;
            _log.LogInformation(
                "Cleanup resolved alarm for {Device}: {Title}/{Phase}", deviceId, alarm.Title, alarm.Phase);
        }

        if (resolved > 0) await db.SaveChangesAsync(ct);

        return resolved;
    }

    /// <summary>
    /// Whether the alarm's condition is still present in this device's newest snapshot.
    /// Unknown titles return <c>true</c>: this sweep does not own them, so it must not close
    /// them (the publish path resolves alarms whose condition disappeared).
    /// </summary>
    private static bool IsStillTriggered(
        AlarmLog alarm, EnergySnapshot snap, DeviceInfo device, DeviceConfig cfg)
    {
        if (device.PhaseCount == 1 && alarm.Phase is "فاز B" or "فاز C")
            return false; // the phase does not exist on this meter

        var (v, i, p, pf, connected) = alarm.Phase switch
        {
            "فاز A" => (snap.VoltageA, snap.CurrentA, snap.PowerA, snap.PfA, device.PhaseAConnected),
            "فاز B" => (snap.VoltageB, snap.CurrentB, snap.PowerB, snap.PfB, device.PhaseBConnected),
            "فاز C" => (snap.VoltageC, snap.CurrentC, snap.PowerC, snap.PfC, device.PhaseCConnected),
            _ => (0m, 0m, 0m, 1m, true)
        };

        return alarm.Title switch
        {
            "قطع فاز" => !connected,
            "ولتاژ بالا" => v > cfg.OverVoltageThreshold,
            "ولتاژ پایین" => v > 0 && v < cfg.UnderVoltageThreshold,
            "جریان بالا" => i > cfg.OverCurrentThreshold,
            "توان بالا" => p > cfg.HighPowerThreshold,
            "ضریب توان پایین" => pf > 0 && pf < cfg.LowPFThreshold,
            _ => true
        };
    }
}
