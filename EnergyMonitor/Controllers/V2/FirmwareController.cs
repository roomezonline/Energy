using System.Security.Cryptography;
using EnergyMonitor.Data;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// Firmware control plane. A release is uploaded once and then "activated"; activating
/// sets the target version that update buttons use and refreshes the legacy boot-check
/// files, so even a meter that reboots before receiving a command finds the same image.
///
/// Update jobs are delivered through the ingest publish response (the meters have no
/// inbound port). Every device row reports its version on each publish, so the fleet view
/// is always the truth from the hardware, not a guess made here.
/// </summary>
[Authorize(Policy = PermissionCodes.FirmwareView)]
[ApiController]
[Route("api/v2/firmware")]
public class FirmwareController : ControllerBase
{
    /// <summary>ESP32 application images are a few hundred KB; 8 MB is a generous guard.</summary>
    private const long MaxImageBytes = 8 * 1024 * 1024;

    private readonly AppDbContext _db;
    private readonly ICenterAccess _access;
    private readonly ICurrentUserService _currentUser;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<FirmwareController> _log;

    public FirmwareController(
        AppDbContext db,
        ICenterAccess access,
        ICurrentUserService currentUser,
        IWebHostEnvironment env,
        ILogger<FirmwareController> log)
    {
        _db = db;
        _access = access;
        _currentUser = currentUser;
        _env = env;
        _log = log;
    }

    // -------------------------------------------------------------------------------
    //  Fleet overview
    // -------------------------------------------------------------------------------

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var allowed = await _access.AllowedCenterIdsAsync(ct);

        // Board types are the source of truth for channels. The old hard-coded list is gone:
        // a board the SuperAdmin adds appears here on the next refresh with no deploy.
        var boards = await _db.BoardTypes.AsNoTracking()
            .OrderBy(b => b.SortOrder).ThenBy(b => b.Name)
            .ToListAsync(ct);
        var boardById = boards.ToDictionary(b => b.Id);
        var boardByCode = boards.ToDictionary(b => b.Code, StringComparer.OrdinalIgnoreCase);
        var boardByTag = boards
            .GroupBy(b => b.HardwareTag, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var activeByBoard = await _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.IsActive)
            .ToListAsync(ct);
        var active = activeByBoard
            .GroupBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt).First(),
                StringComparer.OrdinalIgnoreCase);

        var devices = await _db.Devices.AsNoTracking().ToListAsync(ct);
        if (allowed is not null) devices = devices.Where(d => allowed.Contains(d.CenterId)).ToList();

        var centers = await _db.Centers.AsNoTracking()
            .Select(c => new { c.Id, c.Name })
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var releases = await _db.FirmwareReleases.AsNoTracking()
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        // Open jobs are needed per device; history is bounded so the payload stays small.
        var openJobs = await _db.FirmwareUpdateJobs.AsNoTracking()
            .Where(j => j.Status == FirmwareUpdateStatus.Pending ||
                        j.Status == FirmwareUpdateStatus.Delivered ||
                        j.Status == FirmwareUpdateStatus.Rebooting)
            .ToListAsync(ct);

        var history = await _db.FirmwareUpdateJobs.AsNoTracking()
            .OrderByDescending(j => j.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        if (allowed is not null)
            history = history.Where(j => allowed.Contains(j.CenterId)).ToList();

        var openByDevice = openJobs
            .GroupBy(j => j.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(j => j.CreatedAt).First(), StringComparer.OrdinalIgnoreCase);

        var deviceRows = devices
            .OrderBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(d =>
            {
                openByDevice.TryGetValue(d.DeviceId, out var job);

                // The assignment wins; the reported tag is the fallback for a device the
                // migration has not reached yet. A disagreement between the two is never
                // auto-corrected - it is shown and blocks the update.
                BoardType? board = null;
                if (d.BoardTypeId is Guid boardId) boardById.TryGetValue(boardId, out board);
                if (board is null && d.HardwareTag is not null)
                    boardByTag.TryGetValue(d.HardwareTag, out board);

                var mismatch = board is not null && d.HardwareTag is not null &&
                               !string.Equals(board.HardwareTag, d.HardwareTag, StringComparison.OrdinalIgnoreCase);

                FirmwareRelease? target = null;
                if (board is not null) active.TryGetValue(board.Code, out target);

                var state = board is null ? "unknown" : FirmwareState(d.FirmwareVersion, target?.Version);

                return new
                {
                    id = d.Id,
                    deviceId = d.DeviceId,
                    displayName = d.DisplayName,
                    centerId = d.CenterId,
                    centerName = centers.GetValueOrDefault(d.CenterId, ""),
                    isActive = d.IsActive,
                    lastSeenAt = d.LastSeenAt,
                    online = d.LastSeenAt is DateTime seen &&
                             DateTime.UtcNow - DateTime.SpecifyKind(seen, DateTimeKind.Utc) < TimeSpan.FromMinutes(5),
                    hardwareTag = d.HardwareTag,
                    boardTypeId = board?.Id,
                    board = board?.Name ?? "نامشخص",
                    model = board?.Code ?? "",
                    boardMismatch = mismatch,
                    firmwareVersion = d.FirmwareVersion,
                    firmwareReportedAt = d.FirmwareReportedAt,
                    firmwareUpdatedAt = d.FirmwareUpdatedAt,
                    state,
                    job = job is null ? null : JobDto(job)
                };
            })
            .ToList();

        var now = DateTime.UtcNow;
        var stats = new
        {
            total = deviceRows.Count,
            upToDate = deviceRows.Count(d => d.state == "current"),
            outdated = deviceRows.Count(d => d.state == "outdated"),
            unknown = deviceRows.Count(d => d.state == "unknown"),
            updating = deviceRows.Count(d => d.job is not null),
            failed7d = history.Count(j => j.Status == FirmwareUpdateStatus.Failed &&
                                           j.CompletedAt is DateTime done && now - done < TimeSpan.FromDays(7))
        };

        // One entry per defined board, including boards with no active release - so the page
        // can say "this board has none" instead of hiding it behind a single shared version.
        var boardRows = boards
            .Select(b => new
            {
                boardTypeId = b.Id,
                model = b.Code,
                board = b.Name,
                hardwareTag = b.HardwareTag,
                versionFile = b.VersionFile,
                stableBin = b.StableBin,
                isActive = b.IsActive,
                active = active.TryGetValue(b.Code, out var rel)
                    ? ReleaseDto(rel, true, b.Name)
                    : null
            })
            .ToList();

        return Ok(new
        {
            // Kept for older clients: the classic board's active release.
            active = active.TryGetValue(FirmwareService.Model, out var classic)
                ? ReleaseDto(classic, true, BoardNameFor(classic, boardById, boardByCode))
                : null,
            boards = boardRows,
            releases = releases.Select(r => ReleaseDto(r, r.IsActive, BoardNameFor(r, boardById, boardByCode))),
            devices = deviceRows,
            jobs = history.Select(JobDto),
            stats,
            serverTime = now
        });
    }

    // -------------------------------------------------------------------------------
    //  Releases
    // -------------------------------------------------------------------------------

    [Authorize(Policy = PermissionCodes.FirmwareManage)]
    [HttpPost("releases")]
    [RequestSizeLimit(MaxImageBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxImageBytes + 1024 * 1024)]
    public async Task<IActionResult> Upload([FromForm] UploadReleaseRequest form, CancellationToken ct)
    {
        var version = FirmwareService.NormalizeVersion(form.Version);
        if (version is null || version.Length == 0)
            return BadRequest(new { error = "نسخه نامعتبر است؛ مثل 8.1 یا 8.1.2 وارد کنید" });

        if (!VersionLooksValid(version))
            return BadRequest(new { error = "نسخه باید با عدد شروع شود (مثال: 8.1)" });

        var file = form.File;
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "فایل فریمور را انتخاب کنید" });

        if (file.Length > MaxImageBytes)
            return BadRequest(new { error = "فایل بزرگ‌تر از حد مجاز (۸ مگابایت) است" });

        // The uploaded name and extension are deliberately ignored: any .bin under any
        // name is accepted. The stored name is chosen by the server, so the operator
        // never has to rename a file or remember a convention.
        byte[] bytes;
        await using (var input = file.OpenReadStream())
        using (var ms = new MemoryStream((int)file.Length))
        {
            await input.CopyToAsync(ms, ct);
            bytes = ms.ToArray();
        }

        // ESP32 firmware images start with 0xE9 (magic + segment count). Catching a wrong
        // file here is far cheaper than bricking a fleet; the meter's own updater would
        // reject it too, but only after downloading it over a metered link.
        if (bytes.Length < 4 || bytes[0] != 0xE9)
            return BadRequest(new { error = "این فایل یک ایمیج معتبر ESP32 نیست (بایت آغازین باید 0xE9 باشد)" });

        // The operator selects the board explicitly. The server then verifies the image
        // really belongs to it: every build embeds its HW_TAG as a plain string literal, so
        // a wrong file is caught here instead of after a full download on a metered link.
        if (form.BoardTypeId is not Guid boardTypeId || boardTypeId == Guid.Empty)
            return BadRequest(new { error = "نوع برد را انتخاب کنید" });

        var board = await _db.BoardTypes.FirstOrDefaultAsync(b => b.Id == boardTypeId, ct);
        if (board is null)
            return BadRequest(new { error = "نوع برد انتخاب‌شده پیدا نشد" });
        if (!board.IsActive)
            return BadRequest(new { error = "این نوع برد غیرفعال است؛ ابتدا آن را در اطلاعات پایه فعال کنید" });

        if (!ContainsAscii(bytes, board.HardwareTag))
            return BadRequest(new
            {
                error = $"این فایل متعلق به برد «{board.Name}» نیست؛ تگ «{board.HardwareTag}» در بایت‌های تصویر پیدا نشد"
            });

        // A generic tag such as "esp32" also appears inside other ESP32 builds. If the image
        // contains a longer, more specific tag of another board (e.g. "d1mini32"), it belongs
        // to that board and must be rejected here.
        var foreignTag = (await _db.BoardTypes.AsNoTracking()
                .Where(b => b.Id != board.Id)
                .Select(b => b.HardwareTag)
                .ToListAsync(ct))
            .Where(t => t.Length > board.HardwareTag.Length)
            .FirstOrDefault(t => ContainsAscii(bytes, t));
        if (foreignTag is not null)
            return BadRequest(new
            {
                error = $"این فایل به برد دیگری تعلق دارد (تگ «{foreignTag}» در تصویر پیدا شد)، نه به «{board.Name}»"
            });

        // One folder per version, one file per board code inside it. The code is unique, so
        // two boards can never overwrite each other's image.
        var fileName = board.Code + ".bin";

        if (await _db.FirmwareReleases.AnyAsync(r => r.Model == board.Code && r.Version == version, ct))
            return Conflict(new { error = $"نسخهٔ {version} برای برد «{board.Name}» قبلاً بارگذاری شده است" });

        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var dir = ReleaseDirectory(version);
        Directory.CreateDirectory(dir);

        var absolute = Path.Combine(dir, fileName);
        await System.IO.File.WriteAllBytesAsync(absolute, bytes, ct);

        var release = new FirmwareRelease
        {
            Version = version,
            BoardTypeId = board.Id,
            Model = board.Code,
            FileName = fileName,
            // One shared public folder (the firmware's OTA_UPDATE_URL is fixed); only the
            // file names vary per board.
            FilePath = $"/firmware/{FirmwareService.Model}/{version}/{fileName}",
            SizeBytes = bytes.Length,
            Sha256 = sha,
            ReleaseNotes = string.IsNullOrWhiteSpace(form.Notes) ? null : form.Notes.Trim(),
            CreatedAt = DateTime.UtcNow,
            CreatedBy = _currentUser.Username
        };

        _db.FirmwareReleases.Add(release);
        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Firmware release {Version} ({Model}) uploaded by {User} ({Bytes} bytes, sha {Sha})",
            version, board.Code, _currentUser.Username, release.SizeBytes, sha);

        var warning = (string?)null;
        if (form.Activate)
        {
            // Activation is per board: the image was verified against the selected board's
            // own hardware tag above, so it can only ever land in that board's channel.
            await ActivateAsync(release, ct);
            release.IsActive = true;
            await _db.SaveChangesAsync(ct);
        }

        return Ok(new { release = ReleaseDto(release, release.IsActive, board.Name), warning });
    }

    [Authorize(Policy = PermissionCodes.FirmwareManage)]
    [HttpPost("releases/{id:guid}/activate")]
    public async Task<IActionResult> Activate(Guid id, CancellationToken ct)
    {
        var release = await _db.FirmwareReleases.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (release is null) return NotFound(new { error = "نسخه پیدا نشد" });

        var board = await ResolveReleaseBoardAsync(release, ct);
        if (board is null)
            return Conflict(new { error = "نوع برد این نسخه پیدا نشد؛ ابتدا نوع برد را در اطلاعات پایه تعریف کنید" });

        await ActivateAsync(release, ct);
        release.IsActive = true;
        release.ActivatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Firmware {Version} ({Model}) activated by {User}; channel {VersionFile} refreshed",
            release.Version, release.Model, _currentUser.Username, board.VersionFile);

        return Ok(ReleaseDto(release, true, board.Name));
    }

    [Authorize(Policy = PermissionCodes.FirmwareManage)]
    [HttpDelete("releases/{id:guid}")]
    public async Task<IActionResult> DeleteRelease(Guid id, CancellationToken ct)
    {
        var release = await _db.FirmwareReleases.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (release is null) return NotFound(new { error = "نسخه پیدا نشد" });
        if (release.IsActive) return Conflict(new { error = "نسخهٔ فعال را نمی‌توان حذف کرد؛ ابتدا نسخهٔ دیگری را فعال کنید" });

        if (await _db.FirmwareUpdateJobs.AnyAsync(j => j.ReleaseId == id &&
                (j.Status == FirmwareUpdateStatus.Pending ||
                 j.Status == FirmwareUpdateStatus.Delivered ||
                 j.Status == FirmwareUpdateStatus.Rebooting), ct))
            return Conflict(new { error = "این نسخه هنوز در صف به‌روزرسانی برخی دستگاه‌هاست" });

        _db.FirmwareReleases.Remove(release);
        await _db.SaveChangesAsync(ct);

        try
        {
            // Remove only this release's own image: the folder is shared by the other
            // board type's release of the same version, and deleting the directory would
            // take that file with it.
            var dir = ReleaseDirectory(release.Version);
            var file = Path.Combine(dir, release.FileName);
            if (System.IO.File.Exists(file)) System.IO.File.Delete(file);
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Firmware release {Version} row deleted but its file could not be removed", release.Version);
        }

        return Ok(new { ok = true });
    }

    // -------------------------------------------------------------------------------
    //  Update jobs
    // -------------------------------------------------------------------------------

    [Authorize(Policy = PermissionCodes.FirmwareDeploy)]
    [HttpPost("devices/{deviceGuid:guid}/update")]
    public async Task<IActionResult> UpdateDevice(Guid deviceGuid, [FromBody] UpdateDeviceRequest? request, CancellationToken ct)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceGuid, ct);
        if (device is null) return NotFound(new { error = "دستگاه پیدا نشد" });
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();

        var board = await ResolveDeviceBoardAsync(device, ct);
        if (board is null)
            return Conflict(new { error = "نوع برد این دستگاه مشخص نیست؛ ابتدا در فرم ویرایش دستگاه نوع برد را انتخاب کنید" });

        // A meter whose reported tag disagrees with its assigned board is never updated: the
        // image would be downloaded and then rejected by the hardware's own HW_TAG check.
        if (device.HardwareTag is not null &&
            !string.Equals(device.HardwareTag, board.HardwareTag, StringComparison.OrdinalIgnoreCase))
            return Conflict(new
            {
                error = $"تگ گزارش‌شدهٔ دستگاه «{device.HardwareTag}» با برد انتخابی «{board.Name}» سازگار نیست؛ ابتدا نوع برد دستگاه را اصلاح کنید"
            });

        var release = request?.ReleaseId is Guid releaseId
            ? await _db.FirmwareReleases.FirstOrDefaultAsync(r => r.Id == releaseId, ct)
            : await ActiveReleaseAsync(board.Code, ct);

        if (release is null)
            return BadRequest(new { error = $"هیچ نسخهٔ فعالی برای برد «{board.Name}» وجود ندارد؛ ابتدا یک نسخه بارگذاری و فعال کنید" });

        // A release may only be pushed to a device of its own board. The device would reject
        // the image anyway (HW_TAG), but that failure would only surface after a full download.
        if (!string.Equals(release.Model, board.Code, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { error = $"این نسخه برای برد «{board.Name}» نیست و روی این دستگاه قابل نصب نیست" });

        if (!device.IsActive)
            return Conflict(new { error = "دستگاه غیرفعال است" });

        if (request?.Force != true && FirmwareService.SameVersion(device.FirmwareVersion, release.Version))
            return Conflict(new { error = $"دستگاه از قبل روی نسخهٔ {release.Version} است" });

        await CancelOpenJobsAsync(device.DeviceId, "جایگزین با درخواست جدید", ct);

        var job = new FirmwareUpdateJob
        {
            DeviceGuid = device.Id,
            DeviceId = device.DeviceId,
            CenterId = device.CenterId,
            ReleaseId = release.Id,
            FromVersion = device.FirmwareVersion ?? "",
            TargetVersion = release.Version,
            Status = FirmwareUpdateStatus.Pending,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = _currentUser.Username
        };
        _db.FirmwareUpdateJobs.Add(job);
        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Firmware {Target} queued for {Device} by {User} (was {From})",
            release.Version, device.DeviceId, _currentUser.Username, job.FromVersion);

        return Ok(JobDto(job));
    }

    [Authorize(Policy = PermissionCodes.FirmwareDeploy)]
    [HttpPost("devices/{deviceGuid:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid deviceGuid, CancellationToken ct)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceGuid, ct);
        if (device is null) return NotFound(new { error = "دستگاه پیدا نشد" });
        if (!await _access.CanAccessCenterAsync(device.CenterId, ct)) return Forbid();

        var cancelled = await CancelOpenJobsAsync(device.DeviceId, "لغو توسط کاربر", ct);
        return Ok(new { ok = true, cancelled });
    }

    /// <summary>
    /// Queues the active release for every outdated device in scope (optionally one centre
    /// or an explicit list). Devices already on the target are skipped unless forced.
    /// </summary>
    [Authorize(Policy = PermissionCodes.FirmwareDeploy)]
    [HttpPost("bulk")]
    public async Task<IActionResult> BulkUpdate([FromBody] BulkUpdateRequest? request, CancellationToken ct)
    {
        var activeByBoard = await _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.IsActive)
            .ToListAsync(ct);
        var active = activeByBoard
            .GroupBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt).First(),
                StringComparer.OrdinalIgnoreCase);

        if (active.Count == 0)
            return BadRequest(new { error = "هیچ نسخهٔ فعالی برای به‌روزرسانی وجود ندارد" });

        var boards = await _db.BoardTypes.AsNoTracking().ToListAsync(ct);
        var boardById = boards.ToDictionary(b => b.Id);
        var boardByTag = boards
            .GroupBy(b => b.HardwareTag, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        if (request?.BoardTypeId is Guid onlyBoard && !boardById.ContainsKey(onlyBoard))
            return BadRequest(new { error = "نوع برد انتخاب‌شده پیدا نشد" });

        var allowed = await _access.AllowedCenterIdsAsync(ct);
        var devices = await _db.Devices.Where(d => d.IsActive).ToListAsync(ct);

        if (allowed is not null) devices = devices.Where(d => allowed.Contains(d.CenterId)).ToList();
        if (request?.CenterId is Guid centerId)
        {
            if (allowed is not null && !allowed.Contains(centerId)) return Forbid();
            devices = devices.Where(d => d.CenterId == centerId).ToList();
        }
        if (request?.DeviceGuids is { Count: > 0 } ids)
            devices = devices.Where(d => ids.Contains(d.Id)).ToList();

        // Each device is compared against the active release of its own board, so a mixed
        // fleet is updated correctly instead of pushing one board's image to another.
        // Devices with no board, a mismatched tag, or no active release are counted, not
        // queued - the fleet view shows the same reasons.
        var targets = new List<(DeviceInfo Device, FirmwareRelease Release)>();
        var skipped = 0;
        var noRelease = 0;
        var noBoard = 0;
        var mismatch = 0;

        foreach (var device in devices.OrderBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase))
        {
            BoardType? board = null;
            if (device.BoardTypeId is Guid boardId) boardById.TryGetValue(boardId, out board);
            if (board is null && device.HardwareTag is not null)
                boardByTag.TryGetValue(device.HardwareTag, out board);

            if (request?.BoardTypeId is Guid filter && board?.Id != filter) continue;

            if (board is null)
            {
                noBoard++;
                continue;
            }

            if (device.HardwareTag is not null &&
                !string.Equals(device.HardwareTag, board.HardwareTag, StringComparison.OrdinalIgnoreCase))
            {
                mismatch++;
                continue;
            }

            if (!active.TryGetValue(board.Code, out var release))
            {
                noRelease++;
                continue;
            }

            if (request?.Force != true && FirmwareService.SameVersion(device.FirmwareVersion, release.Version))
            {
                skipped++;
                continue;
            }

            targets.Add((device, release));
        }

        if (targets.Count == 0)
        {
            var parts = new List<string>();
            if (noRelease > 0) parts.Add($"{noRelease} دستگاه برای بردشان نسخهٔ فعال ندارد");
            if (noBoard > 0) parts.Add($"{noBoard} دستگاه نوع برد ندارند");
            if (mismatch > 0) parts.Add($"{mismatch} دستگاه تگ برد ناسازگار دارند");
            var msg = parts.Count > 0
                ? string.Join("؛ ", parts) + "؛ برای بقیه کاری لازم نیست"
                : "همهٔ دستگاه‌های در دسترس روی همین نسخه هستند";
            return Ok(new { queued = 0, skipped, noRelease, noBoard, mismatch, message = msg });
        }
        if (targets.Count > 200)
            return BadRequest(new { error = "حداکثر ۲۰۰ دستگاه در هر درخواست مجاز است" });

        var now = DateTime.UtcNow;
        var queued = 0;
        foreach (var (device, release) in targets)
        {
            var hadOpen = await CancelOpenJobsAsync(device.DeviceId, "جایگزین با به‌روزرسانی گروهی", ct);

            _db.FirmwareUpdateJobs.Add(new FirmwareUpdateJob
            {
                DeviceGuid = device.Id,
                DeviceId = device.DeviceId,
                CenterId = device.CenterId,
                ReleaseId = release.Id,
                FromVersion = device.FirmwareVersion ?? "",
                TargetVersion = release.Version,
                Status = FirmwareUpdateStatus.Pending,
                CreatedAt = now,
                CreatedBy = _currentUser.Username,
                Message = hadOpen > 0 ? "replaced older request" : null
            });
            queued++;
        }

        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Firmware bulk update queued for {Count} device(s) by {User} across {Boards} board(s)",
            queued, _currentUser.Username, targets.Select(t => t.Release.Model).Distinct().Count());

        return Ok(new
        {
            queued,
            skipped,
            noRelease,
            noBoard,
            mismatch,
            target = string.Join(" / ", targets.Select(t => t.Release.Version).Distinct())
        });
    }

    // -------------------------------------------------------------------------------
    //  Helpers
    // -------------------------------------------------------------------------------

    private Task<FirmwareRelease?> ActiveReleaseAsync(string model, CancellationToken ct)
        => _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.Model == model && r.IsActive)
            .OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt)
            .FirstOrDefaultAsync(ct);

    /// <summary>True when the byte array contains the ASCII text (no allocation of a string copy).</summary>
    private static bool ContainsAscii(byte[] data, string text)
        => data.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(text)) >= 0;

    /// <summary>Board of a device: explicit assignment first, reported tag second.</summary>
    private async Task<BoardType?> ResolveDeviceBoardAsync(DeviceInfo device, CancellationToken ct)
    {
        if (device.BoardTypeId is Guid id)
        {
            var assigned = await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
            if (assigned is not null) return assigned;
        }
        var tag = FirmwareService.NormalizeTag(device.HardwareTag);
        return tag is null
            ? null
            : await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.HardwareTag == tag, ct);
    }

    /// <summary>Board of a release: its link first, legacy Model second.</summary>
    private async Task<BoardType?> ResolveReleaseBoardAsync(FirmwareRelease release, CancellationToken ct)
    {
        if (release.BoardTypeId is Guid id)
        {
            var assigned = await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
            if (assigned is not null) return assigned;
        }
        return await _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Code == release.Model, ct);
    }

    /// <summary>Human label for a release's board; falls back to the legacy code.</summary>
    private static string BoardNameFor(
        FirmwareRelease release,
        Dictionary<Guid, BoardType> byId,
        Dictionary<string, BoardType> byCode)
    {
        if (release.BoardTypeId is Guid id && byId.TryGetValue(id, out var board)) return board.Name;
        if (byCode.TryGetValue(release.Model, out var legacy)) return legacy.Name;
        return release.Model;
    }

    private async Task<int> CancelOpenJobsAsync(string deviceId, string reason, CancellationToken ct)
    {
        var open = await _db.FirmwareUpdateJobs
            .Where(j => j.DeviceId == deviceId &&
                        (j.Status == FirmwareUpdateStatus.Pending ||
                         j.Status == FirmwareUpdateStatus.Delivered ||
                         j.Status == FirmwareUpdateStatus.Rebooting))
            .ToListAsync(ct);

        foreach (var job in open)
        {
            job.Status = FirmwareUpdateStatus.Cancelled;
            job.CompletedAt = DateTime.UtcNow;
            job.Message = reason;
        }
        return open.Count;
    }

    /// <summary>
    /// Marks this release as the active one for its own board and refreshes that board's
    /// boot-check files: its version marker, its stable .bin name, and the .sha256 sidecar.
    /// The sidecar is not optional: boot-check firmware refuses an image it cannot verify, so
    /// leaving it out would silently stop every OTA. Other boards' channels are untouched.
    /// </summary>
    private async Task ActivateAsync(FirmwareRelease release, CancellationToken ct)
    {
        var board = await ResolveReleaseBoardAsync(release, ct)
            ?? throw new InvalidOperationException("نوع برد این نسخه پیدا نشد؛ ابتدا نوع برد را در اطلاعات پایه تعریف کنید");

        // Keep the legacy key and the new link in sync so old readers and new readers agree.
        release.BoardTypeId ??= board.Id;
        release.Model = board.Code;

        var others = await _db.FirmwareReleases
            .Where(r => r.Model == board.Code && r.IsActive && r.Id != release.Id)
            .ToListAsync(ct);
        foreach (var other in others) other.IsActive = false;

        release.ActivatedAt ??= DateTime.UtcNow;

        var source = Path.Combine(ReleaseDirectory(release.Version), release.FileName);
        if (!System.IO.File.Exists(source))
            throw new FileNotFoundException("فایل این نسخه روی سرور موجود نیست", source);

        var channelDir = Path.Combine(WebRoot(), "firmware", FirmwareService.Model);
        Directory.CreateDirectory(channelDir);
        var stableBin = Path.Combine(channelDir, board.StableBin);
        System.IO.File.Copy(source, stableBin, overwrite: true);
        await System.IO.File.WriteAllTextAsync(Path.Combine(channelDir, board.VersionFile), release.Version, ct);

        // Re-hash the bytes actually written: the stored digest was computed at upload time,
        // and the two must agree for the device to accept the download.
        var writtenHash = Convert.ToHexString(SHA256.HashData(await System.IO.File.ReadAllBytesAsync(stableBin, ct)))
            .ToLowerInvariant();
        if (!string.Equals(writtenHash, release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogError(
                "Firmware {Version}: copied image hash {Actual} does not match the recorded {Expected}",
                release.Version, writtenHash, release.Sha256);
            throw new InvalidOperationException("هش تصویر کپی‌شده با هش ثبت‌شده تفاوت دارد");
        }
        await System.IO.File.WriteAllTextAsync(stableBin + ".sha256", writtenHash + "\n", ct);
    }

    private string WebRoot()
    {
        var root = _env.WebRootPath;
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(_env.ContentRootPath, "wwwroot");
        return root;
    }

    private string ReleaseDirectory(string version)
        => Path.Combine(WebRoot(), "firmware", FirmwareService.Model, version);

    private static bool VersionLooksValid(string version)
        => version.Length > 0 && char.IsDigit(version[0]);

    private static string FirmwareState(string? current, string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "unknown";
        if (string.IsNullOrWhiteSpace(current)) return "unknown";
        return FirmwareService.SameVersion(current, target) ? "current" : "outdated";
    }

    private static object ReleaseDto(FirmwareRelease r, bool isActive, string? boardName = null) => new
    {
        id = r.Id,
        version = r.Version,
        boardTypeId = r.BoardTypeId,
        model = r.Model,
        board = string.IsNullOrWhiteSpace(boardName) ? r.Model : boardName,
        fileName = r.FileName,
        filePath = r.FilePath,
        sizeBytes = r.SizeBytes,
        sha256 = r.Sha256,
        notes = r.ReleaseNotes,
        isActive,
        createdAt = r.CreatedAt,
        createdBy = r.CreatedBy,
        activatedAt = r.ActivatedAt
    };

    private static object JobDto(FirmwareUpdateJob j) => new
    {
        id = j.Id,
        deviceGuid = j.DeviceGuid,
        deviceId = j.DeviceId,
        centerId = j.CenterId,
        fromVersion = j.FromVersion,
        targetVersion = j.TargetVersion,
        status = j.Status.ToString(),
        createdAt = j.CreatedAt,
        createdBy = j.CreatedBy,
        deliveredAt = j.DeliveredAt,
        completedAt = j.CompletedAt,
        lastReportAt = j.LastReportAt,
        attempts = j.Attempts,
        error = j.Error,
        message = j.Message
    };
}

public class UploadReleaseRequest
{
    public IFormFile? File { get; set; }
    public string? Version { get; set; }
    public string? Notes { get; set; }
    public bool Activate { get; set; }
    /// <summary>Board this image belongs to. Required: the server verifies the tag in the bytes.</summary>
    public Guid? BoardTypeId { get; set; }
}

public class UpdateDeviceRequest
{
    public Guid? ReleaseId { get; set; }
    public bool Force { get; set; }
}

public class BulkUpdateRequest
{
    public Guid? CenterId { get; set; }
    public List<Guid>? DeviceGuids { get; set; }
    public bool Force { get; set; }
    /// <summary>Optional: restrict the batch to one board type.</summary>
    public Guid? BoardTypeId { get; set; }
}
