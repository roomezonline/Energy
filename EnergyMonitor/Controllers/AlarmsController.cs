using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers;

[Authorize(Policy = PermissionCodes.AlarmView)]
[ApiController]
[Route("api/alarms")]
public class AlarmsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICenterAccess _access;

    public AlarmsController(AppDbContext db, ICenterAccess access)
    {
        _db = db;
        _access = access;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] string? severity, [FromQuery] string? phase, [FromQuery] bool? resolved, CancellationToken ct)
    {
        var allowed = await _access.AllowedCenterIdsAsync(ct);

        var query = _db.AlarmLogs.AsQueryable();
        if (allowed is not null)
            query = query.Where(a => allowed.Contains(a.CenterId));
        if (!string.IsNullOrEmpty(severity)) query = query.Where(a => a.Severity == severity);
        if (!string.IsNullOrEmpty(phase)) query = query.Where(a => a.Phase == phase);
        if (resolved.HasValue) query = query.Where(a => a.IsResolved == resolved.Value);

        var alarms = await query.OrderByDescending(a => a.OccurredAt).Take(200).ToListAsync(ct);
        return Ok(alarms);
    }

    [Authorize(Policy = PermissionCodes.AlarmResolve)]
    [HttpPost("{id:int}/resolve")]
    public async Task<IActionResult> Resolve(int id, CancellationToken ct)
    {
        var alarm = await _db.AlarmLogs.FindAsync(new object?[] { id }, ct);
        if (alarm == null) return NotFound();
        if (!await _access.CanAccessCenterAsync(alarm.CenterId, ct)) return Forbid();

        alarm.IsResolved = true;
        alarm.ResolvedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(alarm);
    }

    [Authorize(Policy = PermissionCodes.AlarmResolve)]
    [HttpPost("clear")]
    public async Task<IActionResult> ClearAll(CancellationToken ct)
    {
        var allowed = await _access.AllowedCenterIdsAsync(ct);

        var query = _db.AlarmLogs.Where(a => !a.IsResolved);
        if (allowed is not null)
            query = query.Where(a => allowed.Contains(a.CenterId));
        var active = await query.ToListAsync(ct);

        var now = DateTime.UtcNow;
        foreach (var a in active)
        {
            a.IsResolved = true;
            a.ResolvedAt = now;
        }

        // Advance the clear epoch of every device in scope. The epoch is pushed to the
        // meter, which wipes its local alarm history and echoes it back — so a server-side
        // clear really clears the Arduino too, even if it is offline right now.
        var devices = _db.Devices.AsQueryable();
        if (allowed is not null)
            devices = devices.Where(d => allowed.Contains(d.CenterId));
        var deviceList = await devices.ToListAsync(ct);
        foreach (var device in deviceList)
            device.AlarmClearEpoch = device.AlarmClearEpoch is < 0 or int.MaxValue
                ? 1
                : device.AlarmClearEpoch + 1;

        await _db.SaveChangesAsync(ct);
        return Ok(new { cleared = active.Count, devices = deviceList.Count });
    }
}
