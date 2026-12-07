using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using EnergyMonitor.Data;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// Board types ("اطلاعات پایه"). A SuperAdmin defines each board once; device creation
/// picks one, and every firmware release is bound to one. This replaces the two
/// hard-coded channels that used to live in <c>FirmwareService</c>.
///
/// <para>
/// The three OTA names on a board (<see cref="BoardType.HardwareTag"/>,
/// <see cref="BoardType.VersionFile"/>, <see cref="BoardType.StableBin"/>) are a contract
/// with the firmware: the sketch compiles them as <c>HW_TAG</c>, <c>OTA_VERSION_URL</c> and
/// <c>OTA_FIRMWARE_FILENAME</c>. The panel validates the tag against the uploaded image and
/// refuses a mismatch, so a wrong file cannot be pushed to the fleet.
/// </para>
/// </summary>
[Authorize]
[ApiController]
[Route("api/v2/board-types")]
public class BoardTypesController : ControllerBase
{
    private static readonly Regex CodePattern = new("^[a-z0-9_]{2,60}$", RegexOptions.Compiled);
    private static readonly Regex TagPattern = new("^[A-Za-z0-9._-]{2,32}$", RegexOptions.Compiled);
    private static readonly Regex FilePattern = new("^[A-Za-z0-9._-]{2,128}$", RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public BoardTypesController(AppDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    [Authorize(Policy = PermissionCodes.DeviceView)]
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var boards = await _db.BoardTypes.AsNoTracking()
            .OrderBy(b => b.SortOrder).ThenBy(b => b.Name)
            .ToListAsync(ct);

        // Fleet size is modest (thousands); grouping in memory keeps the query portable.
        var assigned = await _db.Devices.AsNoTracking()
            .Where(d => d.BoardTypeId != null)
            .Select(d => d.BoardTypeId!.Value)
            .ToListAsync(ct);
        var deviceCounts = assigned.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

        var active = await _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.IsActive)
            .ToListAsync(ct);
        var activeByCode = active
            .GroupBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt).First(),
                StringComparer.OrdinalIgnoreCase);

        return Ok(boards.Select(b => ToDto(
            b,
            deviceCounts.GetValueOrDefault(b.Id),
            activeByCode.GetValueOrDefault(b.Code)?.Version)));
    }

    [Authorize(Policy = PermissionCodes.DeviceView)]
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var board = await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
        if (board is null) return NotFound(new { error = "نوع برد پیدا نشد" });

        var deviceCount = await _db.Devices.CountAsync(d => d.BoardTypeId == id, ct);
        var active = await _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.Model == board.Code && r.IsActive)
            .OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return Ok(ToDto(board, deviceCount, active?.Version));
    }

    [Authorize(Policy = PermissionCodes.BoardTypeManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] BoardTypeDto dto, CancellationToken ct)
    {
        var error = await ValidateAsync(dto, null, ct);
        if (error is not null) return BadRequest(new { error });

        var board = new BoardType
        {
            Code = dto.Code.Trim(),
            Name = dto.Name.Trim(),
            HardwareTag = dto.HardwareTag.Trim(),
            VersionFile = dto.VersionFile.Trim(),
            StableBin = dto.StableBin.Trim(),
            DefaultPhaseCount = dto.DefaultPhaseCount,
            IsActive = dto.IsActive,
            SortOrder = dto.SortOrder,
            Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim(),
            CreatedAt = DateTime.UtcNow,
            CreatedBy = _currentUser.Username
        };

        _db.BoardTypes.Add(board);
        await _db.SaveChangesAsync(ct);

        return CreatedAtAction(nameof(Get), new { id = board.Id }, ToDto(board, 0, null));
    }

    [Authorize(Policy = PermissionCodes.BoardTypeManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] BoardTypeDto dto, CancellationToken ct)
    {
        var board = await _db.BoardTypes.FirstOrDefaultAsync(b => b.Id == id, ct);
        if (board is null) return NotFound(new { error = "نوع برد پیدا نشد" });

        // Code is the join key to FirmwareRelease.Model and to the stored file names; changing
        // it would orphan every release and every device that points at this board.
        if (!string.Equals(dto.Code?.Trim(), board.Code, StringComparison.Ordinal))
            return BadRequest(new { error = "کد برد پس از ایجاد قابل تغییر نیست" });

        var error = await ValidateAsync(dto, id, ct);
        if (error is not null) return BadRequest(new { error });

        var channelChanged =
            !string.Equals(dto.VersionFile.Trim(), board.VersionFile, StringComparison.Ordinal) ||
            !string.Equals(dto.StableBin.Trim(), board.StableBin, StringComparison.Ordinal);

        if (channelChanged)
        {
            var hasActive = await _db.FirmwareReleases
                .AnyAsync(r => r.Model == board.Code && r.IsActive, ct);
            if (hasActive && !dto.ConfirmChannelChange)
                return Conflict(new
                {
                    error = "این برد نسخهٔ فعال دارد؛ تغییر نام فایل‌های OTA مسیر به‌روزرسانی را عوض می‌کند. برای ادامه تأیید کنید."
                });
        }

        board.Name = dto.Name.Trim();
        board.HardwareTag = dto.HardwareTag.Trim();
        board.VersionFile = dto.VersionFile.Trim();
        board.StableBin = dto.StableBin.Trim();
        board.DefaultPhaseCount = dto.DefaultPhaseCount;
        board.IsActive = dto.IsActive;
        board.SortOrder = dto.SortOrder;
        board.Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim();

        await _db.SaveChangesAsync(ct);

        var deviceCount = await _db.Devices.CountAsync(d => d.BoardTypeId == id, ct);
        var active = await _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.Model == board.Code && r.IsActive)
            .OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return Ok(ToDto(board, deviceCount, active?.Version));
    }

    [Authorize(Policy = PermissionCodes.BoardTypeManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var board = await _db.BoardTypes.FirstOrDefaultAsync(b => b.Id == id, ct);
        if (board is null) return NotFound(new { error = "نوع برد پیدا نشد" });

        if (await _db.Devices.AnyAsync(d => d.BoardTypeId == id, ct))
            return Conflict(new { error = "این برد به یک یا چند دستگاه متصل است؛ ابتدا نوع برد آن دستگاه‌ها را تغییر دهید" });

        if (await _db.FirmwareReleases.AnyAsync(r => r.BoardTypeId == id || r.Model == board.Code, ct))
            return Conflict(new { error = "برای این برد نسخهٔ فریمور ثبت شده است؛ ابتدا نسخه‌ها را حذف کنید" });

        _db.BoardTypes.Remove(board);
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true });
    }

    /// <summary>Shared validation. Returns a Persian message or null when the DTO is valid.</summary>
    private async Task<string?> ValidateAsync(BoardTypeDto dto, Guid? selfId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            return "نام برد را وارد کنید";
        if (dto.Name.Trim().Length > 120)
            return "نام برد حداکثر ۱۲۰ کاراکتر است";

        var code = dto.Code?.Trim() ?? "";
        if (!CodePattern.IsMatch(code))
            return "کد برد باید ۲ تا ۶۰ کاراکتر و فقط شامل حروف کوچک انگلیسی، رقم و زیرخط باشد (مثل energy_monitor_d1)";

        var tag = dto.HardwareTag?.Trim() ?? "";
        if (!TagPattern.IsMatch(tag))
            return "تگ سخت‌افزاری باید ۲ تا ۳۲ کاراکتر و فقط شامل حروف، رقم، نقطه، خط تیره و زیرخط باشد (مثل d1mini32)";

        var versionFile = dto.VersionFile?.Trim() ?? "";
        if (!FilePattern.IsMatch(versionFile))
            return "نام فایل نسخه معتبر نیست (مثل version_d1.txt)";

        var stableBin = dto.StableBin?.Trim() ?? "";
        if (!FilePattern.IsMatch(stableBin) || !stableBin.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            return "نام فایل پایدار باید با .bin تمام شود (مثل energy_monitor_d1.ino.bin)";

        if (dto.DefaultPhaseCount is not (1 or 3))
            return "تعداد فاز پیش‌فرض باید ۱ یا ۳ باشد";

        var codeTaken = await _db.BoardTypes.AnyAsync(b => b.Code == code && b.Id != selfId, ct);
        if (codeTaken) return "این کد برد قبلاً استفاده شده است";

        var tagTaken = await _db.BoardTypes.AnyAsync(b => b.HardwareTag == tag && b.Id != selfId, ct);
        if (tagTaken) return "این تگ سخت‌افزاری قبلاً برای برد دیگری ثبت شده است";

        var versionTaken = await _db.BoardTypes
            .AnyAsync(b => b.VersionFile == versionFile && b.Id != selfId, ct);
        if (versionTaken) return "این نام فایل نسخه قبلاً برای برد دیگری استفاده شده است";

        var binTaken = await _db.BoardTypes
            .AnyAsync(b => b.StableBin == stableBin && b.Id != selfId, ct);
        if (binTaken) return "این نام فایل پایدار قبلاً برای برد دیگری استفاده شده است";

        return null;
    }

    private static object ToDto(BoardType b, int deviceCount, string? activeVersion) => new
    {
        id = b.Id,
        code = b.Code,
        name = b.Name,
        hardwareTag = b.HardwareTag,
        versionFile = b.VersionFile,
        stableBin = b.StableBin,
        defaultPhaseCount = b.DefaultPhaseCount,
        isActive = b.IsActive,
        sortOrder = b.SortOrder,
        notes = b.Notes,
        createdAt = b.CreatedAt,
        createdBy = b.CreatedBy,
        deviceCount,
        activeVersion
    };
}

public class BoardTypeDto
{
    [Required] public string Code { get; set; } = "";
    [Required] public string Name { get; set; } = "";
    [Required] public string HardwareTag { get; set; } = "";
    [Required] public string VersionFile { get; set; } = "";
    [Required] public string StableBin { get; set; } = "";
    public int DefaultPhaseCount { get; set; } = 3;
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public string? Notes { get; set; }

    /// <summary>Required when the board already has an active release and the OTA names change.</summary>
    public bool ConfirmChannelChange { get; set; }
}
