using System.Security.Cryptography;
using System.Text;

namespace EnergyMonitor.Security;

/// <summary>
/// Detects reuse of secrets that were previously printed to a console, pasted into a chat,
/// or shipped inside a deployment archive.
///
/// Why digests and not the values: putting the compromised passwords back into source
/// control — even as a "do not use" list — would leak them a second time to everyone with
/// repository access. A SHA-256 digest is enough to answer the only question that matters
/// here ("is this deployment still using one of the known-exposed values?") and reveals
/// nothing if the file is read.
///
/// This is a *detector*, not a fix: the only remedy is rotation by the operator. The health
/// endpoint reports <c>secrets.leaked = true</c> so monitoring can chase it, and startup
/// logs an ERROR line, but the application deliberately keeps running — refusing to start
/// over a configuration problem would take a metering site offline, which is worse.
/// </summary>
public static class SecretHygiene
{
    /// <summary>SHA-256 (lower-case hex) of values that must never be used again.</summary>
    private static readonly (string Name, string Sha256)[] KnownExposed =
    {
        // SQL login password for the shared hosting database.
        ("database password", "7db007390ec8b140cedc3c5e045836369fc0795558d229ebdec5593155948ea5"),
        // JWT signing key.
        ("Jwt:SecretKey", "2018f5754188c7316fb321ffb8d05f43a804031696165db691afa08bde9c0729"),
        // External chain anchor signing key.
        ("Integrity:AnchorSigningKey", "46003a7a576122bb357ef1188f0563c3e854f66e8c574eb2550e1403eb0f3b25"),
        // Zero-touch enrolment secret (HMAC source for derived device keys).
        ("Ingestion:EnrollmentSecret", "ff875127811d392601b73d0e980c8795e5ca878ad9b885d51cc2f06b77de0fcd")
    };

    public sealed record Finding(string Secret, string Exposure, string Fingerprint);

    /// <summary>First 8 hex characters of the digest — enough to tell two keys apart in a log.</summary>
    public static string Fingerprint(string? value)
        => string.IsNullOrEmpty(value) ? "-" : Hash(value)[..8];

    public static IReadOnlyList<Finding> Inspect(IConfiguration config)
    {
        var connectionString = config.GetConnectionString("DefaultConnection");
        var candidates = new (string Name, string? Value)[]
        {
            ("ConnectionStrings:DefaultConnection", PasswordFrom(connectionString)),
            ("Jwt:SecretKey", config["Jwt:SecretKey"]),
            ("Integrity:AnchorSigningKey", config["Integrity:AnchorSigningKey"]),
            ("Ingestion:EnrollmentSecret", config["Ingestion:EnrollmentSecret"])
        };

        var findings = new List<Finding>();
        foreach (var (name, value) in candidates)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var hash = Hash(value);
            foreach (var known in KnownExposed)
            {
                if (string.Equals(known.Sha256, hash, StringComparison.Ordinal))
                    findings.Add(new Finding(name, known.Name, hash[..8]));
            }
        }

        return findings;
    }

    /// <summary>Reads <c>Password=…</c> / <c>Pwd=…</c> out of a connection string.</summary>
    private static string? PasswordFrom(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return null;

        foreach (var part in connectionString.Split(';'))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;
            var key = part[..idx].Trim();
            if (key.Equals("Password", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Pwd", StringComparison.OrdinalIgnoreCase))
                return part[(idx + 1)..].Trim();
        }

        return null;
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
