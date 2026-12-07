using System.Globalization;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Application.Services;
using EnergyMonitor.Domain.Entities;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the official 1405 residential calculation against worked examples, so a future
/// edit to the bands, the pattern, or the rounding cannot silently move an invoice.
/// </summary>
public class ResidentialTariffTests
{
    private static readonly PersianCalendar Pc = new();

    private static ConsumerTypeYearlyConfig Config() => new()
    {
        ConsumerTypeCode = "1",
        Year = 1405,
        ConsumptionPatternKWh = 200,
        MonthlyFixedFee = 16508,
        TaxPercent = 9,
        TollPercent = 10,
        ReactivePenaltyThreshold = 0.91m,
        ReactivePenaltyMultiplier = 1m
    };

    private static List<ResidentialTariffBand> ColdBands()
    {
        var bands = new List<ResidentialTariffBand>();
        void Add(string scenario, decimal pf, decimal pt, decimal bf, decimal bt, decimal coef, decimal factor, int sort) =>
            bands.Add(new ResidentialTariffBand
            {
                Year = 1405,
                RegionCode = "NORMAL",
                Season = "Cold",
                Scenario = scenario,
                PatternFromKWh = pf,
                PatternToKWh = pt,
                BandFromKWh = bf,
                BandToKWh = bt,
                Coefficient = coef,
                TariffFactor = factor,
                SortOrder = sort
            });

        // در الگو (تا ۲۰۰)
        Add("WithinPattern", 0, 200, 0, 100, 0.1460m, 1m, 1);
        Add("WithinPattern", 0, 200, 100, 200, 0.1700m, 1m, 2);
        Add("WithinPattern", 0, 200, 200, 300, 0.3650m, 1m, 3);

        // پرمصرف ۲۰۰ تا ۳۰۰ — کل ماه بازمحاسبه می‌شود
        Add("OverPattern", 200, 300, 0, 200, 0.5000m, 0.61m, 1);
        Add("OverPattern", 200, 300, 200, 300, 1.5000m, 1m, 2);

        // پرمصرف بیش از ۳۰۰
        Add("OverPattern", 300, 0, 0, 200, 0.5000m, 1m, 1);
        Add("OverPattern", 300, 0, 200, 300, 1.5000m, 1m, 2);
        Add("OverPattern", 300, 0, 300, 500, 2.5000m, 1m, 3);
        Add("OverPattern", 300, 0, 500, 0, 5.0000m, 1m, 4);

        return bands;
    }

    // A 30-day cold month (Mehr) with the given total kWh spread evenly over its days.
    private static (DateTime From, DateTime To, Dictionary<DateTime, (decimal, decimal, decimal)> Daily) Month(
        int persianYear, int persianMonth, decimal totalKWh)
    {
        var from = Pc.ToDateTime(persianYear, persianMonth, 1, 0, 0, 0, 0);
        var to = persianMonth == 12
            ? Pc.ToDateTime(persianYear + 1, 1, 1, 0, 0, 0, 0)
            : Pc.ToDateTime(persianYear, persianMonth + 1, 1, 0, 0, 0, 0);
        var days = (to - from).Days;
        var perDay = totalKWh / days;
        var daily = new Dictionary<DateTime, (decimal, decimal, decimal)>();
        for (var d = from; d < to; d = d.AddDays(1))
            daily[d] = (perDay, 0m, 0m);
        return (from, to, daily);
    }

    [Fact]
    public void WithinPattern_180kWh_ColdMonth_MatchesOfficialBill()
    {
        var (from, to, daily) = Month(1405, 7, 180m);
        var result = new BillingCalculationResult { MonthlyFixedFee = 16508, TaxPercent = 9 };

        BillingService.ApplyResidentialBilling(
            result, ColdBands(), "NORMAL", 13256m, Config(), from, to, Pc, daily);
        BillingService.ApplyTollAndTax(result, 10m);

        // 100 × 0.146 × 13256 + 80 × 0.17 × 13256 = 373,819.2 → 373,819
        Assert.Equal(373819m, result.EnergyCost);
        Assert.Equal(16508m, result.MonthlyFixedFeeTotal);
        Assert.Equal(390327m, result.SubTotal);
        Assert.Equal(39033m, result.TollAmount);
        Assert.Equal(38642m, result.TaxAmount);
        Assert.Equal(468002m, result.GrandTotal);

        // The invoice lines must add up to the once-rounded subtotal.
        Assert.Equal(result.EnergyCost, result.ResidentialBands.Sum(b => b.Cost));
        Assert.False(result.IsOverPattern);
        Assert.True(result.IsResidential);
    }

    [Fact]
    public void OverPattern_250kWh_ColdMonth_RatesWholeMonthWithOverPatternTable()
    {
        var (from, to, daily) = Month(1405, 7, 250m);
        var result = new BillingCalculationResult { MonthlyFixedFee = 16508, TaxPercent = 9 };

        BillingService.ApplyResidentialBilling(
            result, ColdBands(), "NORMAL", 13256m, Config(), from, to, Pc, daily);

        // 200 × 0.5 × 13256 × 0.61 + 50 × 1.5 × 13256 = 1,802,816
        Assert.Equal(1802816m, result.EnergyCost);
        Assert.True(result.IsOverPattern);
        Assert.Equal(2, result.ResidentialBands.Count);
        Assert.Equal(result.EnergyCost, result.ResidentialBands.Sum(b => b.Cost));
    }
}
