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

        // Fetch consumption data
        List<EnergySnapshotRowDto> snaps;
        List<string> pfDeviceIds = new();
        var devicesInScope = new List<Device>();
        if (!string.IsNullOrEmpty(request.DeviceId))
        {
            var device = await _deviceRepo.GetByDeviceIdAsync(request.DeviceId, ct);
            if (device is null || device.CenterId != center.Id)
                throw new InvalidOperationException("دستگاه مشخص شده برای این مرکز یافت نشد");
            snaps = (await _snapshotReader.GetRangeAsync(device.DeviceId, fromUtc, toUtc, ct)).ToList();
            pfDeviceIds.Add(device.DeviceId);
            devicesInScope.Add(device);
        }
        else
        {
            var activeDevices = (await _deviceRepo.GetByCenterAsync(center.Id, ct))
                .Where(d => d.IsActive).ToList();
            if (activeDevices.Count == 0)
                throw new InvalidOperationException("مرکز فاقد دستگاه فعال است");
            snaps = new List<EnergySnapshotRowDto>();
            foreach (var d in activeDevices)
            {
                var dSnaps = await _snapshotReader.GetRangeAsync(d.DeviceId, fromUtc, toUtc, ct);
                snaps.AddRange(dSnaps);
                pfDeviceIds.Add(d.DeviceId);
            }
            devicesInScope.AddRange(activeDevices);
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

        foreach (var snap in snaps)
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

        // Calibration gate: consumption from a device whose calibration has not been
        // validated is an estimate, not a billable measurement. A calibration that has
        // expired is treated exactly like a missing one: the meter's accuracy is no longer
        // attested, and billing on it would be billing on an assumption.
        var nowUtc = DateTime.UtcNow;
        var uncalibratedDeviceIds = devicesInScope
            .Where(d => !d.IsCalibrated)
            .Select(d => d.DeviceId)
            .Distinct()
            .ToList();
        if (uncalibratedDeviceIds.Count > 0)
            warnings.Add("کالیبراسیون این دستگاه‌ها تأیید نشده است و اعداد قابل استناد برای صورت‌حساب نیستند: "
                         + string.Join("، ", uncalibratedDeviceIds));

        var expiredCalibrationDeviceIds = devicesInScope
            .Where(d => d.IsCalibrated
                        && !CalibrationPolicy.IsValid(d.IsCalibrated, d.CalibrationValidUntil, nowUtc))
            .Select(d => d.DeviceId)
            .Distinct()
            .ToList();
        if (expiredCalibrationDeviceIds.Count > 0)
            warnings.Add("اعتبار کالیبراسیون این دستگاه‌ها منقضی شده است و تا کالیبراسیون مجدد قابل صورت‌حساب نیستند: "
                         + string.Join("، ", expiredCalibrationDeviceIds));

        // Period completeness: calibration proves the meter counts correctly; this proves
        // it was actually reporting for the whole period. One grouped SQL query per device
        // (hourly counts), so a month is ~720 rows/device instead of every timestamp.
        var dataQuality = new List<DataCompletenessResult>();
        foreach (var dev in devicesInScope.DistinctBy(d => d.DeviceId))
        {
            var hourly = await _snapshotReader.GetHourlySnapshotCountsAsync(dev.DeviceId, fromUtc, toUtc, ct);
            dataQuality.Add(DataCompletenessEngine.Evaluate(dev.DeviceId, hourly, fromUtc, toUtc));
        }

        var incompleteDevices = dataQuality.Where(q => !q.IsComplete).ToList();
        if (incompleteDevices.Count > 0)
        {
            warnings.Add("دادهٔ این دستگاه‌ها در کل دوره کامل نیست؛ صورت‌حساب قطعی برای آن‌ها صادر نمی‌شود: "
                         + string.Join("، ", incompleteDevices.Select(q =>
                             $"{q.DeviceId} (پوشش {q.CoveragePercent:0.#}٪، بزرگ‌ترین شکاف {q.MaxGapHours:0.##} ساعت)")));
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
                    // === Tiered billing (Residential, etc.) ===
                    var supplyCost = yearlyBaseRate.SupplyCostPerKwh;
                    result.SupplyCostPerKwh = supplyCost;

                    var pattern = center.ConsumptionPatternKWh ?? typeConfig.ConsumptionPatternKWh;
                    result.ConsumptionPatternKWh = pattern;

                    result.MonthlyFixedFee = typeConfig.MonthlyFixedFee > 0 ? typeConfig.MonthlyFixedFee : tariff.MonthlyFixedFee;
                    result.MonthlyFixedFeeTotal = totalMonths > 0 ? result.MonthlyFixedFee * totalMonths : result.MonthlyFixedFee;
                    result.ReactivePenaltyThreshold = typeConfig.ReactivePenaltyThreshold;
                    result.ReactivePenaltyMultiplier = typeConfig.ReactivePenaltyMultiplier;
                    result.TaxPercent = (int)typeConfig.TaxPercent;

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

                    // Per-phase cost (proportional to each phase's share of total consumption)
                    if (totalKWh > 0)
                    {
                        result.PhaseACost = Math.Round(result.EnergyCost * phaseA.Total / totalKWh, 0);
                        result.PhaseBCost = Math.Round(result.EnergyCost * phaseB.Total / totalKWh, 0);
                        result.PhaseCCost = result.EnergyCost - result.PhaseACost - result.PhaseBCost;
                    }

                    // For tiered billing, all periods use the same supply cost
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
            var tollBase = result.EnergyCost + result.MonthlyFixedFeeTotal + result.DemandCost + result.ReactivePenalty + result.PeakPenalty + result.Article16Cost - result.OffPeakDiscount;
            if (tollBase < 0) tollBase = 0;
            var tollPercent = typeConfig?.TollPercent ?? 10m;
            result.TollPercent = tollPercent;
            result.TollAmount = Math.Round(tollBase * tollPercent / 100m, 0);

            // === Totals ===
            result.SubTotal = tollBase;
            result.TaxAmount = Math.Round((result.SubTotal + result.TollAmount) * result.TaxPercent / 100m, 0);
            result.GrandTotal = result.SubTotal + result.TollAmount + result.TaxAmount;

            // === Build editable items ===
            BuildEditableItems(result);
        }

        return result;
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
