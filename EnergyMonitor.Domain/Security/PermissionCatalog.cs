namespace EnergyMonitor.Domain.Security;

public sealed record PermissionInfo(string Code, string Group, string Title);

public sealed record DefaultRole(
    string Code,
    string Name,
    string Description,
    int Rank,
    bool IsCenterScoped,
    string[] Permissions);

/// <summary>
/// Catalogue + the six built-in roles. The built-in rows are inserted once on
/// startup; afterwards the database is the source of truth and a SuperAdmin may
/// change any of them (except the SuperAdmin role, which always keeps everything).
/// </summary>
public static class PermissionCatalog
{
    public static readonly IReadOnlyList<PermissionInfo> All = new List<PermissionInfo>
    {
        new(PermissionCodes.DashboardView, "نمای کلی", "مشاهده داشبورد"),

        new(PermissionCodes.DeviceView,   "دستگاه‌ها", "مشاهده دستگاه‌ها"),
        new(PermissionCodes.DeviceManage, "دستگاه‌ها", "افزودن/ویرایش/حذف دستگاه"),
        new(PermissionCodes.DeviceKeyIssue, "دستگاه‌ها", "صدور و چرخش کلید دستگاه"),
        new(PermissionCodes.BoardTypeManage, "اطلاعات پایه", "تعریف و مدیریت انواع برد"),

        new(PermissionCodes.ConfigView,       "پیکربندی", "مشاهده تنظیمات دستگاه"),
        new(PermissionCodes.ConfigEdit,       "پیکربندی", "ویرایش تنظیمات دستگاه"),
        new(PermissionCodes.CalibrationView,  "پیکربندی", "مشاهده کالیبراسیون"),
        new(PermissionCodes.CalibrationEdit,  "پیکربندی", "ویرایش کالیبراسیون"),
        new(PermissionCodes.GroupManage,      "پیکربندی", "مدیریت گروه‌های دستگاه"),

        new(PermissionCodes.FirmwareView,   "فریمور", "مشاهده نسخه و تاریخچه به‌روزرسانی"),
        new(PermissionCodes.FirmwareDeploy, "فریمور", "ارسال به‌روزرسانی به دستگاه"),
        new(PermissionCodes.FirmwareManage, "فریمور", "بارگذاری و فعال‌سازی نسخه فریمور"),

        new(PermissionCodes.MonitorView,  "پایش", "مشاهده پایش لحظه‌ای"),
        new(PermissionCodes.AlarmView,    "پایش", "مشاهده آلارم‌ها"),
        new(PermissionCodes.AlarmResolve, "پایش", "بستن آلارم"),
        new(PermissionCodes.ReportView,   "پایش", "گزارش‌ها"),
        new(PermissionCodes.LimitView,    "پایش", "مشاهده محدودیت مصرف"),
        new(PermissionCodes.LimitManage,  "پایش", "تعریف محدودیت مصرف"),

        new(PermissionCodes.BillingView,   "صورتحساب", "مشاهده صورتحساب"),
        new(PermissionCodes.BillingManage, "صورتحساب", "صدور و مدیریت صورتحساب"),

        new(PermissionCodes.UserManage,        "مدیریت", "مدیریت کاربران"),
        new(PermissionCodes.RoleManage,        "مدیریت", "تعریف نقش و مجوز"),
        new(PermissionCodes.CenterManage,      "مدیریت", "مدیریت مراکز"),
        new(PermissionCodes.EnrollmentApprove, "مدیریت", "تأیید ثبت‌نام دستگاه"),
        new(PermissionCodes.ContentManage,     "مدیریت", "مدیریت محتوا (اخبار/اسلایدر)")
    };

    public static readonly string[] AllCodes = All.Select(p => p.Code).ToArray();

    public static bool IsKnown(string code) => All.Any(p => p.Code == code);

    /// <summary>Codes every role that can sign in must have, otherwise it lands on a blank page.</summary>
    public static readonly string[] BaseCodes =
    {
        PermissionCodes.DashboardView,
        PermissionCodes.DeviceView,
        PermissionCodes.AlarmView
    };

    public static readonly IReadOnlyList<DefaultRole> DefaultRoles = new List<DefaultRole>
    {
        new("SuperAdmin", "سوپر ادمین", "دسترسی کامل به همه مراکز و تنظیمات سامانه", 100, false, AllCodes),

        new("RegionalAdmin", "مدیر منطقه", "مدیریت همه مراکز یک منطقه", 80, false, new[]
        {
            PermissionCodes.DashboardView,
            PermissionCodes.DeviceView, PermissionCodes.DeviceManage, PermissionCodes.DeviceKeyIssue,
            PermissionCodes.ConfigView, PermissionCodes.ConfigEdit,
            PermissionCodes.CalibrationView, PermissionCodes.CalibrationEdit, PermissionCodes.GroupManage,
            PermissionCodes.FirmwareView, PermissionCodes.FirmwareDeploy, PermissionCodes.FirmwareManage,
            PermissionCodes.MonitorView, PermissionCodes.AlarmView, PermissionCodes.AlarmResolve,
            PermissionCodes.ReportView, PermissionCodes.LimitView, PermissionCodes.LimitManage,
            PermissionCodes.BillingView, PermissionCodes.BillingManage,
            PermissionCodes.UserManage, PermissionCodes.CenterManage, PermissionCodes.EnrollmentApprove
        }),

        new("Admin", "مدیر مرکز", "مدیریت کامل یک مرکز: دستگاه‌ها، کاربران و گزارش‌های همان مرکز", 60, true, new[]
        {
            PermissionCodes.DashboardView,
            PermissionCodes.DeviceView, PermissionCodes.DeviceManage, PermissionCodes.DeviceKeyIssue,
            PermissionCodes.ConfigView, PermissionCodes.ConfigEdit,
            PermissionCodes.CalibrationView, PermissionCodes.CalibrationEdit, PermissionCodes.GroupManage,
            PermissionCodes.FirmwareView, PermissionCodes.FirmwareDeploy,
            PermissionCodes.MonitorView, PermissionCodes.AlarmView, PermissionCodes.AlarmResolve,
            PermissionCodes.ReportView, PermissionCodes.LimitView, PermissionCodes.LimitManage,
            PermissionCodes.BillingView,
            PermissionCodes.UserManage
        }),

        new("BillingOperator", "کارشناس صورتحساب", "صدور و پیگیری صورتحساب مرکز", 40, true, new[]
        {
            PermissionCodes.DashboardView, PermissionCodes.DeviceView,
            PermissionCodes.MonitorView, PermissionCodes.ReportView,
            PermissionCodes.BillingView, PermissionCodes.BillingManage
        }),

        new("Operator", "اپراتور", "پایش روزانه و بستن آلارم‌های مرکز", 30, true, new[]
        {
            PermissionCodes.DashboardView, PermissionCodes.DeviceView,
            PermissionCodes.ConfigView, PermissionCodes.CalibrationView,
            PermissionCodes.FirmwareView,
            PermissionCodes.MonitorView, PermissionCodes.AlarmView, PermissionCodes.AlarmResolve,
            PermissionCodes.ReportView, PermissionCodes.LimitView
        }),

        new("Viewer", "بازدیدکننده", "فقط مشاهده؛ بدون هیچ تغییری", 10, true, new[]
        {
            PermissionCodes.DashboardView, PermissionCodes.DeviceView,
            PermissionCodes.MonitorView, PermissionCodes.AlarmView, PermissionCodes.ReportView
        })
    };
}
