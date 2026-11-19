using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Guarded deletion of very old raw snapshots.
///
/// This is the only code allowed to delete rows from <c>EnergySnapshots</c>, and it never runs
/// implicitly: it requires <c>Retention:AllowPrune=true</c>, a cutoff older than the retention
/// window, a row count confirmed by the caller, an intact chain and a valid external seal. Before
/// deleting it writes a signed <see cref="EnergySnapshotRetentionRoot"/> so the remaining history
/// is provably continuous from a documented start, and any *further* deletion is still detected.
///
/// The head row of every device is always kept, so a device is never left without a chain head
/// (which would make its anchor unverifiable).
///
/// Honest limitation: if SQL Server commits the cut but the acknowledgement is lost, the
/// execution strategy retries and the call reports an error. The data is still consistent (the
/// rows are gone and the root is committed); a fresh preview then reports zero rows.
/// </summary>
public sealed class SnapshotRetentionService
{
    private readonly AppDbContext _db;
    private readonly SnapshotIntegrityService _integrity;
    private readonly IConfiguration _config;
    private readonly ILogger<SnapshotRetentionService> _log;

    public SnapshotRetentionService(
        AppDbContext db,
        SnapshotIntegrityService integrity,
        IConfiguration config,
        ILogger<SnapshotRetentionService> log)
    {
        _db = db;
        _integrity = integrity;
        _config = config;
        _log = log;
    }

    public bool PruningEnabled => _config.GetValue("Retention:AllowPrune", false);

    public int RetentionDays =>
        _config.GetValue("Retention:MinRetentionDays", SnapshotRetentionPolicy.DefaultRetentionDays);

    public async Task<RetentionPreview> PreviewAsync(
        string? deviceId, DateTime? requestedCutoffUtc, CancellationToken ct = default)
    {
        var decision = SnapshotRetentionPolicy.Decide(
            DateTime.UtcNow, requestedCutoffUtc, RetentionDays, PruningEnabled);

        var preview = new RetentionPreview
        {
            CheckedAtUtc = DateTime.UtcNow,
            PruningEnabled = PruningEnabled,
            Allowed = decision.Allowed,
            Reason = decision.Reason,
            CutoffUtc = decision.CutoffUtc,
            RetentionDays = Math.Max(SnapshotRetentionPolicy.HardFloorDays, RetentionDays)
        };

        if (!decision.Allowed || decision.CutoffUtc is not { } cutoff)
            return preview;

        var report = await _integrity.VerifyAsync(deviceId, ct);

        foreach (var device in report.Devices)
        {
            var entry = new RetentionDevicePreview
            {
                DeviceId = device.DeviceId,
                ChainStatus = device.Status.ToString(),
                AnchorStatus = device.AnchorStatus.ToString(),
                RetentionStatus = device.RetentionStatus.ToString()
            };

            // Never touch a device whose history is already untrustworthy: the prune would
            // destroy the evidence of the break and look like the cause of it.
            if (device.Status == SnapshotChainStatus.Broken)
            {
                entry.Blocked = "زنجیرهٔ هش این دستگاه سالم نیست؛ حذف انجام نمی‌شود";
                preview.Devices.Add(entry);
                continue;
            }

            if (device.AnchorStatus is AnchorStatus.Mismatch or AnchorStatus.InvalidSignature)
            {
                entry.Blocked = "مهر بیرونی این دستگاه معتبر نیست؛ حذف انجام نمی‌شود";
                preview.Devices.Add(entry);
                continue;
            }

            if (device.HeadTicks is not { } headTicks)
            {
                preview.Devices.Add(entry);
                continue;
            }

            var headTs = new DateTime(headTicks, DateTimeKind.Utc);

            var lastPruned = await _db.EnergySnapshots.AsNoTracking()
                .Where(s => s.DeviceId == device.DeviceId && s.Timestamp < cutoff && s.Timestamp < headTs)
                .OrderByDescending(s => s.Timestamp)
                .Select(s => new { s.Timestamp, s.RecordHash })
                .FirstOrDefaultAsync(ct);

            if (lastPruned is null)
            {
                preview.Devices.Add(entry);
                continue;
            }

            entry.RowsToPrune = await _db.EnergySnapshots.AsNoTracking()
                .CountAsync(s => s.DeviceId == device.DeviceId && s.Timestamp < cutoff && s.Timestamp < headTs, ct);

            entry.LastPrunedTicks = lastPruned.Timestamp.Ticks;

            var firstRetained = await _db.EnergySnapshots.AsNoTracking()
                .Where(s => s.DeviceId == device.DeviceId && s.Timestamp >= cutoff)
                .OrderBy(s => s.Timestamp)
                .Select(s => new { s.Timestamp, s.PrevHash })
                .FirstOrDefaultAsync(ct);

            // All rows older than the cutoff: the head itself becomes the retained start.
            if (firstRetained is null)
            {
                firstRetained = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => s.DeviceId == device.DeviceId)
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => new { s.Timestamp, s.PrevHash })
                    .FirstAsync(ct);
            }

            entry.FirstRetainedTicks = firstRetained.Timestamp.Ticks;
            preview.Devices.Add(entry);
        }

        preview.TotalRowsToPrune = preview.Devices.Sum(d => d.RowsToPrune);
        return preview;
    }

    public async Task<RetentionPruneResult> PruneAsync(
        string? deviceId, DateTime? requestedCutoffUtc, int confirm, string? reason, CancellationToken ct = default)
    {
        var preview = await PreviewAsync(deviceId, requestedCutoffUtc, ct);

        if (!preview.Allowed)
            throw new InvalidOperationException(preview.Reason);

        var cutoff = preview.CutoffUtc!.Value;

        if (preview.TotalRowsToPrune == 0)
        {
            return new RetentionPruneResult
            {
                CutoffUtc = cutoff,
                TotalRowsPruned = 0
            };
        }

        if (confirm != preview.TotalRowsToPrune)
        {
            throw new InvalidOperationException(
                $"تعداد تأییدشده ({confirm}) با تعداد قابل حذف ({preview.TotalRowsToPrune}) یکسان نیست؛" +
                " ابتدا preview را بگیرید و همان عدد را تأیید کنید.");
        }

        var note = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (note is { Length: > 400 }) note = note[..400];

        var createdAt = DateTime.UtcNow;

        // The DbContext is configured with SQL Server's retrying execution strategy, which
        // forbids a plain user-initiated transaction. The whole cut (boundary re-read, root
        // insert, delete) must be one retriable unit, otherwise a transient failure could leave
        // rows deleted without their signed root.
        var strategy = _db.Database.CreateExecutionStrategy();

        var result = await strategy.ExecuteAsync(async () =>
        {
            // A retry re-runs this delegate. Detach anything a failed attempt left tracked,
            // otherwise the same retention root would be inserted twice on the retry.
            _db.ChangeTracker.Clear();

            var pruned = new RetentionPruneResult { CutoffUtc = cutoff, CreatedAtUtc = createdAt };

            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            foreach (var entry in preview.Devices.Where(d => d.RowsToPrune > 0))
            {
                var deviceIdValue = entry.DeviceId;

                // Re-read the boundary inside the transaction: ingestion may have advanced the
                // head since the preview, and the root must describe what is actually there.
                var firstRetainedTs = new DateTime(entry.FirstRetainedTicks!.Value, DateTimeKind.Utc);

                var firstRetainedPrevHash = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => s.DeviceId == deviceIdValue && s.Timestamp == firstRetainedTs)
                    .Select(s => s.PrevHash)
                    .FirstAsync(ct);

                var lastPruned = await _db.EnergySnapshots.AsNoTracking()
                    .Where(s => s.DeviceId == deviceIdValue && s.Timestamp < firstRetainedTs)
                    .OrderByDescending(s => s.Timestamp)
                    .Select(s => new { s.Timestamp, s.RecordHash })
                    .FirstAsync(ct);

                var rowsNow = await _db.EnergySnapshots
                    .CountAsync(s => s.DeviceId == deviceIdValue && s.Timestamp < firstRetainedTs, ct);

                if (rowsNow != entry.RowsToPrune)
                {
                    throw new InvalidOperationException(
                        $"تعداد ردیف‌های {deviceIdValue} بین preview و اجرا تغییر کرد" +
                        $" ({entry.RowsToPrune} → {rowsNow})؛ دوباره preview بگیرید.");
                }

                _db.EnergySnapshotRetentionRoots.Add(new EnergySnapshotRetentionRoot
                {
                    DeviceId = deviceIdValue,
                    FirstRetainedTicks = firstRetainedTs.Ticks,
                    FirstRetainedPrevHash = firstRetainedPrevHash,
                    PrunedRows = rowsNow,
                    PrunedThroughTicks = lastPruned.Timestamp.Ticks,
                    PrunedThroughHash = lastPruned.RecordHash,
                    CreatedAtUtc = createdAt,
                    Note = note,
                    Signature = RetentionRootEngine.Sign(
                        deviceIdValue,
                        firstRetainedTs.Ticks,
                        firstRetainedPrevHash,
                        rowsNow,
                        lastPruned.Timestamp.Ticks,
                        lastPruned.RecordHash,
                        createdAt,
                        _integrity.SealKey)
                });

                var deleted = await _db.EnergySnapshots
                    .Where(s => s.DeviceId == deviceIdValue && s.Timestamp < firstRetainedTs)
                    .ExecuteDeleteAsync(ct);

                if (deleted != rowsNow)
                {
                    throw new InvalidOperationException(
                        $"حذف {deviceIdValue} ناقص بود ({deleted} از {rowsNow})؛ تراکنش برگشت داده شد.");
                }

                pruned.TotalRowsPruned += deleted;
                pruned.Devices.Add(new RetentionDeviceResult
                {
                    DeviceId = deviceIdValue,
                    RowsPruned = deleted,
                    FirstRetainedTicks = firstRetainedTs.Ticks,
                    PrunedThroughTicks = lastPruned.Timestamp.Ticks
                });
            }

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return pruned;
        });

        _log.LogWarning(
            "Retention prune: {Rows} row(s) older than {Cutoff:o} removed from {Devices} device(s); signed roots written. Reason: {Reason}",
            result.TotalRowsPruned, cutoff, result.Devices.Count, note ?? "(none)");

        return result;
    }
}

public sealed class RetentionPreview
{
    public DateTime CheckedAtUtc { get; set; }
    public bool PruningEnabled { get; set; }
    public bool Allowed { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime? CutoffUtc { get; set; }
    public int RetentionDays { get; set; }
    public int TotalRowsToPrune { get; set; }
    public List<RetentionDevicePreview> Devices { get; set; } = new();
}

public sealed class RetentionDevicePreview
{
    public string DeviceId { get; set; } = string.Empty;
    public int RowsToPrune { get; set; }
    public long? FirstRetainedTicks { get; set; }
    public long? LastPrunedTicks { get; set; }
    public string ChainStatus { get; set; } = string.Empty;
    public string AnchorStatus { get; set; } = string.Empty;
    public string RetentionStatus { get; set; } = string.Empty;
    public string? Blocked { get; set; }
}

public sealed class RetentionPruneResult
{
    public DateTime CutoffUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public int TotalRowsPruned { get; set; }
    public List<RetentionDeviceResult> Devices { get; set; } = new();
}

public sealed class RetentionDeviceResult
{
    public string DeviceId { get; set; } = string.Empty;
    public int RowsPruned { get; set; }
    public long FirstRetainedTicks { get; set; }
    public long PrunedThroughTicks { get; set; }
}
