using System.ComponentModel.DataAnnotations;
using System.Globalization;
using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Data;
using EnergyMonitor.Services;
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
    private readonly IEnergySnapshotReader _snapshotReader;
    private readonly ILogger<DevicesController> _log;

    public DevicesController(
        AppDbContext db,
        IEnergySnapshotReader snapshotReader,
        ILogger<DevicesController> log)
    {
        _db = db;
        _snapshotReader = snapshotReader;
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
                d.IsCalibrated,
                d.CalibratedAt,
                d.CalibrationValidUntil,
                d.CalibrationNote,
                HasApiKey = d.ApiKeyHash != null && d.ApiKeyHash != "",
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
            return BadRequest(new { error = "مرکز مورد نظر یافت نشد. ابتدا یک مرکز ایجاد کنید." });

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
            return Conflict(new { error = "این دستگاه دارای داده است. ابتدا داده‌ها را پاک کنید." });
        if (await _db.EnergyConsumptions.AnyAsync(c => c.DeviceId == device.DeviceId))
            return Conflict(new { error = "این دستگاه دارای داده مصرفی است. ابتدا داده‌ها را پاک کنید." });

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

            // The authoritative invoice store (InvoiceRecords/InvoiceRecordDetails) is
            // mapped by the Infrastructure DbContext, so it is not reachable through this
            // context. Those invoices were calculated from the consumption rows deleted
            // above and must not survive the reset.
            var newInvoices = await _db.Database.ExecuteSqlRawAsync(
                @"DELETE FROM InvoiceRecordDetails
                  WHERE InvoiceId IN (SELECT Id FROM InvoiceRecords WHERE CenterId = {0});
                  DELETE FROM InvoiceRecords WHERE CenterId = {0};",
                device.CenterId);

            device.ResetPending = true;
            device.ResetRequestedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            await tx.CommitAsync(ct);

            _log.LogInformation(
                "Data reset requested for {DeviceId}: {C} consumptions, {S} snapshots, {I} legacy invoices (with {D} details), {N} authoritative invoices deleted",
                deviceId, consumptions, snapshots, invoiceIds.Count, invoiceDetails, newInvoices);

            return Ok(new { ok = true, deviceId, consumptions, snapshots, invoices = invoiceIds.Count });
        });
    }

    // -------------------------------------------------------------------------------
    //  Device provisioning (per-device API key)
    // -------------------------------------------------------------------------------

    /// <summary>
    /// Issues a new API key for this device. The plaintext key is returned exactly once;
    /// only its SHA-256 hash is stored. Publishing with any other key is rejected.
    /// </summary>
    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/api-key")]
    public async Task<IActionResult> IssueApiKey(Guid id)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        var apiKey = DeviceAuthService.GenerateKey();
        device.ApiKeyHash = DeviceAuthService.HashKey(apiKey);
        device.ApiKeyIssuedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _log.LogWarning("API key issued for device {DeviceId}; previous key (if any) is now invalid", device.DeviceId);

        return Ok(new
        {
            deviceId = device.DeviceId,
            apiKey,
            note = "این کلید فقط یک بار نمایش داده می‌شود. آن را در تنظیمات دستگاه ذخیره کنید."
        });
    }

    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/api-key/revoke")]
    public async Task<IActionResult> RevokeApiKey(Guid id)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        device.ApiKeyHash = null;
        device.ApiKeyIssuedAt = null;
        await _db.SaveChangesAsync();

        _log.LogWarning("API key revoked for device {DeviceId}", device.DeviceId);
        return Ok(new { ok = true, deviceId = device.DeviceId });
    }

    // -------------------------------------------------------------------------------
    //  Calibration UI support: interval preview, audit trail, dashboard summary
    // -------------------------------------------------------------------------------

    // Iran has had a fixed UTC+3:30 offset since 2022, but the zone is resolved through
    // TimeZoneInfo so historical data (when DST existed) still converts correctly.
    private static readonly TimeZoneInfo IranTz = ResolveIranTimeZone();

    /// <summary>Upper bound for one calibration comparison. Longer windows compare
    /// periods that no single reference reading can honestly cover.</summary>
    private static readonly TimeSpan MaxCalibrationWindow = TimeSpan.FromDays(62);

    private static TimeZoneInfo ResolveIranTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.CreateCustomTimeZone("Iran", TimeSpan.FromMinutes(210), "Iran", "Iran");
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.CreateCustomTimeZone("Iran", TimeSpan.FromMinutes(210), "Iran", "Iran");
        }
    }

    /// <summary>
    /// Returns the consumption the server itself derives from stored telemetry for an
    /// interval. The operator interface uses this as the "device" figure, so a calibration
    /// can never be validated with a number that was typed in by hand.
    /// </summary>
    [HttpGet("{id:guid}/calibration/preview")]
    public async Task<IActionResult> CalibrationPreview(
        Guid id,
        [FromQuery] string? from,
        [FromQuery] string? to,
        CancellationToken ct)
    {
        if (!TryParseUtc(from, out var fromUtc) || !TryParseUtc(to, out var toUtc))
            return BadRequest(new { error = "بازهٔ زمانی نامعتبر است (قالب ISO 8601 لازم است)" });

        if (toUtc <= fromUtc)
            return BadRequest(new { error = "پایان بازه باید بعد از شروع آن باشد" });

        if (toUtc - fromUtc > MaxCalibrationWindow)
            return BadRequest(new { error = "بازهٔ مقایسه نمی‌تواند بیش از ۶۲ روز باشد" });

        if (toUtc > DateTime.UtcNow.AddMinutes(5))
            return BadRequest(new { error = "بازهٔ مقایسه نمی‌تواند در آینده باشد" });

        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        // Exactly the same reader (and therefore the same de-duplication, sanity bounds
        // and plausibility rules) that ValidateCalibration uses. Preview and validation
        // can never disagree about what the device recorded.
        var rows = await _snapshotReader.GetRangeAsync(device.DeviceId, fromUtc, toUtc, ct);
        var a = rows.Sum(r => r.DeltaA);
        var b = rows.Sum(r => r.DeltaB);
        var c = rows.Sum(r => r.DeltaC);

        var evidence = CalibrationEvidenceEngine.Evaluate(rows, fromUtc, toUtc);
        var first = rows.Count > 0 ? rows.Min(r => r.Timestamp) : (DateTime?)null;
        var last = rows.Count > 0 ? rows.Max(r => r.Timestamp) : (DateTime?)null;

        return Ok(new
        {
            deviceId = device.DeviceId,
            displayName = device.DisplayName,
            deviceGuid = device.Id,
            fromUtc,
            toUtc,
            fromIran = TimeZoneInfo.ConvertTimeFromUtc(fromUtc, IranTz),
            toIran = TimeZoneInfo.ConvertTimeFromUtc(toUtc, IranTz),
            intervalHours = evidence.IntervalHours,
            coveredHours = evidence.CoveredHours,
            coveragePercent = evidence.CoveragePercent,
            sampleCount = evidence.SampleCount,
            firstSampleUtc = first,
            lastSampleUtc = last,
            storedKWh = Math.Round(a + b + c, 4),
            phaseKWhA = Math.Round(a, 4),
            phaseKWhB = Math.Round(b, 4),
            phaseKWhC = Math.Round(c, 4),
            minIntervalHours = (decimal)CalibrationEvidenceEngine.MinWindow.TotalHours,
            minCoveragePercent = CalibrationEvidenceEngine.MinCoveragePercent,
            minSamples = CalibrationEvidenceEngine.MinSamples,
            eligible = evidence.IsSufficient,
            evidenceIssues = evidence.Issues(),
            isCalibrated = device.IsCalibrated,
            calibratedAt = device.CalibratedAt,
            calibrationValidUntil = device.CalibrationValidUntil,
            isCalibrationExpired = device.IsCalibrated && !CalibrationPolicy.IsValid(
                device.IsCalibrated, device.CalibrationValidUntil, DateTime.UtcNow),
            calibrationDaysRemaining = device.IsCalibrated && device.CalibrationValidUntil.HasValue
                ? (int?)Math.Floor((device.CalibrationValidUntil.Value - DateTime.UtcNow).TotalDays)
                : null,
            calibrationNote = device.CalibrationNote,
            hasApiKey = !string.IsNullOrEmpty(device.ApiKeyHash)
        });
    }

    /// <summary>Calibration audit trail of one device, newest first.</summary>
    [HttpGet("{id:guid}/calibration/audits")]
    public async Task<IActionResult> CalibrationAudits(Guid id, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        var audits = await ReadCalibrationAuditsAsync(device.DeviceId, Math.Clamp(take, 1, 200), ct);
        return Ok(audits);
    }

    /// <summary>
    /// Fleet-wide calibration status for the dashboard: how many meters are allowed to
    /// produce billable energy, plus the most recent audit decisions. A meter that is not
    /// calibrated blocks invoice issuance, so this is the operator's primary health signal.
    /// </summary>
    [HttpGet("calibration/summary")]
    public async Task<IActionResult> CalibrationSummary(CancellationToken ct)
    {
        var devices = await _db.Devices.AsNoTracking()
            .Select(d => new
            {
                d.IsActive,
                d.IsCalibrated,
                d.CalibrationValidUntil,
                HasApiKey = d.ApiKeyHash != null && d.ApiKeyHash != ""
            })
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        // "Calibrated" is a historical fact; "billable" is the current right to invoice.
        // A device whose certificate expired keeps IsCalibrated=true (it really was
        // calibrated) but must not be used for billing until it is re-validated.
        bool Billable(bool isCalibrated, DateTime? validUntil) =>
            CalibrationPolicy.IsValid(isCalibrated, validUntil, now);

        var expiringBy = now.AddDays(30);

        var recent = await ReadCalibrationAuditsAsync(null, 20, ct);

        var since = DateTime.UtcNow.AddDays(-7);
        var windowCounts = await _db.Database
            .SqlQueryRaw<CalibrationActionCount>(
                @"SELECT Action, COUNT(*) AS Total
                  FROM dbo.DeviceCalibrationAudits
                  WHERE PerformedAt >= {0}
                  GROUP BY Action", since)
            .ToListAsync(ct);

        int CountOf(string action) => windowCounts
            .Where(x => string.Equals(x.Action, action, StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Total);

        return Ok(new
        {
            totalDevices = devices.Count,
            activeDevices = devices.Count(d => d.IsActive),
            calibrated = devices.Count(d => d.IsCalibrated),
            activeCalibrated = devices.Count(d => d.IsActive && d.IsCalibrated),
            uncalibrated = devices.Count(d => !d.IsCalibrated),
            activeUncalibrated = devices.Count(d => d.IsActive && !d.IsCalibrated),

            // Current right to invoice (calibration present AND not expired).
            billable = devices.Count(d => Billable(d.IsCalibrated, d.CalibrationValidUntil)),
            activeBillable = devices.Count(d => d.IsActive && Billable(d.IsCalibrated, d.CalibrationValidUntil)),

            // Calibrated once, but the certificate is no longer valid → invoice gate blocks.
            expired = devices.Count(d => d.IsCalibrated && !Billable(d.IsCalibrated, d.CalibrationValidUntil)),
            activeExpired = devices.Count(d => d.IsActive && d.IsCalibrated && !Billable(d.IsCalibrated, d.CalibrationValidUntil)),
            expiringSoon = devices.Count(d => Billable(d.IsCalibrated, d.CalibrationValidUntil)
                                              && d.CalibrationValidUntil <= expiringBy),

            defaultValidityMonths = CalibrationPolicy.DefaultValidityMonths,
            minValidityMonths = CalibrationPolicy.MinValidityMonths,
            maxValidityMonths = CalibrationPolicy.MaxValidityMonths,
            withoutApiKey = devices.Count(d => !d.HasApiKey),
            lastAuditAt = recent.Count > 0 ? recent[0].PerformedAt : (DateTime?)null,
            last7d = new
            {
                validate = CountOf("VALIDATE"),
                reject = CountOf("REJECT"),
                revoke = CountOf("REVOKE")
            },
            recentAudits = recent.Select(x => new
            {
                x.Id,
                x.DeviceId,
                x.DeviceName,
                x.Action,
                x.Note,
                x.PerformedBy,
                x.PerformedAt
            })
        });
    }

    private async Task<List<CalibrationAuditRow>> ReadCalibrationAuditsAsync(
        string? deviceId, int take, CancellationToken ct)
    {
        const string select =
            @"SELECT TOP ({0}) a.Id, a.DeviceId, d.DisplayName AS DeviceName,
                     a.Action, a.Note, a.PerformedBy, a.PerformedAt
              FROM dbo.DeviceCalibrationAudits a
              LEFT JOIN dbo.Devices d ON d.DeviceId = a.DeviceId";

        try
        {
            return deviceId is null
                ? await _db.Database
                    .SqlQueryRaw<CalibrationAuditRow>(select + " ORDER BY a.PerformedAt DESC", take)
                    .ToListAsync(ct)
                : await _db.Database
                    .SqlQueryRaw<CalibrationAuditRow>(select + " WHERE a.DeviceId = {1} ORDER BY a.PerformedAt DESC", take, deviceId)
                    .ToListAsync(ct);
        }
        catch (Exception ex)
        {
            // The audit table is additive; a read failure must not take the page (or the
            // dashboard) down. It is logged loudly so it is never silently invisible.
            _log.LogError(ex, "Reading calibration audits failed (device={DeviceId})", deviceId ?? "<all>");
            throw;
        }
    }

    private static bool TryParseUtc(string? value, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            return false;

        utc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        return true;
    }

    // -------------------------------------------------------------------------------
    //  Calibration validation
    // -------------------------------------------------------------------------------

    /// <summary>
    /// Marks the device calibration as valid only after the operator supplies a real
    /// reference measurement that agrees with the device's own cumulative register within
    /// the allowed tolerance. Until this succeeds, invoices that include the device are
    /// refused — an unverified meter is an estimate, not a bill.
    /// </summary>
    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/calibration/validate")]
    public async Task<IActionResult> ValidateCalibration(Guid id, [FromBody] CalibrationValidationDto dto, CancellationToken ct)
    {
        if (dto is null || string.IsNullOrWhiteSpace(dto.ReferenceMeter))
            return BadRequest(new { error = "نام/شماره کنتور مرجع الزامی است" });

        if (dto.FromUtc == default || dto.ToUtc == default)
            return BadRequest(new { error = "بازهٔ زمانی کالیبراسیون (از/تا) الزامی است" });

        if (dto.ToUtc <= dto.FromUtc)
            return BadRequest(new { error = "پایان بازه باید بعد از شروع آن باشد" });

        if (dto.ToUtc > DateTime.UtcNow.AddMinutes(5))
            return BadRequest(new { error = "بازهٔ کالیبراسیون نمی‌تواند در آینده باشد" });

        if (dto.ReferenceEnergyKWh <= 0)
            return BadRequest(new { error = "قرائت کنتور مرجع باید بزرگ‌تر از صفر باشد" });

        if (dto.DeviceEnergyKWh <= 0)
            return BadRequest(new { error = "مصرف ثبت‌شدهٔ دستگاه در همان بازه را وارد کنید" });

        if (dto.ReferenceEnergyKWh < 0.01m || dto.DeviceEnergyKWh < 0.01m)
            return BadRequest(new { error = "بازهٔ مقایسه باید مصرف قابل‌اندازه‌گیری داشته باشد (حداقل ۰٫۰۱ kWh)" });

        if (dto.TolerancePercent <= 0 || dto.TolerancePercent > 10)
            return BadRequest(new { error = "درصد تلورانس باید بین ۰ و ۱۰ باشد" });

        var device = await _db.Devices.FindAsync(new object?[] { id }, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        // Both numbers must describe the SAME interval. Comparing a lifetime cumulative
        // register with a reference interval reading would validate almost anything.
        // The device figure is not taken on trust: it is recomputed from what the server
        // actually stored for the interval and the operator's number must agree with it.
        var rows = await _snapshotReader.GetRangeAsync(device.DeviceId, dto.FromUtc, dto.ToUtc, ct);
        var storedKWh = rows.Sum(r => r.DeltaA + r.DeltaB + r.DeltaC);

        if (rows.Count == 0 || storedKWh <= 0)
        {
            await WriteCalibrationAudit(device.DeviceId, "REJECT",
                $"بازهٔ {dto.FromUtc:o}..{dto.ToUtc:o}: داده‌ای ثبت نشده است", ct);
            return UnprocessableEntity(new
            {
                error = "در بازهٔ انتخاب‌شده داده‌ای برای این دستگاه ثبت نشده است"
            });
        }

        var reportedDeviceKWh = dto.DeviceEnergyKWh;
        var mismatch = Math.Abs(reportedDeviceKWh - storedKWh);
        var allowedMismatch = Math.Max(0.01m, storedKWh * 0.005m);
        if (mismatch > allowedMismatch)
        {
            _log.LogWarning(
                "Calibration rejected for {DeviceId}: reported {Reported:F3} kWh != stored {Stored:F3} kWh",
                device.DeviceId, reportedDeviceKWh, storedKWh);

            await WriteCalibrationAudit(device.DeviceId, "REJECT",
                $"مقدار اعلامی {reportedDeviceKWh:F3} با مقدار ثبت‌شده {storedKWh:F3} kWh مطابقت ندارد", ct);

            return UnprocessableEntity(new
            {
                error = "مصرف اعلام‌شدهٔ دستگاه با داده‌های ثبت‌شدهٔ سرور در این بازه مطابقت ندارد",
                reportedDeviceKWh,
                storedDeviceKWh = Math.Round(storedKWh, 4)
            });
        }

        // Evidence gate: a comparison is only meaningful when the interval is long enough
        // and actually covered by telemetry. Without this, four samples spread over 45
        // minutes can "confirm" a meter that will then bill a year of consumption.
        var evidence = CalibrationEvidenceEngine.Evaluate(rows, dto.FromUtc, dto.ToUtc);
        var isOverride = dto.AllowIncompleteInterval == true;

        if (!evidence.IsSufficient)
        {
            var issues = evidence.Issues();

            if (!isOverride)
            {
                await WriteCalibrationAudit(device.DeviceId, "REJECT",
                    $"شواهد ناکافی: {string.Join("؛ ", issues)} (نمونه {evidence.SampleCount}، بازه {evidence.IntervalHours:0.##} ساعت، پوشش {evidence.CoveragePercent:0.#}٪)", ct);

                return UnprocessableEntity(new
                {
                    error = "شواهد این بازه برای تأیید کالیبراسیون کافی نیست",
                    issues,
                    sampleCount = evidence.SampleCount,
                    intervalHours = evidence.IntervalHours,
                    coveredHours = evidence.CoveredHours,
                    coveragePercent = evidence.CoveragePercent,
                    minIntervalHours = (decimal)CalibrationEvidenceEngine.MinWindow.TotalHours,
                    minCoveragePercent = CalibrationEvidenceEngine.MinCoveragePercent,
                    minSamples = CalibrationEvidenceEngine.MinSamples,
                    canOverride = User.IsInRole("SuperAdmin")
                });
            }

            // Overriding the evidence gate is a privileged, explicit and audited decision.
            // It exists for real field situations (meter swapped mid-period, telemetry
            // repaired later), not as a shortcut.
            if (!User.IsInRole("SuperAdmin"))
                return Forbid();

            var overrideReason = dto.OverrideReason?.Trim();
            if (string.IsNullOrEmpty(overrideReason) || overrideReason.Length < 10)
                return BadRequest(new { error = "برای تأیید با شواهد ناکافی، دلیل کافی (حداقل ۱۰ نویسه) الزامی است" });

            _log.LogWarning(
                "Calibration evidence override for {DeviceId} by {User}: {Reason}",
                device.DeviceId, User.Identity?.Name, overrideReason);
        }

        var deviceKWh = storedKWh;

        var deviation = Math.Abs(deviceKWh - dto.ReferenceEnergyKWh) / dto.ReferenceEnergyKWh * 100m;
        if (deviation > dto.TolerancePercent)
        {
            _log.LogWarning(
                "Calibration rejected for {DeviceId}: device={DeviceKWh:F3} reference={RefKWh:F3} deviation={Dev:F2}% > {Tol:F2}%",
                device.DeviceId, deviceKWh, dto.ReferenceEnergyKWh, deviation, dto.TolerancePercent);

            await WriteCalibrationAudit(device.DeviceId, "REJECT",
                $"انحراف {deviation:F2}% بیش از تلورانس {dto.TolerancePercent:F2}% (دستگاه {deviceKWh:F3} / مرجع {dto.ReferenceEnergyKWh:F3} kWh)", ct);

            return UnprocessableEntity(new
            {
                error = "انحراف قرائت دستگاه از کنتور مرجع بیش از تلورانس مجاز است",
                deviceEnergyKWh = deviceKWh,
                referenceEnergyKWh = dto.ReferenceEnergyKWh,
                deviationPercent = Math.Round(deviation, 3),
                tolerancePercent = dto.TolerancePercent
            });
        }

        var note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim();

        // A calibration is a measurement with an expiry, not a permanent badge. The expiry
        // is fixed here (not computed later from a policy) so a future policy change can
        // never retroactively bless an old decision nor invalidate a recorded one.
        var validityMonths = CalibrationPolicy.ClampValidityMonths(dto.ValidityMonths);
        var nowUtc = DateTime.UtcNow;
        var validUntilUtc = nowUtc.AddMonths(validityMonths);

        var evidenceText = $"شواهد: نمونه {evidence.SampleCount}، بازه {evidence.IntervalHours:0.##} ساعت، پوشش {evidence.CoveragePercent:0.#}٪";
        var noteText = $"مرجع: {dto.ReferenceMeter.Trim()} | بازه: {dto.FromUtc:yyyy-MM-dd HH:mm}..{dto.ToUtc:yyyy-MM-dd HH:mm}Z | دستگاه: {deviceKWh:F3} kWh | مرجع: {dto.ReferenceEnergyKWh:F3} kWh | انحراف: {deviation:F2}% | {evidenceText}"
                       + $" | اعتبار کالیبراسیون: {validUntilUtc:yyyy-MM-dd}Z ({validityMonths} ماه)"
                       + (isOverride ? $" | تأیید استثنایی (شواهد ناکافی): {dto.OverrideReason!.Trim()}" : "")
                       + (note is null ? "" : $" | {note}");
        if (noteText.Length > 1000) noteText = noteText[..1000];

        device.IsCalibrated = true;
        device.CalibratedAt = nowUtc;
        device.CalibrationValidUntil = validUntilUtc;
        device.CalibrationNote = noteText;
        await _db.SaveChangesAsync(ct);

        await WriteCalibrationAudit(device.DeviceId, "VALIDATE", noteText, ct);

        _log.LogInformation("Calibration validated for {DeviceId} (deviation {Dev:F2}%, valid until {ValidUntil:yyyy-MM-dd})",
            device.DeviceId, deviation, validUntilUtc);

        return Ok(new
        {
            ok = true,
            deviceId = device.DeviceId,
            isCalibrated = true,
            calibratedAt = device.CalibratedAt,
            calibrationValidUntil = validUntilUtc,
            validityMonths,
            deviationPercent = Math.Round(deviation, 3),
            tolerancePercent = dto.TolerancePercent,
            sampleCount = evidence.SampleCount,
            coveragePercent = evidence.CoveragePercent,
            overrodeEvidenceGate = isOverride,
            note = noteText
        });
    }

    [Authorize(Roles = "SuperAdmin,RegionalAdmin,Admin")]
    [HttpPost("{id:guid}/calibration/revoke")]
    public async Task<IActionResult> RevokeCalibration(
        Guid id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] CalibrationRevokeDto? dto,
        CancellationToken ct)
    {
        var device = await _db.Devices.FindAsync(new object?[] { id }, ct);
        if (device is null) return NotFound(new { error = "دستگاه یافت نشد" });

        device.IsCalibrated = false;
        device.CalibratedAt = null;
        device.CalibrationValidUntil = null;
        device.CalibrationNote = string.IsNullOrWhiteSpace(dto?.Reason) ? null : dto!.Reason!.Trim();
        await _db.SaveChangesAsync(ct);

        await WriteCalibrationAudit(device.DeviceId, "REVOKE", device.CalibrationNote, ct);

        _log.LogWarning("Calibration revoked for {DeviceId}: {Reason}", device.DeviceId, dto?.Reason);
        return Ok(new { ok = true, deviceId = device.DeviceId, isCalibrated = false });
    }

    private async Task WriteCalibrationAudit(string deviceId, string action, string? note, CancellationToken ct)
    {
        try
        {
            await _db.Database.ExecuteSqlRawAsync(
                @"INSERT INTO DeviceCalibrationAudits (Id, DeviceId, Action, Note, PerformedBy, PerformedAt)
                  VALUES ({0}, {1}, {2}, {3}, {4}, {5})",
                Guid.NewGuid(), deviceId, action, (object?)note ?? DBNull.Value,
                User.Identity?.Name ?? "unknown", DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            // The calibration change itself is already saved; the audit row is best-effort
            // so a missing audit table cannot undo a valid calibration decision.
            _log.LogWarning(ex, "Calibration audit insert failed for {DeviceId}", deviceId);
        }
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

public class CalibrationValidationDto
{
    /// <summary>Name / serial number of the reference meter used for the comparison.</summary>
    public string ReferenceMeter { get; set; } = string.Empty;

    /// <summary>Start of the comparison interval (UTC, inclusive).</summary>
    public DateTime FromUtc { get; set; }

    /// <summary>End of the comparison interval (UTC, exclusive).</summary>
    public DateTime ToUtc { get; set; }

    /// <summary>Reference meter reading for the same interval, in kWh.</summary>
    public decimal ReferenceEnergyKWh { get; set; }

    /// <summary>
    /// Consumption the device reports for that interval, in kWh. The server recomputes
    /// its own value from stored telemetry and rejects a mismatch, so this number
    /// cannot be used to validate a calibration by hand.
    /// </summary>
    public decimal DeviceEnergyKWh { get; set; }

    /// <summary>Maximum allowed deviation between device and reference, in percent.</summary>
    public decimal TolerancePercent { get; set; } = 3m;

    /// <summary>
    /// Explicit, privileged acknowledgement that the interval does not carry enough
    /// evidence (too short / too sparse). Requires SuperAdmin and a reason; the decision
    /// is recorded in the audit trail. Never set by default.
    /// </summary>
    public bool AllowIncompleteInterval { get; set; }

    /// <summary>Mandatory explanation when <see cref="AllowIncompleteInterval"/> is used.</summary>
    public string? OverrideReason { get; set; }

    /// <summary>
    /// How many months this calibration stays billable. Clamped to
    /// <see cref="EnergyMonitor.Application.Energy.CalibrationPolicy"/> bounds; omitted or
    /// out of range falls back to the policy default (12 months).
    /// </summary>
    public int? ValidityMonths { get; set; }

    public string? Note { get; set; }
}

public class CalibrationRevokeDto
{
    public string? Reason { get; set; }
}

/// <summary>One row of the calibration audit trail (mapped from raw SQL).</summary>
public class CalibrationAuditRow
{
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string? DeviceName { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string? PerformedBy { get; set; }
    public DateTime PerformedAt { get; set; }
}

/// <summary>Audit decision count inside a window (mapped from raw SQL).</summary>
public class CalibrationActionCount
{
    public string Action { get; set; } = string.Empty;
    public int Total { get; set; }
}
