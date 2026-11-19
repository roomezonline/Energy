using EnergyMonitor.Application.Energy;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Verifies the tamper-evident snapshot chain (see <see cref="SnapshotChainEngine"/>) and
/// compares it with signed anchors (see <see cref="ChainAnchorEngine"/>).
///
/// Read-only by design: verification never "fixes" a chain, because rewriting history to
/// make it verify is exactly the attack the chain exists to expose.
/// </summary>
public sealed class SnapshotIntegrityService
{
    /// <summary>
    /// Fallback key used only when no key is configured. It is public, therefore it protects
    /// against accidental corruption but NOT against an attacker who can run this code.
    /// </summary>
    private const string DevSigningKey = "dev-anchor-key-not-for-production";

    private readonly AppDbContext _db;
    private readonly IConfiguration _config;
    private readonly ILogger<SnapshotIntegrityService> _log;

    public SnapshotIntegrityService(AppDbContext db, IConfiguration config, ILogger<SnapshotIntegrityService> log)
    {
        _db = db;
        _config = config;
        _log = log;
    }

    private string SigningKey => _config["Integrity:AnchorSigningKey"] ?? DevSigningKey;

    public bool SigningKeyConfigured =>
        !string.IsNullOrWhiteSpace(_config["Integrity:AnchorSigningKey"]);

    /// <summary>
    /// The key used to seal anchors *and* retention roots. Exposed so the two seal types can
    /// never silently drift to different keys (which would make one of them look forged).
    /// </summary>
    public string SealKey => SigningKey;

    public async Task<FleetIntegrityReport> VerifyAsync(string? deviceId, CancellationToken ct = default)
    {
        var filter = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();

        // Every device is reported, including ones with no telemetry, so "no data" is
        // never confused with "device not found".
        var devices = await _db.Devices.AsNoTracking()
            .Where(d => filter == null || d.DeviceId == filter)
            .Select(d => new { d.DeviceId, d.IsActive })
            .OrderBy(d => d.DeviceId)
            .ToListAsync(ct);

        if (filter != null && devices.Count == 0)
            throw new InvalidOperationException($"دستگاه «{filter}» یافت نشد");

        var report = new FleetIntegrityReport
        {
            CheckedAtUtc = DateTime.UtcNow,
            DeviceFilter = filter,
            AnchorKeyConfigured = SigningKeyConfigured
        };

        // Retention roots: a legitimate prune replaces "the chain must start at a null PrevHash"
        // with "the chain must start exactly at this signed row". Loaded before streaming.
        var retentionRoots = await _db.EnergySnapshotRetentionRoots.AsNoTracking()
            .Where(r => filter == null || r.DeviceId == filter)
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenByDescending(r => r.Id)
            .ToListAsync(ct);

        var latestRoot = retentionRoots
            .GroupBy(r => r.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var rows = _db.EnergySnapshots.AsNoTracking()
            .Where(s => filter == null || s.DeviceId == filter)
            // Chain order is the ingestion order contract: strictly ascending timestamp.
            // Id is a tie-breaker only; equal timestamps are already impossible for new data.
            .OrderBy(s => s.DeviceId)
            .ThenBy(s => s.Timestamp)
            .ThenBy(s => s.Id)
            .Select(s => new
            {
                s.DeviceId,
                s.Timestamp,
                s.VoltageA,
                s.CurrentA,
                s.PowerA,
                s.PfA,
                s.EnergyA,
                s.VoltageB,
                s.CurrentB,
                s.PowerB,
                s.PfB,
                s.EnergyB,
                s.VoltageC,
                s.CurrentC,
                s.PowerC,
                s.PfC,
                s.EnergyC,
                s.Frequency,
                s.Temperature,
                s.TotalPower,
                s.PrevHash,
                s.RecordHash
            });

        SnapshotChainVerifier? verifier = null;
        string? currentDevice = null;

        void Finish(SnapshotChainVerifier v)
        {
            var result = v.Complete();
            ApplyRetentionRoot(result, latestRoot.GetValueOrDefault(result.DeviceId), SigningKey);
            report.Devices.Add(result);
        }

        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!string.Equals(currentDevice, row.DeviceId, StringComparison.Ordinal))
            {
                if (verifier is not null)
                    Finish(verifier);

                verifier = new SnapshotChainVerifier(
                    row.DeviceId, allowUnknownFirstLink: latestRoot.ContainsKey(row.DeviceId));
                currentDevice = row.DeviceId;
            }

            verifier!.Feed(new SnapshotChainNode
            {
                DeviceId = row.DeviceId,
                TimestampTicks = row.Timestamp.Ticks,
                VoltageA = row.VoltageA,
                CurrentA = row.CurrentA,
                PowerA = row.PowerA,
                PfA = row.PfA,
                EnergyA = row.EnergyA,
                VoltageB = row.VoltageB,
                CurrentB = row.CurrentB,
                PowerB = row.PowerB,
                PfB = row.PfB,
                EnergyB = row.EnergyB,
                VoltageC = row.VoltageC,
                CurrentC = row.CurrentC,
                PowerC = row.PowerC,
                PfC = row.PfC,
                EnergyC = row.EnergyC,
                Frequency = row.Frequency,
                Temperature = row.Temperature,
                TotalPower = row.TotalPower,
                PrevHash = row.PrevHash,
                RecordHash = row.RecordHash
            });
        }

        if (verifier is not null)
            Finish(verifier);

        // Devices that produced no rows at all.
        var reported = report.Devices.Select(d => d.DeviceId).ToHashSet(StringComparer.Ordinal);
        foreach (var device in devices.Where(d => !reported.Contains(d.DeviceId)))
        {
            var verification = new SnapshotChainVerification
            {
                DeviceId = device.DeviceId,
                Status = SnapshotChainStatus.Unchained
            };

            // A signed root says rows existed. Zero rows now means the whole history was
            // removed — the one case pruning never does (the head row is always kept).
            if (latestRoot.TryGetValue(device.DeviceId, out var root))
            {
                ApplyRetentionRoot(verification, root, SigningKey);
                if (verification.RetentionSignatureValid)
                {
                    verification.Status = SnapshotChainStatus.Broken;
                    verification.BreakReason = "history_truncated";
                    verification.FirstBreakRow = 1;
                    verification.FirstBreakTicks = root.FirstRetainedTicks;
                }
            }

            report.Devices.Add(verification);
        }

        // Latest anchor per device. Anchors are append-only; the newest one is the contract.
        var anchors = await _db.EnergyChainAnchors.AsNoTracking()
            .Where(a => filter == null || a.DeviceId == filter)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .ToListAsync(ct);

        var latestAnchor = anchors
            .GroupBy(a => a.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var device in report.Devices)
        {
            if (!latestAnchor.TryGetValue(device.DeviceId, out var anchor))
            {
                device.AnchorStatus = AnchorStatus.None;
                continue;
            }

            device.AnchoredHeadHash = anchor.HeadHash;
            device.AnchoredHeadTicks = anchor.HeadTicks;
            device.AnchoredAtUtc = anchor.CreatedAtUtc;
            device.AnchoredRowCount = anchor.RowCount;
            device.AnchorNote = anchor.Note;
            device.AnchorSignatureValid = ChainAnchorEngine.Verify(
                anchor.DeviceId, anchor.HeadHash, anchor.HeadTicks, anchor.RowCount,
                anchor.CreatedAtUtc, anchor.Signature, SigningKey);

            device.AnchorStatus = await CompareWithAnchorAsync(device, anchor, ct);
        }

        report.Devices = report.Devices
            .OrderBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        report.DevicesChecked = report.Devices.Count;
        report.IntactDevices = report.Devices.Count(d => d.Status == SnapshotChainStatus.Intact);
        report.BrokenDevices = report.Devices.Count(d => d.Status == SnapshotChainStatus.Broken);
        report.UnchainedDevices = report.Devices.Count(d => d.Status == SnapshotChainStatus.Unchained);
        report.TotalRows = report.Devices.Sum(d => (long)d.TotalRows);
        report.ChainedRows = report.Devices.Sum(d => (long)d.ChainedRows);
        report.FleetIntact = report.BrokenDevices == 0;
        report.AnchoredDevices = report.Devices.Count(d => d.AnchorStatus != AnchorStatus.None);
        report.AnchorMismatches = report.Devices.Count(d => d.AnchorStatus == AnchorStatus.Mismatch);
        report.RetentionRootDevices = report.Devices.Count(d => d.RetentionStatus != RetentionRootStatus.None);
        report.RetentionMismatches = report.Devices.Count(
            d => d.RetentionStatus is RetentionRootStatus.Mismatch or RetentionRootStatus.InvalidSignature);

        if (report.BrokenDevices > 0)
        {
            _log.LogError(
                "Snapshot chain verification found {Broken} broken device chain(s) of {Checked} (rows={Rows})",
                report.BrokenDevices, report.DevicesChecked, report.TotalRows);
        }
        else
        {
            _log.LogInformation(
                "Snapshot chain verification OK: {Checked} device(s), {Rows} row(s), {Chained} chained",
                report.DevicesChecked, report.TotalRows, report.ChainedRows);
        }

        if (report.AnchorMismatches > 0)
        {
            _log.LogError(
                "Anchor mismatch for {Count} device(s): the stored history no longer contains a previously sealed head",
                report.AnchorMismatches);
        }

        if (report.RetentionMismatches > 0)
        {
            _log.LogError(
                "Retention root mismatch for {Count} device(s): the retained history does not start at the signed boundary",
                report.RetentionMismatches);
        }

        if (!SigningKeyConfigured)
        {
            _log.LogWarning(
                "Integrity:AnchorSigningKey is not configured; anchors use the public development key and are not a real seal");
        }

        return report;
    }

    /// <summary>
    /// Creates a signed anchor for every intact device (or one device). Anchors are append-only:
    /// an existing anchor is never updated or deleted. Re-anchoring the same head is skipped so
    /// repeated calls do not flood the table.
    ///
    /// If the device's latest seal is already broken (<c>Mismatch</c> / <c>InvalidSignature</c>),
    /// a new seal is only written when the caller explicitly forces it with a reason. Otherwise
    /// "anchor again" would silently launder a rewritten history and erase the only alarm that
    /// exposed it. A forced seal keeps the reason in <see cref="EnergyChainAnchor.Note"/> and is
    /// logged as an error; the broken seal itself is never modified or removed.
    /// </summary>
    public async Task<AnchorCreationResult> AnchorAsync(
        string? deviceId, bool force = false, string? reason = null, CancellationToken ct = default)
    {
        var report = await VerifyAsync(deviceId, ct);
        var key = SigningKey;

        var existing = await _db.EnergyChainAnchors.AsNoTracking()
            .Where(a => report.DeviceFilter == null || a.DeviceId == report.DeviceFilter)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .ToListAsync(ct);

        var latest = existing
            .GroupBy(a => a.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var result = new AnchorCreationResult
        {
            CreatedAtUtc = DateTime.UtcNow,
            AnchorsCreated = 0,
            Skipped = new List<string>(),
            Blocked = new List<string>()
        };

        var forcedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (forcedReason is { Length: > 400 }) forcedReason = forcedReason[..400];

        foreach (var device in report.Devices)
        {
            if (device.Status != SnapshotChainStatus.Intact || string.IsNullOrEmpty(device.HeadHash))
            {
                // Never seal a broken or empty chain: that would certify untrustworthy data.
                result.Skipped.Add(device.DeviceId);
                continue;
            }

            if (latest.TryGetValue(device.DeviceId, out var last)
                && string.Equals(last.HeadHash, device.HeadHash, StringComparison.Ordinal))
            {
                result.Skipped.Add(device.DeviceId);
                continue;
            }

            var previousSealBroken = device.AnchorStatus is AnchorStatus.Mismatch or AnchorStatus.InvalidSignature;
            if (previousSealBroken && (!force || forcedReason is null))
            {
                result.Blocked.Add(device.DeviceId);
                _log.LogWarning(
                    "Anchoring blocked for {DeviceId}: previous seal is {Status}; a forced re-anchor with a reason is required",
                    device.DeviceId, device.AnchorStatus);
                continue;
            }

            var anchor = new EnergyChainAnchor
            {
                DeviceId = device.DeviceId,
                HeadHash = device.HeadHash,
                HeadTicks = device.HeadTicks ?? 0,
                RowCount = device.ChainedRows,
                CreatedAtUtc = result.CreatedAtUtc,
                Note = previousSealBroken
                    ? $"forced re-anchor after {device.AnchorStatus}: {forcedReason}"
                    : null
            };
            anchor.Signature = ChainAnchorEngine.Sign(
                anchor.DeviceId, anchor.HeadHash, anchor.HeadTicks, anchor.RowCount,
                anchor.CreatedAtUtc, key);

            _db.EnergyChainAnchors.Add(anchor);
            result.AnchorsCreated++;

            if (previousSealBroken)
            {
                _log.LogError(
                    "Forced re-anchor for {DeviceId} after {Status}: {Reason} (new head {Head})",
                    device.DeviceId, device.AnchorStatus, forcedReason, device.HeadHash);
            }
        }

        if (result.AnchorsCreated > 0)
            await _db.SaveChangesAsync(ct);

        _log.LogInformation(
            "Chain anchoring: created {Created} anchor(s), skipped {Skipped}, blocked {Blocked}, keyConfigured={KeyConfigured}",
            result.AnchorsCreated, result.Skipped.Count, result.Blocked.Count, SigningKeyConfigured);

        return result;
    }

    public async Task<List<EnergyChainAnchor>> GetAnchorsAsync(string? deviceId, CancellationToken ct = default)
    {
        var filter = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();

        return await _db.EnergyChainAnchors.AsNoTracking()
            .Where(a => filter == null || a.DeviceId == filter)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .Take(1000)
            .ToListAsync(ct);
    }

    /// <summary>
    /// One canonical, human-readable line per device for the latest anchor. Meant to be copied
    /// into a file and archived outside this server; the signature can be re-verified later with
    /// the same key.
    /// </summary>
    public async Task<string> BuildSealedExportAsync(string? deviceId, CancellationToken ct = default)
    {
        var filter = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();

        var anchors = await _db.EnergyChainAnchors.AsNoTracking()
            .Where(a => filter == null || a.DeviceId == filter)
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .ToListAsync(ct);

        var latest = anchors
            .GroupBy(a => a.DeviceId, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(a => a.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# energy-chain-anchors v1");
        sb.AppendLine("# exportedAtUtc=" + DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        sb.AppendLine("# keyConfigured=" + (SigningKeyConfigured ? "true" : "false"));
        sb.AppendLine("# fields: device|headHash|headTicks|rowCount|createdAtUtc|signature");
        foreach (var a in latest)
        {
            var payload = ChainAnchorEngine.BuildPayload(
                a.DeviceId, a.HeadHash, a.HeadTicks, a.RowCount, a.CreatedAtUtc);
            sb.Append(payload).Append('|').AppendLine(a.Signature);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Same anchor export, plus a signed manifest line that seals the whole file (device count,
    /// line count, SHA-256 of the exact lines, export time). Use this variant for off-site
    /// archiving: it makes removing or adding a device's line detectable.
    /// </summary>
    public async Task<string> BuildArchiveExportAsync(string? deviceId, CancellationToken ct = default)
    {
        var sealedText = await BuildSealedExportAsync(deviceId, ct);

        var lines = sealedText
            .Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();

        var createdAt = DateTime.UtcNow;
        var linesHash = ArchiveManifestEngine.ComputeLinesHash(lines);
        var devices = lines
            .Select(l => l.Split('|'))
            .Where(parts => parts.Length > 1)
            .Select(parts => parts[1])
            .Distinct(StringComparer.Ordinal)
            .Count();

        var signature = ArchiveManifestEngine.Sign(devices, lines.Count, linesHash, createdAt, SealKey);
        var manifest = ArchiveManifestEngine.BuildLine(devices, lines.Count, linesHash, createdAt, signature);

        return sealedText.TrimEnd('\n') + "\n" + manifest + "\n";
    }

    /// <summary>
    /// Compares a verified chain with its signed retention root. This is what lets a legitimate
    /// prune stay <c>Intact</c> while a further deletion still fails: the retained start must be
    /// exactly the row the signed root names.
    /// </summary>
    private static void ApplyRetentionRoot(
        SnapshotChainVerification device, EnergySnapshotRetentionRoot? root, string key)
    {
        if (root is null)
        {
            device.RetentionStatus = RetentionRootStatus.None;
            return;
        }

        device.RetentionPrunedRows = root.PrunedRows;
        device.RetentionFirstRetainedTicks = root.FirstRetainedTicks;
        device.RetentionAtUtc = root.CreatedAtUtc;
        device.RetentionNote = root.Note;
        device.RetentionSignatureValid = RetentionRootEngine.Verify(
            root.DeviceId, root.FirstRetainedTicks, root.FirstRetainedPrevHash,
            root.PrunedRows, root.PrunedThroughTicks, root.PrunedThroughHash,
            root.CreatedAtUtc, root.Signature, key);

        if (!device.RetentionSignatureValid)
        {
            device.RetentionStatus = RetentionRootStatus.InvalidSignature;
            device.Status = SnapshotChainStatus.Broken;
            device.BreakReason = "retention_root_invalid_signature";
            device.FirstBreakRow = 1;
            device.FirstBreakTicks = device.FirstSeenTicks;
            return;
        }

        if (device.Status == SnapshotChainStatus.Intact
            && (device.FirstSeenTicks != root.FirstRetainedTicks
                || !string.Equals(
                    device.FirstSeenPrevHash, root.FirstRetainedPrevHash, StringComparison.Ordinal)))
        {
            device.RetentionStatus = RetentionRootStatus.Mismatch;
            device.Status = SnapshotChainStatus.Broken;
            device.BreakReason = "retention_root_mismatch";
            device.BreakExpected = root.FirstRetainedPrevHash;
            device.BreakActual = device.FirstSeenPrevHash;
            device.FirstBreakRow = 1;
            device.FirstBreakTicks = device.FirstSeenTicks;
            return;
        }

        device.RetentionStatus = RetentionRootStatus.Verified;
    }

    private async Task<AnchorStatus> CompareWithAnchorAsync(
        SnapshotChainVerification device, EnergyChainAnchor anchor, CancellationToken ct)
    {
        // A signature that does not verify means the anchor row itself was altered (or the
        // key changed). Either way it no longer proves anything.
        if (!ChainAnchorEngine.Verify(
                anchor.DeviceId, anchor.HeadHash, anchor.HeadTicks, anchor.RowCount,
                anchor.CreatedAtUtc, anchor.Signature, SigningKey))
        {
            return AnchorStatus.InvalidSignature;
        }

        if (device.HeadHash is not null
            && device.HeadTicks == anchor.HeadTicks
            && string.Equals(device.HeadHash, anchor.HeadHash, StringComparison.Ordinal))
        {
            return AnchorStatus.Matches;
        }

        // The anchored row must still exist unchanged. If it does, the chain simply grew.
        var anchoredTs = new DateTime(anchor.HeadTicks, DateTimeKind.Utc);
        var alive = await _db.EnergySnapshots.AsNoTracking()
            .AnyAsync(s => s.DeviceId == device.DeviceId
                           && s.Timestamp == anchoredTs
                           && s.RecordHash == anchor.HeadHash, ct);

        return alive ? AnchorStatus.Extended : AnchorStatus.Mismatch;
    }
}

public sealed class FleetIntegrityReport
{
    public DateTime CheckedAtUtc { get; set; }
    public string? DeviceFilter { get; set; }

    public int DevicesChecked { get; set; }
    public int IntactDevices { get; set; }
    public int BrokenDevices { get; set; }
    public int UnchainedDevices { get; set; }

    public long TotalRows { get; set; }
    public long ChainedRows { get; set; }

    /// <summary>True only when nothing is broken. Unchained legacy data does not count as a break.</summary>
    public bool FleetIntact { get; set; }

    public int AnchoredDevices { get; set; }
    public int AnchorMismatches { get; set; }

    /// <summary>Devices whose history starts at a signed retention root (i.e. were pruned).</summary>
    public int RetentionRootDevices { get; set; }

    /// <summary>Devices whose retained start no longer matches the signed root.</summary>
    public int RetentionMismatches { get; set; }

    /// <summary>False means anchors use a public dev key and are not a real external seal.</summary>
    public bool AnchorKeyConfigured { get; set; }

    public List<SnapshotChainVerification> Devices { get; set; } = new();
}

public sealed class AnchorCreationResult
{
    public DateTime CreatedAtUtc { get; set; }
    public int AnchorsCreated { get; set; }
    public List<string> Skipped { get; set; } = new();

    /// <summary>
    /// Devices the previous seal of which is broken, so sealing was refused. Callers must pass
    /// force + a reason to acknowledge a rewritten history explicitly.
    /// </summary>
    public List<string> Blocked { get; set; } = new();
}
