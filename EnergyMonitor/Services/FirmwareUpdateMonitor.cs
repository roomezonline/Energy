using EnergyMonitor.Data;

namespace EnergyMonitor.Services;

/// <summary>
/// Closes firmware jobs that will never finish (device offline, response lost before the
/// meter could react). Without this the UI would show "در حال به‌روزرسانی" forever.
/// </summary>
public sealed class FirmwareUpdateMonitor : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<FirmwareUpdateMonitor> _log;

    public FirmwareUpdateMonitor(IServiceScopeFactory scopes, ILogger<FirmwareUpdateMonitor> log)
    {
        _scopes = scopes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the host time to finish starting (DB warm-up, migrations) before the first sweep.
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(SweepInterval);
        do
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var service = new FirmwareService(db);
                var changed = await service.ExpireStaleJobsAsync(DateTime.UtcNow, stoppingToken);
                if (changed > 0)
                    _log.LogInformation("Firmware: {Count} stale update job(s) marked failed", changed);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Firmware sweep failed; will retry");
            }
        }
        while (await SafeWaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
