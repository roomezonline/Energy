using System.ComponentModel.DataAnnotations;
using System.Globalization;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using EnergyMonitor.Domain.Security;
using Microsoft.EntityFrameworkCore;
using NewDbContext = EnergyMonitor.Infrastructure.Data.AppDbContext;

namespace EnergyMonitor.Controllers.V2;

[Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceView)]
[ApiController]
[Route("api/v2/devices")]
public class DevicesController : ControllerBase
{
    /// <summary>Meter numbers are issued by the server as <c>AYSAD-001</c>, <c>AYSAD-002</c>, …</summary>
    private const string DeviceIdPrefix = "AYSAD";

    private readonly IDeviceRepository _devices;
    private readonly ICenterRepository _centers;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUserService _currentUser;
    private readonly ICenterAccess _access;
    private readonly DeviceAuthService _auth;
    private readonly NewDbContext _db;

    public DevicesController(IDeviceRepository devices, ICenterRepository centers, IUnitOfWork uow,
        ICurrentUserService currentUser, ICenterAccess access, DeviceAuthService auth, NewDbContext db)
    {
        _devices = devices;
        _centers = centers;
        _uow = uow;
        _currentUser = currentUser;
        _access = access;
        _auth = auth;
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var allowed = await _access.AllowedCenterIdsAsync(ct);
        var list = await _devices.GetAllAsync(ct);
        if (allowed is not null)
            list = list.Where(d => allowed.Contains(d.CenterId)).ToList();
        // Project explicitly: the entity's ApiKeyHash must never reach a client, and the
        // UI needs "has a key" rather than the stored value.
        var boardMap = await BoardMapAsync(ct);
        return Ok(list.Select(d => ToDto(d, BoardFor(d, boardMap))));
    }

    [HttpGet("by-center/{centerId:guid}")]
    public async Task<IActionResult> GetByCenter(Guid centerId, CancellationToken ct)
    {
        if (!await _access.CanAccessCenterAsync(centerId, ct)) return Forbid();
        var list = await _devices.GetByCenterAsync(centerId, ct);
        var boardMap = await BoardMapAsync(ct);
        return Ok(list.Select(d => ToDto(d, BoardFor(d, boardMap))));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();
        var board = device.BoardTypeId is Guid boardId
            ? await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == boardId, ct)
            : null;
        return Ok(ToDto(device, board));
    }

    /// <summary>
    /// The number the next device will receive. It is a preview for the create form only:
    /// <see cref="Create"/> issues the real (and immutable) number itself.
    /// </summary>
    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceManage)]
    [HttpGet("next-id")]
    public async Task<IActionResult> NextDeviceId(CancellationToken ct)
    {
        var next = await ComputeNextDeviceIdAsync(ct);
        return Ok(new { deviceId = next, prefix = DeviceIdPrefix });
    }

    /// <summary>
    /// Highest existing <c>AYSAD-nnn</c> plus one. Any other device id format is ignored so a
    /// legacy/manual id can never shift the sequence.
    /// </summary>
    private async Task<string> ComputeNextDeviceIdAsync(CancellationToken ct)
    {
        var all = await _devices.GetAllAsync(ct);
        var max = 0;
        foreach (var device in all)
        {
            var n = ParseDeviceNumber(device.DeviceId);
            if (n > max) max = n;
        }
        return FormatDeviceNumber(max + 1);
    }

    private static int ParseDeviceNumber(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 0;
        var value = deviceId.Trim();
        var prefix = DeviceIdPrefix + "-";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 0;
        var digits = value[prefix.Length..];
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : 0;
    }

    private static string FormatDeviceNumber(int number) => $"{DeviceIdPrefix}-{number:D3}";

    private static object ToDto(Device device, BoardType? board) => new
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
        // Board assignment chosen at creation; the reported tag is shown next to it so an
        // operator can spot a disagreement before pushing firmware.
        boardTypeId = device.BoardTypeId,
        boardName = board?.Name ?? "",
        boardCode = board?.Code ?? "",
        boardMismatch = board is not null && device.HardwareTag is not null &&
                        !string.Equals(board.HardwareTag, device.HardwareTag, StringComparison.OrdinalIgnoreCase),
        device.HardwareTag,
        // Firmware version reported by the meter itself (null = image without reporting).
        device.FirmwareVersion,
        device.FirmwareReportedAt,
        device.FirmwareUpdatedAt,
        device.IsCalibrated,
        device.CalibratedAt,
        device.CalibrationValidUntil,
        HasApiKey = !string.IsNullOrEmpty(device.ApiKeyHash),
        device.ApiKeyIssuedAt,
        // A key that exists but has never been approved is "pending": the device is
        // answered but its data is quarantined until a SuperAdmin approves it.
        keyApproved = device.ApiKeyApprovedAt is not null,
        pendingApproval = !string.IsNullOrEmpty(device.ApiKeyHash) && device.ApiKeyApprovedAt is null,
        device.ApiKeyApprovedAt
    };

    /// <summary>All boards in one query, keyed by id, for list projections.</summary>
    private async Task<Dictionary<Guid, BoardType>> BoardMapAsync(CancellationToken ct)
        => await _db.BoardTypes.AsNoTracking().ToDictionaryAsync(b => b.Id, ct);

    private static BoardType? BoardFor(Device device, Dictionary<Guid, BoardType> map)
        => device.BoardTypeId is Guid id ? map.GetValueOrDefault(id) : null;

    // -------------------------------------------------------------------------------
    //  Provisioning keys
    // -------------------------------------------------------------------------------

    /// <summary>
    /// Issues (or rotates) this device's key. The plaintext is returned exactly once; only
    /// its SHA-256 hash is stored. The previous key stops working immediately, so a
    /// rotation requires a visit to the device — which is the point of a provisioning key.
    /// </summary>
    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceKeyIssue)]
    [HttpPost("{id:guid}/api-key")]
    public async Task<IActionResult> IssueApiKey(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();

        // Keys are derived from the immutable device number, not random: the same key can be
        // regenerated for any meter at any time, so a device that lost its NVS key can always
        // be re-provisioned from the panel (and from its own publish, see DeviceAuthService).
        var apiKey = _auth.DeriveDeviceKey(device.DeviceId);
        var hadKey = !string.IsNullOrEmpty(device.ApiKeyHash);
        var now = DateTime.UtcNow;
        device.ApiKeyHash = DeviceAuthService.HashKey(apiKey);
        device.ApiKeyIssuedAt = now;
        // A key issued by an admin is explicitly approved by that action.
        device.ApiKeyApprovedAt = now;
        // Queue delivery: the meter picks the key up on its next publish that proves its MAC.
        device.ApiKeyRefreshAt = now;
        device.ApiKeyDeliveredAt = null;
        device.ApiKeyConfirmedAt = null;
        device.ApiKeyLastError = null;
        _devices.Update(device);
        await _uow.SaveChangesAsync(ct);

        return Ok(new
        {
            deviceId = device.DeviceId,
            apiKey,
            rotated = hadKey,
            issuedAt = device.ApiKeyIssuedAt,
            note = "کلید روی دستگاه به‌صورت خودکار اعمال می‌شود؛ این مقدار را برای نصب دستی نگه دارید."
        });
    }

    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceKeyIssue)]
    [HttpPost("{id:guid}/api-key/revoke")]
    public async Task<IActionResult> RevokeApiKey(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();

        device.ApiKeyHash = null;
        device.ApiKeyApprovedAt = null;
        device.ApiKeyRefreshAt = null;
        device.ApiKeyDeliveredAt = null;
        device.ApiKeyConfirmedAt = null;
        device.ApiKeyLastError = null;
        // ApiKeyIssuedAt is deliberately kept: a device that has ever held a key must not
        // fall back to DeviceId-only trust.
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
    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceKeyIssue)]
    [HttpPost("api-keys/bulk")]
    public async Task<IActionResult> BulkIssueApiKeys([FromBody] BulkApiKeyRequest? request, CancellationToken ct)
    {
        var onlyMissing = request?.OnlyMissing ?? true;
        var requestedIds = request?.DeviceIds?.Where(x => x != Guid.Empty).Distinct().ToList() ?? new List<Guid>();

        var allowed = await _access.AllowedCenterIdsAsync(ct);
        var all = await _devices.GetAllAsync(ct);
        var targets = all
            .Where(d => allowed is null || allowed.Contains(d.CenterId))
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
            var apiKey = _auth.DeriveDeviceKey(device.DeviceId);
            device.ApiKeyHash = DeviceAuthService.HashKey(apiKey);
            device.ApiKeyIssuedAt = now;
            device.ApiKeyApprovedAt = now;
            device.ApiKeyRefreshAt = now;
            device.ApiKeyDeliveredAt = null;
            device.ApiKeyConfirmedAt = null;
            device.ApiKeyLastError = null;
            _devices.Update(device);
            issued.Add(new { deviceId = device.DeviceId, deviceGuid = device.Id, apiKey });
        }

        await _uow.SaveChangesAsync(ct);

        return Ok(new
        {
            issued,
            count = issued.Count,
            issuedAt = now,
            note = "کلیدها از شمارهٔ دستگاه ساخته می‌شوند و قابل بازیابی‌اند؛ در اولین ارسال بعدی روی هر دستگاه اعمال می‌شوند."
        });
    }

    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateDeviceRequest dto, CancellationToken ct)
    {
        if (!await _access.CanAccessCenterAsync(dto.CenterId, ct)) return Forbid();
        var center = await _centers.GetByIdAsync(dto.CenterId, ct);
        if (center is null)
            return BadRequest(new { error = "مرکز مشخص شده وجود ندارد" });

        if (dto.BoardTypeId is not Guid boardTypeId)
            return BadRequest(new { error = "نوع برد دستگاه را انتخاب کنید" });
        var board = await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == boardTypeId, ct);
        if (board is null)
            return BadRequest(new { error = "نوع برد انتخاب‌شده پیدا نشد" });
        if (!board.IsActive)
            return BadRequest(new { error = "نوع برد انتخاب‌شده غیرفعال است" });

        // The meter number is server-issued and immutable. Whatever the client posted is
        // only a preview, so it is never trusted here.
        string? deviceId = null;
        for (var attempt = 0; attempt < 5 && deviceId is null; attempt++)
        {
            var candidate = await ComputeNextDeviceIdAsync(ct);
            if (await _devices.GetByDeviceIdAsync(candidate, ct) is null)
                deviceId = candidate;
        }
        if (deviceId is null)
            return Conflict(new { error = "شماره دستگاه هم‌زمان توسط درخواست دیگری ثبت شد؛ دوباره تلاش کنید" });

        var device = new Device
        {
            DeviceId = deviceId,
            DisplayName = dto.DisplayName,
            MacAddress = dto.MacAddress,
            CenterId = dto.CenterId,
            DeviceGroupId = dto.DeviceGroupId,
            IsActive = dto.IsActive,
            Location = dto.Location ?? $"{center.Name} - {center.Code}",
            PhaseCount = dto.PhaseCount,
            BoardTypeId = boardTypeId,
            CreatedAt = DateTime.UtcNow
        };
        _devices.Add(device);

        try
        {
            await _uow.SaveChangesAsync(ct);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            // The unique index on DeviceId is the final arbiter under concurrency.
            return Conflict(new { error = "شماره دستگاه هم‌زمان ثبت شد؛ دوباره تلاش کنید" });
        }

        return CreatedAtAction(nameof(Get), new { id = device.Id }, ToDto(device, board));
    }

    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] CreateDeviceRequest dto, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound();
        // Both ends matter: the device's current centre and the centre it is being moved
        // to. Checking only the destination lets a manager "steal" another centre's meter.
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();
        if (!await _access.CanAccessCenterAsync(dto.CenterId, ct)) return Forbid();

        var center = await _centers.GetByIdAsync(dto.CenterId, ct);

        if (dto.BoardTypeId is not Guid boardTypeId)
            return BadRequest(new { error = "نوع برد دستگاه را انتخاب کنید" });
        var board = await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == boardTypeId, ct);
        if (board is null)
            return BadRequest(new { error = "نوع برد انتخاب‌شده پیدا نشد" });
        if (!board.IsActive && boardTypeId != device.BoardTypeId)
            return BadRequest(new { error = "نوع برد انتخاب‌شده غیرفعال است" });

        // DeviceId is deliberately not updated: telemetry and calibration history are
        // keyed by it, and the number is issued once at creation.
        device.DisplayName = dto.DisplayName;
        device.MacAddress = dto.MacAddress;
        device.CenterId = dto.CenterId;
        device.DeviceGroupId = dto.DeviceGroupId;
        device.IsActive = dto.IsActive;
        device.Location = dto.Location ?? (center?.Name is not null ? $"{center.Name} - {center.Code}" : device.Location);
        device.PhaseCount = dto.PhaseCount;
        device.BoardTypeId = boardTypeId;
        _devices.Update(device);
        await _uow.SaveChangesAsync(ct);
        return Ok(ToDto(device, board));
    }

    [Authorize(Policy = EnergyMonitor.Domain.Security.PermissionCodes.DeviceManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var device = await _devices.GetByIdAsync(id, ct);
        if (device is null) return NotFound();
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();
        _devices.Remove(device);
        await _uow.SaveChangesAsync(ct);
        return NoContent();
    }
}

public class CreateDeviceRequest
{
    /// <summary>
    /// Preview only. The server issues and stores the real number (<c>AYSAD-nnn</c>) on
    /// create and never changes it afterwards, so this value is ignored by the API.
    /// </summary>
    public string? DeviceId { get; set; }
    [Required] public string DisplayName { get; set; } = "";
    public string? MacAddress { get; set; }
    [Required] public Guid CenterId { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }
    public int PhaseCount { get; set; } = 3;

    /// <summary>Board type chosen at creation; required so updates can never target a guess.</summary>
    public Guid? BoardTypeId { get; set; }
}

public class BulkApiKeyRequest
{
    /// <summary>When true (default) only devices without a key are provisioned.</summary>
    public bool OnlyMissing { get; set; } = true;

    /// <summary>Optional explicit device list; empty means every active device in scope.</summary>
    public List<Guid>? DeviceIds { get; set; }
}
