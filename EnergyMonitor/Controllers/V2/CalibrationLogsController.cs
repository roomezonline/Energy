using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NewDbContext = EnergyMonitor.Infrastructure.Data.AppDbContext;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.CalibrationView)]
[ApiController]
[Route("api/v2/calibration-logs")]
public class CalibrationLogsController : ControllerBase
{
    private readonly NewDbContext _db;
    private readonly ICenterAccess _access;

    public CalibrationLogsController(NewDbContext db, ICenterAccess access)
    {
        _db = db;
        _access = access;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] string? deviceId,
        CancellationToken ct)
    {
        var query = _db.CalibrationLogs.AsQueryable();

        if (!string.IsNullOrEmpty(deviceId))
        {
            if (!await _access.CanAccessDeviceAsync(deviceId, ct)) return Forbid();
            query = query.Where(c => c.DeviceId == deviceId);
        }
        else
        {
            var allowed = await _access.AllowedCenterIdsAsync(ct);
            if (allowed is not null)
            {
                var deviceIds = await _db.Devices
                    .Where(d => allowed.Contains(d.CenterId))
                    .Select(d => d.DeviceId)
                    .ToListAsync(ct);
                query = query.Where(c => deviceIds.Contains(c.DeviceId));
            }
        }

        var list = await query.OrderByDescending(c => c.ChangedAt).Take(100).ToListAsync(ct);
        return Ok(list);
    }
}
