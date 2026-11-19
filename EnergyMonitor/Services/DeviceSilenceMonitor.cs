using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Background watchdog: raises (and clears) an alarm when a device stops delivering
/// measurements, instead of letting the gap run until the invoice is refused.
///
/// Thresholds come from configuration so operations can tune them without a rebuild:
///   <c>Monitoring:Silence:WarningMinutes</c>  (default 5)
///   <c>Monitoring:Silence:CriticalMinutes</c> (default 30)
///   <c>Monitoring:Silence:CheckIntervalSeconds</c> (default 60)
///
/// Alarms are keyed by (device, <see cref="DeviceSilencePolicy.AlarmTitle"/>) and reused:
/// a continuing silence updates the existing open row (severity/message) rather than adding a
/// new row every minute, and recovery resolves it. That keeps the alarm list readable and makes
/// "how long was it down" answerable from one row's OccurredAt/ResolvedAt.
/// </summary>
public sealed class DeviceSilenceMonitor : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<DeviceSilenceMonitor> _log;

    public DeviceSilenceMonitor(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<DeviceSilenceMonitor> log)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _log = log;
    }

    private TimeSpan WarningAfter =>
        TimeSpan.FromMinutes(Math.Max(1, _config.GetValue("Monitoring:Silence:WarningMinutes", 5)));

    private TimeSpan CriticalAfter =>
        TimeSpan.FromMinutes(Math.Max(1, _config.GetValue("Monitoring:Silence:CriticalMinutes", 30)));

    private TimeSpan Interval =>
        TimeSpan.FromSeconds(Math.Clamp(_config.GetValue("Monitoring:Silence:CheckIntervalSeconds", 60), 15, 3600));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the web host finish starting (and run migrations) before the first sweep.
        try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await CheckSilenceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "DeviceSilenceMonitor sweep failed"); }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CheckSilenceAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var now = DateTime.UtcNow;

        var devices = await db.Devices.AsNoTracking()
            .Select(d => new
            {
                d.DeviceId,
                d.CenterId,
                d.IsActive,
                d.LastSeenAt,
                Provisioned = d.ApiKeyHash != null
            })
            .ToListAsync(ct);

        if (devices.Count == 0) return;

        var openAlarms = await db.AlarmLogs
            .Where(a => !a.IsResolved && a.Title == DeviceSilencePolicy.AlarmTitle && a.DeviceId != null)
            .ToListAsync(ct);

        var openByDevice = openAlarms
            .GroupBy(a => a.DeviceId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var changed = false;

        foreach (var device in devices)
        {
            var assessment = DeviceSilencePolicy.Assess(
                now, device.LastSeenAt, device.IsActive, device.Provisioned,
                WarningAfter, CriticalAfter);

            openByDevice.TryGetValue(device.DeviceId, out var open);

            if (!DeviceSilencePolicy.NeedsAlarm(assessment.State))
            {
                if (open is not null)
                {
                    open.IsResolved = true;
                    open.ResolvedAt = now;
                    changed = true;
                    _log.LogInformation(
                        "Device {Device} is reporting again after silence; alarm resolved", device.DeviceId);
                }
                continue;
            }

            var severity = DeviceSilencePolicy.SeverityFor(assessment.State);
            var message = assessment.Detail;
            var value = assessment.Silence is { } s ? (decimal?)Math.Round(s.TotalMinutes, 1) : null;

            if (open is null)
            {
                var added = new AlarmLog
                {
                    CenterId = device.CenterId,
                    DeviceId = device.DeviceId,
                    Severity = severity,
                    Title = DeviceSilencePolicy.AlarmTitle,
                    Message = message,
                    Value = value,
                    OccurredAt = device.LastSeenAt ?? now
                };
                db.AlarmLogs.Add(added);

                // Keep the in-memory map in sync so a second pass in the same sweep cannot
                // create a duplicate row for the same device.
                openByDevice[device.DeviceId] = added;

                changed = true;

                // Warning/critical are operational facts; never-report and clock-ahead mean the
                // meter's data cannot be trusted for billing, so they are logged at error level.
                if (assessment.State is SilenceState.NeverReported or SilenceState.ClockAhead)
                {
                    _log.LogError("Silence alarm for {Device}: {State} - {Detail}",
                        device.DeviceId, assessment.State, message);
                }
                else
                {
                    _log.LogWarning("Silence alarm for {Device}: {State} - {Detail}",
                        device.DeviceId, assessment.State, message);
                }
            }
            else
            {
                // Escalation/refresh: keep OccurredAt (when the silence started) and update the rest.
                if (!string.Equals(open.Severity, severity, StringComparison.Ordinal)
                    || !string.Equals(open.Message, message, StringComparison.Ordinal))
                {
                    if (!string.Equals(open.Severity, severity, StringComparison.Ordinal))
                    {
                        _log.LogWarning("Silence alarm severity for {Device}: {From} -> {To} ({Detail})",
                            device.DeviceId, open.Severity, severity, message);
                    }

                    open.Severity = severity;
                    open.Message = message;
                    open.Value = value;
                    changed = true;
                }
            }
        }

        if (changed) await db.SaveChangesAsync(ct);
    }
}
