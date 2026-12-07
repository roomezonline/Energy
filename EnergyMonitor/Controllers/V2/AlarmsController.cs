using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OldDbContext = EnergyMonitor.Data.AppDbContext;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.AlarmView)]
[ApiController]
[Route("api/v2/alarms")]
public class AlarmsController : ControllerBase
{
    private readonly OldDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly ICenterAccess _access;

    public AlarmsController(OldDbContext db, ICurrentUserService currentUser, ICenterAccess access)
    {
        _db = db;
        _currentUser = currentUser;
        _access = access;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] Guid? centerId,
        [FromQuery] string? deviceId,
        [FromQuery] string? severity,
        [FromQuery] bool? resolved,
        CancellationToken ct)
    {
        var query = _db.AlarmLogs.AsQueryable();

        if (centerId.HasValue)
        {
            if (!await _access.CanAccessCenterAsync(centerId.Value, ct)) return Forbid();
            query = query.Where(a => a.CenterId == centerId.Value);
        }
        else
        {
            // No centre given: restrict to what this account may see instead of returning
            // every alarm of every centre.
            var allowed = await _access.AllowedCenterIdsAsync(ct);
            if (allowed is not null)
                query = query.Where(a => allowed.Contains(a.CenterId));
        }

        if (!string.IsNullOrEmpty(deviceId))
            query = query.Where(a => a.DeviceId == deviceId);
        if (!string.IsNullOrEmpty(severity))
            query = query.Where(a => a.Severity == severity);
        if (resolved.HasValue)
            query = query.Where(a => a.IsResolved == resolved.Value);

        var list = await query.OrderByDescending(a => a.OccurredAt).Take(100).ToListAsync(ct);
        return Ok(list);
    }

    /// <summary>
    /// Clears every open alarm in scope (optionally one device) and advances the device's
    /// clear epoch. The epoch is what makes the reset reach the Arduino: each meter sees a
    /// newer number on its next publish, wipes its local alarm history and echoes it back.
    /// </summary>
    [Authorize(Policy = PermissionCodes.AlarmResolve)]
    [HttpPost("clear")]
    public async Task<IActionResult> ClearAll(
        [FromQuery] string? deviceId,
        [FromQuery] Guid? centerId,
        CancellationToken ct)
    {
        var alarmQuery = _db.AlarmLogs.Where(a => !a.IsResolved);
        var deviceQuery = _db.Devices.AsQueryable();

        if (!string.IsNullOrEmpty(deviceId))
        {
            var deviceCenter = await _access.GetDeviceCenterAsync(deviceId, ct);
            if (deviceCenter is null) return NotFound(new { error = "دستگاه یافت نشد" });
            if (!await _access.CanAccessCenterAsync(deviceCenter.Value, ct)) return Forbid();

            alarmQuery = alarmQuery.Where(a => a.DeviceId == deviceId);
            deviceQuery = deviceQuery.Where(d => d.DeviceId == deviceId);
        }
        else if (centerId.HasValue)
        {
            if (!await _access.CanAccessCenterAsync(centerId.Value, ct)) return Forbid();
            alarmQuery = alarmQuery.Where(a => a.CenterId == centerId.Value);
            deviceQuery = deviceQuery.Where(d => d.CenterId == centerId.Value);
        }
        else
        {
            var allowed = await _access.AllowedCenterIdsAsync(ct);
            if (allowed is not null)
            {
                alarmQuery = alarmQuery.Where(a => allowed.Contains(a.CenterId));
                deviceQuery = deviceQuery.Where(d => allowed.Contains(d.CenterId));
            }
        }

        var active = await alarmQuery.ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var alarm in active)
        {
            alarm.IsResolved = true;
            alarm.ResolvedAt = now;
        }

        var devices = await deviceQuery.ToListAsync(ct);
        foreach (var device in devices)
            device.AlarmClearEpoch = device.AlarmClearEpoch is < 0 or int.MaxValue
                ? 1
                : device.AlarmClearEpoch + 1;

        await _db.SaveChangesAsync(ct);
        return Ok(new { cleared = active.Count, devices = devices.Count });
    }

    [Authorize(Policy = PermissionCodes.AlarmResolve)]
    [HttpPost("{id}/resolve")]
    public async Task<IActionResult> Resolve(int id, CancellationToken ct)
    {
        var alarm = await _db.AlarmLogs.FindAsync(new object[] { id }, ct);
        if (alarm is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(alarm.CenterId, ct)) return Forbid();

        alarm.IsResolved = true;
        alarm.ResolvedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(alarm);
    }
}
