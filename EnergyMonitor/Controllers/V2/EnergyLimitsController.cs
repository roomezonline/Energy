using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = PermissionCodes.LimitView)]
[ApiController]
[Route("api/v2/limits")]
public class EnergyLimitsController : ControllerBase
{
    private static readonly string[] AllowedLimitTypes = { "Consumption", "Power" };
    private static readonly string[] AllowedPeriodTypes = { "Daily", "Weekly", "Monthly", "Bimonthly" };

    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly ICenterAccess _access;

    public EnergyLimitsController(AppDbContext db, ICurrentUserService currentUser, ICenterAccess access)
    {
        _db = db;
        _currentUser = currentUser;
        _access = access;
    }

    [HttpGet("by-center/{centerId:guid}")]
    public async Task<IActionResult> GetByCenter(Guid centerId, [FromQuery] string? deviceId)
    {
        if (!await _access.CanAccessCenterAsync(centerId)) return Forbid();
        var query = _db.EnergyLimits.AsNoTracking().Where(l => l.CenterId == centerId);
        if (!string.IsNullOrEmpty(deviceId))
        {
            var device = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId && d.CenterId == centerId);
            if (device is not null)
                query = query.Where(l => l.DeviceId == device.Id);
            else
                return Ok(new List<object>());
        }
        else
            query = query.Where(l => l.DeviceId == null);
        var list = await query
            .OrderBy(l => l.LimitType).ThenBy(l => l.PeriodType)
            .ToListAsync();
        return Ok(list);
    }

    [Authorize(Policy = PermissionCodes.LimitManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] LimitRequest request)
    {
        if (request.CenterId == Guid.Empty)
            return BadRequest(new { error = "شناسه مرکز الزامی است" });
        if (!await _access.CanAccessCenterAsync(request.CenterId)) return Forbid();

        var validationError = Validate(request);
        if (validationError is not null) return BadRequest(new { error = validationError });

        Guid? deviceGuid = null;
        if (!string.IsNullOrEmpty(request.DeviceId))
        {
            var device = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == request.DeviceId && d.CenterId == request.CenterId);
            if (device is null)
                return BadRequest(new { error = "دستگاه مشخص شده به این مرکز تعلق ندارد" });
            deviceGuid = device.Id;
        }

        var limit = new EnergyLimit
        {
            Id = Guid.NewGuid(),
            CenterId = request.CenterId,
            DeviceId = deviceGuid,
            LimitType = request.LimitType,
            PeriodType = request.PeriodType,
            MaxValue = request.MaxValue,
            AlertThresholdPercent = request.AlertThresholdPercent,
            IsActive = request.IsActive
        };
        _db.EnergyLimits.Add(limit);
        await _db.SaveChangesAsync();
        return Ok(limit);
    }

    [Authorize(Policy = PermissionCodes.LimitManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] LimitRequest request)
    {
        var limit = await _db.EnergyLimits.FindAsync(id);
        if (limit is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(limit.CenterId)) return Forbid();

        var validationError = Validate(request);
        if (validationError is not null) return BadRequest(new { error = validationError });

        Guid? deviceGuid = null;
        if (!string.IsNullOrEmpty(request.DeviceId))
        {
            var device = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == request.DeviceId && d.CenterId == limit.CenterId);
            if (device is null)
                return BadRequest(new { error = "دستگاه مشخص شده به این مرکز تعلق ندارد" });
            deviceGuid = device.Id;
        }

        limit.LimitType = request.LimitType;
        limit.PeriodType = request.PeriodType;
        limit.MaxValue = request.MaxValue;
        limit.AlertThresholdPercent = request.AlertThresholdPercent;
        limit.IsActive = request.IsActive;
        limit.DeviceId = deviceGuid;
        await _db.SaveChangesAsync();
        return Ok(limit);
    }

    [Authorize(Policy = PermissionCodes.LimitManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var limit = await _db.EnergyLimits.FindAsync(id);
        if (limit is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(limit.CenterId)) return Forbid();
        _db.EnergyLimits.Remove(limit);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    private static string? Validate(LimitRequest limit)
    {
        if (string.IsNullOrWhiteSpace(limit.LimitType) || !AllowedLimitTypes.Contains(limit.LimitType))
            return "نوع محدودیت نامعتبر است (Consumption یا Power)";
        if (string.IsNullOrWhiteSpace(limit.PeriodType) || !AllowedPeriodTypes.Contains(limit.PeriodType))
            return "دوره نامعتبر است (Daily، Weekly، Monthly یا Bimonthly)";
        if (limit.MaxValue <= 0)
            return "حداکثر مقدار باید بزرگتر از صفر باشد";
        if (limit.AlertThresholdPercent <= 0 || limit.AlertThresholdPercent > 100)
            return "آستانه هشدار باید بین ۱ تا ۱۰۰ باشد";
        return null;
    }

    public class LimitRequest
    {
        public Guid CenterId { get; set; }
        public string? DeviceId { get; set; }
        public string LimitType { get; set; } = "";
        public string PeriodType { get; set; } = "";
        public decimal MaxValue { get; set; }
        public decimal AlertThresholdPercent { get; set; } = 80;
        public bool IsActive { get; set; } = true;
    }
}
