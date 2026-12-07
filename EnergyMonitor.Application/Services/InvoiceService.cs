using System.Text.Json;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using EnergyMonitor.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace EnergyMonitor.Application.Services;

public class InvoiceService : IInvoiceService
{
    private readonly IInvoiceRepository _invoiceRepo;
    private readonly ICenterRepository _centerRepo;
    private readonly IDeviceRepository _deviceRepo;
    private readonly ITariffRepository _tariffRepo;
    private readonly IBillingService _billing;
    private readonly IEnergyReconciliationService _reconciliation;
    private readonly IBillingEvidenceVerifier _evidence;
    private readonly IUnitOfWork _uow;
    private readonly ILogger<InvoiceService> _log;

    public InvoiceService(
        IInvoiceRepository invoiceRepo,
        ICenterRepository centerRepo,
        IDeviceRepository deviceRepo,
        ITariffRepository tariffRepo,
        IBillingService billing,
        IEnergyReconciliationService reconciliation,
        IBillingEvidenceVerifier evidence,
        IUnitOfWork uow,
        ILogger<InvoiceService> log)
    {
        _invoiceRepo = invoiceRepo;
        _centerRepo = centerRepo;
        _deviceRepo = deviceRepo;
        _tariffRepo = tariffRepo;
        _billing = billing;
        _reconciliation = reconciliation;
        _evidence = evidence;
        _uow = uow;
        _log = log;
    }

    public async Task<SaveInvoiceResult> SaveInvoiceAsync(SaveInvoiceRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.FromDate) || string.IsNullOrWhiteSpace(request.ToDate))
            return new SaveInvoiceResult { Success = false, Error = "بازه تاریخ الزامی است" };

        if (request.IdempotencyKey.HasValue)
        {
            var existing = await _invoiceRepo.GetByIdempotencyKeyAsync(request.IdempotencyKey.Value, ct);
            if (existing != null)
                return new SaveInvoiceResult { Success = true, Invoice = existing, IsDuplicate = true };
        }

        var center = await _centerRepo.GetByIdAsync(request.CenterId, ct);
        if (center is null)
            return new SaveInvoiceResult { Success = false, Error = "مرکز یافت نشد" };

        // The device must exist and belong to the center; CalculateAsync re-validates this.
        if (!string.IsNullOrWhiteSpace(request.DeviceId))
        {
            var device = await _deviceRepo.GetByDeviceIdAsync(request.DeviceId, ct);
            if (device is null || device.CenterId != center.Id)
                return new SaveInvoiceResult { Success = false, Error = "دستگاه مشخص شده برای این مرکز یافت نشد" };
        }

        Guid tariffId;
        if (request.TariffId.HasValue && request.TariffId.Value != Guid.Empty)
            tariffId = request.TariffId.Value;
        else if (center.TariffId.HasValue)
            tariffId = center.TariffId.Value;
        else
            return new SaveInvoiceResult { Success = false, Error = "مرکز فاقد تعرفه است" };

        var tariff = await _tariffRepo.GetByIdAsync(tariffId, ct);
        if (tariff is null)
            return new SaveInvoiceResult { Success = false, Error = "تعرفه یافت نشد" };

        var billingRequest = new BillingCalculationRequest
        {
            CenterId = request.CenterId,
            DeviceId = string.IsNullOrWhiteSpace(request.DeviceId) ? null : request.DeviceId,
            TariffId = request.TariffId,
            FromDate = request.FromDate,
            ToDate = request.ToDate
        };

        BillingCalculationResult billing;
        try
        {
            billing = await _billing.CalculateAsync(billingRequest, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Billing calculation failed for center {CenterId}", center.Id);
            return new SaveInvoiceResult { Success = false, Error = "خطا در محاسبه صورت‌حساب" };
        }

        // Calibration is no longer a hard gate. The supported way to operate the meter is
        // manual multiplicative calibration: the operator measures a real current/voltage
        // and stores the factor on the device, and every number the device sends is already
        // calibrated. The reference-meter certificate is an OPTIONAL seal, so a device
        // without one is billable — but only after the operator explicitly acknowledges it.
        //
        // Why keep the acknowledgement at all: without it an automated caller could issue
        // an authoritative invoice from a unit that was reset, replaced or never set up,
        // and nobody would be able to tell later that this was a conscious decision.
        if (!billing.AllDevicesCalibrated)
        {
            var parts = new List<string>();
            if (billing.UncalibratedDeviceIds.Count > 0)
                parts.Add("بدون گواهی مرجع: " + string.Join("، ", billing.UncalibratedDeviceIds));
            if (billing.ExpiredCalibrationDeviceIds.Count > 0)
                parts.Add("گواهی منقضی: " + string.Join("، ", billing.ExpiredCalibrationDeviceIds));

            var devices = parts.Count > 0 ? string.Join(" | ", parts) : "نامشخص";

            if (!request.AcknowledgeUncalibrated)
            {
                _log.LogWarning(
                    "Invoice blocked for center {CenterId}: calibration not acknowledged ({Devices})",
                    center.Id, devices);
                return new SaveInvoiceResult
                {
                    Success = false,
                    Error = $"کالیبراسیون این دستگاه‌ها گواهی مرجع ندارد ({devices}). "
                            + "برای صدور، تیک «می‌پذیرم» را بزنید یا کالیبراسیون را تأیید کنید."
                };
            }

            _log.LogWarning(
                "Invoice issued for center {CenterId} with calibration NOT validated against a reference meter "
                + "(acknowledged by the operator): {Devices}",
                center.Id, devices);
        }

        // Completeness gate: a calibrated meter that was offline for part of the period
        // did not measure that part. Issuing a "final" invoice would silently drop the
        // unbilled energy, so the period must be covered before it can be billed.
        if (!billing.AllDevicesComplete)
        {
            var details = billing.DataQuality
                .Where(q => !q.IsComplete)
                .Select(q => $"{q.DeviceId} (پوشش {q.CoveragePercent:0.#}٪، بزرگ‌ترین شکاف {q.MaxGapHours:0.##} ساعت)")
                .ToList();
            var detailText = details.Count > 0 ? string.Join("، ", details) : "نامشخص";
            _log.LogWarning("Invoice refused for center {CenterId}: incomplete period for {Details}",
                center.Id, detailText);
            return new SaveInvoiceResult
            {
                Success = false,
                Error = $"صدور صورت‌حساب ممکن نیست: دادهٔ این دوره کامل نیست: {detailText}. "
                        + "پوشش داده باید حداقل ۹۵٪ و بزرگ‌ترین شکاف حداکثر ۲ ساعت باشد."
            };
        }

        // Integrity gate: the derived consumption rows are a deterministic projection of the
        // raw cumulative counters in EnergySnapshots, but they are ordinary editable rows.
        // Recompute the counter total for the exact period and refuse to issue when the billed
        // number diverges materially. This is what makes an edited/duplicated/fabricated
        // consumption row unable to silently change an invoice.
        var integrityProblems = new List<string>();
        foreach (var deviceId in billing.DataQuality.Select(q => q.DeviceId).Distinct())
        {
            var audit = await _reconciliation.AuditCountersAsync(
                deviceId, billing.FromUtc, billing.ToUtc, ct);

            if (!audit.IsConsistent)
            {
                integrityProblems.Add(
                    $"{deviceId} (کنتور {audit.CounterKWh:0.###} کیلووات‌ساعت / صورت‌حساب {audit.BilledKWh:0.###} کیلووات‌ساعت، اختلاف {audit.DifferenceKWh:0.###})");
            }
        }

        if (integrityProblems.Count > 0)
        {
            var detailText = string.Join("، ", integrityProblems);
            _log.LogError("Invoice refused for center {CenterId}: counter/consumption divergence: {Details}",
                center.Id, detailText);
            return new SaveInvoiceResult
            {
                Success = false,
                Error = $"صدور صورت‌حساب ممکن نیست: عدد صورت‌حساب با شمارندهٔ خام کنتور هم‌خوانی ندارد: {detailText}. "
                        + "این نشانهٔ تغییر یا تکثیر دادهٔ محاسبه‌شده است؛ ابتدا بازسازی از روی دادهٔ خام را بررسی کنید."
            };
        }

        // Evidence gate: the numbers above are only trustworthy if the raw rows they came from
        // are still the rows that were written and still match the externally sealed head.
        // A consistent-but-fabricated history (all hashes recomputed) is caught only by the
        // anchor; an edited channel value is caught by the row hash. Both refuse the invoice.
        var evidenceProblems = new List<string>();
        foreach (var deviceId in billing.DataQuality.Select(q => q.DeviceId).Distinct())
        {
            var issues = await _evidence.VerifyAsync(deviceId, billing.FromUtc, billing.ToUtc, ct);
            foreach (var issue in issues)
                evidenceProblems.Add($"{deviceId}: {issue.Detail}");
        }

        if (evidenceProblems.Count > 0)
        {
            var detailText = string.Join("، ", evidenceProblems);
            _log.LogError("Invoice refused for center {CenterId}: snapshot evidence failed: {Details}",
                center.Id, detailText);
            return new SaveInvoiceResult
            {
                Success = false,
                Error = $"صدور صورت‌حساب ممکن نیست: اصالت دادهٔ خام این دوره تأیید نشد: {detailText}. "
                        + "پس از بررسی و بازگردانی دادهٔ صحیح، تاریخچه را دوباره مهر (Anchor) کنید."
            };
        }

        // Apply overrides from request
        if (request.Overrides is not null && request.Overrides.Count > 0)
        {
            ApplyOverrides(billing, request.Overrides);
        }

        await _uow.BeginTransactionAsync(ct);

        try
        {
            var invoiceNumber = await _invoiceRepo.GetNextInvoiceNumberAsync(ct);

            var invoice = new Invoice
            {
                InvoiceNumber = invoiceNumber,
                CenterId = center.Id,
                DeviceId = billing.DeviceId,
                TariffId = tariff.Id,
                IdempotencyKey = request.IdempotencyKey,
                FromDate = request.FromDate,
                ToDate = request.ToDate,
                Days = billing.Days,
                Months = billing.Months,
                TotalKWh = billing.TotalKWh,
                EnergyCost = billing.EnergyCost,
                MonthlyFixedFeeTotal = billing.MonthlyFixedFeeTotal,
                ReactivePenalty = billing.ReactivePenalty,
                PeakPenalty = billing.PeakPenalty > 0 ? billing.PeakPenalty : null,
                OffPeakDiscount = billing.OffPeakDiscount > 0 ? billing.OffPeakDiscount : null,
                Article16Cost = billing.Article16Cost > 0 ? billing.Article16Cost : null,
                DemandCost = billing.DemandCost > 0 ? billing.DemandCost : null,
                TollAmount = billing.TollAmount > 0 ? billing.TollAmount : null,
                SubTotal = billing.SubTotal,
                TaxAmount = billing.TaxAmount,
                GrandTotal = billing.GrandTotal,
                Status = InvoiceStatus.Final,
                DataQualityJson = JsonSerializer.Serialize(new
                {
                    issuedAtUtc = DateTime.UtcNow,
                    minCoveragePercent = 95m,
                    maxGapHours = 2m,
                    devices = billing.DataQuality.Select(q => new
                    {
                        q.DeviceId,
                        q.PeriodHours,
                        q.CoveredHours,
                        q.CoveragePercent,
                        q.MaxGapHours,
                        q.MissingHours,
                        q.SampleCount,
                        q.IsComplete,
                        q.RecoveredHours,
                        q.RecoveredKWh,
                        q.Issues
                    })
                }),
                CreatedByUserId = request.CreatedByUserId,
                TariffSnapshot = new TariffSnapshot
                {
                    OriginalTariffId = tariff.Id,
                    TariffName = tariff.Name,
                    SummerOffPeakStart = GetSummerOffPeakStart(tariff, billing),
                    SummerOffPeakEnd = GetSummerOffPeakEnd(tariff, billing),
                    SummerMidPeakStart = GetSummerMidPeakStart(tariff, billing),
                    SummerMidPeakEnd = GetSummerMidPeakEnd(tariff, billing),
                    SummerPeakStart = GetSummerPeakStart(tariff, billing),
                    SummerPeakEnd = GetSummerPeakEnd(tariff, billing),
                    WinterOffPeakStart = GetWinterOffPeakStart(tariff, billing),
                    WinterOffPeakEnd = GetWinterOffPeakEnd(tariff, billing),
                    WinterMidPeakStart = GetWinterMidPeakStart(tariff, billing),
                    WinterMidPeakEnd = GetWinterMidPeakEnd(tariff, billing),
                    WinterPeakStart = GetWinterPeakStart(tariff, billing),
                    WinterPeakEnd = GetWinterPeakEnd(tariff, billing),
                    OffPeakRate = billing.OffPeakRate,
                    MidPeakRate = billing.MidPeakRate,
                    PeakRate = billing.PeakRate,
                    MonthlyFixedFee = billing.MonthlyFixedFee,
                    ReactivePenaltyThreshold = billing.ReactivePenaltyThreshold,
                    ReactivePenaltyMultiplier = billing.ReactivePenaltyMultiplier,

                    // Derivation snapshot
                    ConsumerTypeCode = billing.ConsumerTypeCode,
                    ConsumerTypeName = billing.ConsumerTypeName,
                    Year = billing.Year,
                    BaseEcaRate = billing.BaseEcaRate,
                    EcaCoefficient = billing.EcaCoefficient,
                    TouOffPeakMultiplier = billing.TouOffPeakMultiplier,
                    TouMidPeakMultiplier = billing.TouMidPeakMultiplier,
                    TouPeakMultiplier = billing.TouPeakMultiplier,
                    EffectiveOffPeakRate = billing.EffectiveOffPeakRate,
                    EffectiveMidPeakRate = billing.EffectiveMidPeakRate,
                    EffectivePeakRate = billing.EffectivePeakRate,
                    PeakPenaltyAmount = billing.PeakPenalty > 0 ? billing.PeakPenalty : null,
                    OffPeakDiscountAmount = billing.OffPeakDiscount > 0 ? billing.OffPeakDiscount : null,
                    Article16Amount = billing.Article16Cost > 0 ? billing.Article16Cost : null,
                    DemandCost = billing.DemandCost > 0 ? billing.DemandCost : null,
                    TotalPenaltyBeforeTax = billing.ReactivePenalty + billing.PeakPenalty + billing.Article16Cost - billing.OffPeakDiscount > 0
                        ? billing.ReactivePenalty + billing.PeakPenalty + billing.Article16Cost - billing.OffPeakDiscount : null,

                    OverrideDetailsJson = request.Overrides is not null && request.Overrides.Count > 0
                        ? JsonSerializer.Serialize(request.Overrides) : null
                }
            };

            // Per-period breakdown
            var periods = new[] {
                ("OffPeak", billing.OffPeakKWh, billing.OffPeakRate, billing.OffPeakCost),
                ("MidPeak", billing.MidPeakKWh, billing.MidPeakRate, billing.MidPeakCost),
                ("Peak",    billing.PeakKWh,    billing.PeakRate,    billing.PeakCost)
            };
            foreach (var (periodType, kwh, rate, cost) in periods)
            {
                if (kwh > 0)
                {
                    invoice.Details.Add(new InvoiceDetail
                    {
                        Phase = "Total",
                        PeriodType = periodType,
                        KWh = kwh,
                        RatePerKWh = rate,
                        Amount = cost
                    });
                }
            }

            // Per-phase breakdown
            var phases = new[] { ("A", billing.PhaseA), ("B", billing.PhaseB), ("C", billing.PhaseC) };
            foreach (var (phaseName, phase) in phases)
            {
                if (phase.OffPeak > 0)
                    invoice.Details.Add(new InvoiceDetail { Phase = phaseName, PeriodType = "OffPeak", KWh = phase.OffPeak, RatePerKWh = billing.OffPeakRate, Amount = Math.Round(phase.OffPeak * billing.OffPeakRate, 0) });
                if (phase.MidPeak > 0)
                    invoice.Details.Add(new InvoiceDetail { Phase = phaseName, PeriodType = "MidPeak", KWh = phase.MidPeak, RatePerKWh = billing.MidPeakRate, Amount = Math.Round(phase.MidPeak * billing.MidPeakRate, 0) });
                if (phase.Peak > 0)
                    invoice.Details.Add(new InvoiceDetail { Phase = phaseName, PeriodType = "Peak", KWh = phase.Peak, RatePerKWh = billing.PeakRate, Amount = Math.Round(phase.Peak * billing.PeakRate, 0) });
            }

            _invoiceRepo.Add(invoice);
            await _uow.SaveChangesAsync(ct);
            await _uow.CommitTransactionAsync(ct);

            _log.LogInformation("Invoice {InvoiceNumber} created for center {CenterId}: {TotalKWh:F3} kWh, {GrandTotal:N0} IRR",
                invoiceNumber, center.Id, billing.TotalKWh, billing.GrandTotal);

            return new SaveInvoiceResult { Success = true, Invoice = invoice };
        }
        catch (Exception ex)
        {
            await _uow.RollbackTransactionAsync(ct);

            // A concurrent request with the same idempotency key won the unique index:
            // return its invoice instead of failing the operator's click.
            if (request.IdempotencyKey.HasValue && IsDuplicateKey(ex))
            {
                var existing = await _invoiceRepo.GetByIdempotencyKeyAsync(request.IdempotencyKey.Value, ct);
                if (existing is not null)
                    return new SaveInvoiceResult { Success = true, Invoice = existing, IsDuplicate = true };
            }

            _log.LogError(ex, "Failed to save invoice for center {CenterId}", center.Id);
            return new SaveInvoiceResult { Success = false, Error = "خطا در ذخیره صورتحساب" };
        }
    }

    private static bool IsDuplicateKey(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var msg = e.Message;
            if (msg.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("UNIQUE KEY", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("IX_InvoiceRecords", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("Cannot insert duplicate", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Applies manual overrides coherently.
    ///
    /// The old implementation overwrote every field it touched and then unconditionally
    /// recomputed SubTotal/Tax/GrandTotal from the *auto* components, so an override of
    /// e.g. TollAmount or GrandTotal was silently discarded, and overriding a period cost
    /// did not change EnergyCost at all (the invoice header kept the automatic value).
    /// Here each override is tracked: dependent values are recomputed only when the user
    /// did not override them directly.
    /// </summary>
    private static void ApplyOverrides(BillingCalculationResult billing, List<BillingOverrideItem> overrides)
    {
        bool energyOverridden = false, tollOverridden = false, taxOverridden = false, totalOverridden = false;
        bool offOverridden = false, midOverridden = false, peakOverridden = false;

        foreach (var ov in overrides)
        {
            if (!ov.OverrideValue.HasValue) continue;
            var value = ov.OverrideValue.Value;

            switch (ov.FieldName)
            {
                case "OffPeakCost": billing.OffPeakCost = value; offOverridden = true; break;
                case "MidPeakCost": billing.MidPeakCost = value; midOverridden = true; break;
                case "PeakCost": billing.PeakCost = value; peakOverridden = true; break;
                case "EnergyCost": billing.EnergyCost = value; energyOverridden = true; break;
                case "MonthlyFixedFeeTotal": billing.MonthlyFixedFeeTotal = value; break;
                case "DemandCost": billing.DemandCost = value; break;
                case "ReactivePenalty": billing.ReactivePenalty = value; break;
                case "PeakPenalty": billing.PeakPenalty = value; break;
                case "OffPeakDiscount": billing.OffPeakDiscount = value; break;
                case "Article16Cost": billing.Article16Cost = value; break;
                case "TollAmount": billing.TollAmount = value; tollOverridden = true; break;
                case "TaxAmount": billing.TaxAmount = value; taxOverridden = true; break;
                case "GrandTotal": billing.GrandTotal = value; totalOverridden = true; break;
            }
        }

        // A period-cost override must roll up into the energy total, otherwise the
        // invoice shows a total that does not equal the sum of its lines.
        if (!energyOverridden && (offOverridden || midOverridden || peakOverridden))
            billing.EnergyCost = billing.OffPeakCost + billing.MidPeakCost + billing.PeakCost;

        billing.SubTotal = Math.Max(0,
            billing.EnergyCost + billing.MonthlyFixedFeeTotal + billing.DemandCost + billing.ReactivePenalty
            + billing.PeakPenalty + billing.Article16Cost - billing.OffPeakDiscount);

        if (!tollOverridden)
            billing.TollAmount = Math.Round(billing.SubTotal * billing.TollPercent / 100m, 0);

        if (!taxOverridden)
            billing.TaxAmount = Math.Round((billing.SubTotal + billing.TollAmount) * billing.TaxPercent / 100m, 0);

        if (!totalOverridden)
            billing.GrandTotal = billing.SubTotal + billing.TollAmount + billing.TaxAmount;
    }

    // Helpers to get time slots from tariff or type config
    private static string GetSummerOffPeakStart(Tariff t, BillingCalculationResult r) => t.SummerOffPeakStart;
    private static string GetSummerOffPeakEnd(Tariff t, BillingCalculationResult r) => t.SummerOffPeakEnd;
    private static string GetSummerMidPeakStart(Tariff t, BillingCalculationResult r) => t.SummerMidPeakStart;
    private static string GetSummerMidPeakEnd(Tariff t, BillingCalculationResult r) => t.SummerMidPeakEnd;
    private static string GetSummerPeakStart(Tariff t, BillingCalculationResult r) => t.SummerPeakStart;
    private static string GetSummerPeakEnd(Tariff t, BillingCalculationResult r) => t.SummerPeakEnd;
    private static string GetWinterOffPeakStart(Tariff t, BillingCalculationResult r) => t.WinterOffPeakStart;
    private static string GetWinterOffPeakEnd(Tariff t, BillingCalculationResult r) => t.WinterOffPeakEnd;
    private static string GetWinterMidPeakStart(Tariff t, BillingCalculationResult r) => t.WinterMidPeakStart;
    private static string GetWinterMidPeakEnd(Tariff t, BillingCalculationResult r) => t.WinterMidPeakEnd;
    private static string GetWinterPeakStart(Tariff t, BillingCalculationResult r) => t.WinterPeakStart;
    private static string GetWinterPeakEnd(Tariff t, BillingCalculationResult r) => t.WinterPeakEnd;
}
