namespace EnergyMonitor.Data;

/// <summary>
/// A device's first-contact enrolment, kept as an audit record of exactly what the server
/// saw before a SuperAdmin approved its key.
///
/// The device key itself is issued automatically on first contact (so installation needs
/// no typing), but it is <b>not</b> trusted for billing until a human approves it here.
/// While pending, the device's publishes are answered normally but no snapshot, consumption
/// row or alarm is written; only the sample below is refreshed, so the reviewer can judge
/// whether the meter is real and wired correctly.
/// </summary>
public class DeviceEnrollmentRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string DeviceId { get; set; } = string.Empty;

    /// <summary>MAC the device presented. Must match the label on the meter.</summary>
    public string? MacAddress { get; set; }

    /// <summary>MAC already registered for this device (admin-entered), if any.</summary>
    public string? ExpectedMac { get; set; }

    /// <summary>Different MAC presented while a mismatch is already flagged.</summary>
    public string? LastMacSeen { get; set; }

    /// <summary>True when the presented MAC contradicts the registered one — a red flag.</summary>
    public bool MacMismatch { get; set; }

    public string? RequestedIp { get; set; }
    public string? LastIp { get; set; }

    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    /// <summary>How many publishes arrived while pending (a live device keeps this rising).</summary>
    public int PublishCount { get; set; }

    // Latest diagnostic sample (never used for billing or reporting).
    public double? VoltageA { get; set; }
    public double? CurrentA { get; set; }
    public double? PowerA { get; set; }
    public double? VoltageB { get; set; }
    public double? CurrentB { get; set; }
    public double? PowerB { get; set; }
    public double? VoltageC { get; set; }
    public double? CurrentC { get; set; }
    public double? PowerC { get; set; }
    public double? Frequency { get; set; }
    public double? Temperature { get; set; }
    public double? TotalPower { get; set; }

    /// <summary>Pending | Approved | Rejected.</summary>
    public string Status { get; set; } = EnrollmentStatus.Pending;

    public DateTime? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }
    public string? ReviewNote { get; set; }

    // ---- Key handshake trace --------------------------------------------------
    // These timestamps are what the panel shows as the exchange between the meter and
    // the server: the key was issued, it reached the device, and the device proved it
    // holds the key by publishing with it.

    /// <summary>FirstContact | KeyLost | InvalidKey | KeyRecovered | AdminRefresh.</summary>
    public string? Reason { get; set; }

    /// <summary>Last auth failure code this request was opened/refreshed for.</summary>
    public string? LastAuthError { get; set; }

    public DateTime? KeyIssuedAt { get; set; }
    public DateTime? KeyDeliveredAt { get; set; }
    public DateTime? KeyConfirmedAt { get; set; }
}

public static class EnrollmentStatus
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

public static class EnrollmentReason
{
    public const string FirstContact = "FirstContact";
    public const string KeyLost = "KeyLost";
    public const string InvalidKey = "InvalidKey";
    public const string KeyRecovered = "KeyRecovered";
    public const string AdminRefresh = "AdminRefresh";
}
