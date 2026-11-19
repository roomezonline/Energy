using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Seals the *set* of anchor lines in an exported file, so an archived copy can be proven to be
/// exactly what the server produced.
///
/// Why the anchor signatures alone are not enough: each <c>anchor-v1</c> line authenticates one
/// device, but nothing authenticates the file as a whole. Dropping a device's line from an
/// archive (or adding one) would still leave every remaining line individually valid. The
/// manifest covers the device count, the line count, a SHA-256 of the exact lines, and the
/// export time, then signs that with the same external key.
///
/// Honest limitation: this proves the file was produced by a holder of the key and not edited
/// afterwards. It does not prove the *live* database still matches the archived head — that is
/// what the per-device anchors are for.
/// </summary>
public static class ArchiveManifestEngine
{
    public const string FormatVersion = "archive-v1";

    /// <summary>SHA-256 over each line followed by LF, uppercase hex.</summary>
    public static string ComputeLinesHash(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines) sb.Append(line).Append('\n');

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static string BuildPayload(
        int devices, int lines, string linesSha256, DateTime createdAtUtc)
    {
        var ticks = createdAtUtc.Kind == DateTimeKind.Local
            ? createdAtUtc.ToUniversalTime().Ticks
            : DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc).Ticks;

        return string.Join('|',
            FormatVersion,
            devices.ToString(CultureInfo.InvariantCulture),
            lines.ToString(CultureInfo.InvariantCulture),
            linesSha256,
            ticks.ToString(CultureInfo.InvariantCulture));
    }

    public static string Sign(
        int devices, int lines, string linesSha256, DateTime createdAtUtc, string key)
    {
        var payload = BuildPayload(devices, lines, linesSha256, createdAtUtc);
        return ChainAnchorEngine.HmacHex(payload, key);
    }

    public static bool Verify(
        int devices, int lines, string linesSha256, DateTime createdAtUtc,
        string signature, string key)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(signature)) return false;

        var expected = Sign(devices, lines, linesSha256, createdAtUtc, key);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(signature));
    }

    /// <summary>
    /// The single manifest line appended to an archive. Kept as a comment (<c>#</c>) so tools
    /// that read anchor lines can ignore it.
    /// </summary>
    public static string BuildLine(
        int devices, int lines, string linesSha256, DateTime createdAtUtc, string signature)
    {
        var ticks = createdAtUtc.Kind == DateTimeKind.Local
            ? createdAtUtc.ToUniversalTime().Ticks
            : DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc).Ticks;

        return string.Join('|',
            "# archive-v1", // the leading "# " keeps anchor readers from treating it as data
            devices.ToString(CultureInfo.InvariantCulture),
            lines.ToString(CultureInfo.InvariantCulture),
            linesSha256,
            ticks.ToString(CultureInfo.InvariantCulture),
            signature);
    }
}
