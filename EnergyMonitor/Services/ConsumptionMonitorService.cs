using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace EnergyMonitor.Services;

/// <summary>
/// Evaluates the configured consumption/power limits and raises alarms.
///
/// Previous behaviour (all fixed here):
///   * only the *first* device of a center was summed, so a center with several
///     meters under-reported its consumption;
///   * <see cref="EnergyLimit.DeviceId"/> was ignored, so a device-scoped limit
///     was evaluated against the whole center;
///   * the week started on Sunday instead of Saturday (Iranian week);
///   * a warning alarm was never resolved because resolution required &lt;90%
///     while the alert threshold itself could be higher;
///   * a single absurd legacy row (or a negative delta) distorted the total.
/// </summary>
public class ConsumptionMonitorService : BackgroundService
{
    /// <summary>
    /// Sanity bound for one stored row. Shared with billing/reports so alarms, dashboards
    /// and invoices always see exactly the same numbers.
    /// </summary>
    private const decimal MaxRowKWhPerPhase = EnergyDeltaEngine.MaxStoredRowKWh;

    private const string ConsumptionAlarmTitle = "مصرف انرژی";
    private const string PowerAlarmTitle = "حد توان";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ConsumptionMonitorService> _log;

    public ConsumptionMonitorService(IServiceScopeFactory scopeFactory, ILogger<ConsumptionMonitorService> log)
    {
        _scopeFactory = scopeFactory;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await CheckLimits(); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "ConsumptionMonitor failed"); }

            try { await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CheckLimits()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var limits = await db.EnergyLimits.Where(l => l.IsActive && l.MaxValue > 0).ToListAsync();
        if (limits.Count == 0) return;

        var now = DateTime.UtcNow;
        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var iranNow = TimeZoneInfo.ConvertTimeFromUtc(now, iranTz);
        var pc = new PersianCalendar();

        var centerIds = limits.Select(l => l.CenterId).Distinct().ToList();

        // Load each center's active devices once. DeviceId in the limit is Devices.Id.
        var devicesByCenter = (await db.Devices.AsNoTracking()
                .Where(d => d.IsActive && centerIds.Contains(d.CenterId))
                .Select(d => new DeviceRef(d.Id, d.DeviceId, d.CenterId))
                .ToListAsync())
            .GroupBy(d => d.CenterId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var deviceIdById = await db.Devices.AsNoTracking()
            .Where(d => centerIds.Contains(d.CenterId))
            .ToDictionaryAsync(d => d.Id, d => d.DeviceId);

        foreach (var group in limits.GroupBy(l => l.CenterId))
        {
            var centerId = group.Key;
            if (!devicesByCenter.TryGetValue(centerId, out var centerDevices) || centerDevices.Count == 0)
                continue;

            foreach (var limit in group)
            {
                var scopeDevices = ResolveScope(limit, centerDevices, deviceIdById);
                if (scopeDevices.Count == 0) continue;

                // A device-scoped alarm is stored on that device; a center-wide limit keeps DeviceId null.
                var alarmDeviceId = limit.DeviceId.HasValue ? scopeDevices[0] : null;

                if (string.Equals(limit.LimitType, "Power", StringComparison.OrdinalIgnoreCase))
                {
                    var powerKw = await GetPeakPowerKwAsync(db, scopeDevices);
                    if (powerKw is null) continue;
                    await EvaluateAsync(db, centerId, limit, alarmDeviceId, PowerAlarmTitle, "Power",
                        powerKw.Value, now, "kW");
                    continue;
                }

                var fromUtc = ResolvePeriodStart(limit.PeriodType, iranNow, iranTz, pc);
                if (fromUtc is null) continue;

                var consumption = await GetConsumptionKWhAsync(db, scopeDevices, fromUtc.Value);
                await EvaluateAsync(db, centerId, limit, alarmDeviceId, ConsumptionAlarmTitle, limit.PeriodType,
                    consumption, now, "kWh");
            }
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Devices a limit applies to: its own device, or every active device of the center.</summary>
    private static List<string> ResolveScope(
        EnergyLimit limit,
        List<DeviceRef> centerDevices,
        Dictionary<Guid, string> deviceIdById)
    {
        if (limit.DeviceId.HasValue)
        {
            return deviceIdById.TryGetValue(limit.DeviceId.Value, out var id)
                ? new List<string> { id }
                : new List<string>();
        }

        return centerDevices.Select(d => d.DeviceId).Distinct().ToList();
    }

    /// <summary>Start of the limit period in UTC (Iran-local calendar).</summary>
    private static DateTime? ResolvePeriodStart(string periodType, DateTime iranNow, TimeZoneInfo iranTz,
        PersianCalendar pc)
        => LimitPeriods.StartUtc(periodType, iranNow, iranTz, pc);

    /// <summary>
    /// Sum of stored consumption for the given devices since <paramref name="fromUtc"/>.
    /// Physically impossible rows are excluded instead of being clamped.
    /// </summary>
    private static Task<decimal> GetConsumptionKWhAsync(AppDbContext db, List<string> deviceIds, DateTime fromUtc)
    {
        return db.EnergyConsumptions
            .Where(c => deviceIds.Contains(c.DeviceId) && c.Timestamp >= fromUtc
                        && c.DeltaA >= 0 && c.DeltaA <= MaxRowKWhPerPhase
                        && c.DeltaB >= 0 && c.DeltaB <= MaxRowKWhPerPhase
                        && c.DeltaC >= 0 && c.DeltaC <= MaxRowKWhPerPhase)
            .SumAsync(c => c.DeltaA + c.DeltaB + c.DeltaC);
    }

    /// <summary>
    /// Current demand in kW: the most recent power reading of any device in scope.
    /// A PZEM reports watts, so divide by 1000 (the previous code compared watts
    /// directly against a kW limit, which could never trigger).
    /// </summary>
    private static async Task<decimal?> GetPeakPowerKwAsync(AppDbContext db, List<string> deviceIds)
    {
        var latest = await db.EnergySnapshots.AsNoTracking()
            .Where(s => deviceIds.Contains(s.DeviceId) && s.TotalPower >= 0 && s.TotalPower <= 1_000_000)
            .OrderByDescending(s => s.Timestamp)
            .Select(s => (decimal?)s.TotalPower)
            .FirstOrDefaultAsync();

        return latest is null ? null : Math.Round(latest.Value / 1000m, 3);
    }

    private async Task EvaluateAsync(
        AppDbContext db, Guid centerId, EnergyLimit limit, string? deviceId,
        string title, string phase, decimal value, DateTime now, string unit)
    {
        var maxValue = limit.MaxValue;
        if (maxValue <= 0) return;

        var usagePercent = value / maxValue * 100m;
        var alertThreshold = Math.Clamp(limit.AlertThresholdPercent, 1m, 100m);

        var existingAlarm = await db.AlarmLogs
            .Where(a => a.CenterId == centerId && !a.IsResolved
                        && a.Title == title && a.Phase == phase && a.DeviceId == deviceId)
            .FirstOrDefaultAsync();

        if (usagePercent >= 100m)
        {
            if (existingAlarm is null)
            {
                db.AlarmLogs.Add(new AlarmLog
                {
                    CenterId = centerId,
                    DeviceId = deviceId,
                    Severity = "Critical",
                    Title = title,
                    Phase = phase,
                    Message = $"مصرف {phase} از حد مجاز فراتر رفت: {value:F1} از {maxValue} {unit}",
                    Value = value,
                    OccurredAt = now
                });
                _log.LogWarning("Limit exceeded: {CenterId} {Device} {Period} {Value:F1}/{Max}",
                    centerId, deviceId ?? "-", phase, value, maxValue);
            }
            else if (Math.Abs(existingAlarm.Value.GetValueOrDefault() - value) > 0.1m
                     || existingAlarm.Severity != "Critical")
            {
                existingAlarm.Value = value;
                existingAlarm.Severity = "Critical";
                existingAlarm.Message = $"مصرف {phase} از حد مجاز فراتر رفت: {value:F1} از {maxValue} {unit}";
            }
        }
        else if (usagePercent >= alertThreshold)
        {
            if (existingAlarm is null)
            {
                db.AlarmLogs.Add(new AlarmLog
                {
                    CenterId = centerId,
                    DeviceId = deviceId,
                    Severity = "Warning",
                    Title = title,
                    Phase = phase,
                    Message = $"مصرف {phase} به {usagePercent:F0}% حد مجاز رسید: {value:F1} از {maxValue} {unit}",
                    Value = value,
                    OccurredAt = now
                });
                _log.LogInformation("Limit approaching: {CenterId} {Device} {Period} {Percent:F0}%",
                    centerId, deviceId ?? "-", phase, usagePercent);
            }
            else if (Math.Abs(existingAlarm.Value.GetValueOrDefault() - value) > 0.1m)
            {
                existingAlarm.Value = value;
                existingAlarm.Message = $"مصرف {phase} به {usagePercent:F0}% حد مجاز رسید: {value:F1} از {maxValue} {unit}";
            }
        }
        else if (existingAlarm is not null)
        {
            // Resolve as soon as usage falls below the configured alert threshold.
            existingAlarm.IsResolved = true;
            existingAlarm.ResolvedAt = now;
            _log.LogInformation("Limit alarm resolved: {CenterId} {Device} {Period} {Percent:F0}%",
                centerId, deviceId ?? "-", phase, usagePercent);
        }
    }

    private sealed record DeviceRef(Guid Id, string DeviceId, Guid CenterId);
}
