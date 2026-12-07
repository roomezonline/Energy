using EnergyMonitor.Application.Energy;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using EnergyMonitor.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace EnergyMonitor.Application.Services;

public class BillingService : IBillingService
{
    // Per-row sanity limits live in EnergyDeltaEngine so billing, dashboard and reports
    // can never disagree with each other.
    private const decimal MaxRowDeltaKWh = EnergyDeltaEngine.MaxStoredRowKWh;

    private static decimal Sanitize(decimal value, decimal max)
        => value < 0 || value > max ? 0m : value;

    private readonly ICenterRepository _centerRepo;
    private readonly IDeviceRepository _deviceRepo;
    private readonly IEnergySnapshotReader _snapshotReader;
    private readonly ITariffRepository _tariffRepo;
    private readonly ILogger<BillingService> _log;

    public BillingService(
        ICenterRepository centerRepo,
        IDeviceRepository deviceRepo,
        IEnergySnapshotReader snapshotReader,
        ITariffRepository tariffRepo,
        ILogger<BillingService> log)
    {
        _centerRepo = centerRepo;
        _deviceRepo = deviceRepo;
        _snapshotReader = snapshotReader;
        _tariffRepo = tariffRepo;
        _log = log;
    }

    public async Task<BillingCalculationResult> CalculateAsync(BillingCalculationRequest request, CancellationToken ct = default)
    {
        var center = await _centerRepo.GetByIdAsync(request.CenterId, ct);
        if (center is null)
            throw new InvalidOperationException("مرکز یافت نشد");

        var iranTz = TimeZoneInfo.FindSystemTimeZoneById("Iran Standard Time");
        var pc = new System.Globalization.PersianCalendar();

        var fromPersian = ParsePersianDate(request.FromDate, pc);
        var toPersian = ParsePersianDate(request.ToDate, pc).AddDays(1);

        if (toPersian <= fromPersian)
            throw new InvalidOperationException("بازه تاریخ نامعتبر است: تاریخ پایان باید بعد از تاریخ شروع باشد");

        if ((toPersian - fromPersian).TotalDays > 400)
            throw new InvalidOperationException("بازه تاریخ بیش از ۴۰۰ روز است");

        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(fromPersian, iranTz);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(toPersian, iranTz);

        // Rates are resolved for the year the billing period belongs to, not for
        // "today": re-issuing a 1402 invoice in 1404 must use 1402 tariffs.
        var periodYear = pc.GetYear(fromPersian);

        // Resolve tariff
        var tariffId = request.TariffId ?? center.TariffId;
        Tariff? tariff = null;
        List<TieredRate> tieredRates = new();
        List<TariffOverride> overrides = new();

        // Consumer type / yearly config for automatic derivation
        ConsumerTypeYearlyConfig? typeConfig = null;
        YearlyBaseRate? yearlyBaseRate = null;
        ConsumerType? consumerType = null;
        int? resolvedYear = null;

        if (tariffId.HasValue)
        {
            tariff = await _tariffRepo.GetByIdAsync(tariffId.Value, ct);
            if (tariff is not null)
            {
                tieredRates = await _tariffRepo.GetTieredRatesAsync(tariff.Id, ct);
                overrides = tariff.Overrides.ToList();

                // Load consumer type config if in Automatic mode
                if (tariff.RateDerivationMode == RateDerivationMode.Automatic && !string.IsNullOrEmpty(tariff.ConsumerTypeCode))
                {
                    consumerType = await _tariffRepo.GetConsumerTypeAsync(tariff.ConsumerTypeCode, ct);

                    // Auto-resolve yearly base rate, most specific first:
                    // 1. the year pinned on the tariff
                    // 2. the year the billing period starts in
                    // 3. the latest year available at or before the period year
                    resolvedYear = tariff.Year;

                    if (tariff.Year.HasValue)
                        yearlyBaseRate = await _tariffRepo.GetYearlyBaseRateAsync(tariff.Year.Value, ct);

                    if (yearlyBaseRate is null)
                    {
                        yearlyBaseRate = await _tariffRepo.GetYearlyBaseRateAsync(periodYear, ct);
                        if (yearlyBaseRate is not null) resolvedYear = periodYear;
                    }

                    if (yearlyBaseRate is null)
                    {
                        yearlyBaseRate = await _tariffRepo.GetLatestYearlyBaseRateAsync(periodYear, ct);
                        if (yearlyBaseRate is not null) resolvedYear = yearlyBaseRate.Year;
                    }

                    if (resolvedYear.HasValue)
                        typeConfig = await _tariffRepo.GetConsumerTypeYearlyConfigAsync(tariff.ConsumerTypeCode, resolvedYear.Value, ct);
                }
            }
        }

        // Resolve effective consumer type code (center override > tariff consumer type)
        var effectiveConsumerTypeCode = center.ConsumerTypeCode ?? tariff?.ConsumerTypeCode;

        // Consumption is streamed per device and folded straight into the totals. The old
        // version materialised every row of every device first: a yearly invoice means
        // millions of 15-second rows, held in memory at once, on a shared database host.
        List<string> pfDeviceIds = new();
        var devicesInScope = new List<Device>();
        if (!string.IsNullOrEmpty(request.DeviceId))
        {
            var device = await _deviceRepo.GetByDeviceIdAsync(request.DeviceId, ct);
            if (device is null || device.CenterId != center.Id)
                throw new InvalidOperationException("دستگاه مشخص شده برای این مرکز یافت نشد");
            pfDeviceIds.Add(device.DeviceId);
            devicesInScope.Add(device);
        }
        else
        {
            var activeDevices = (await _deviceRepo.GetByCenterAsync(center.Id, ct))
                .Where(d => d.IsActive).ToList();
            if (activeDevices.Count == 0)
                throw new InvalidOperationException("مرکز فاقد دستگاه فعال است");
            devicesInScope.AddRange(activeDevices);
            pfDeviceIds.AddRange(activeDevices.Select(d => d.DeviceId));
        }

        // Aggregate consumption in a single pass. Every row is classified exactly once,
        // so the per-day detail and the invoice totals can never disagree near a TOU
        // boundary (the previous code re-derived the classification in a second pass with
        // an hour-only helper).
        decimal totalA = 0, totalB = 0, totalC = 0;
        decimal offPeakTotal = 0, midPeakTotal = 0, peakTotal = 0;
        var phaseA = new PhasePeriodKWh();
        var phaseB = new PhasePeriodKWh();
        var phaseC = new PhasePeriodKWh();
        var daily = new Dictionary<DateTime, (decimal Off, decimal Mid, decimal Peak)>();

        foreach (var billingDeviceId in devicesInScope.Select(d => d.DeviceId).Distinct(StringComparer.Ordinal))
        {
            await foreach (var snap in _snapshotReader.StreamRangeAsync(billingDeviceId, fromUtc, toUtc, ct))
            {
                // Two independent sanity limits: the old code applied the 5000 bound meant for
                // kWh deltas to the peak power in WATTS as well, so every site drawing more
                // than 5 kW had its demand silently replaced by 0.
                var deltaA = Sanitize(snap.DeltaA, MaxRowDeltaKWh);
                var deltaB = Sanitize(snap.DeltaB, MaxRowDeltaKWh);
                var deltaC = Sanitize(snap.DeltaC, MaxRowDeltaKWh);
                var totalDelta = deltaA + deltaB + deltaC;

                if (totalDelta <= 0.0001m) continue;

                var iran = TimeZoneInfo.ConvertTimeFromUtc(snap.Timestamp, iranTz);
                var dayKey = iran.Date;
                daily.TryGetValue(dayKey, out var day);

                totalA += deltaA;
                totalB += deltaB;
                totalC += deltaC;

                var period = ClassifyHour(iran, tariff, typeConfig);
                if (period == 0)
                {
                    offPeakTotal += totalDelta;
                    phaseA.OffPeak += deltaA; phaseB.OffPeak += deltaB; phaseC.OffPeak += deltaC;
                    day.Off += totalDelta;
                }
                else if (period == 1)
                {
                    midPeakTotal += totalDelta;
                    phaseA.MidPeak += deltaA; phaseB.MidPeak += deltaB; phaseC.MidPeak += deltaC;
                    day.Mid += totalDelta;
                }
                else
                {
                    peakTotal += totalDelta;
                    phaseA.Peak += deltaA; phaseB.Peak += deltaB; phaseC.Peak += deltaC;
                    day.Peak += totalDelta;
                }

                daily[dayKey] = day;
            }
        }

        var periodDetails = new List<BillingPeriodDetail>();
        foreach (var day in daily.OrderBy(d => d.Key))
        {
            var pDate = $"{pc.GetYear(day.Key):D4}/{pc.GetMonth(day.Key):D2}/{pc.GetDayOfMonth(day.Key):D2}";
            periodDetails.Add(new BillingPeriodDetail
            {
                PersianDate = pDate,
                OffPeakKWh = Math.Round(day.Value.Off, 4),
                MidPeakKWh = Math.Round(day.Value.Mid, 4),
                PeakKWh = Math.Round(day.Value.Peak, 4),
                TotalKWh = Math.Round(day.Value.Off + day.Value.Mid + day.Value.Peak, 4)
            });
        }

        var dateSpan = toPersian - fromPersian;
        var totalDays = dateSpan.Days;
        var totalMonths = (toPersian.Year - fromPersian.Year) * 12 + toPersian.Month - fromPersian.Month;
        var totalKWh = totalA + totalB + totalC;

        // Demand is the maximum 15-minute average active power of the period, computed
        // from the real power series. The previous implementation used the single largest
        // row, so one noisy sample could set the demand charge for the whole month.
        // Each phase sample is also rejected when P > V×I (physically impossible).
        // Samples are folded into windows while streaming so a year-long period cannot
        // exhaust memory; all the arithmetic still lives in EnergyDeltaEngine.
        var demandAccumulators = new List<EnergyDeltaEngine.DemandAccumulator>();
        foreach (var dev in devicesInScope.DistinctBy(d => d.DeviceId))
        {
            var accumulator = new EnergyDeltaEngine.DemandAccumulator(iranTz);
            await foreach (var r in _snapshotReader.StreamPowerSamplesAsync(dev.DeviceId, fromUtc, toUtc, ct))
            {
                var powerW =
                    EnergyDeltaEngine.PlausiblePhasePower(r.VoltageA, r.CurrentA, r.PowerA)
                    + EnergyDeltaEngine.PlausiblePhasePower(r.VoltageB, r.CurrentB, r.PowerB)
                    + EnergyDeltaEngine.PlausiblePhasePower(r.VoltageC, r.CurrentC, r.PowerC);

                if (powerW > 0) accumulator.Add(r.Timestamp, powerW);
            }
            demandAccumulators.Add(accumulator);
        }
        var maxDemandKW = EnergyDeltaEngine.AggregateDemandKW(demandAccumulators);

        var warnings = new List<string>();
        if (totalKWh > 0 && maxDemandKW <= 0)
            warnings.Add("داده‌ی توان برای محاسبه‌ی دیماند کافی نبود؛ دیماند صفر در نظر گرفته شد.");

        // Reference-certificate status. This is NOT a billing gate any more: the numbers
        // come from the meter's own multiplicative calibration, which is applied before
        // publishing, so they are billable without a certificate. The warning only tells the
        // operator that issuing an invoice will require an explicit acknowledgement.
        var nowUtc = DateTime.UtcNow;
        var uncalibratedDeviceIds = devicesInScope
            .Where(d => !d.IsCalibrated)
            .Select(d => d.DeviceId)
            .Distinct()
            .ToList();
        if (uncalibratedDeviceIds.Count > 0)
            warnings.Add("این دستگاه‌ها گواهی کنتور مرجع ندارند (ضریب کالیبراسیون دستی مبنای اعداد است؛ "
                         + "هنگام صدور صورت‌حساب، پذیرش دستی ثبت می‌شود): "
                         + string.Join("، ", uncalibratedDeviceIds));

        var expiredCalibrationDeviceIds = devicesInScope
            .Where(d => d.IsCalibrated
                        && !CalibrationPolicy.IsValid(d.IsCalibrated, d.CalibrationValidUntil, nowUtc))
            .Select(d => d.DeviceId)
            .Distinct()
            .ToList();
        if (expiredCalibrationDeviceIds.Count > 0)
            warnings.Add("گواهی مرجع این دستگاه‌ها منقضی شده است (ضریب دستی همچنان اعمال می‌شود؛ "
                         + "برای صدور، پذیرش دستی یا تمدید گواهی لازم است): "
                         + string.Join("، ", expiredCalibrationDeviceIds));

        // Period completeness: calibration proves the meter counts correctly; this proves
        // it was actually reporting for the whole period. One grouped SQL query per device
        // (hourly counts), so a month is ~720 rows/device instead of every timestamp.
        //
        // Recovered periods count as measured: an outage whose energy was rebuilt from the
        // meter's cumulative counter was measured by the meter, only delivered late. Without
        // this, a 3-hour outage blocked the invoice even though every kWh of it was in the
        // database.
        var dataQuality = new List<DataCompletenessResult>();
        foreach (var dev in devicesInScope.DistinctBy(d => d.DeviceId))
        {
            var hourly = await _snapshotReader.GetHourlySnapshotCountsAsync(dev.DeviceId, fromUtc, toUtc, ct);
            var recovered = await _snapshotReader.GetRecoveredPeriodsAsync(dev.DeviceId, fromUtc, toUtc, ct);
            dataQuality.Add(DataCompletenessEngine.Evaluate(dev.DeviceId, hourly, fromUtc, toUtc, null, recovered));
        }

        var incompleteDevices = dataQuality.Where(q => !q.IsComplete).ToList();
        if (incompleteDevices.Count > 0)
        {
            warnings.Add("دادهٔ این دستگاه‌ها در کل دوره کامل نیست؛ صورت‌حساب قطعی برای آن‌ها صادر نمی‌شود: "
                         + string.Join("، ", incompleteDevices.Select(q =>
                             $"{q.DeviceId} (پوشش {q.CoveragePercent:0.#}٪، بزرگ‌ترین شکاف {q.MaxGapHours:0.##} ساعت)")));
        }

        // Recovered data is billable but must never be silent: the invoice states which
        // hours were delivered late and how much energy they carried.
        var recoveredDevices = dataQuality.Where(q => q.RecoveredHours > 0).ToList();
        if (recoveredDevices.Count > 0)
        {
            warnings.Add("بخشی از انرژی این دوره با تأخیر (بازیابی‌شده) ثبت شده است و در پوشش داده لحاظ شد: "
                         + string.Join("، ", recoveredDevices.Select(q =>
                             $"{q.DeviceId} ({q.RecoveredHours:0.#} ساعت، {q.RecoveredKWh:0.###} kWh)")));
        }

        // Build result
        var result = new BillingCalculationResult
        {
            CenterId = request.CenterId,
            DeviceId = request.DeviceId,
            TariffId = tariffId,
            CenterName = center.Name,
            TariffName = tariff?.Name ?? "بدون تعرفه",
            FromDate = request.FromDate,
            ToDate = request.ToDate,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Days = totalDays,
            Months = totalMonths,
            OffPeakKWh = Math.Round(offPeakTotal, 4),
            MidPeakKWh = Math.Round(midPeakTotal, 4),
            PeakKWh = Math.Round(peakTotal, 4),
            TotalKWh = Math.Round(totalKWh, 4),
            PhaseA = phaseA,
            PhaseB = phaseB,
            PhaseC = phaseC,
            PeriodDetails = periodDetails,
            MaxDemandKW = maxDemandKW,
            AllDevicesCalibrated = uncalibratedDeviceIds.Count == 0 && expiredCalibrationDeviceIds.Count == 0,
            UncalibratedDeviceIds = uncalibratedDeviceIds,
            ExpiredCalibrationDeviceIds = expiredCalibrationDeviceIds,
            AllDevicesComplete = incompleteDevices.Count == 0,
            IncompleteDeviceIds = incompleteDevices.Select(q => q.DeviceId).ToList(),
            DataQuality = dataQuality,
            Warnings = warnings
        };

        if (tariff is not null)
        {
            // Populate consumer type info
            result.ConsumerTypeCode = effectiveConsumerTypeCode;
            result.ConsumerTypeName = consumerType?.Name;
            result.Year = resolvedYear ?? tariff.Year;

            // === DETERMINE EFFECTIVE RATES ===
            decimal effOffPeakRate, effMidPeakRate, effPeakRate;

            if (tariff.RateDerivationMode == RateDerivationMode.Automatic && typeConfig is not null && yearlyBaseRate is not null)
            {
                result.BaseEcaRate = yearlyBaseRate.BaseRatePerKwh;
                result.EcaCoefficient = typeConfig.EcaCoefficient;

                if (consumerType?.BillingModel == BillingModel.Tiered)
                {
                    // === Official residential (خانگی) billing ===
                    //
                    // The tariff is not a single ladder: the circular has one table per
                    // region + season + consumption bracket. The rows live in
                    // ResidentialTariffBands, so the calculation is fully data-driven and
                    // every invoice line can be traced back to a row in that table.
                    var supplyCost = yearlyBaseRate.SupplyCostPerKwh;
                    result.SupplyCostPerKwh = supplyCost;

                    result.MonthlyFixedFee = typeConfig.MonthlyFixedFee > 0
                        ? typeConfig.MonthlyFixedFee
                        : tariff.MonthlyFixedFee;

                    // آبونمان is a monthly amount; the fallback (no band table) prorates it
                    // by days/30. When the official bands are present, ApplyResidentialBilling
                    // replaces this with an exact per-Persian-month charge.
                    result.MonthlyFixedFeeTotal = totalDays > 0
                        ? Math.Round(result.MonthlyFixedFee * totalDays / 30m, 0)
                        : result.MonthlyFixedFee;

                    result.ReactivePenaltyThreshold = typeConfig.ReactivePenaltyThreshold;
                    result.ReactivePenaltyMultiplier = typeConfig.ReactivePenaltyMultiplier;
                    result.TaxPercent = (int)typeConfig.TaxPercent;

                    var regionCode = string.IsNullOrWhiteSpace(center.ResidentialRegionCode)
                        ? "NORMAL"
                        : center.ResidentialRegionCode!;

                    var residentialBands = await _tariffRepo.GetResidentialBandsAsync(resolvedYear ?? periodYear, ct);

                    if (residentialBands.Count > 0)
                    {
                        ApplyResidentialBilling(
                            result, residentialBands, regionCode, supplyCost, typeConfig,
                            fromPersian, toPersian, pc, daily);
                    }
                    else
                    {
                        // Legacy fallback: no official band table seeded for this year yet.
                        // Keep the old single-pattern model so an invoice is still produced.
                        var pattern = center.ConsumptionPatternKWh ?? typeConfig.ConsumptionPatternKWh;
                        result.ConsumptionPatternKWh = pattern;

                        var numMonths = totalMonths > 0 ? totalMonths : 1;
                        var monthlyKWh = totalKWh / numMonths;

                        if (typeConfig.TieredRates.Count > 0 && pattern.HasValue && pattern > 0)
                        {
                            result.HasTieredRates = true;
                            ApplyTieredRatesMonthly(result, typeConfig.TieredRates.ToList(), supplyCost, monthlyKWh, numMonths);
                        }
                        else
                        {
                            result.EnergyCost = Math.Round(totalKWh * supplyCost, 0);
                        }
                    }

                    // Per-phase cost (proportional to each phase's share of total consumption)
                    if (totalKWh > 0)
                    {
                        result.PhaseACost = Math.Round(result.EnergyCost * phaseA.Total / totalKWh, 0);
                        result.PhaseBCost = Math.Round(result.EnergyCost * phaseB.Total / totalKWh, 0);
                        result.PhaseCCost = result.EnergyCost - result.PhaseACost - result.PhaseBCost;
                    }

                    // For residential billing, all periods use the same supply cost.
                    effOffPeakRate = effMidPeakRate = effPeakRate = supplyCost;
                    result.OffPeakRate = result.MidPeakRate = result.PeakRate = supplyCost;

                    // Per-period costs proportional to consumption share
                    if (totalKWh > 0 && result.EnergyCost > 0)
                    {
                        result.OffPeakCost = Math.Round(result.EnergyCost * offPeakTotal / totalKWh, 0);
                        result.MidPeakCost = Math.Round(result.EnergyCost * midPeakTotal / totalKWh, 0);
                        result.PeakCost = result.EnergyCost - result.OffPeakCost - result.MidPeakCost;
                    }
                }
                else
                {
                    // === TOU billing (Industrial, Commercial, etc.) ===
                    var baseRate = yearlyBaseRate.BaseRatePerKwh;
                    var coeff = typeConfig.EcaCoefficient;
                    var supplyCost = baseRate * coeff;

                    result.TouOffPeakMultiplier = typeConfig.TouOffPeakMultiplier;
                    result.TouMidPeakMultiplier = typeConfig.TouMidPeakMultiplier;
                    result.TouPeakMultiplier = typeConfig.TouPeakMultiplier;

                    effOffPeakRate = supplyCost * typeConfig.TouOffPeakMultiplier;
                    effMidPeakRate = supplyCost * typeConfig.TouMidPeakMultiplier;
                    effPeakRate = supplyCost * typeConfig.TouPeakMultiplier;

                    result.EffectiveOffPeakRate = effOffPeakRate;
                    result.EffectiveMidPeakRate = effMidPeakRate;
                    result.EffectivePeakRate = effPeakRate;

                    // Apply overrides
                    foreach (var ov in overrides.Where(o => !o.IsPercentage))
                    {
                        if (ov.FieldName == "OffPeakRate") effOffPeakRate = ov.OverrideValue;
                        else if (ov.FieldName == "MidPeakRate") effMidPeakRate = ov.OverrideValue;
                        else if (ov.FieldName == "PeakRate") effPeakRate = ov.OverrideValue;
                    }
                    foreach (var ov in overrides.Where(o => o.IsPercentage))
                    {
                        if (ov.FieldName == "OffPeakRate") effOffPeakRate += effOffPeakRate * ov.OverrideValue / 100m;
                        else if (ov.FieldName == "MidPeakRate") effMidPeakRate += effMidPeakRate * ov.OverrideValue / 100m;
                        else if (ov.FieldName == "PeakRate") effPeakRate += effPeakRate * ov.OverrideValue / 100m;
                    }

                    result.OffPeakRate = effOffPeakRate;
                    result.MidPeakRate = effMidPeakRate;
                    result.PeakRate = effPeakRate;
                    result.MonthlyFixedFee = typeConfig.MonthlyFixedFee > 0 ? typeConfig.MonthlyFixedFee : tariff.MonthlyFixedFee;
                    result.MonthlyFixedFeeTotal = totalMonths > 0 ? result.MonthlyFixedFee * totalMonths : result.MonthlyFixedFee;
                    result.ReactivePenaltyThreshold = typeConfig.ReactivePenaltyThreshold;
                    result.ReactivePenaltyMultiplier = typeConfig.ReactivePenaltyMultiplier;
                    result.TaxPercent = (int)typeConfig.TaxPercent;
                    result.DemandRate = typeConfig.DemandRate;

                    result.HasTieredRates = typeConfig.TieredRates.Count > 0;

                    if (typeConfig.TieredRates.Count > 0)
                    {
                        ApplyTieredRates(result, typeConfig.TieredRates.ToList(), supplyCost);
                        if (totalKWh > 0 && result.EnergyCost > 0)
                        {
                            result.OffPeakCost = Math.Round(result.EnergyCost * offPeakTotal / totalKWh, 0);
                            result.MidPeakCost = Math.Round(result.EnergyCost * midPeakTotal / totalKWh, 0);
                            result.PeakCost = result.EnergyCost - result.OffPeakCost - result.MidPeakCost;
                        }
                    }
                    else
                    {
                        result.OffPeakCost = Math.Round(result.OffPeakKWh * effOffPeakRate, 0);
                        result.MidPeakCost = Math.Round(result.MidPeakKWh * effMidPeakRate, 0);
                        result.PeakCost = Math.Round(result.PeakKWh * effPeakRate, 0);
                        result.EnergyCost = result.OffPeakCost + result.MidPeakCost + result.PeakCost;
                    }

                    // Demand charge uses the 15-minute maximum demand computed above.
                    if (typeConfig.DemandChargeEnabled && typeConfig.DemandRate > 0 && result.MaxDemandKW > 0)
                    {
                        result.DemandCost = Math.Round(result.MaxDemandKW * typeConfig.DemandRate, 0);
                    }

                    // Peak penalty — the 600 kWh threshold is a MONTHLY figure, so
                    // compare it with the monthly average, not with the period total.
                    var monthlyAverageKWh = totalMonths > 0 ? totalKWh / totalMonths : totalKWh;
                    var isHighConsumer = IsHighConsumer(effectiveConsumerTypeCode, monthlyAverageKWh);
                    var peakCoeff = isHighConsumer ? typeConfig.PeakPenaltyCoefficient : typeConfig.PeakPenaltyNormalCoefficient;
                    if (peakCoeff > 0 && result.PeakKWh > 0)
                    {
                        result.PeakPenalty = Math.Round(result.PeakKWh * peakCoeff * (baseRate * coeff), 0);
                        result.HasPeakPenalty = true;
                    }

                    // Off-peak discount
                    if (typeConfig.OffPeakDiscountCoefficient > 0 && result.OffPeakKWh > 0)
                    {
                        result.OffPeakDiscount = Math.Round(result.OffPeakKWh * typeConfig.OffPeakDiscountCoefficient * (baseRate * coeff), 0);
                        result.HasOffPeakDiscount = true;
                    }

                    // Article 16
                    if (typeConfig.Article16Enabled && totalKWh > 0)
                    {
                        var centerPowerMW = center.ContractCapacityMW ?? 0;
                        if (centerPowerMW > 1 || IsHeavyIndustry(effectiveConsumerTypeCode))
                        {
                            var mandatedKWh = totalKWh * typeConfig.Article16Percent / 100m;
                            result.Article16Cost = Math.Round(mandatedKWh * typeConfig.Article16GreenEnergyRate, 0);
                            result.HasArticle16 = true;
                        }
                    }
                }
            }
            else
            {
                // Manual mode — use tariff's own rates (existing behavior)
                effOffPeakRate = tariff.OffPeakRate;
                effMidPeakRate = tariff.MidPeakRate;
                effPeakRate = tariff.PeakRate;

                result.OffPeakRate = tariff.OffPeakRate;
                result.MidPeakRate = tariff.MidPeakRate;
                result.PeakRate = tariff.PeakRate;
                result.MonthlyFixedFee = tariff.MonthlyFixedFee;
                result.MonthlyFixedFeeTotal = totalMonths > 0 ? tariff.MonthlyFixedFee * totalMonths : tariff.MonthlyFixedFee;
                result.ReactivePenaltyThreshold = tariff.ReactivePenaltyThreshold;
                result.ReactivePenaltyMultiplier = tariff.ReactivePenaltyMultiplier;
                result.DemandRate = tariff.DemandRate;
                result.HasTieredRates = tieredRates.Count > 0;

                if (tieredRates.Count > 0)
                {
                    ApplyTieredRates(result, tieredRates);
                }
                else
                {
                    result.OffPeakCost = Math.Round(result.OffPeakKWh * tariff.OffPeakRate, 0);
                    result.MidPeakCost = Math.Round(result.MidPeakKWh * tariff.MidPeakRate, 0);
                    result.PeakCost = Math.Round(result.PeakKWh * tariff.PeakRate, 0);
                    result.EnergyCost = result.OffPeakCost + result.MidPeakCost + result.PeakCost;
                }

                // Demand charge uses the 15-minute maximum demand computed above.
                if (tariff.DemandChargeEnabled && tariff.DemandRate > 0 && result.MaxDemandKW > 0)
                {
                    result.DemandCost = Math.Round(result.MaxDemandKW * tariff.DemandRate, 0);
                }
            }

            // === Per-phase cost (proportional to each phase's share of total) ===
            if (totalKWh > 0 && result.EnergyCost > 0 && result.PhaseACost == 0 && result.PhaseBCost == 0 && result.PhaseCCost == 0)
            {
                result.PhaseACost = Math.Round(result.EnergyCost * phaseA.Total / totalKWh, 0);
                result.PhaseBCost = Math.Round(result.EnergyCost * phaseB.Total / totalKWh, 0);
                result.PhaseCCost = result.EnergyCost - result.PhaseACost - result.PhaseBCost;
            }

            // === Reactive Power Penalty (common to both modes) ===
            // Weighted PF per phase: Σ(Pf×P)/Σ(P). Combining the raw sums across
            // devices keeps the weighting correct even when devices have very
            // different load levels.
            WeightedPfSums? pfSums = null;
            if (pfDeviceIds.Count > 0)
            {
                foreach (var pid in pfDeviceIds.Distinct())
                {
                    var part = await _snapshotReader.GetWeightedPfAsync(pid, fromUtc, toUtc, ct);
                    if (part is null) continue;
                    if (pfSums is null) pfSums = part;
                    else pfSums.Add(part);
                }
            }

            result.AveragePfA = pfSums?.PfA ?? 0.9m;
            result.AveragePfB = pfSums?.PfB ?? 0.9m;
            result.AveragePfC = pfSums?.PfC ?? 0.9m;

            // Overall PF is energy-weighted across phases, not the worst phase:
            // a lightly loaded phase must not decide the reactive penalty.
            var totalWeighted = (pfSums?.WeightedA ?? 0) + (pfSums?.WeightedB ?? 0) + (pfSums?.WeightedC ?? 0);
            var totalWeight = (pfSums?.WeightA ?? 0) + (pfSums?.WeightB ?? 0) + (pfSums?.WeightC ?? 0);
            result.AveragePf = totalWeight > 0
                ? Math.Round(totalWeighted / totalWeight, 4)
                : 0.9m;

            var minPf = Math.Min(Math.Min(result.AveragePfA, result.AveragePfB), result.AveragePfC);
            var isTiered = consumerType?.BillingModel == BillingModel.Tiered || consumerType?.BillingModel == BillingModel.TOU_Tiered;
            if (!isTiered && minPf < result.ReactivePenaltyThreshold && totalKWh > 0)
            {
                var pfShortfall = result.ReactivePenaltyThreshold - minPf;
                result.ReactivePenalty = Math.Round(result.EnergyCost * pfShortfall * result.ReactivePenaltyMultiplier, 0);
                result.HasReactivePenalty = true;
            }
            else
            {
                result.ReactivePenalty = 0;
                result.HasReactivePenalty = false;
            }

            // === Toll (عوارض) ===
            ApplyTollAndTax(result, typeConfig?.TollPercent ?? 10m);

            // === Build editable items ===
            BuildEditableItems(result);
        }

        return result;
    }

    /// <summary>
    /// Splits a billing period into Persian-calendar month slices. The official residential
    /// tariff is defined per month (and per season), so a 3-month invoice must not be treated
    /// as one giant block: Khordad–Shahrivar have a different pattern from the cold months.
    /// </summary>
    private static List<(int Year, int Month, DateTime Start, DateTime End, int Days)> SplitByPersianMonth(
        DateTime from, DateTime to, System.Globalization.PersianCalendar pc)
    {
        var segments = new List<(int, int, DateTime, DateTime, int)>();
        var cursor = from.Date;
        var end = to.Date;

        while (cursor < end)
        {
            var year = pc.GetYear(cursor);
            var month = pc.GetMonth(cursor);
            var monthStart = pc.ToDateTime(year, month, 1, 0, 0, 0, 0);
            var nextMonth = month == 12
                ? pc.ToDateTime(year + 1, 1, 1, 0, 0, 0, 0)
                : pc.ToDateTime(year, month + 1, 1, 0, 0, 0, 0);

            var segStart = cursor > monthStart ? cursor : monthStart;
            var segEnd = end < nextMonth ? end : nextMonth;
            var days = (segEnd - segStart).Days;
            if (days > 0) segments.Add((year, month, segStart, segEnd, days));

            cursor = segEnd;
        }

        return segments;
    }

    /// <summary>
    /// Applies the official 1405 residential tables month by month.
    ///
    /// For each Persian month:
    ///  • hot months are Khordad–Shahrivar (months 3–6), everything else is cold;
    ///  • the pattern is 200 kWh (cold) or 300 kWh (hot) in the normal region and is read
    ///    from the WithinPattern rows themselves, so it is editable in the database;
    ///  • the month's kWh is normalised to a 30-day month before the pattern comparison and
    ///    the band split, then scaled back to the real number of days;
    ///  • above the pattern the OverPattern table for that consumption bracket is applied to
    ///    the whole month, exactly as the circular does (it is not "only the excess").
    /// </summary>
    internal static void ApplyResidentialBilling(
        BillingCalculationResult result,
        List<ResidentialTariffBand> allBands,
        string regionCode,
        decimal supplyCost,
        ConsumerTypeYearlyConfig typeConfig,
        DateTime fromPersian,
        DateTime toPersian,
        System.Globalization.PersianCalendar pc,
        Dictionary<DateTime, (decimal Off, decimal Mid, decimal Peak)> daily)
    {
        result.IsResidential = true;
        result.ResidentialRegionCode = regionCode;
        result.HasTieredRates = true;

        var segments = SplitByPersianMonth(fromPersian, toPersian, pc);
        decimal totalActualKWh = 0;
        decimal totalEnergyCost = 0;
        decimal fixedFeeTotal = 0;
        var anyOverPattern = false;
        var seasonsSeen = new HashSet<string>(StringComparer.Ordinal);
        decimal? lastPattern = null;

        foreach (var seg in segments)
        {
            // آبونمان is a monthly amount. A full Persian month is charged once, whether it
            // has 29 or 31 days; a partial month is prorated by the days it actually covers.
            // This matches the utility, which does not turn a 31-day month into 31/30 of the
            // monthly fee. Charging it per month is also why a 3-month invoice is not simply
            // three times the fee of a 30-day month.
            var segMonthStart = pc.ToDateTime(seg.Year, seg.Month, 1, 0, 0, 0, 0);
            var segNextMonth = seg.Month == 12
                ? pc.ToDateTime(seg.Year + 1, 1, 1, 0, 0, 0, 0)
                : pc.ToDateTime(seg.Year, seg.Month + 1, 1, 0, 0, 0, 0);
            var daysInMonth = (segNextMonth - segMonthStart).Days;
            var isFullMonth = seg.Start == segMonthStart && seg.End == segNextMonth;
            fixedFeeTotal += isFullMonth || daysInMonth <= 0
                ? result.MonthlyFixedFee
                : result.MonthlyFixedFee * seg.Days / daysInMonth;

            decimal monthKWh = 0;
            foreach (var kv in daily)
            {
                if (kv.Key >= seg.Start && kv.Key < seg.End)
                    monthKWh += kv.Value.Off + kv.Value.Mid + kv.Value.Peak;
            }

            if (monthKWh <= 0) continue;

            var norm = monthKWh * 30m / seg.Days;
            var scale = seg.Days / 30m;

            var season = seg.Month >= 3 && seg.Month <= 6 ? "Hot" : "Cold";
            seasonsSeen.Add(season);

            // Region + season family. Hot-region centres use the normal table in the
            // non-hot months, exactly as the circular's table header states.
            var family = allBands
                .Where(b => b.RegionCode.Equals(regionCode, StringComparison.OrdinalIgnoreCase)
                            && b.Season.Equals(season, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (family.Count == 0 && season == "Cold")
                family = allBands
                    .Where(b => b.RegionCode.Equals("NORMAL", StringComparison.OrdinalIgnoreCase)
                                && b.Season.Equals("Cold", StringComparison.OrdinalIgnoreCase))
                    .ToList();

            if (family.Count == 0)
                family = allBands
                    .Where(b => b.RegionCode.Equals("NORMAL", StringComparison.OrdinalIgnoreCase))
                    .ToList();

            var within = family
                .Where(b => b.Scenario.Equals("WithinPattern", StringComparison.OrdinalIgnoreCase))
                .OrderBy(b => b.BandFromKWh)
                .ToList();

            var pattern = within.Count > 0
                ? within.Max(b => b.PatternToKWh)
                : (typeConfig.ConsumptionPatternKWh ?? (season == "Hot" ? 300m : 200m));
            if (pattern <= 0) pattern = season == "Hot" ? 300m : 200m;
            lastPattern = pattern;

            List<ResidentialTariffBand> rows;
            bool overPattern;

            if (norm <= pattern)
            {
                rows = within;
                overPattern = false;
            }
            else
            {
                overPattern = true;
                anyOverPattern = true;

                rows = family
                    .Where(b => b.Scenario.Equals("OverPattern", StringComparison.OrdinalIgnoreCase)
                                && norm > b.PatternFromKWh
                                && (b.PatternToKWh == 0 || norm <= b.PatternToKWh))
                    .OrderBy(b => b.BandFromKWh)
                    .ToList();

                if (rows.Count == 0)
                {
                    var overBands = family
                        .Where(b => b.Scenario.Equals("OverPattern", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (overBands.Count > 0)
                    {
                        var maxFrom = overBands.Max(b => b.PatternFromKWh);
                        rows = overBands
                            .Where(b => b.PatternFromKWh == maxFrom)
                            .OrderBy(b => b.BandFromKWh)
                            .ToList();
                    }
                }
            }

            if (rows.Count == 0)
            {
                // No table for this combination: bill at supply cost so the invoice is
                // complete, and make the gap visible instead of silently dropping energy.
                totalEnergyCost += monthKWh * supplyCost;
                totalActualKWh += monthKWh;
                result.Warnings.Add(
                    $"برای {seg.Year:D4}/{seg.Month:D2} جدول تعرفه خانگی یافت نشد؛ نرخ تأمین برق اعمال شد.");
                continue;
            }

            var monthCost = 0m;
            var remaining = norm;
            var firstOfGroup = true;
            var groupLabel =
                $"{seg.Year:D4}/{seg.Month:D2} — {(season == "Hot" ? "ماه گرم" : "ماه سرد")} — " +
                $"{(overPattern ? "پرمصرف" : "در الگو")} (مصرف {norm:N0} / الگو {pattern:N0} kWh)";

            foreach (var band in rows)
            {
                var size = band.BandToKWh > 0 ? band.BandToKWh - band.BandFromKWh : decimal.MaxValue;
                var kwh = Math.Min(remaining, size);
                if (kwh <= 0) continue;

                var rate = band.Coefficient * supplyCost * band.TariffFactor;
                var cost = kwh * rate;
                monthCost += cost;

                result.ResidentialBands.Add(new ResidentialBandDetail
                {
                    Season = season,
                    Scenario = overPattern ? "OverPattern" : "WithinPattern",
                    PersianYear = seg.Year,
                    PersianMonth = seg.Month,
                    PatternKWh = pattern,
                    MonthlyKWh = norm,
                    BandFromKWh = band.BandFromKWh,
                    BandToKWh = band.BandToKWh,
                    Coefficient = band.Coefficient,
                    TariffFactor = band.TariffFactor,
                    RatePerKWh = Math.Round(rate, 0),
                    KWh = Math.Round(kwh * scale, 4),
                    Cost = Math.Round(cost * scale, 0),
                    ShowGroupHeader = firstOfGroup,
                    GroupLabel = groupLabel
                });

                firstOfGroup = false;
                remaining -= kwh;
                if (remaining <= 0) break;
            }

            totalEnergyCost += monthCost * scale;
            totalActualKWh += monthKWh;
        }

        // Round the total once, not each line: the official example (180 kWh → 373,819)
        // is rounded at the energy subtotal, and rounding each band would add a ریال.
        result.EnergyCost = Math.Round(totalEnergyCost, 0);
        result.MonthlyFixedFeeTotal = Math.Round(fixedFeeTotal, 0);

        // The lines are displayed as whole ریال, so their rounded sum can differ from the
        // once-rounded subtotal by a few ریال. Absorb that difference in the last line: the
        // invoice then adds up exactly while the total still matches the official bill.
        if (result.ResidentialBands.Count > 0)
        {
            var displayedSum = result.ResidentialBands.Sum(b => b.Cost);
            var diff = result.EnergyCost - displayedSum;
            if (diff != 0) result.ResidentialBands[^1].Cost += diff;
        }

        var periodDays = Math.Max(1, (toPersian - fromPersian).Days);
        result.MonthlyAverageKWh = totalActualKWh > 0
            ? Math.Round(totalActualKWh * 30m / periodDays, 2)
            : 0m;

        result.IsOverPattern = anyOverPattern;
        result.ResidentialSeason = seasonsSeen.Count == 0
            ? null
            : seasonsSeen.Count == 1 ? seasonsSeen.First() : "Mixed";
        result.ConsumptionPatternKWh = lastPattern ?? typeConfig.ConsumptionPatternKWh;

        // Keep the legacy Tier1..3 fields populated for the PDF and older clients.
        var firstBands = result.ResidentialBands.Take(3).ToList();
        if (firstBands.Count > 0)
        {
            result.Tier1KWh = firstBands[0].KWh; result.Tier1Rate = firstBands[0].RatePerKWh; result.Tier1Cost = firstBands[0].Cost;
        }
        if (firstBands.Count > 1)
        {
            result.Tier2KWh = firstBands[1].KWh; result.Tier2Rate = firstBands[1].RatePerKWh; result.Tier2Cost = firstBands[1].Cost;
        }
        if (firstBands.Count > 2)
        {
            result.Tier3KWh = firstBands[2].KWh; result.Tier3Rate = firstBands[2].RatePerKWh; result.Tier3Cost = firstBands[2].Cost;
        }
    }

    /// <summary>
    /// Applies عوارض (toll) and ارزش افزوده (VAT) in the order the utility uses:
    /// toll is a percentage of the pre-tax subtotal, and VAT is a percentage of
    /// (subtotal + toll). Kept as a pure helper so the official worked example can be
    /// pinned by a test without constructing the whole billing pipeline.
    /// </summary>
    internal static void ApplyTollAndTax(BillingCalculationResult result, decimal tollPercent)
    {
        var tollBase = result.EnergyCost + result.MonthlyFixedFeeTotal + result.DemandCost
                       + result.ReactivePenalty + result.PeakPenalty + result.Article16Cost
                       - result.OffPeakDiscount;
        if (tollBase < 0) tollBase = 0;

        result.TollPercent = tollPercent;
        result.TollAmount = Math.Round(tollBase * tollPercent / 100m, 0);
        result.SubTotal = tollBase;
        result.TaxAmount = Math.Round((result.SubTotal + result.TollAmount) * result.TaxPercent / 100m, 0);
        result.GrandTotal = result.SubTotal + result.TollAmount + result.TaxAmount;
    }

    private static void ApplyTieredRates(BillingCalculationResult result, List<TieredRate> tieredRates)
    {
        var totalPeriodKWh = result.OffPeakKWh + result.MidPeakKWh + result.PeakKWh;
        var tiers = tieredRates.Where(r => r.PeriodType == "All" || r.PeriodType == "Total")
            .OrderBy(r => r.TierFrom).ToList();
        if (tiers.Count == 0)
            tiers = tieredRates.OrderBy(r => r.TierFrom).ToList();

        decimal remaining = totalPeriodKWh;
        decimal totalCost = 0;
        var tierKWh = new List<decimal>();
        var tierCosts = new List<decimal>();
        var tierRates = new List<decimal>();

        foreach (var tier in tiers)
        {
            var tierSize = tier.TierTo > 0 ? (decimal)tier.TierTo - tier.TierFrom : 999999m;
            var kwh = Math.Min(remaining, tierSize);
            var cost = kwh * tier.RatePerKWh;
            tierKWh.Add(kwh);
            tierCosts.Add(Math.Round(cost, 0));
            tierRates.Add(tier.RatePerKWh);
            totalCost += cost;
            remaining -= kwh;
            if (remaining <= 0) break;
        }

        while (tierKWh.Count < 3) tierKWh.Add(0);
        while (tierCosts.Count < 3) tierCosts.Add(0);
        while (tierRates.Count < 3) tierRates.Add(0);

        result.Tier1KWh = tierKWh[0];
        result.Tier2KWh = tierKWh[1];
        result.Tier3KWh = tierKWh[2];
        result.Tier1Cost = tierCosts[0];
        result.Tier2Cost = tierCosts[1];
        result.Tier3Cost = tierCosts[2];
        result.Tier1Rate = tierRates[0];
        result.Tier2Rate = tierRates[1];
        result.Tier3Rate = tierRates[2];
        result.EnergyCost = Math.Round(totalCost, 0);
    }

    private static void ApplyTieredRates(BillingCalculationResult result, List<ConsumerTypeTieredRate> tieredRates, decimal supplyCost = 0)
    {
        var totalKWh = result.OffPeakKWh + result.MidPeakKWh + result.PeakKWh;
        var tiers = tieredRates.OrderBy(r => r.SortOrder).ThenBy(r => r.TierFrom).ToList();

        decimal remaining = totalKWh;
        decimal totalCost = 0;
        var tierKWh = new List<decimal>();
        var tierCosts = new List<decimal>();
        var tierRates = new List<decimal>();

        foreach (var tier in tiers)
        {
            var tierSize = tier.TierTo > 0 ? tier.TierTo - tier.TierFrom : 999999m;
            var kwh = Math.Min(remaining, tierSize);
            if (kwh <= 0) continue;

            var rate = tier.Coefficient.HasValue && supplyCost > 0
                ? tier.Coefficient.Value * supplyCost
                : tier.RatePerKwh > 0
                    ? tier.RatePerKwh
                    : supplyCost > 0
                        ? supplyCost
                        : 0;
            var cost = kwh * rate;
            tierKWh.Add(kwh);
            tierCosts.Add(Math.Round(cost, 0));
            tierRates.Add(Math.Round(rate, 0));
            totalCost += cost;
            remaining -= kwh;
            if (remaining <= 0) break;
        }

        while (tierKWh.Count < 3) tierKWh.Add(0);
        while (tierCosts.Count < 3) tierCosts.Add(0);
        while (tierRates.Count < 3) tierRates.Add(0);

        result.Tier1KWh = tierKWh[0];
        result.Tier2KWh = tierKWh[1];
        result.Tier3KWh = tierKWh[2];
        result.Tier1Cost = tierCosts[0];
        result.Tier2Cost = tierCosts[1];
        result.Tier3Cost = tierCosts[2];
        result.Tier1Rate = tierRates[0];
        result.Tier2Rate = tierRates[1];
        result.Tier3Rate = tierRates[2];
        result.EnergyCost = Math.Round(totalCost, 0);
    }

    private static void ApplyTieredRatesMonthly(BillingCalculationResult result, List<ConsumerTypeTieredRate> tieredRates, decimal supplyCost, decimal monthlyKWh, int numMonths)
    {
        var tiers = tieredRates.OrderBy(r => r.SortOrder).ThenBy(r => r.TierFrom).ToList();

        decimal remaining = monthlyKWh;
        decimal monthlyCost = 0;
        var tierKWh = new List<decimal>();
        var tierCosts = new List<decimal>();
        var tierRates = new List<decimal>();

        foreach (var tier in tiers)
        {
            var tierSize = tier.TierTo > 0 ? tier.TierTo - tier.TierFrom : 999999m;
            var kwh = Math.Min(remaining, tierSize);
            if (kwh <= 0) continue;

            var rate = tier.Coefficient.HasValue && supplyCost > 0
                ? tier.Coefficient.Value * supplyCost
                : tier.RatePerKwh > 0
                    ? tier.RatePerKwh
                    : supplyCost > 0
                        ? supplyCost
                        : 0;
            var cost = kwh * rate;
            tierKWh.Add(kwh);
            tierCosts.Add(Math.Round(cost, 0));
            tierRates.Add(Math.Round(rate, 0));
            monthlyCost += cost;
            remaining -= kwh;
            if (remaining <= 0) break;
        }

        while (tierKWh.Count < 3) tierKWh.Add(0);
        while (tierCosts.Count < 3) tierCosts.Add(0);
        while (tierRates.Count < 3) tierRates.Add(0);

        result.Tier1KWh = tierKWh[0] * numMonths;
        result.Tier2KWh = tierKWh[1] * numMonths;
        result.Tier3KWh = tierKWh[2] * numMonths;
        result.Tier1Cost = tierCosts[0] * numMonths;
        result.Tier2Cost = tierCosts[1] * numMonths;
        result.Tier3Cost = tierCosts[2] * numMonths;
        result.Tier1Rate = tierRates[0];
        result.Tier2Rate = tierRates[1];
        result.Tier3Rate = tierRates[2];
        result.EnergyCost = Math.Round(monthlyCost * numMonths, 0);
    }

    private static void BuildEditableItems(BillingCalculationResult result)
    {
        result.EditableItems = new List<BillingResultItem>
        {
            new() { FieldName = "OffPeakCost", Label = "هزینه کم‌باری", AutoValue = result.OffPeakCost },
            new() { FieldName = "MidPeakCost", Label = "هزینه میان‌باری", AutoValue = result.MidPeakCost },
            new() { FieldName = "PeakCost", Label = "هزینه اوج‌باری", AutoValue = result.PeakCost },
            new() { FieldName = "EnergyCost", Label = "جمع هزینه انرژی", AutoValue = result.EnergyCost },
            new() { FieldName = "MonthlyFixedFeeTotal", Label = "آبونمان", AutoValue = result.MonthlyFixedFeeTotal },
            new() { FieldName = "DemandCost", Label = "هزینه دیماند", AutoValue = result.DemandCost },
            new() { FieldName = "ReactivePenalty", Label = "جریمه راکتیو", AutoValue = result.ReactivePenalty },
            new() { FieldName = "PeakPenalty", Label = "جریمه اوج بار", AutoValue = result.PeakPenalty },
            new() { FieldName = "OffPeakDiscount", Label = "تخفیف کم‌باری", AutoValue = result.OffPeakDiscount },
            new() { FieldName = "Article16Cost", Label = "هزینه ماده ۱۶", AutoValue = result.Article16Cost },
            new() { FieldName = "TollAmount", Label = "عوارض", AutoValue = result.TollAmount },
            new() { FieldName = "TaxAmount", Label = "مالیات بر ارزش افزوده", AutoValue = result.TaxAmount },
            new() { FieldName = "GrandTotal", Label = "قابل پرداخت", AutoValue = result.GrandTotal }
        };
    }

    // --- TOU Classification ---
    //
    // Slots are configured as "HH:mm" and are evaluated at minute resolution. The old
    // implementation ignored the minutes entirely, so a reading at 12:59 was billed as
    // peak even when the peak window started at 13:00 (and vice versa), and an invalid
    // slot string crashed the whole invoice.

    private static int ClassifyHour(DateTime iranTime, Tariff? tariff, ConsumerTypeYearlyConfig? typeConfig)
    {
        var minuteOfDay = iranTime.Hour * 60 + iranTime.Minute;

        if (typeConfig is not null)
        {
            var isSummer = IsSummer(iranTime);
            return ClassifyMinuteOfDay(
                minuteOfDay,
                isSummer ? typeConfig.SummerOffPeakStart : typeConfig.WinterOffPeakStart,
                isSummer ? typeConfig.SummerOffPeakEnd : typeConfig.WinterOffPeakEnd,
                isSummer ? typeConfig.SummerPeakStart : typeConfig.WinterPeakStart,
                isSummer ? typeConfig.SummerPeakEnd : typeConfig.WinterPeakEnd);
        }

        if (tariff is not null)
        {
            var isSummer = IsSummer(iranTime);
            return ClassifyMinuteOfDay(
                minuteOfDay,
                isSummer ? tariff.SummerOffPeakStart : tariff.WinterOffPeakStart,
                isSummer ? tariff.SummerOffPeakEnd : tariff.WinterOffPeakEnd,
                isSummer ? tariff.SummerPeakStart : tariff.WinterPeakStart,
                isSummer ? tariff.SummerPeakEnd : tariff.WinterPeakEnd);
        }

        return ClassifyHourDefault(iranTime.Hour);
    }

    private static int ClassifyMinuteOfDay(int minuteOfDay, string offPeakStart, string offPeakEnd,
        string peakStart, string peakEnd)
    {
        var (offStart, offEnd) = ParseSlot(offPeakStart, offPeakEnd);
        var (pkStart, pkEnd) = ParseSlot(peakStart, peakEnd);

        if (InSlot(minuteOfDay, offStart, offEnd)) return 0;
        if (InSlot(minuteOfDay, pkStart, pkEnd)) return 2;
        return 1;
    }

    private static bool InSlot(int minuteOfDay, int start, int end)
    {
        if (start == end) return false; // zero-length slot
        return start < end
            ? minuteOfDay >= start && minuteOfDay < end
            : minuteOfDay >= start || minuteOfDay < end; // wraps midnight
    }

    private static int ClassifyHourDefault(int hour)
    {
        if (hour >= 23 || hour < 6) return 0;
        if (hour >= 17) return 2;
        return 1;
    }

    private static bool IsSummer(DateTime iranTime)
    {
        var pc = new System.Globalization.PersianCalendar();
        int month = pc.GetMonth(iranTime);
        return month >= 4 && month <= 9;
    }

    private static (int start, int end) ParseSlot(string start, string end)
        => (ParseHhMm(start, 23 * 60), ParseHhMm(end, 6 * 60));

    private static int ParseHhMm(string value, int fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        var parts = value.Trim().Split(':');
        if (parts.Length < 2) return fallback;
        if (!int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m)) return fallback;
        if (h < 0 || h > 24 || m < 0 || m > 59) return fallback;

        var total = h * 60 + m;
        return total >= 24 * 60 ? 0 : total;
    }

    private static DateTime ParsePersianDate(string persianDate, System.Globalization.PersianCalendar pc)
    {
        var parts = (persianDate ?? string.Empty).Trim().Split('/');
        if (parts.Length != 3
            || !int.TryParse(parts[0], out var year)
            || !int.TryParse(parts[1], out var month)
            || !int.TryParse(parts[2], out var day))
        {
            throw new InvalidOperationException($"قالب تاریخ شمسی نامعتبر است: {persianDate} (مثال صحیح: 1403/05/01)");
        }

        try
        {
            return pc.ToDateTime(year, month, day, 0, 0, 0, 0);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidOperationException($"تاریخ شمسی نامعتبر است: {persianDate}");
        }
    }

    private static bool IsHighConsumer(string? consumerTypeCode, decimal monthlyKWh)
    {
        if (string.IsNullOrEmpty(consumerTypeCode)) return false;
        // 600 kWh is a monthly threshold for residential consumers.
        return consumerTypeCode == "1" && monthlyKWh > 600;
    }

    private static bool IsHeavyIndustry(string? consumerTypeCode)
    {
        if (string.IsNullOrEmpty(consumerTypeCode)) return false;
        return consumerTypeCode == "4-DAL" || consumerTypeCode == "4-HE";
    }
}
