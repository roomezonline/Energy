namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Materiality rule for "does the billed number match the immutable counters?".
///
/// The derived <c>EnergyConsumptions</c> rows are a deterministic projection of the raw
/// cumulative counters, but they are ordinary rows: anyone with database write access can
/// edit them without touching a single chained snapshot. Billing therefore recomputes the
/// counter total for the exact period and refuses to issue when the two disagree
/// materially.
///
/// A tolerance is unavoidable and honest: hour-bucket allocation rounds to 0.0001 kWh, and
/// a legacy row may predate the current distribution rules. The tolerance is small enough
/// that no meaningful amount of fabricated energy can hide inside it (0.1%, floor 0.05 kWh).
/// </summary>
public static class ConsumptionIntegrityPolicy
{
    /// <summary>Absolute floor so tiny periods are not rejected over rounding noise.</summary>
    public const decimal MinToleranceKWh = 0.05m;

    /// <summary>Relative tolerance for larger periods (0.1%).</summary>
    public const decimal RelativeTolerance = 0.001m;

    public static decimal ToleranceFor(decimal billedKWh)
        => Math.Max(MinToleranceKWh, Math.Abs(billedKWh) * RelativeTolerance);

    public static bool IsConsistent(decimal counterKWh, decimal billedKWh)
        => Math.Abs(counterKWh - billedKWh) <= ToleranceFor(billedKWh);
}
