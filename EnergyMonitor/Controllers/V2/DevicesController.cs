using System.ComponentModel.DataAnnotations;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin,Operator,Viewer")]
[ApiController]
[Route("api/v2/devices")]
public class DevicesController : ControllerBase
{
    private readonly IDeviceRepository _devices;
    private readonly ICenterRepository _centers;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUserService _currentUser;

    public DevicesController(IDeviceRepository devices, ICenterRepository centers, IUnitOfWork uow, ICurrentUserService currentUser)
    {
        _devices = devices;
        _centers = centers;
        _uow = uow;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var list = await _devices.GetAllAsync(ct);
        // Project explicitly: the entity's ApiKeyHash must never reach a client, and the
        // UI needs "has a key" rather than the stored value.
        return Ok(list.Select(ToDto));
    }

    [HttpGet("by-center/{centerId:guid}")]
    public async Task<IActionResult> GetByCenter(Guid centerId, CancellationToken ct)
    {
        if (!_currentUser.CanAccessCenter(centerId)) return Forbid();
        var list = await _devices.GetByCenterAsync(centerId, ct);
        return Ok(list.Select(ToDto));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound();
        return Ok(ToDto(device));
    }

    private static object ToDto(Device device) => new
    {
        device.Id,
        device.DeviceId,
        device.DisplayName,
        device.MacAddress,
        device.CenterId,
        device.DeviceGroupId,
        device.IsActive,
        device.Location,
        device.LastSeenAt,
        device.PhaseCount,
        device.CreatedAt,
        device.IsCalibrated,
        device.CalibratedAt,
        device.CalibrationValidUntil,
        HasApiKey = !string.IsNullOrEmpty(device.ApiKeyHash),
        device.ApiKeyIssuedAt
    };

    // -------------------------------------------------------------------------------
    //  Provisioning keys
    // -------------------------------------------------------------------------------

    /// <summary>
    /// Issues (or rotates) this device's key. The plaintext is returned exactly once; only
    /// its SHA-256 hash is stored. The previous key stops working immediately, so a
    /// rotation requires a visit to the device — which is the point of a provisioning key.
    /// </summary>
    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/api-key")]
    public async Task<IActionResult> IssueApiKey(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        var apiKey = DeviceAuthService.GenerateKey();
        var hadKey = !string.IsNullOrEmpty(device.ApiKeyHash);
        device.ApiKeyHash = DeviceAuthService.HashKey(apiKey);
        device.ApiKeyIssuedAt = DateTime.UtcNow;
        _devices.Update(device);
        await _uow.SaveChangesAsync(ct);

        return Ok(new
        {
            deviceId = device.DeviceId,
            apiKey,
            rotated = hadKey,
            issuedAt = device.ApiKeyIssuedAt,
            note = "این کلید فقط یک بار نمایش داده می‌شود. آن را در تنظیمات دستگاه ذخیره کنید."
        });
    }

    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/api-key/revoke")]
    public async Task<IActionResult> RevokeApiKey(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        device.ApiKeyHash = null;
        device.ApiKeyIssuedAt = null;
        _devices.Update(device);
        await _uow.SaveChangesAsync(ct);
        return Ok(new { ok = true, deviceId = device.DeviceId, hasApiKey = false });
    }

    /// <summary>
    /// Issues keys for many devices in one call (fleet rollout). By default only devices
    /// that have no key are touched, so re-running it never rotates keys that are already
    /// deployed. The response is a one-time table of plaintext keys to hand to the
    /// installer; nothing is stored but hashes.
    /// </summary>
    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("api-keys/bulk")]
    public async Task<IActionResult> BulkIssueApiKeys([FromBody] BulkApiKeyRequest? request, CancellationToken ct)
    {
        var onlyMissing = request?.OnlyMissing ?? true;
        var requestedIds = request?.DeviceIds?.Where(x => x != Guid.Empty).Distinct().ToList() ?? new List<Guid>();

        var all = await _devices.GetAllAsync(ct);
        var targets = all
            .Where(d => requestedIds.Count == 0 || requestedIds.Contains(d.Id))
            .Where(d => !onlyMissing || string.IsNullOrEmpty(d.ApiKeyHash))
            .Where(d => d.IsActive)
            .OrderBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targets.Count == 0)
            return Ok(new { issued = Array.Empty<object>(), count = 0, note = "دستگاهی برای صدور کلید پیدا نشد." });
        if (targets.Count > 200)
            return BadRequest(new { error = "حداکثر ۲۰۰ دستگاه در هر درخواست مجاز است" });

        var now = DateTime.UtcNow;
        var issued = new List<object>(targets.Count);
        foreach (var device in targets)
        {
            var apiKey = DeviceAuthService.GenerateKey();
            device.ApiKeyHash = DeviceAuthService.HashKey(apiKey);
            device.ApiKeyIssuedAt = now;
            _devices.Update(device);
            issued.Add(new { deviceId = device.DeviceId, deviceGuid = device.Id, apiKey });
        }

        await _uow.SaveChangesAsync(ct);

        return Ok(new
        {
            issued,
            count = issued.Count,
            issuedAt = now,
            note = "کلیدها فقط همین یک بار نمایش داده می‌شوند. هر کلید را در تنظیمات دستگاه مربوطه ذخیره کنید."
        });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateDeviceRequest dto, CancellationToken ct)
    {
        if (!_currentUser.CanAccessCenter(dto.CenterId)) return Forbid();
        if (await _devices.GetByDeviceIdAsync(dto.DeviceId, ct) is not null)
            return Conflict(new { error = "DeviceId تکراری است" });
        var center = await _centers.GetByIdAsync(dto.CenterId, ct);
        if (center is null)
            return BadRequest(new { error = "مرکز مشخص شده وجود ندارد" });

        var device = new Device
        {
            DeviceId = dto.DeviceId,
            DisplayName = dto.DisplayName,
            MacAddress = dto.MacAddress,
            CenterId = dto.CenterId,
            DeviceGroupId = dto.DeviceGroupId,
            IsActive = dto.IsActive,
            Location = dto.Location ?? $"{center.Name} - {center.Code}",
            PhaseCount = dto.PhaseCount,
            CreatedAt = DateTime.UtcNow
        };
        _devices.Add(device);
        await _uow.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { id = device.Id }, device);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] CreateDeviceRequest dto, CancellationToken ct)
    {
        if (!_currentUser.CanAccessCenter(dto.CenterId)) return Forbid();
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound();

        var dup = await _devices.GetByDeviceIdAsync(dto.DeviceId, ct);
        if (dup is not null && dup.Id != id)
            return Conflict(new { error = "DeviceId تکراری است" });

        var center = await _centers.GetByIdAsync(dto.CenterId, ct);

        device.DeviceId = dto.DeviceId;
        device.DisplayName = dto.DisplayName;
        device.MacAddress = dto.MacAddress;
        device.CenterId = dto.CenterId;
        device.DeviceGroupId = dto.DeviceGroupId;
        device.IsActive = dto.IsActive;
        device.Location = dto.Location ?? (center?.Name is not null ? $"{center.Name} - {center.Code}" : device.Location);
        device.PhaseCount = dto.PhaseCount;
        _devices.Update(device);
        await _uow.SaveChangesAsync(ct);
        return Ok(device);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound();
        _devices.Remove(device);
        await _uow.SaveChangesAsync(ct);
        return NoContent();
    }
}

public class CreateDeviceRequest
{
    [Required] public string DeviceId { get; set; } = "";
    [Required] public string DisplayName { get; set; } = "";
    public string? MacAddress { get; set; }
    [Required] public Guid CenterId { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }
    public int PhaseCount { get; set; } = 3;
}

public class BulkApiKeyRequest
{
    /// <summary>When true (default) only devices without a key are provisioned.</summary>
    public bool OnlyMissing { get; set; } = true;

    /// <summary>Optional explicit device list; empty means every active device in scope.</summary>
    public List<Guid>? DeviceIds { get; set; }
}
