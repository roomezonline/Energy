using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Calibration is a certificate with an expiry, not a permanent badge. These tests pin the
/// rules that decide whether a meter still has the right to produce billable energy.
///
/// The billing consequence matters: an expired calibration must be treated exactly like a
/// missing one. Otherwise a meter calibrated two years ago keeps invoicing forever, and a
/// silent accuracy drift becomes a silent financial error.
/// </summary>
public class CalibrationPolicyTests
{
    private static readonly DateTime Now = new(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ValidCalibration_IsBillable()
    {
        Assert.True(CalibrationPolicy.IsValid(true, Now.AddDays(30), Now));
    }

    [Fact]
    public void ExpiredCalibration_IsNotBillable()
    {
        Assert.False(CalibrationPolicy.IsValid(true, Now.AddDays(-1), Now));
    }

    [Fact]
    public void ExpiryBoundary_IsExclusive()
    {
        // At the exact expiry instant the certificate is no longer valid: the safe reading
        // of an end date is "up to, but not including".
        Assert.False(CalibrationPolicy.IsValid(true, Now, Now));
        Assert.True(CalibrationPolicy.IsValid(true, Now.AddSeconds(1), Now));
    }

    [Fact]
    public void UncalibratedDevice_IsNeverBillable_EvenWithAFutureExpiry()
    {
        // A revoked calibration may leave the old date behind (or a bug could); the flag is
        // authoritative. Never bill on a date alone.
        Assert.False(CalibrationPolicy.IsValid(false, Now.AddYears(1), Now));
    }

    [Fact]
    public void CalibratedButWithoutExpiry_IsTreatedAsExpired()
    {
        // Legacy rows calibrated before expiry existed carry no date. The safe direction is
        // to require one re-validation, not to keep billing forever on an unknown age.
        Assert.False(CalibrationPolicy.IsValid(true, null, Now));
    }

    [Theory]
    [InlineData(null, CalibrationPolicy.DefaultValidityMonths)]
    [InlineData(0, CalibrationPolicy.DefaultValidityMonths)]
    [InlineData(-5, CalibrationPolicy.DefaultValidityMonths)]
    [InlineData(1, 1)]
    [InlineData(12, 12)]
    [InlineData(36, 36)]
    [InlineData(37, CalibrationPolicy.DefaultValidityMonths)]
    [InlineData(1000, CalibrationPolicy.DefaultValidityMonths)]
    public void ValidityMonths_IsClampedToThePolicyWindow(int? requested, int expected)
    {
        Assert.Equal(expected, CalibrationPolicy.ClampValidityMonths(requested));
    }

    [Fact]
    public void ClampedValidity_ProducesAnExpiryInTheExpectedWindow()
    {
        var months = CalibrationPolicy.ClampValidityMonths(24);
        var validUntil = Now.AddMonths(months);

        Assert.True(CalibrationPolicy.IsValid(true, validUntil, Now));
        Assert.False(CalibrationPolicy.IsValid(true, validUntil, validUntil.AddSeconds(1)));
    }

    [Fact]
    public void PolicyWindow_IsSanityBounded()
    {
        Assert.True(CalibrationPolicy.MinValidityMonths >= 1);
        Assert.True(CalibrationPolicy.MaxValidityMonths <= 36);
        Assert.InRange(CalibrationPolicy.DefaultValidityMonths,
            CalibrationPolicy.MinValidityMonths, CalibrationPolicy.MaxValidityMonths);
    }
}
