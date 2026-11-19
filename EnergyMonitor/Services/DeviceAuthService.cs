using System.Security.Cryptography;
using System.Text;
using EnergyMonitor.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EnergyMonitor.Services;

/// <summary>
/// Security policy for the device ingestion endpoint.
///
/// The endpoint writes the numbers that later become a bill, so it must not accept data
/// from an arbitrary anonymous caller. Defaults are deliberately strict:
///   - unknown DeviceIds are rejected,
///   - a device with a provisioned key must present the matching key,
///   - a device without a key is rejected unless RequireDeviceAuth is turned off.
/// A shared <see cref="SharedSecret"/> can be used during rollout for devices that do not
/// have their own key yet.
/// </summary>
public class IngestionSecurityOptions
{
    public const string SectionName = "Ingestion";

    public bool RequireDeviceAuth { get; set; } = true;
    public bool AllowUnknownDevices { get; set; }
    public bool AllowInactiveDevices { get; set; }
    public string? SharedSecret { get; set; }
}

public sealed class DeviceAuthResult
{
    public bool Allowed { get; init; }
    public string? ErrorCode { get; init; }
    public DeviceInfo? Device { get; init; }

    public static DeviceAuthResult Allow(DeviceInfo? device) => new() { Allowed = true, Device = device };
    public static DeviceAuthResult Deny(string code) => new() { Allowed = false, ErrorCode = code };
}

public class DeviceAuthService
{
    private readonly AppDbContext _db;
    private readonly IngestionSecurityOptions _options;
    private readonly ILogger<DeviceAuthService> _log;

    public DeviceAuthService(
        AppDbContext db,
        IOptions<IngestionSecurityOptions> options,
        ILogger<DeviceAuthService> log)
    {
        _db = db;
        _options = options.Value;
        _log = log;
    }

    /// <summary>Generates a new random device key. Returned to the admin exactly once.</summary>
    public static string GenerateKey()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    /// <summary>Single hashing rule used by provisioning endpoints and verification.</summary>
    public static string HashKey(string apiKey)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    public async Task<DeviceAuthResult> AuthenticateAsync(string deviceId, string? apiKey, CancellationToken ct = default)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId, ct);

        if (device is null)
        {
            if (_options.AllowUnknownDevices)
                return DeviceAuthResult.Allow(null);

            _log.LogWarning("Ingestion rejected: unknown device {Device}", deviceId);
            return DeviceAuthResult.Deny("unknown_device");
        }

        if (!device.IsActive && !_options.AllowInactiveDevices)
        {
            _log.LogWarning("Ingestion rejected: inactive device {Device}", deviceId);
            return DeviceAuthResult.Deny("device_inactive");
        }

        if (!string.IsNullOrWhiteSpace(device.ApiKeyHash))
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                return DeviceAuthResult.Deny("missing_api_key");

            var presented = HashKey(apiKey.Trim());
            if (!FixedTimeEquals(presented, device.ApiKeyHash.Trim()))
            {
                _log.LogWarning("Ingestion rejected: bad API key for {Device}", deviceId);
                return DeviceAuthResult.Deny("invalid_api_key");
            }

            return DeviceAuthResult.Allow(device);
        }

        if (!string.IsNullOrWhiteSpace(_options.SharedSecret))
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                return DeviceAuthResult.Deny("missing_api_key");

            if (!FixedTimeEquals(apiKey.Trim(), _options.SharedSecret))
            {
                _log.LogWarning("Ingestion rejected: bad shared secret for {Device}", deviceId);
                return DeviceAuthResult.Deny("invalid_api_key");
            }

            return DeviceAuthResult.Allow(device);
        }

        if (_options.RequireDeviceAuth)
        {
            _log.LogWarning("Ingestion rejected: device {Device} has no provisioning key", deviceId);
            return DeviceAuthResult.Deny("device_not_provisioned");
        }

        return DeviceAuthResult.Allow(device);
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
