namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Calibration validity policy.
///
/// A calibration is a measurement with an expiry, not a permanent badge. Meters drift,
/// CTs age, and a meter can be replaced or re-flashed while an old "calibrated" flag
/// survives in the database. Billing must stop when the certificate is no longer valid.
///
/// The expiry date is stored per device at validation time, so changing the policy later
/// cannot retroactively bless or invalidate past decisions.
/// </summary>
public static class CalibrationPolicy
{
    public const int DefaultValidityMonths = 12;
    public const int MinValidityMonths = 1;
    public const int MaxValidityMonths = 36;

    public static int ClampValidityMonths(int? months)
        => months is >= MinValidityMonths and <= MaxValidityMonths
            ? months!.Value
            : DefaultValidityMonths;

    /// <summary>
    /// Billable only when the calibration was validated and has not expired. A calibrated
    /// device with no expiry date (legacy row) is treated as expired: the safe direction
    /// is to require one re-validation, not to silently keep billing forever.
    /// </summary>
    public static bool IsValid(bool isCalibrated, DateTime? validUntilUtc, DateTime nowUtc)
        => isCalibrated
           && validUntilUtc.HasValue
           && validUntilUtc.Value > nowUtc;
}
