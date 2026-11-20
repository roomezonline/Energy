namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Decides whether the configured anchor key can be treated as a real seal.
///
/// The server falls back to a *public* development key when <c>Integrity:AnchorSigningKey</c> is
/// empty. That keeps tests and local demos working, but it also means every snapshot hash and
/// retention root is signed with a value that is in the source code — anyone could forge them.
/// Billing quotes "anchored" evidence, so silently running in Production with that fallback is
/// not acceptable: this policy turns it into a startup failure instead.
/// </summary>
public static class AnchorKeyPolicy
{
    /// <summary>HMAC-SHA256 keys shorter than this are brute-forceable, so they are rejected.</summary>
    public const int MinimumLength = 32;

    /// <summary>Returns <c>null</c> when the key is usable, otherwise a human-readable reason.</summary>
    public static string? Validate(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return "Integrity:AnchorSigningKey is not configured. Set a secret of at least " +
                   MinimumLength + " characters (environment variable or key vault); without it " +
                   "anchors and retention roots are signed with the public development key and " +
                   "are not evidence.";
        }

        if (key.Trim().Length < MinimumLength)
        {
            return $"Integrity:AnchorSigningKey is too short ({key.Trim().Length} characters); " +
                   $"use at least {MinimumLength}. A short key makes the HMAC brute-forceable.";
        }

        return null;
    }
}
