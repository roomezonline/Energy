namespace EnergyMonitor.Domain.Enums;

/// <summary>
/// Lifecycle of a server-requested firmware update for one meter.
///
///   Pending    → queued in .NET, the device has not asked for work yet
///   Delivered  → the command was included in a publish response at least once
///   Rebooting  → the device reported that the image was applied and is restarting
///   Succeeded  → the device came back and reported the target version
///   Failed     → the device reported an error, or it never answered in time
///   Cancelled  → an operator withdrew the request before it completed
/// </summary>
public enum FirmwareUpdateStatus
{
    Pending,
    Delivered,
    Rebooting,
    Succeeded,
    Failed,
    Cancelled
}
