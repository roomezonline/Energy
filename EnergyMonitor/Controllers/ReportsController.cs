using EnergyMonitor.Data;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnergyMonitor.Controllers;

/// <summary>
/// Legacy <c>api/reports</c> entry point, kept for backwards compatibility.
///
/// It used to implement its own aggregation (first device only, no shared sanity
/// bounds), which could disagree with <c>api/v2/reports</c> for the same period.
/// Every endpoint now delegates to the v2 controller, so there is exactly one
/// reporting implementation.
/// </summary>
[Authorize]
[ApiController]
[Route("api/reports")]
public class ReportsController : ControllerBase
{
    private readonly V2.ReportsController _inner;

    public ReportsController(AppDbContext db, ILogger<V2.ReportsController> log, ICurrentUserService currentUser, ICenterAccess access)
    {
        _inner = new V2.ReportsController(db, log, currentUser, access);
    }

    [HttpGet("{centerId}/daily")]
    public Task<IActionResult> GetDaily(Guid centerId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? deviceId)
        => _inner.GetDaily(centerId, from, to, deviceId);

    [HttpGet("{centerId}/monthly")]
    public Task<IActionResult> GetMonthly(Guid centerId, [FromQuery] int year, [FromQuery] int? compareTo,
        [FromQuery] string? deviceId)
        => _inner.GetMonthly(centerId, year, compareTo, deviceId);

    [HttpGet("{centerId}/peak")]
    public Task<IActionResult> GetPeak(Guid centerId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? deviceId)
        => _inner.GetPeak(centerId, from, to, deviceId);

    [HttpGet("{centerId}/comparison")]
    public Task<IActionResult> Compare(Guid centerId,
        [FromQuery] string from1, [FromQuery] string to1,
        [FromQuery] string from2, [FromQuery] string to2,
        [FromQuery] string? deviceId)
        => _inner.Compare(centerId, from1, to1, from2, to2, deviceId);

    [HttpGet("{centerId}/export")]
    public Task<IActionResult> ExportCsv(Guid centerId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? deviceId)
        => _inner.ExportCsv(centerId, from, to, deviceId);
}
