using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Proves that the raw rows a bill is about to be computed from are exactly the rows that were
/// written, and that they still contain the head that was sealed outside the database.
///
/// Three independent facts are checked for one device and one billing window:
///
/// 1. <b>Row hashes</b>: every chained row in the window re-hashes to its stored
///    <c>RecordHash</c>. An edited voltage/current/energy value is caught here.
/// 2. <b>Chain continuity</b>: each row's <c>PrevHash</c> equals the previous row's stored
///    hash. A deleted or inserted row is caught here.
/// 3. <b>External seal</b>: the device's latest signed anchor must still exist in the history
///    with a valid signature. A rewrite that also re-hashes everything passes 1 and 2, and is
///    caught here.
///
/// Scope (honest): the window starts at the baseline row at/before <c>fromUtc</c> — the row the
/// first billed delta depends on — so edits inside the billed period and at its left boundary
/// are covered. Edits strictly before that baseline are out of scope here and are exposed by
/// <see cref="SnapshotIntegrityService"/> (whole-history check). A device that was never
/// anchored reports no anchor issue: absence of a seal is not evidence of tampering.
/// </summary>
public sealed class BillingEvidenceVerifier : IBillingEvidenceVerifier
{
    // Must match SnapshotIntegrityService.DevSigningKey so both read the same seal.
    private const string DevSigningKey = "dev-anchor-key-not-for-production";

    private readonly AppDbContext _db;
    private readonly IConfiguration _config;
    private readonly ILogger<BillingEvidenceVerifier> _log;

    public BillingEvidenceVerifier(
        AppDbContext db, IConfiguration config, ILogger<BillingEvidenceVerifier> log)
    {
        _db = db;
        _config = config;
        _log = log;
    }

    private string SigningKey => _config["Integrity:AnchorSigningKey"] ?? DevSigningKey;

    public async Task<IReadOnlyList<BillingEvidenceIssue>> VerifyAsync(
        string deviceId, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var issues = new List<BillingEvidenceIssue>();
        if (string.IsNullOrWhiteSpace(deviceId)) return issues;

        fromUtc = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
        toUtc = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc);

        // Baseline: the last row at/before period start. Its counter value is the reference for
        // the first delta inside the period, so it must be included in verification.
        var baseline = await _db.EnergySnapshots.AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Timestamp <= fromUtc)
            .OrderByDescending(s => s.Timestamp)
            .ThenByDescending(s => s.Id)
            .Select(s => new SnapshotChainNode
            {
                DeviceId = s.DeviceId,
                TimestampTicks = s.Timestamp.Ticks,
                VoltageA = s.VoltageA, CurrentA = s.CurrentA, PowerA = s.PowerA, PfA = s.PfA, EnergyA = s.EnergyA,
                VoltageB = s.VoltageB, CurrentB = s.CurrentB, PowerB = s.PowerB, PfB = s.PfB, EnergyB = s.EnergyB,
                VoltageC = s.VoltageC, CurrentC = s.CurrentC, PowerC = s.PowerC, PfC = s.PfC, EnergyC = s.EnergyC,
                Frequency = s.Frequency,
                Temperature = s.Temperature,
                TotalPower = s.TotalPower,
                PrevHash = s.PrevHash,
                RecordHash = s.RecordHash
            })
            .FirstOrDefaultAsync(ct);

        var verifier = new SnapshotChainVerifier(deviceId, allowUnknownFirstLink: true);
        var fed = 0;

        if (baseline is not null)
        {
            verifier.Feed(baseline);
            fed++;
        }

        // Stream the window: constant memory even for a yearly meter history.
        var rows = _db.EnergySnapshots.AsNoTracking()
            .Where(s => s.DeviceId == deviceId && s.Timestamp > fromUtc && s.Timestamp <= toUtc)
            .OrderBy(s => s.Timestamp)
            .ThenBy(s => s.Id)
            .Select(s => new SnapshotChainNode
            {
                DeviceId = s.DeviceId,
                TimestampTicks = s.Timestamp.Ticks,
                VoltageA = s.VoltageA, CurrentA = s.CurrentA, PowerA = s.PowerA, PfA = s.PfA, EnergyA = s.EnergyA,
                VoltageB = s.VoltageB, CurrentB = s.CurrentB, PowerB = s.PowerB, PfB = s.PfB, EnergyB = s.EnergyB,
                VoltageC = s.VoltageC, CurrentC = s.CurrentC, PowerC = s.PowerC, PfC = s.PfC, EnergyC = s.EnergyC,
                Frequency = s.Frequency,
                Temperature = s.Temperature,
                TotalPower = s.TotalPower,
                PrevHash = s.PrevHash,
                RecordHash = s.RecordHash
            });

        await foreach (var node in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            verifier.Feed(node);
            fed++;
        }

        if (fed > 0)
        {
            var chain = verifier.Complete();
            if (chain.Status == SnapshotChainStatus.Broken)
            {
                var when = chain.FirstBreakTicks is long ticks
                    ? new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss")
                    : "?";
                issues.Add(new BillingEvidenceIssue
                {
                    DeviceId = deviceId,
                    Kind = "chain",
                    Detail = $"ردیف خام دستکاری/حذف شده است ({BreakReasonText(chain.BreakReason)}) در {when} UTC"
                });

                _log.LogError(
                    "Billing evidence: broken snapshot chain for {DeviceId} in window {From:o}..{To:o}: {Reason} at row {Row}",
                    deviceId, fromUtc, toUtc, chain.BreakReason, chain.FirstBreakRow);
            }
        }

        await CheckAnchorAsync(deviceId, issues, ct);

        return issues;
    }

    private async Task CheckAnchorAsync(
        string deviceId, List<BillingEvidenceIssue> issues, CancellationToken ct)
    {
        var anchor = await _db.EnergyChainAnchors.AsNoTracking()
            .Where(a => a.DeviceId == deviceId)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);

        // Never anchored: no seal exists, so this check has nothing to say. The calibration,
        // completeness and counter gates still apply.
        if (anchor is null) return;

        if (!ChainAnchorEngine.Verify(
                anchor.DeviceId, anchor.HeadHash, anchor.HeadTicks, anchor.RowCount,
                anchor.CreatedAtUtc, anchor.Signature, SigningKey))
        {
            issues.Add(new BillingEvidenceIssue
            {
                DeviceId = deviceId,
                Kind = "anchor",
                Detail = "امضای اثر انگشت بیرونی معتبر نیست (رکورد مهر یا کلید امضا تغییر کرده است)"
            });

            _log.LogError("Billing evidence: anchor signature invalid for {DeviceId} (anchor id {AnchorId})",
                deviceId, anchor.Id);
            return;
        }

        var anchoredTs = new DateTime(anchor.HeadTicks, DateTimeKind.Utc);
        var alive = await _db.EnergySnapshots.AsNoTracking()
            .AnyAsync(s => s.DeviceId == deviceId
                           && s.Timestamp == anchoredTs
                           && s.RecordHash == anchor.HeadHash, ct);

        if (!alive)
        {
            issues.Add(new BillingEvidenceIssue
            {
                DeviceId = deviceId,
                Kind = "anchor",
                Detail = $"تاریخچه دیگر شامل سر مهرشده ({anchoredTs:yyyy-MM-dd HH:mm:ss} UTC) نیست؛ "
                         + "یعنی پس از مهر، ردیف‌های خام بازنویسی یا حذف شده‌اند"
            });

            _log.LogError(
                "Billing evidence: anchored head missing for {DeviceId} (sealed {Ticks}, head {Head})",
                deviceId, anchor.HeadTicks, anchor.HeadHash);
        }
    }

    private static string BreakReasonText(string? reason) => reason switch
    {
        "hash_mismatch" => "مقدار ردیف با هش ثبت‌شده نمی‌خواند",
        "prev_mismatch" => "پیوند با ردیف قبلی قطع شده (حذف/درج ردیف)",
        "missing_hash" => "ردیف بعد از شروع زنجیر بدون هش است",
        _ => "دلیل نامشخص"
    };
}
