using System.Security.Claims;
using EnergyMonitor.Domain.Enums;

namespace EnergyMonitor.Services;

public interface ICurrentUserService
{
    Guid? UserId { get; }
    string Username { get; }

    /// <summary>Role code as stored in the Roles table (e.g. "Admin", "Technician").</summary>
    string RoleCode { get; }

    /// <summary>Legacy enum view of <see cref="RoleCode"/>; unknown custom codes map to Viewer.</summary>
    UserRole Role { get; }

    /// <summary>The single centre this account is attached to (null for global roles).</summary>
    Guid? CenterId { get; }

    /// <summary>Legacy multi-centre claim, kept until old rows are migrated to one centre.</summary>
    List<Guid> CenterIds { get; }
    Guid? RegionId { get; }

    bool IsSuperAdmin { get; }
    bool HasPermission(string permission);

    bool IsInRole(UserRole role);
    bool IsInAnyRole(params UserRole[] roles);

    /// <summary>
    /// Synchronous fast path: SuperAdmin always; a centre user only for its own centre.
    /// Anything that needs the database (region membership, device → centre) must use
    /// <see cref="ICenterAccess"/> instead.
    /// </summary>
    bool CanAccessCenter(Guid centerId);
}

public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _http;
    private readonly IRolePermissionProvider _permissions;

    public CurrentUserService(IHttpContextAccessor http, IRolePermissionProvider permissions)
    {
        _http = http;
        _permissions = permissions;
    }

    private ClaimsPrincipal? User => _http.HttpContext?.User;

    public Guid? UserId
    {
        get
        {
            var v = User?.FindFirstValue(ClaimTypes.NameIdentifier);
            return v is not null && Guid.TryParse(v, out var id) ? id : null;
        }
    }

    public string Username => User?.FindFirstValue(ClaimTypes.Name) ?? "";

    public string RoleCode => User?.FindFirstValue(ClaimTypes.Role) ?? "";

    public UserRole Role
    {
        get
        {
            var v = RoleCode;
            return Enum.TryParse<UserRole>(v, true, out var r) ? r : UserRole.Viewer;
        }
    }

    public Guid? CenterId
    {
        get
        {
            var v = User?.FindFirstValue("centerId");
            return v is not null && Guid.TryParse(v, out var id) ? id : null;
        }
    }

    public List<Guid> CenterIds
    {
        get
        {
            var v = User?.FindFirstValue("centerIds");
            if (string.IsNullOrEmpty(v)) return new List<Guid>();
            return v.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => Guid.TryParse(s.Trim(), out var id) ? id : (Guid?)null)
                    .Where(id => id.HasValue)
                    .Select(id => id!.Value)
                    .ToList();
        }
    }

    public Guid? RegionId
    {
        get
        {
            var v = User?.FindFirstValue("regionId");
            return v is not null && Guid.TryParse(v, out var id) ? id : null;
        }
    }

    public bool IsSuperAdmin => string.Equals(RoleCode, "SuperAdmin", StringComparison.OrdinalIgnoreCase);

    public bool HasPermission(string permission)
    {
        if (string.IsNullOrEmpty(permission)) return false;
        if (IsSuperAdmin) return true;
        return _permissions.GetPermissions(RoleCode).Contains(permission, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsInRole(UserRole role) => Role == role;
    public bool IsInAnyRole(params UserRole[] roles) => roles.Contains(Role);

    public bool CanAccessCenter(Guid centerId)
    {
        if (IsSuperAdmin) return true;
        if (CenterId.HasValue && CenterId.Value == centerId) return true;
        // Legacy multi-centre rows: still honoured until every account has been
        // migrated to a single centre.
        return CenterIds.Contains(centerId);
    }
}
