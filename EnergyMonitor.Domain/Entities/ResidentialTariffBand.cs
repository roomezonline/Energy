namespace EnergyMonitor.Domain.Entities;

/// <summary>
/// One row of the official Iranian residential (خانگی) tariff tables.
///
/// The circular is not a single flat ladder: it is a set of tables selected by
/// region (عادی / گرمسیر ۱..۴), season (ماه‌های گرم / غیرگرم) and whether the
/// customer is inside the consumption pattern (در الگو) or over it (پرمصرف).
/// Each table then has consumption bands. Encoding every table as rows keeps the
/// calculation fully data-driven: changing a coefficient is an UPDATE, not a code
/// change, and the panel can show the exact table that produced an invoice line.
///
/// Row selection for a given month:
///  1. Region + Season pick the table family.
///  2. Monthly average consumption picks the scenario bracket:
///       WithinPattern : PatternFromKWh &lt;= monthly &lt;= PatternToKWh (the pattern)
///       OverPattern   : PatternFromKWh &lt; monthly &lt;= PatternToKWh (0 = infinity)
///  3. BandFromKWh..BandToKWh (0 = infinity) split that month's kWh.
///  4. Final rate = Coefficient × SupplyCostPerKwh × TariffFactor.
/// </summary>
public class ResidentialTariffBand
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Solar (Persian) tariff year, e.g. 1405.</summary>
    public int Year { get; set; }

    /// <summary>NORMAL, HOT1, HOT2, HOT3, HOT4.</summary>
    public string RegionCode { get; set; } = "NORMAL";

    /// <summary>Cold (ماه‌های غیرگرم) or Hot (ماه‌های گرم: خرداد تا شهریور).</summary>
    public string Season { get; set; } = "Cold";

    /// <summary>WithinPattern or OverPattern.</summary>
    public string Scenario { get; set; } = "WithinPattern";

    /// <summary>
    /// Lower bound of the monthly-average bracket that selects this table.
    /// WithinPattern always starts at 0.
    /// </summary>
    public decimal PatternFromKWh { get; set; }

    /// <summary>
    /// Upper bound of the monthly-average bracket that selects this table.
    /// 0 means "no upper bound". For WithinPattern this equals the pattern
    /// (200 in cold months, 300 in hot months for the normal region).
    /// </summary>
    public decimal PatternToKWh { get; set; }

    /// <summary>Lower bound of the consumption band inside the selected table.</summary>
    public decimal BandFromKWh { get; set; }

    /// <summary>Upper bound of the band; 0 means "and above".</summary>
    public decimal BandToKWh { get; set; }

    /// <summary>Multiplier of the supply cost (هزینه تأمین برق), e.g. 0.146.</summary>
    public decimal Coefficient { get; set; }

    /// <summary>ضریب اعمال تعرفه — 1 for within-pattern, 0.61 / 0.85 for some over-pattern tables.</summary>
    public decimal TariffFactor { get; set; } = 1m;

    public int SortOrder { get; set; }

    /// <summary>Official circular / table reference, so a bill line is traceable.</summary>
    public string? SourceDocument { get; set; }

    /// <summary>Human explanation shown in the panel.</summary>
    public string? Description { get; set; }
}
