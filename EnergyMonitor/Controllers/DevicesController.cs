using System.ComponentModel.DataAnnotations;
using EnergyMonitor.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers;

[Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin,Operator,Viewer")]
[ApiController]
[Route("api/devices")]
public class DevicesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ILogger<DevicesController> _log;

    public DevicesController(AppDbContext db, ILogger<DevicesController> log)
    {
        _db = db;
        _log = log;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var devices = await _db.Devices
            .OrderByDescending(d => d.LastSeenAt)
            .Select(d => new
            {
                d.Id,
                d.DeviceId,
                d.DisplayName,
                d.MacAddress,
                d.CenterId,
                d.IsActive,
                d.Location,
                d.LastSeenAt,
                d.PhaseCount,
                d.CreatedAt
            })
            .ToListAsync();
        return Ok(devices);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device is null) return NotFound();
        return Ok(device);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] DeviceCreateDto dto)
    {
        if (await _db.Devices.AnyAsync(d => d.DeviceId == dto.DeviceId))
            return Conflict(new { error = "DeviceId already exists" });

        if (!await _db.Centers.AnyAsync(c => c.Id == dto.CenterId))
            return BadRequest(new { error = "???? ???? ??? ???? ?????. ????? ?? ???? ??? ????." });

        if (dto.DeviceGroupId.HasValue && !await _db.DeviceGroups.AnyAsync(g => g.Id == dto.DeviceGroupId.Value))
            return BadRequest(new { error = "گروه دستگاه یافت نشد" });

        var device = new DeviceInfo
        {
            DeviceId = dto.DeviceId,
            DisplayName = dto.DisplayName,
            MacAddress = dto.MacAddress,
            CenterId = dto.CenterId,
            DeviceGroupId = dto.DeviceGroupId,
            IsActive = dto.IsActive,
            Location = dto.Location,
            PhaseCount = dto.PhaseCount
        };

        _db.Devices.Add(device);
        await _db.SaveChangesAsync();

        return CreatedAtAction(nameof(GetById), new { id = device.Id }, device);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] DeviceCreateDto dto)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device is null) return NotFound();

        if (await _db.Devices.AnyAsync(d => d.DeviceId == dto.DeviceId && d.Id != id))
            return Conflict(new { error = "DeviceId already exists" });

        if (dto.DeviceGroupId.HasValue && !await _db.DeviceGroups.AnyAsync(g => g.Id == dto.DeviceGroupId.Value))
            return BadRequest(new { error = "گروه دستگاه یافت نشد" });

        device.DeviceId = dto.DeviceId;
        device.DisplayName = dto.DisplayName;
        device.MacAddress = dto.MacAddress;
        device.CenterId = dto.CenterId;
        device.DeviceGroupId = dto.DeviceGroupId;
        device.IsActive = dto.IsActive;
        device.Location = dto.Location;
        device.PhaseCount = dto.PhaseCount;

        await _db.SaveChangesAsync();
        return Ok(device);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device is null) return NotFound();

        if (await _db.EnergySnapshots.AnyAsync(s => s.DeviceId == device.DeviceId))
            return Conflict(new { error = "??? ?????? ????? ???? ???. ????? ??????? ?? ??? ????." });
        if (await _db.EnergyConsumptions.AnyAsync(c => c.DeviceId == device.DeviceId))
            return Conflict(new { error = "??? ?????? ????? ???? ???? ???. ????? ??????? ?? ??? ????." });

        _db.Devices.Remove(device);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // One-shot "reset data" — deletes this device's consumption data, peak data,
    // snapshots and (center-level) invoices, then arms ResetPending so the next
    // publish tells the Arduino to reset its own tracker once. Device settings are
    // untouched.
    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/reset-data")]
    public async Task<IActionResult> ResetData(Guid id, CancellationToken ct)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        var deviceId = device.DeviceId;
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            // Invoices are per-center — remove the ones aggregating this device's consumption
            var invoiceIds = await _db.Invoices
                .Where(i => i.CenterId == device.CenterId)
                .Select(i => i.Id)
                .ToListAsync(ct);
            var invoiceDetails = 0;
            if (invoiceIds.Count > 0)
            {
                invoiceDetails = await _db.InvoiceDetails
                    .Where(d => invoiceIds.Contains(d.InvoiceId))
                    .ExecuteDeleteAsync(ct);
                await _db.Invoices.Where(i => invoiceIds.Contains(i.Id)).ExecuteDeleteAsync(ct);
            }

            var consumptions = await _db.EnergyConsumptions
                .Where(c => c.DeviceId == deviceId)
                .ExecuteDeleteAsync(ct);
            var snapshots = await _db.EnergySnapshots
                .Where(s => s.DeviceId == deviceId)
                .ExecuteDeleteAsync(ct);

            device.ResetPending = true;
            device.ResetRequestedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            await tx.CommitAsync(ct);

            _log.LogInformation(
                "Data reset requested for {DeviceId}: {C} consumptions, {S} snapshots, {I} invoices (with {D} details) deleted",
                deviceId, consumptions, snapshots, invoiceIds.Count, invoiceDetails);

            return Ok(new { ok = true, deviceId, consumptions, snapshots, invoices = invoiceIds.Count });
        });
    }
}

public class DeviceCreateDto
{
    [Required(ErrorMessage = "DeviceId الزامی است")]
    public string DeviceId { get; set; } = string.Empty;
    [Required]
    public string DisplayName { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    [Required]
    public Guid CenterId { get; set; }
    public Guid? DeviceGroupId { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Location { get; set; }
    [Range(1, 3, ErrorMessage = "تعداد فاز باید ۱ یا ۳ باشد")]
    public int PhaseCount { get; set; } = 3;
}
