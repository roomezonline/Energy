using EnergyMonitor.Data;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Firmware update plumbing shared by ingestion (which delivers the command and records
/// the device's report) and the admin API (which queues and inspects jobs).
///
/// The meter has no inbound port, so the only reliable channel is the publish response:
/// the server attaches a command, the device downloads the image, restarts, and reports
/// its new version on the next publish. Nothing here trusts the device: a job counts as
/// succeeded only when the reported version equals the target version.
/// </summary>
public sealed class FirmwareService
{
    /// <summary>
    /// The classic ESP32 (arduino/energy_monitor) build. Its channel file names are frozen:
    /// the deployed firmware reads <c>version.txt</c> and <c>energy_monitor.ino.bin</c> and
    /// cannot be changed any more. Kept only as the seed/default code - routing is driven by
    /// the <see cref="BoardType"/> rows, never by a hard-coded list.
    /// </summary>
    public const string Model = "energy_monitor";

    /// <summary>Model id of the Wemos D1 mini ESP32 build (arduino/energy_monitor_d1).</summary>
    public const string D1Model = "energy_monitor_d1";

    /// <summary>A pending command younger than this is not re-sent on every publish.</summary>
    private static readonly TimeSpan RedeliverAfter = TimeSpan.FromMinutes(2);

    private static readonly FirmwareUpdateStatus[] OpenStatuses =
    {
        FirmwareUpdateStatus.Pending,
        FirmwareUpdateStatus.Delivered,
        FirmwareUpdateStatus.Rebooting
    };

    private readonly AppDbContext _db;

    public FirmwareService(AppDbContext db) => _db = db;

    // ------------------------------------------------------------------
    //  Board types
    // ------------------------------------------------------------------

    /// <summary>Board types ordered for selectors; inactive ones are hidden when asked.</summary>
    public Task<List<BoardType>> GetBoardTypesAsync(bool activeOnly = false, CancellationToken ct = default)
        => _db.BoardTypes.AsNoTracking()
            .Where(b => !activeOnly || b.IsActive)
            .OrderBy(b => b.SortOrder).ThenBy(b => b.Name)
            .ToListAsync(ct);

    public Task<BoardType?> GetBoardTypeAsync(Guid id, CancellationToken ct = default)
        => _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);

    /// <summary>Board whose hardware tag matches what the firmware reported.</summary>
    public Task<BoardType?> GetBoardTypeByTagAsync(string? hardwareTag, CancellationToken ct = default)
    {
        var tag = NormalizeTag(hardwareTag);
        return tag is null
            ? Task.FromResult<BoardType?>(null)
            : _db.BoardTypes.AsNoTracking().FirstOrDefaultAsync(b => b.HardwareTag == tag, ct);
    }

    /// <summary>
    /// The board a device belongs to: the explicit assignment first, then the tag the
    /// hardware reported. Never falls back to "classic" silently - a caller that gets null
    /// must refuse the operation instead of guessing a channel.
    /// </summary>
    public async Task<BoardType?> ResolveBoardAsync(DeviceInfo device, CancellationToken ct = default)
    {
        if (device.BoardTypeId is Guid id)
        {
            var assigned = await GetBoardTypeAsync(id, ct);
            if (assigned is not null) return assigned;
        }
        return await GetBoardTypeByTagAsync(device.HardwareTag, ct);
    }

    public Task<FirmwareRelease?> GetActiveReleaseAsync(CancellationToken ct = default)
        => GetActiveReleaseAsync(Model, ct);

    /// <summary>Active release of one board's channel (null when that board has none).</summary>
    public Task<FirmwareRelease?> GetActiveReleaseAsync(string model, CancellationToken ct = default)
        => _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.Model == model && r.IsActive)
            .OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt)
            .FirstOrDefaultAsync(ct);

    /// <summary>Every active release, keyed by board model.</summary>
    public async Task<Dictionary<string, FirmwareRelease>> GetActiveReleasesAsync(CancellationToken ct = default)
    {
        var active = await _db.FirmwareReleases.AsNoTracking()
            .Where(r => r.IsActive)
            .ToListAsync(ct);

        return active
            .GroupBy(r => r.Model, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.ActivatedAt ?? r.CreatedAt).First(),
                StringComparer.OrdinalIgnoreCase);
    }

    public Task<FirmwareRelease?> GetReleaseAsync(Guid id, CancellationToken ct = default)
        => _db.FirmwareReleases.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    /// <summary>
    /// Applies what the device said about itself and returns the command that must be
    /// embedded in this publish response (null when there is nothing to send).
    /// The caller owns SaveChanges; this method only mutates tracked entities.
    /// </summary>
    public async Task<FirmwareCommand?> ApplyDeviceReportAsync(
        DeviceInfo device,
        string? reportedVersion,
        string? hardwareTag,
        string? jobId,
        string? status,
        string? error,
        DateTime now,
        CancellationToken ct = default)
    {
        // The board identifies which OTA channel may update this meter. Recorded only when the
        // device actually sends it, so an old classic build never overwrites a known value.
        var tag = NormalizeTag(hardwareTag);
        if (tag is not null && !string.Equals(device.HardwareTag, tag, StringComparison.Ordinal))
            device.HardwareTag = tag;

        // Heal a missing assignment from the hardware's own evidence. A device that already
        // has a board is never switched automatically: a disagreement is surfaced in the
        // firmware page and blocks the update until an admin fixes it.
        if (tag is not null && device.BoardTypeId is null)
        {
            var reportedBoard = await _db.BoardTypes.AsNoTracking()
                .FirstOrDefaultAsync(b => b.HardwareTag == tag, ct);
            if (reportedBoard is not null) device.BoardTypeId = reportedBoard.Id;
        }

        var version = NormalizeVersion(reportedVersion);
        if (version is not null)
        {
            if (!SameVersion(device.FirmwareVersion, version))
            {
                if (!string.IsNullOrWhiteSpace(device.FirmwareVersion))
                    device.FirmwareUpdatedAt = now;
                device.FirmwareVersion = version;
            }
            device.FirmwareReportedAt = now;
        }

        var job = await _db.FirmwareUpdateJobs
            .Where(j => j.DeviceId == device.DeviceId && OpenStatuses.Contains(j.Status))
            .OrderByDescending(j => j.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (job is not null)
        {
            job.LastReportAt = now;
            var reportedThisJob = Guid.TryParse(jobId, out var reportedJobId) && reportedJobId == job.Id;

            if (reportedThisJob && IsFailed(status))
            {
                job.Status = FirmwareUpdateStatus.Failed;
                job.CompletedAt = now;
                job.Error = Truncate(error, 500) ?? "دستگاه اعلام خطا کرد";
                job.Message = "failed on device";
                job = null;
            }
            else
            {
                if (reportedThisJob && IsSuccess(status))
                {
                    job.Status = FirmwareUpdateStatus.Rebooting;
                    job.Message = "image applied, waiting for reboot";
                }

                // The authoritative success signal: the meter is now running the target
                // version. This works even if the "success" report itself was lost.
                if (version is not null && SameVersion(version, job.TargetVersion))
                {
                    job.Status = FirmwareUpdateStatus.Succeeded;
                    job.CompletedAt = now;
                    job.Error = null;
                    job.Message = "new version confirmed";
                    device.FirmwareUpdatedAt ??= now;
                    job = null;
                }
            }

            // A command that was handed out but produced no reaction (the response may be
            // lost on a flaky link, or the image is still downloading) is sent again, but
            // only after a grace period. Repeating it on every 10-second publish would
            // burn the attempt budget in minutes and could interrupt a slow download.
            if (job is not null && job.Status == FirmwareUpdateStatus.Delivered &&
                job.DeliveredAt is DateTime deliveredAt)
            {
                if (now - deliveredAt < RedeliverAfter) return null;
                job.Status = FirmwareUpdateStatus.Pending;
                job.Message = "retrying delivery";
            }
        }

        job ??= await _db.FirmwareUpdateJobs
            .Where(j => j.DeviceId == device.DeviceId && j.Status == FirmwareUpdateStatus.Pending)
            .OrderByDescending(j => j.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (job is null) return null;

        // The device already reported that the image was applied; the next publish after
        // the restart confirms the version. Sending the command again here could
        // interrupt the reboot or re-flash the same image in a loop.
        if (job.Status == FirmwareUpdateStatus.Rebooting) return null;

        if (job.Attempts >= 20)
        {
            job.Status = FirmwareUpdateStatus.Failed;
            job.CompletedAt = now;
            job.Error = "دستگاه فرمان به‌روزرسانی را نپذیرفت؛ اگر نسخهٔ فعلی قدیمی‌تر از 8.1 است، یک‌بار دستگاه را خاموش/روشن کنید تا فایل فعال را از مسیر بوت دریافت کند";
            job.Message = "delivery budget exhausted";
            return null;
        }

        var release = await _db.FirmwareReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == job.ReleaseId, ct);
        if (release is null)
        {
            job.Status = FirmwareUpdateStatus.Failed;
            job.CompletedAt = now;
            job.Error = "فایل نسخهٔ هدف پیدا نشد";
            return null;
        }

        // The device refuses an image without a digest (see ota_updater.h: an unverified
        // flash can brick the board). Fail here with an actionable message instead of
        // sending a command that is guaranteed to be rejected.
        if (string.IsNullOrWhiteSpace(release.Sha256) || release.Sha256.Length != 64)
        {
            job.Status = FirmwareUpdateStatus.Failed;
            job.CompletedAt = now;
            job.Error = "هش SHA-256 این نسخه ثبت نشده است؛ نسخه را دوباره از پنل بارگذاری کنید";
            job.Message = "release has no sha256";
            return null;
        }

        if (job.Status == FirmwareUpdateStatus.Pending)
        {
            job.Status = FirmwareUpdateStatus.Delivered;
            job.DeliveredAt ??= now;
            job.Message = "command delivered";
        }

        job.Attempts++;
        job.LastReportAt = now;

        return new FirmwareCommand(job.Id, release.Version, release.FilePath, release.Sha256, release.SizeBytes);
    }

    /// <summary>
    /// Older images likely predate version reporting (or were never online). A device that
    /// has not published for a day cannot be updated anyway; failing the job with a clear
    /// reason is better than showing "in progress" forever.
    /// </summary>
    public async Task<int> ExpireStaleJobsAsync(DateTime now, CancellationToken ct = default)
    {
        var stale = await _db.FirmwareUpdateJobs
            .Where(j => OpenStatuses.Contains(j.Status))
            .ToListAsync(ct);

        var changed = 0;
        foreach (var job in stale)
        {
            var (limit, reason) = job.Status switch
            {
                FirmwareUpdateStatus.Pending => (TimeSpan.FromHours(24), "دستگاه تا ۲۴ ساعت فرمان را دریافت نکرد"),
                FirmwareUpdateStatus.Delivered => (TimeSpan.FromMinutes(30), "دستگاه پس از دریافت فرمان پاسخی نداد"),
                _ => (TimeSpan.FromMinutes(30), "دستگاه پس از اعمال نسخهٔ جدید دوباره آنلاین نشد")
            };

            if (now - job.CreatedAt < limit) continue;

            job.Status = FirmwareUpdateStatus.Failed;
            job.CompletedAt = now;
            job.Error = reason;
            job.Message = "expired";
            changed++;
        }

        if (changed > 0) await _db.SaveChangesAsync(ct);
        return changed;
    }

    // ------------------------------------------------------------------
    //  Version helpers
    // ------------------------------------------------------------------

    /// <summary>Trims and bounds a version string so a hostile payload cannot bloat a column.</summary>
    public static string? NormalizeVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > 32) v = v[..32];
        foreach (var c in v)
        {
            if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_' && c != '+')
                return null;
        }
        return v;
    }

    public static bool SameVersion(string? a, string? b)
        => string.Equals(NormalizeVersion(a), NormalizeVersion(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bounds and validates a hardware tag. Only letters, digits, dot, dash and underscore;
    /// anything else is dropped rather than stored, so a hostile payload cannot write arbitrary
    /// text into the column.
    /// </summary>
    public static string? NormalizeTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > 32) v = v[..32];
        foreach (var c in v)
        {
            if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
                return null;
        }
        return v.Length == 0 ? null : v;
    }

    /// <summary>
    /// Best-effort ordering for dotted numeric versions ("8.1" &gt; "8.0"). Non-numeric
    /// segments compare case-insensitively, so a label like "8.1-beta" still sorts.
    /// </summary>
    public static int CompareVersions(string? left, string? right)
    {
        var a = NormalizeVersion(left) ?? "";
        var b = NormalizeVersion(right) ?? "";
        var ap = a.Split('.', '-', '_', '+');
        var bp = b.Split('.', '-', '_', '+');

        for (var i = 0; i < Math.Max(ap.Length, bp.Length); i++)
        {
            var sa = i < ap.Length ? ap[i] : "";
            var sb = i < bp.Length ? bp[i] : "";
            if (long.TryParse(sa, out var na) && long.TryParse(sb, out var nb))
            {
                if (na != nb) return na.CompareTo(nb);
            }
            else
            {
                var c = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
            }
        }
        return 0;
    }

    private static bool IsFailed(string? status)
        => string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(status, "error", StringComparison.OrdinalIgnoreCase);

    private static bool IsSuccess(string? status)
        => string.Equals(status, "success", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(status, "applied", StringComparison.OrdinalIgnoreCase);

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return v.Length <= max ? v : v[..max];
    }
}

/// <summary>The piece of work attached to a publish response.</summary>
public sealed record FirmwareCommand(
    Guid JobId,
    string Version,
    string Url,
    string Sha256,
    long SizeBytes);
