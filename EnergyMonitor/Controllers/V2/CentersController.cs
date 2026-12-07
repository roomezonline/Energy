using System.ComponentModel.DataAnnotations;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// Centres. Reading is open to every signed-in account (pages need centre names for their
/// dropdowns) but the list itself is filtered; writing requires <c>center.manage</c>.
/// </summary>
[Authorize]
[ApiController]
[Route("api/v2/centers")]
public class CentersController : ControllerBase
{
    private readonly ICenterRepository _centers;
    private readonly IDeviceRepository _devices;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUserService _currentUser;
    private readonly ICenterAccess _access;

    public CentersController(ICenterRepository centers, IDeviceRepository devices, IUnitOfWork uow,
        ICurrentUserService currentUser, ICenterAccess access)
    {
        _centers = centers;
        _devices = devices;
        _uow = uow;
        _currentUser = currentUser;
        _access = access;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var allowed = await _access.AllowedCenterIdsAsync(ct);
        var list = await _centers.GetAllAsync(ct);
        if (allowed is not null)
            list = list.Where(x => allowed.Contains(x.Id)).ToList();
        return Ok(list);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var center = await _centers.GetByIdAsync(id, ct);
        if (center is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(id, ct)) return Forbid();
        return Ok(center);
    }

    [Authorize(Policy = PermissionCodes.CenterManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateCenterRequest dto, CancellationToken ct)
    {
        // Only a SuperAdmin may add a centre: a centre manager can maintain its own
        // centre, but adding one would create data it cannot even see.
        if (!_currentUser.IsSuperAdmin)
            return Forbid();

        var existing = await _centers.GetByCodeAsync(dto.Code, ct);
        if (existing is not null)
            return Conflict(new { error = "کد مرکز تکراری است" });

        var center = new Center
        {
            Name = dto.Name,
            Code = dto.Code,
            CityId = dto.CityId,
            IsActive = dto.IsActive
        };
        _centers.Add(center);
        await _uow.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { id = center.Id }, center);
    }

    [Authorize(Policy = PermissionCodes.CenterManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] CreateCenterRequest dto, CancellationToken ct)
    {
        var center = await _centers.GetByIdAsync(id, ct);
        if (center is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(id, ct)) return Forbid();

        var dup = await _centers.GetByCodeAsync(dto.Code, ct);
        if (dup is not null && dup.Id != id)
            return Conflict(new { error = "کد مرکز تکراری است" });

        center.Name = dto.Name;
        center.Code = dto.Code;
        center.CityId = dto.CityId;
        center.IsActive = dto.IsActive;
        _centers.Update(center);
        await _uow.SaveChangesAsync(ct);
        return Ok(center);
    }

    [Authorize(Policy = PermissionCodes.CenterManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        // Deleting is a global decision (it removes the centre's devices with it).
        if (!_currentUser.IsSuperAdmin)
            return Forbid();

        var center = await _centers.GetByIdAsync(id, ct);
        if (center is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(id, ct)) return Forbid();
        _centers.Remove(center);
        await _uow.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/devices")]
    public async Task<IActionResult> GetDevices(Guid id, CancellationToken ct)
    {
        var center = await _centers.GetByIdAsync(id, ct);
        if (center is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(id, ct)) return Forbid();
        var list = await _devices.GetByCenterAsync(id, ct);
        return Ok(list.Select(d => new { d.DeviceId, d.DisplayName }));
    }
}

public class CreateCenterRequest
{
    [Required] public string Name { get; set; } = "";
    [Required] public string Code { get; set; } = "";
    public Guid? CityId { get; set; }
    public bool IsActive { get; set; } = true;
}
