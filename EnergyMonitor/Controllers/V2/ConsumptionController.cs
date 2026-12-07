using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.MonitorView)]
[ApiController]
[Route("api/v2/consumption")]
public class ConsumptionController : ControllerBase
{
    private readonly IConsumptionService _consumption;
    private readonly ICenterAccess _access;

    public ConsumptionController(IConsumptionService consumption, ICenterAccess access)
    {
        _consumption = consumption;
        _access = access;
    }

    [HttpGet("daily/{deviceId}")]
    public async Task<IActionResult> GetDaily(
        string deviceId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        CancellationToken ct)
    {
        // A device id in the URL is caller-supplied: resolve its centre and check it before
        // returning anything, otherwise any signed-in user can read any meter's history.
        if (!await _access.CanAccessDeviceAsync(deviceId, ct)) return Forbid();

        var fromUtc = from ?? DateTime.UtcNow.AddDays(-7);
        var toUtc = to ?? DateTime.UtcNow;

        var result = await _consumption.GetDailyAsync(deviceId, fromUtc, toUtc, ct);
        return Ok(result);
    }

    [HttpGet("monthly/{deviceId}")]
    public async Task<IActionResult> GetMonthly(
        string deviceId,
        [FromQuery] int? fromYear, [FromQuery] int? fromMonth,
        [FromQuery] int? toYear, [FromQuery] int? toMonth,
        CancellationToken ct)
    {
        if (!await _access.CanAccessDeviceAsync(deviceId, ct)) return Forbid();

        var now = DateTime.UtcNow;
        var fy = fromYear ?? now.Year;
        var fm = fromMonth ?? 1;
        var ty = toYear ?? now.Year;
        var tm = toMonth ?? now.Month;

        var result = await _consumption.GetMonthlyAsync(deviceId, fy, fm, ty, tm, ct);
        return Ok(result);
    }
}
