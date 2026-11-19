using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// SuperAdmin-only data-integrity tools.
///
/// The raw cumulative meter counters stored in <c>EnergySnapshots</c> are the single
/// source of truth for consumption. Derived rows can therefore always be rebuilt
/// deterministically. Both endpoints run the exact same engine as live ingestion.
/// </summary>
[Authorize(Roles = "SuperAdmin")]
[ApiController]
[Route("api/v2/admin/energy")]
public class AdminEnergyController : ControllerBase
{
    private readonly IEnergyReconciliationService _reconciliation;
    private readonly SnapshotIntegrityService _integrity;
    private readonly IBillingEvidenceVerifier _evidence;
    private readonly SnapshotRetentionService _retention;
    private readonly ILogger<AdminEnergyController> _log;

    public AdminEnergyController(
        IEnergyReconciliationService reconciliation,
        SnapshotIntegrityService integrity,
        IBillingEvidenceVerifier evidence,
        SnapshotRetentionService retention,
        ILogger<AdminEnergyController> log)
    {
        _reconciliation = reconciliation;
        _integrity = integrity;
        _evidence = evidence;
        _retention = retention;
        _log = log;
    }

    /// <summary>
    /// Verifies the tamper-evident hash chain of the raw snapshots (all devices, or one).
    /// Read-only: a broken chain is reported, never repaired.
    /// </summary>
    [HttpGet("integrity")]
    public async Task<IActionResult> Integrity([FromQuery] string? deviceId, CancellationToken ct)
    {
        try
        {
            var report = await _integrity.VerifyAsync(deviceId, ct);
            return Ok(report);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Streaming, memory-constant comparison of the authoritative cumulative counters against
    /// the derived consumption rows for an exact UTC period. This is the same check the
    /// invoice gate runs; exposed read-only so a divergence can be investigated without
    /// issuing anything. No data is written.
    /// </summary>
    [HttpGet("counter-audit")]
    public async Task<IActionResult> CounterAudit(
        [FromQuery] string deviceId,
        [FromQuery] DateTime fromUtc,
        [FromQuery] DateTime toUtc,
        CancellationToken ct)
    {
        try
        {
            var audit = await _reconciliation.AuditCountersAsync(deviceId, fromUtc, toUtc, ct);

            if (!audit.IsConsistent)
            {
                _log.LogError(
                    "Counter audit mismatch for {Device} {From:o}..{To:o}: counters={Counter:F3}, billed={Billed:F3}, diff={Diff:F3}",
                    audit.DeviceId, audit.FromUtc, audit.ToUtc,
                    audit.CounterKWh, audit.BilledKWh, audit.DifferenceKWh);
            }

            return Ok(audit);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Read-only check of the exact evidence the invoice gate requires for one device and one
    /// period: row hashes, chain continuity inside the window (including the baseline row), and
    /// the external seal. Returns an empty list when a bill could be issued on this data.
    /// </summary>
    [HttpGet("evidence")]
    public async Task<IActionResult> Evidence(
        [FromQuery] string deviceId,
        [FromQuery] DateTime fromUtc,
        [FromQuery] DateTime toUtc,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return BadRequest(new { error = "شناسه دستگاه الزامی است" });
        if (toUtc <= fromUtc)
            return BadRequest(new { error = "بازهٔ زمانی نامعتبر است" });

        return Ok(await _evidence.VerifyAsync(deviceId, fromUtc, toUtc, ct));
    }

    /// <summary>
    /// Creates a signed anchor of each intact device's chain head. The signature uses a key
    /// held outside the database, so a later full-history rewrite no longer matches it.
    /// When a previous seal is broken, the call is refused unless <c>force=true</c> and a
    /// <c>reason</c> are supplied (audited, and stored on the new anchor).
    /// </summary>
    [HttpPost("anchors")]
    public async Task<IActionResult> Anchor(
        [FromQuery] string? deviceId,
        [FromQuery] bool force,
        [FromQuery] string? reason,
        CancellationToken ct)
    {
        try
        {
            if (force && string.IsNullOrWhiteSpace(reason))
                return BadRequest(new { error = "برای مهر مجدد اجباری، دلیل الزامی است" });

            return Ok(await _integrity.AnchorAsync(deviceId, force, reason, ct));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpGet("anchors")]
    public async Task<IActionResult> Anchors([FromQuery] string? deviceId, CancellationToken ct)
        => Ok(await _integrity.GetAnchorsAsync(deviceId, ct));

    /// <summary>
    /// Canonical text export of the latest anchor per device, for archiving off this server.
    /// </summary>
    [HttpGet("anchors/export")]
    public async Task<IActionResult> ExportAnchors([FromQuery] string? deviceId, CancellationToken ct)
    {
        var text = await _integrity.BuildSealedExportAsync(deviceId, ct);
        var name = $"energy-anchors-{DateTime.UtcNow:yyyyMMdd-HHmmss}.txt";
        return File(System.Text.Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", name);
    }

    /// <summary>
    /// Anchor export with an additional signed <c>archive-v1</c> manifest over the whole file.
    /// Prefer this for off-site retention: the export endpoint authenticates each device, the
    /// archive manifest additionally authenticates the set of devices.
    /// </summary>
    [HttpGet("anchors/archive")]
    public async Task<IActionResult> ArchiveAnchors([FromQuery] string? deviceId, CancellationToken ct)
    {
        var text = await _integrity.BuildArchiveExportAsync(deviceId, ct);
        var name = $"energy-anchors-archive-{DateTime.UtcNow:yyyyMMdd-HHmmss}.txt";
        return File(System.Text.Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", name);
    }

    /// <summary>
    /// Compares the stored consumption with the value rebuilt from the snapshots.
    /// Nothing is written. Use it to quantify (and date) any historical corruption.
    /// </summary>
    [HttpPost("audit")]    public async Task<IActionResult> Audit([FromBody] EnergyRebuildRequest request, CancellationToken ct)
    {
        request.DryRun = true;
        return await RunAsync(request, ct);
    }

    /// <summary>
    /// Rebuilds the derived consumption rows from the snapshots in the requested range.
    /// </summary>
    [HttpPost("rebuild")]
    public async Task<IActionResult> Rebuild([FromBody] EnergyRebuildRequest request, CancellationToken ct)
    {
        request.DryRun = false;
        return await RunAsync(request, ct);
    }

    /// <summary>
    /// Read-only preview of a guarded raw-snapshot prune: how many rows would be deleted per
    /// device, which devices are blocked because their history is already untrustworthy, and
    /// the exact row count the caller must confirm. Requires <c>Retention:AllowPrune=true</c>.
    /// </summary>
    [HttpGet("retention/preview")]
    public async Task<IActionResult> RetentionPreview(
        [FromQuery] string? deviceId,
        [FromQuery] DateTime? cutoffUtc,
        CancellationToken ct)
    {
        try
        {
            return Ok(await _retention.PreviewAsync(deviceId, cutoffUtc, ct));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Deletes raw snapshots older than the retention window. Refused unless pruning is
    /// explicitly enabled, the window is respected, and the confirmed count matches the
    /// preview exactly. Each cut writes an append-only signed retention root; the chain head is
    /// always kept. A device with a broken chain or invalid seal is skipped.
    /// </summary>
    [HttpPost("retention/prune")]
    public async Task<IActionResult> RetentionPrune(
        [FromQuery] string? deviceId,
        [FromQuery] DateTime? cutoffUtc,
        [FromQuery] int confirm,
        [FromQuery] string? reason,
        CancellationToken ct)
    {
        try
        {
            var result = await _retention.PruneAsync(deviceId, cutoffUtc, confirm, reason, ct);
            _log.LogWarning(
                "Admin retention prune: {Rows} row(s) removed, cutoff {Cutoff:o}, reason: {Reason}",
                result.TotalRowsPruned, result.CutoffUtc, reason ?? "(none)");
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    private async Task<IActionResult> RunAsync(EnergyRebuildRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _reconciliation.RebuildAsync(request, ct);

            _log.LogInformation(
                "Admin energy {Mode} for {Device}: snapshots={Snapshots}, existing={ExistingKWh:F3} kWh, planned={PlannedKWh:F3} kWh, applied={Applied}",
                request.DryRun ? "audit" : "rebuild", result.DeviceId,
                result.SnapshotsRead, result.ExistingKWh, result.PlannedKWh, result.Applied);

            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
