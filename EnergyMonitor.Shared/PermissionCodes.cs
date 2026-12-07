namespace EnergyMonitor.Domain.Security;

/// <summary>
/// Permission codes, shared by the server (which enforces them) and the Blazor client
/// (which decides what to render). They live in the Shared assembly on purpose so the two
/// sides can never drift apart, while the rich catalogue stays on the server.
/// </summary>
public static class PermissionCodes
{
    // --- overview ---------------------------------------------------------
    public const string DashboardView = "dashboard.view";

    // --- devices ----------------------------------------------------------
    public const string DeviceView = "device.view";
    public const string DeviceManage = "device.manage";        // create / edit / delete
    public const string DeviceKeyIssue = "device.key.issue";   // provisioning keys

    // --- base information -------------------------------------------------
    public const string BoardTypeManage = "board.manage";      // define board types (SuperAdmin)

    // --- device configuration --------------------------------------------
    public const string ConfigView = "config.view";
    public const string ConfigEdit = "config.edit";
    public const string CalibrationView = "calibration.view";
    public const string CalibrationEdit = "calibration.edit";
    public const string GroupManage = "group.manage";

    // --- firmware ---------------------------------------------------------
    public const string FirmwareView = "firmware.view";        // versions, fleet state, history
    public const string FirmwareDeploy = "firmware.deploy";    // push an update to a meter
    public const string FirmwareManage = "firmware.manage";    // upload / activate release binaries

    // --- monitoring -------------------------------------------------------
    public const string MonitorView = "monitor.view";
    public const string AlarmView = "alarm.view";
    public const string AlarmResolve = "alarm.resolve";
    public const string ReportView = "report.view";
    public const string LimitView = "limit.view";
    public const string LimitManage = "limit.manage";

    // --- billing ----------------------------------------------------------
    public const string BillingView = "billing.view";
    public const string BillingManage = "billing.manage";

    // --- administration ---------------------------------------------------
    public const string UserManage = "user.manage";
    public const string RoleManage = "role.manage";
    public const string CenterManage = "center.manage";
    public const string EnrollmentApprove = "enrollment.approve";
    public const string ContentManage = "content.manage";
}
