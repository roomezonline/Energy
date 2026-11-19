using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EnergyMonitor.Application.Energy;

/// <summary>
/// Seals a device's chain head with an HMAC so it can be archived outside the database.
///
/// Threat model: an attacker with full database write access can re-hash every snapshot and
/// produce a self-consistent fake history. If a signed anchor of the old head exists outside
/// the database (or in a table the attacker cannot re-sign), the rewrite no longer matches:
/// the signed payload covers device, head hash, head time and row count, and the key lives in
/// configuration/secret storage, not in the database.
///
/// Honest limitation: if the signing key sits next to the database (e.g. in the same
/// appsettings file on the same host), an attacker who owns the host owns the key too. The
/// guarantee only holds when the key is kept separately (environment variable injected by the
/// host, key vault, or signed export stored off-site).
/// </summary>
public static class ChainAnchorEngine
{
    public const string FormatVersion = "anchor-v1";

    /// <summary>
    /// Canonical string that is signed. Fixed field order, invariant culture, UTC ticks.
    /// Changing this is a format change and must bump <see cref="FormatVersion"/>.
    /// </summary>
    public static string BuildPayload(
        string deviceId, string headHash, long headTicks, int rowCount, DateTime createdAtUtc)
    {
        var ticks = DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc).Ticks;
        return string.Join('|',
            FormatVersion,
            deviceId,
            headHash,
            headTicks.ToString(CultureInfo.InvariantCulture),
            rowCount.ToString(CultureInfo.InvariantCulture),
            ticks.ToString(CultureInfo.InvariantCulture));
    }

    public static string Sign(
        string deviceId, string headHash, long headTicks, int rowCount, DateTime createdAtUtc, string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("کلید امضای اثر انگشت تنظیم نشده است");

        var payload = BuildPayload(deviceId, headHash, headTicks, rowCount, createdAtUtc);
        return HmacHex(payload, key);
    }

    /// <summary>HMAC-SHA256 of a canonical payload, uppercase hex. Shared with the retention root seal.</summary>
    public static string HmacHex(string payload, string key)
    {
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("کلید امضای اثر انگشت تنظیم نشده است");

        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(mac);
    }

    public static bool Verify(
        string deviceId, string headHash, long headTicks, int rowCount, DateTime createdAtUtc,
        string signature, string key)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(signature)) return false;

        var expected = Sign(deviceId, headHash, headTicks, rowCount, createdAtUtc, key);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(signature));
    }
}

public enum AnchorStatus
{
    /// <summary>No anchor has ever been created for this device.</summary>
    None,

    /// <summary>The anchored head is exactly the current chain head.</summary>
    Matches,

    /// <summary>The anchored head is still an ancestor; the chain simply grew since then.</summary>
    Extended,

    /// <summary>The current history no longer contains the anchored head: it was rewritten.</summary>
    Mismatch,

    /// <summary>The stored anchor signature does not verify with the configured key.</summary>
    InvalidSignature
}
