using System.Collections.Concurrent;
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
///   - a device with an approved key must present the matching key,
///   - a device without a key is rejected unless it is eligible for enrolment.
///
/// Zero-touch enrolment with human approval (<see cref="AutoProvisionKeys"/>):
///   1. A brand-new meter publishes once and reports its Wi-Fi MAC. The server derives a
///      per-device key (HMAC of <see cref="EnrollmentSecret"/> and the DeviceId), stores
///      only its hash, opens a <see cref="DeviceEnrollmentRequest"/> and returns the key.
///      The firmware stores it in NVS; nobody has to type anything on site.
///   2. Until a SuperAdmin approves, the key is <b>pending</b>: publishes are answered
///      (live readings, config, clock) but nothing is persisted, billed or alarmed. The
///      approval screen shows the MAC, IP and a live sample so a human can verify it.
///   3. On approval the same key becomes authoritative; on rejection it is revoked and
///      the device is refused until an operator resets the enrolment.
///
/// Old firmware that cannot store a key sends no MAC; during the migration window it is
/// still accepted (DeviceId trust) so the fleet does not go dark. Closing the window
/// (AutoProvisionKeys=false or the deadline passing) makes a provisioned key mandatory.
/// </summary>
public class IngestionSecurityOptions
{
    public const string SectionName = "Ingestion";

    public bool RequireDeviceAuth { get; set; } = true;
    public bool AllowUnknownDevices { get; set; }
    public bool AllowInactiveDevices { get; set; }
    public string? SharedSecret { get; set; }

    /// <summary>Allow unprovisioned devices to obtain a pending key automatically.</summary>
    public bool AutoProvisionKeys { get; set; }

    /// <summary>Hard stop for enrolment. Null means "no deadline" (not recommended).</summary>
    public DateTime? AutoProvisionUntilUtc { get; set; }

    /// <summary>
    /// HMAC secret behind the derived device keys. Must be at least 32 characters and must
    /// never change after the fleet has enrolled (rotation would lock every meter out).
    /// </summary>
    public string? EnrollmentSecret { get; set; }
}

public sealed class DeviceAuthResult
{
    public bool Allowed { get; init; }
    public string? ErrorCode { get; init; }
    public DeviceInfo? Device { get; init; }

    /// <summary>Set when this publish provisioned the device: store this key, exactly once.</summary>
    public string? IssuedApiKey { get; init; }

    /// <summary>
    /// The device holds a valid key that no SuperAdmin has approved yet. It may publish,
    /// but its data must not enter the billing chain.
    /// </summary>
    public bool AwaitingApproval { get; init; }

    /// <summary>True when an old-firmware device was accepted without any key.</summary>
    public bool LegacyKeyless { get; init; }

    /// <summary>Enrolment row created/refreshed by this publish, when one exists.</summary>
    public DeviceEnrollmentRequest? EnrollmentRequest { get; init; }

    public static DeviceAuthResult Allow(DeviceInfo? device) => new() { Allowed = true, Device = device };
    public static DeviceAuthResult Deny(string code) => new() { Allowed = false, ErrorCode = code };
}

public class DeviceAuthService
{
    /// <summary>
    /// A device with a broken key retries on a 3 s..normal-interval backoff. Recording every
    /// single failure meant ~20 UPDATE round-trips per minute per meter, forever, on a shared
    /// database — the exact write amplification an attacker with a valid DeviceId could aim
    /// at. Diagnostic state is therefore written at most once per device per interval; the
    /// *decision* (allow/deny) is still made on every publish, and the throttled attempt is
    /// still visible in the log.
    /// </summary>
    private const int FailureWriteIntervalSeconds = 120;

    /// <summary>Bound on the throttle table so invented device ids cannot grow it forever.</summary>
    private const int FailureWriteTableLimit = 4096;

    private static readonly ConcurrentDictionary<string, DateTime> LastFailureWrite =
        new(StringComparer.Ordinal);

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

    /// <summary>
    /// Returns true when this failed attempt should be persisted (and logged loudly).
    /// The in-memory table only holds ids that reached this point, and it is pruned
    /// opportunistically once it grows past a small bound.
    /// </summary>
    private static bool ShouldPersistFailure(string deviceId, DateTime now)
    {
        if (LastFailureWrite.Count > FailureWriteTableLimit) PruneThrottleTable(now);

        while (true)
        {
            if (!LastFailureWrite.TryGetValue(deviceId, out var last))
            {
                if (LastFailureWrite.TryAdd(deviceId, now)) return true;
                continue;
            }

            if ((now - last).TotalSeconds < FailureWriteIntervalSeconds) return false;
            if (LastFailureWrite.TryUpdate(deviceId, now, last)) return true;
            // Another request updated it first; re-evaluate against the new value.
        }
    }

    private static void PruneThrottleTable(DateTime now)
    {
        foreach (var pair in LastFailureWrite)
        {
            if ((now - pair.Value).TotalMinutes > 30) LastFailureWrite.TryRemove(pair.Key, out _);
        }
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

    /// <summary>
    /// Per-device key derived from the server secret. Deterministic on purpose: concurrent
    /// enrolments cannot hand out two different keys, and an operator can recover the key
    /// for a factory-reset device without visiting the site.
    /// </summary>
    public string DeriveDeviceKey(string deviceId)
        => Base64Url(Hmac("energycal-device-key-v1|" + deviceId.Trim()));

    public bool EnrollmentWindowOpen()
    {
        if (!_options.AutoProvisionKeys) return false;
        if (string.IsNullOrWhiteSpace(_options.EnrollmentSecret)) return false;
        var until = _options.AutoProvisionUntilUtc;
        return !until.HasValue || DateTime.UtcNow <= until.Value;
    }

    /// <summary>Convenience overload for callers that only present a key.</summary>
    public Task<DeviceAuthResult> AuthenticateAsync(
        string deviceId, string? apiKey, CancellationToken ct = default)
        => AuthenticateAsync(deviceId, apiKey, mac: null, enrollToken: null, ct);

    /// <param name="enrollToken">Kept for wire compatibility with older firmware; unused.</param>
    public async Task<DeviceAuthResult> AuthenticateAsync(
        string deviceId, string? apiKey, string? mac, string? enrollToken,
        CancellationToken ct = default)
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
            var now = DateTime.UtcNow;
            var normalizedMac = NormalizeMac(mac);
            var registeredMac = NormalizeMac(device.MacAddress);
            bool hasKey = !string.IsNullOrWhiteSpace(apiKey);
            bool keyMatches = hasKey &&
                FixedTimeEquals(HashKey(apiKey!.Trim()), device.ApiKeyHash.Trim());

            if (keyMatches)
            {
                // The meter proved it holds the expected key. Record the handshake once so
                // the panel can show "key reached the device / device confirmed" instead of
                // guessing from the last-seen time.
                if (device.ApiKeyConfirmedAt is null || device.ApiKeyRefreshAt is not null)
                {
                    bool refreshWasPending = device.ApiKeyRefreshAt is not null;
                    device.ApiKeyConfirmedAt ??= now;
                    device.ApiKeyRefreshAt = null;
                    device.ApiKeyLastError = null;
                    if (refreshWasPending) device.ApiKeyDeliveredAt = now;
                    var done = await _db.DeviceEnrollmentRequests
                        .FirstOrDefaultAsync(r => r.DeviceId == deviceId, ct);
                    if (done is not null)
                    {
                        done.KeyConfirmedAt ??= now;
                        if (refreshWasPending) done.KeyDeliveredAt = now;
                        done.LastAuthError = null;
                        done.LastSeenAt = now;
                    }
                    await _db.SaveChangesAsync(ct);
                }

                if (device.ApiKeyApprovedAt is null)
                {
                    // Authentic device, but its key has never been approved. Allowed to talk,
                    // not allowed to write billable rows (enforced by the controller).
                    return new DeviceAuthResult
                    {
                        Allowed = true,
                        Device = device,
                        AwaitingApproval = true
                    };
                }

                return DeviceAuthResult.Allow(device);
            }

            // ---- the device is talking but cannot prove its key ---------------------
            // This is not a dead end any more: the attempt is recorded for the admin and,
            // when the hardware can be identified by MAC, the deterministic per-device key
            // is re-issued and returned in this response. The meter stores it and comes
            // back online; until an admin approves, its data stays quarantined.
            string code = hasKey ? "invalid_api_key" : "missing_api_key";
            bool macMatches = normalizedMac.Length > 0 &&
                (registeredMac.Length == 0 || registeredMac == normalizedMac);

            var enroll = await _db.DeviceEnrollmentRequests
                .FirstOrDefaultAsync(r => r.DeviceId == deviceId, ct);
            bool rejected = enroll?.Status == EnrollmentStatus.Rejected;

            // An admin-requested refresh (ApiKeyRefreshAt, set by the panel's "push key" /
            // "re-issue" action) is itself the human check. The operator has already decided
            // that this device number belongs to the hardware that is asking, so a stale MAC
            // must not veto the delivery: otherwise "reuse an existing device id on a new
            // board" can be prepared in the panel but the meter can never collect the key.
            bool adminAuthorised = device.ApiKeyRefreshAt is not null;

            // One write per device per two minutes, no matter how often a broken device
            // retries; the allow/deny decision below is still made every time. An explicit
            // admin refresh bypasses the throttle: it must take effect on the very next
            // publish, not two minutes later.
            bool persistDiagnostics = adminAuthorised || ShouldPersistFailure(deviceId, now);

            if (enroll is null && normalizedMac.Length > 0)
            {
                enroll = new DeviceEnrollmentRequest
                {
                    DeviceId = deviceId,
                    MacAddress = normalizedMac,
                    ExpectedMac = registeredMac.Length > 0 ? registeredMac : null,
                    MacMismatch = registeredMac.Length > 0 && registeredMac != normalizedMac,
                    RequestedAt = now,
                    LastSeenAt = now,
                    Status = EnrollmentStatus.Pending
                };
                _db.DeviceEnrollmentRequests.Add(enroll);
            }

            if (enroll is not null && persistDiagnostics)
            {
                enroll.LastSeenAt = now;
                enroll.PublishCount++;
                enroll.LastAuthError = code;
                enroll.Reason ??= code == "invalid_api_key"
                    ? EnrollmentReason.InvalidKey
                    : EnrollmentReason.KeyLost;
                if (!rejected) enroll.Status = EnrollmentStatus.Pending;
                if (normalizedMac.Length > 0)
                {
                    // Remember the MAC the hardware actually presents. When a device number is
                    // reused on a new board the row keeps the *old* MAC, so the admin has no
                    // way to see which hardware is asking and "approve" cannot repair the
                    // binding. LastMacSeen is that evidence.
                    enroll.LastMacSeen = normalizedMac;
                    if (string.IsNullOrEmpty(enroll.MacAddress))
                        enroll.MacAddress = normalizedMac;
                }
            }

            if (persistDiagnostics) device.ApiKeyLastError = code;

            // Re-keying is opt-in, needs the enrolment window and needs proof of identity:
            // a MAC that contradicts the registered hardware must be resolved by a human
            // (approval in the panel), unless an admin already asked for this refresh.
            if (rejected || (!macMatches && !adminAuthorised) || !EnrollmentWindowOpen())
            {
                if (persistDiagnostics) await _db.SaveChangesAsync(ct);
                _log.Log(persistDiagnostics ? LogLevel.Warning : LogLevel.Debug,
                    "Ingestion rejected: {Code} for {Device} (mac={Mac}, matches={Match}){Throttled}",
                    code, deviceId, normalizedMac, macMatches,
                    persistDiagnostics ? "" : " [diagnostics write throttled]");
                return DeviceAuthResult.Deny(rejected ? "enrollment_rejected" : code);
            }

            var issued = DeriveDeviceKey(deviceId);
            bool adminRecovery = adminAuthorised;
            // A meter the admin already vetted stays approved when it merely lost its key;
            // only a never-approved meter has to enter the review queue again.
            bool wasApproved = device.ApiKeyApprovedAt is not null;

            if (persistDiagnostics)
            {
                if (normalizedMac.Length > 0 &&
                    (registeredMac.Length == 0 || (adminAuthorised && !macMatches)))
                {
                    // First proof of identity binds the meter's MAC, so a later different MAC is
                    // treated as a mismatch and cannot silently take over this device number.
                    // An admin-authorised refresh is the one exception: the operator has moved
                    // this device number to new hardware, so the binding follows the hardware
                    // that just proved it holds the key.
                    device.MacAddress = normalizedMac;
                    if (enroll is not null)
                    {
                        enroll.ExpectedMac = normalizedMac;
                        enroll.MacMismatch = false;
                        enroll.LastMacSeen = normalizedMac;
                    }
                }

                device.ApiKeyHash = HashKey(issued);
                device.ApiKeyIssuedAt = now;
                device.ApiKeyRefreshAt = null;
                device.ApiKeyDeliveredAt = now;
                device.ApiKeyConfirmedAt = null;
                device.ApiKeyLastError = null;
                if (!adminRecovery && !wasApproved) device.ApiKeyApprovedAt = null;

                if (enroll is not null)
                {
                    enroll.KeyIssuedAt = now;
                    enroll.KeyDeliveredAt = now;
                    enroll.KeyConfirmedAt = null;
                    enroll.LastAuthError = code;
                    enroll.Reason = adminRecovery
                        ? EnrollmentReason.AdminRefresh
                        : EnrollmentReason.KeyRecovered;
                    if (adminRecovery || wasApproved)
                    {
                        enroll.Status = EnrollmentStatus.Approved;
                        enroll.ReviewedAt ??= now;
                        enroll.ReviewedBy ??= "system";
                    }
                }

                await _db.SaveChangesAsync(ct);
            }

            _log.Log(persistDiagnostics ? LogLevel.Warning : LogLevel.Debug,
                "Ingestion: {Code} from {Device} (mac {Mac}); key re-issued and delivered ({Mode}). " +
                "Location/quarantine: {Quarantined}{Throttled}",
                code, deviceId, normalizedMac,
                adminRecovery ? "admin refresh" : "automatic recovery",
                device.ApiKeyApprovedAt is null,
                persistDiagnostics ? "" : " [diagnostics write throttled]");

            return new DeviceAuthResult
            {
                Allowed = true,
                Device = device,
                IssuedApiKey = issued,
                AwaitingApproval = device.ApiKeyApprovedAt is null,
                EnrollmentRequest = enroll
            };
        }

        if (!string.IsNullOrWhiteSpace(_options.SharedSecret))
        {
            if (string.IsNullOrWhiteSpace(apiKey) || !FixedTimeEquals(apiKey.Trim(), _options.SharedSecret))
            {
                _log.LogWarning("Ingestion rejected: bad shared secret for {Device}", deviceId);
                return DeviceAuthResult.Deny("invalid_api_key");
            }

            return DeviceAuthResult.Allow(device);
        }

        // ---- device has no key yet -------------------------------------------------
        var request = await _db.DeviceEnrollmentRequests
            .FirstOrDefaultAsync(r => r.DeviceId == deviceId, ct);

        // A rejected/revoked device must not silently fall back to the legacy keyless path.
        if (request is not null && request.Status == EnrollmentStatus.Rejected)
        {
            _log.LogWarning("Ingestion rejected: enrolment for {Device} was rejected by an admin", deviceId);
            return DeviceAuthResult.Deny("enrollment_rejected");
        }

        // Only a device that has never held a key may use the DeviceId-only legacy path.
        bool neverProvisioned = device.ApiKeyIssuedAt is null && request is null;

        if (EnrollmentWindowOpen())
        {
            var normalizedMac = NormalizeMac(mac);

            // Older firmware cannot store a key and therefore sends no MAC. Keep it
            // reporting during the rollout, but make it visible in the log and in the
            // device list (HasApiKey=false) so the window can be closed when it is gone.
            if (normalizedMac.Length == 0)
            {
                if (!neverProvisioned)
                {
                    _log.LogWarning(
                        "Ingestion rejected: {Device} has no key and sent no mac; it must re-enrol", deviceId);
                    return DeviceAuthResult.Deny("enrollment_required");
                }

                _log.LogWarning(
                    "Ingestion: keyless legacy publish from {Device} (no mac in payload) — " +
                    "accepted only while AutoProvisionKeys is on", deviceId);
                return new DeviceAuthResult { Allowed = true, Device = device, LegacyKeyless = true };
            }

            // First contact: issue the key now (no typing on site) but mark it pending.
            var issued = DeriveDeviceKey(deviceId);
            device.ApiKeyHash = HashKey(issued);
            device.ApiKeyIssuedAt = DateTime.UtcNow;
            device.ApiKeyApprovedAt = null;
            device.ApiKeyDeliveredAt = DateTime.UtcNow;
            device.ApiKeyConfirmedAt = null;
            device.ApiKeyRefreshAt = null;
            device.ApiKeyLastError = null;

            var expectedMac = NormalizeMac(device.MacAddress);
            if (string.IsNullOrWhiteSpace(device.MacAddress))
                device.MacAddress = normalizedMac;

            var now = DateTime.UtcNow;
            if (request is null)
            {
                request = new DeviceEnrollmentRequest
                {
                    DeviceId = deviceId,
                    MacAddress = normalizedMac,
                    ExpectedMac = expectedMac.Length > 0 ? expectedMac : null,
                    MacMismatch = expectedMac.Length > 0 && expectedMac != normalizedMac,
                    RequestedAt = now,
                    LastSeenAt = now,
                    Status = EnrollmentStatus.Pending,
                    Reason = EnrollmentReason.FirstContact,
                    KeyIssuedAt = now,
                    KeyDeliveredAt = now
                };
                _db.DeviceEnrollmentRequests.Add(request);
            }
            else
            {
                request.RequestedAt = now;
                request.LastSeenAt = now;
                request.Status = EnrollmentStatus.Pending;
                request.Reason ??= EnrollmentReason.FirstContact;
                request.KeyIssuedAt = now;
                request.KeyDeliveredAt = now;
                request.KeyConfirmedAt = null;
                request.LastAuthError = null;
                if (expectedMac.Length > 0 && expectedMac != normalizedMac)
                {
                    request.MacMismatch = true;
                    request.LastMacSeen = normalizedMac;
                }
                else
                {
                    request.MacAddress = normalizedMac;
                }
            }

            await _db.SaveChangesAsync(ct);

            _log.LogWarning(
                "Ingestion: issued a PENDING device key to {Device} (mac {Mac}); awaiting SuperAdmin approval",
                deviceId, normalizedMac);

            return new DeviceAuthResult
            {
                Allowed = true,
                Device = device,
                IssuedApiKey = issued,
                AwaitingApproval = true,
                EnrollmentRequest = request
            };
        }

        if (_options.RequireDeviceAuth)
        {
            _log.LogWarning("Ingestion rejected: device {Device} has no provisioning key", deviceId);
            return DeviceAuthResult.Deny("device_not_provisioned");
        }

        return DeviceAuthResult.Allow(device);
    }

    private byte[] Hmac(string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_options.EnrollmentSecret!.Trim()));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return string.Empty;
        var sb = new StringBuilder(17);
        foreach (var c in mac.Trim().ToUpperInvariant())
        {
            if (c is >= '0' and <= '9' or >= 'A' and <= 'F' or ':')
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
