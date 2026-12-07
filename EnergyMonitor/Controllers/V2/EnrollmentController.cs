using EnergyMonitor.Data;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// SuperAdmin review of automatically enrolled devices.
///
/// A new meter gets its key on the very first publish (no typing on site), but that key is
/// pending until it is approved here. While pending the device is answered normally yet
/// nothing it sends is stored or billed. This endpoint is the only place that can turn a
/// pending meter into a trusted one.
/// </summary>
[Authorize(Policy = PermissionCodes.EnrollmentApprove)]
[ApiController]
[Route("api/v2/enrollment")]
public class EnrollmentController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly DeviceAuthService _auth;
    private readonly ICurrentUserService _currentUser;

    public EnrollmentController(AppDbContext db, DeviceAuthService auth, ICurrentUserService currentUser)
    {
        _db = db;
        _auth = auth;
        _currentUser = currentUser;
    }

    [HttpGet("requests")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var devices = await _db.Devices.AsNoTracking().ToListAsync(ct);
        var requests = await _db.DeviceEnrollmentRequests.AsNoTracking().ToDictionaryAsync(r => r.DeviceId, ct);
        var centers = await _db.Centers.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var rows = devices
            .Select(d =>
            {
                requests.TryGetValue(d.DeviceId, out var r);
                centers.TryGetValue(d.CenterId, out var centerName);

                var status =
                    r?.Status == EnrollmentStatus.Rejected ? "Rejected"
                    : r?.Status == EnrollmentStatus.Approved || d.ApiKeyApprovedAt is not null ? "Approved"
                    : !string.IsNullOrEmpty(d.ApiKeyHash) ? "Pending"
                    : r is not null ? "Pending"
                    : "LegacyKeyless";

                // The derived key is reproducible from the server secret, so a SuperAdmin
                // may see it before deciding. A manually issued random key cannot be shown.
                string? apiKey = null;
                if (!string.IsNullOrEmpty(d.ApiKeyHash))
                {
                    try
                    {
                        var derived = _auth.DeriveDeviceKey(d.DeviceId);
                        if (DeviceAuthService.HashKey(derived) == d.ApiKeyHash) apiKey = derived;
                    }
                    catch { }
                }

                return new
                {
                    deviceGuid = d.Id,
                    deviceId = d.DeviceId,
                    displayName = d.DisplayName,
                    centerName = centerName ?? "",
                    phaseCount = d.PhaseCount,
                    isActive = d.IsActive,
                    location = d.Location,
                    lastSeenAt = d.LastSeenAt,
                    registeredMac = d.MacAddress,
                    macAddress = r?.MacAddress ?? d.MacAddress,
                    macMismatch = r?.MacMismatch ?? false,
                    lastMacSeen = r?.LastMacSeen,
                    hasApiKey = !string.IsNullOrEmpty(d.ApiKeyHash),
                    keyApproved = d.ApiKeyApprovedAt is not null,
                    keyIssuedAt = r?.KeyIssuedAt ?? d.ApiKeyIssuedAt,
                    keyApprovedAt = d.ApiKeyApprovedAt,
                    // Exchange trace: issued → delivered to the meter → confirmed by a
                    // publish that authenticated with it.
                    keyDeliveredAt = r?.KeyDeliveredAt ?? d.ApiKeyDeliveredAt,
                    keyConfirmedAt = r?.KeyConfirmedAt ?? d.ApiKeyConfirmedAt,
                    keyRefreshPending = d.ApiKeyRefreshAt is not null,
                    lastAuthError = r?.LastAuthError ?? d.ApiKeyLastError,
                    reason = r?.Reason,
                    apiKey,
                    status,
                    requestedAt = r?.RequestedAt,
                    requestedIp = r?.RequestedIp,
                    lastIp = r?.LastIp,
                    publishCount = r?.PublishCount ?? 0,
                    sample = r is null ? null : new
                    {
                        voltageA = r.VoltageA,
                        currentA = r.CurrentA,
                        powerA = r.PowerA,
                        voltageB = r.VoltageB,
                        currentB = r.CurrentB,
                        powerB = r.PowerB,
                        voltageC = r.VoltageC,
                        currentC = r.CurrentC,
                        powerC = r.PowerC,
                        frequency = r.Frequency,
                        temperature = r.Temperature,
                        totalPower = r.TotalPower
                    },
                    reviewedAt = r?.ReviewedAt,
                    reviewedBy = r?.ReviewedBy,
                    reviewNote = r?.ReviewNote
                };
            })
            .OrderBy(x => x.status == "Pending" ? 0 : x.status == "Rejected" ? 1 : x.status == "LegacyKeyless" ? 2 : 3)
            .ThenBy(x => x.deviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Ok(rows);
    }

    /// <summary>Approves the key. Returns it so the installer can also enter it by hand.</summary>
    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, [FromBody] ReviewRequest? body, CancellationToken ct)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });
        if (string.IsNullOrEmpty(device.ApiKeyHash))
            return BadRequest(new { error = "این دستگاه هنوز کلیدی دریافت نکرده است؛ ابتدا باید یک بار منتشر کند" });

        var now = DateTime.UtcNow;
        device.ApiKeyApprovedAt = now;

        var request = await _db.DeviceEnrollmentRequests.FirstOrDefaultAsync(r => r.DeviceId == device.DeviceId, ct);
        if (request is not null)
        {
            // Approval is the human decision that this device number now belongs to the
            // hardware in front of the operator. When the board was replaced (same id, new
            // hardware) the stored MAC is the old board's; leaving it in place would keep
            // flagging every future key exchange as a mismatch. Adopt the MAC the device
            // actually presented, then clear the mismatch.
            var presented = DeviceAuthService.NormalizeMac(request.LastMacSeen);
            if (presented.Length == 0)
                presented = DeviceAuthService.NormalizeMac(request.MacAddress);
            if (presented.Length > 0)
            {
                device.MacAddress = presented;
                request.ExpectedMac = presented;
                request.MacMismatch = false;
            }

            request.Status = EnrollmentStatus.Approved;
            request.ReviewedAt = now;
            request.ReviewedBy = _currentUser.Username;
            request.ReviewNote = body?.Note;
            request.KeyIssuedAt ??= device.ApiKeyIssuedAt ?? now;
            // If the meter never received the key (or NVS lost it), ask the next publish to
            // deliver it again. The device proves itself with its MAC and picks it up.
            if (request.KeyConfirmedAt is null && request.KeyDeliveredAt is null)
                device.ApiKeyRefreshAt = now;
        }
        else if (device.ApiKeyConfirmedAt is null)
        {
            device.ApiKeyRefreshAt = now;
        }

        await _db.SaveChangesAsync(ct);

        // Only a key derived from the server secret can be reproduced. A manually issued
        // random key was shown once and cannot be recovered.
        string? apiKey = null;
        try
        {
            var derived = _auth.DeriveDeviceKey(device.DeviceId);
            if (DeviceAuthService.HashKey(derived) == device.ApiKeyHash)
                apiKey = derived;
        }
        catch (Exception)
        {
            // Enrolment secret not configured: nothing to reproduce.
        }

        return Ok(new
        {
            ok = true,
            deviceId = device.DeviceId,
            approvedAt = now,
            apiKey,
            note = apiKey is null
                ? "کلید این دستگاه قابل بازیابی نیست؛ در صورت نیاز آن را از صفحهٔ دستگاه‌ها بازنشانی کنید."
                : "این کلید از شناسهٔ دستگاه ساخته می‌شود و همیشه قابل بازیابی است."
        });
    }

    /// <summary>
    /// (Re)sends the current key to the meter on its next publish. The device identifies
    /// itself with its MAC; the key lands in its NVS and the next publish confirms it.
    /// </summary>
    [HttpPost("{id:guid}/push-key")]
    public async Task<IActionResult> PushKey(Guid id, CancellationToken ct)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });
        if (string.IsNullOrEmpty(device.ApiKeyHash))
            return BadRequest(new { error = "این دستگاه هنوز کلیدی ندارد" });

        var now = DateTime.UtcNow;
        device.ApiKeyRefreshAt = now;
        device.ApiKeyDeliveredAt = null;

        var request = await _db.DeviceEnrollmentRequests.FirstOrDefaultAsync(r => r.DeviceId == device.DeviceId, ct);
        if (request is not null)
        {
            request.Reason = EnrollmentReason.AdminRefresh;
            request.KeyDeliveredAt = null;
            request.KeyConfirmedAt = null;
        }

        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, deviceId = device.DeviceId, queuedAt = now });
    }

    /// <summary>Rejects (and revokes) the key. The device is refused until the enrolment is reset.</summary>
    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] ReviewRequest? body, CancellationToken ct)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        var now = DateTime.UtcNow;
        device.ApiKeyHash = null;
        device.ApiKeyApprovedAt = null;
        device.ApiKeyRefreshAt = null;
        device.ApiKeyDeliveredAt = null;
        device.ApiKeyConfirmedAt = null;
        device.ApiKeyLastError = null;

        var request = await _db.DeviceEnrollmentRequests.FirstOrDefaultAsync(r => r.DeviceId == device.DeviceId, ct);
        if (request is null)
        {
            request = new DeviceEnrollmentRequest { DeviceId = device.DeviceId, RequestedAt = now };
            _db.DeviceEnrollmentRequests.Add(request);
        }
        request.Status = EnrollmentStatus.Rejected;
        request.ReviewedAt = now;
        request.ReviewedBy = _currentUser.Username;
        request.ReviewNote = body?.Note;
        request.KeyConfirmedAt = null;
        request.KeyDeliveredAt = null;

        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, deviceId = device.DeviceId, status = EnrollmentStatus.Rejected });
    }

    /// <summary>
    /// Clears everything so the device can enrol from scratch (factory reset / replacement).
    /// The device must present its MAC again, and approval is required again.
    /// </summary>
    [HttpPost("{id:guid}/reset")]
    public async Task<IActionResult> Reset(Guid id, CancellationToken ct)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        device.ApiKeyHash = null;
        device.ApiKeyIssuedAt = null;
        device.ApiKeyApprovedAt = null;
        device.ApiKeyRefreshAt = null;
        device.ApiKeyDeliveredAt = null;
        device.ApiKeyConfirmedAt = null;
        device.ApiKeyLastError = null;

        var request = await _db.DeviceEnrollmentRequests.FirstOrDefaultAsync(r => r.DeviceId == device.DeviceId, ct);
        if (request is not null) _db.DeviceEnrollmentRequests.Remove(request);

        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, deviceId = device.DeviceId, status = "Reset" });
    }

    public class ReviewRequest
    {
        public string? Note { get; set; }
    }
}
