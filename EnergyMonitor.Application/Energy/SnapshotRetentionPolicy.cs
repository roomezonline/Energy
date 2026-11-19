using System.Globalization;

namespace EnergyMonitor.Application.Energy;

/// <summary>Outcome of a retention request, before any row is touched.</summary>
public sealed record RetentionDecision(
    bool Allowed,
    DateTime? CutoffUtc,
    string Reason)
{
    public static RetentionDecision Denied(string reason) => new(false, null, reason);
    public static RetentionDecision Allow(DateTime cutoffUtc, string reason) => new(true, cutoffUtc, reason);
}

/// <summary>
/// The rules for deleting raw snapshots. Pure on purpose: the destructive endpoint must not
/// contain logic that is only testable by deleting real data.
///
/// Deleting a prefix of a hash chain is normally indistinguishable from "someone removed
/// history", so retention is only allowed when it is:
///   * explicitly enabled (<c>Retention:AllowPrune</c>, default <b>false</b>);
///   * older than a hard floor (default 400 days, never below 30), which comfortably exceeds
///     the 12-month calibration validity and any monthly billing period;
///   * recorded as a signed root seal (see <see cref="RetentionRootEngine"/>), so the cut is
///     provable and further deletion is still detected.
/// </summary>
public static class SnapshotRetentionPolicy
{
    public const int HardFloorDays = 30;
    public const int DefaultRetentionDays = 400;

    /// <summary>
    /// Resolves the effective cutoff.
    /// </summary>
    /// <param name="requestedCutoffUtc">
    /// What the operator asked for. Null means "the oldest date the policy permits", i.e. the
    /// default behaviour of keeping the minimum window and nothing more.
    /// </param>
    public static RetentionDecision Decide(
        DateTime nowUtc,
        DateTime? requestedCutoffUtc,
        int configuredRetentionDays,
        bool pruningEnabled)
    {
        if (!pruningEnabled)
        {
            return RetentionDecision.Denied(
                "حذف تاریخچهٔ خام خاموش است (Retention:AllowPrune=false). حذف فقط با فعال‌سازی صریح انجام می‌شود.");
        }

        var days = Math.Max(HardFloorDays, configuredRetentionDays);
        var floor = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).AddDays(-days);

        if (requestedCutoffUtc is null)
        {
            return RetentionDecision.Allow(
                floor,
                $"دورهٔ نگهداشت {days} روز است؛ قدیمی‌تر از {floor:yyyy-MM-dd} حذف می‌شود.");
        }

        var requested = DateTime.SpecifyKind(requestedCutoffUtc.Value, DateTimeKind.Utc);

        if (requested > floor)
        {
            return RetentionDecision.Denied(
                $"تاریخ درخواستی داخل دورهٔ نگهداشت است: حداقل {days} روز (قبل از {floor:yyyy-MM-dd}) لازم است" +
                " تا شواهد کالیبراسیون و صورت‌حساب از دست نروند.");
        }

        return RetentionDecision.Allow(
            requested,
            $"حذف ردیف‌های قدیمی‌تر از {requested:yyyy-MM-dd HH:mm} UTC با مهر ریشه ثبت می‌شود.");
    }

    /// <summary>Canonical, human-readable description used in logs and the preview response.</summary>
    public static string Describe(DateTime cutoffUtc) =>
        cutoffUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
