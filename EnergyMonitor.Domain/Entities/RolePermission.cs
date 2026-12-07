namespace EnergyMonitor.Domain.Entities;

/// <summary>One granted permission code (see <see cref="Security.PermissionCodes"/>) for a role.</summary>
public class RolePermission
{
    public Guid RoleId { get; set; }
    public Role Role { get; set; } = null!;

    public string Permission { get; set; } = string.Empty;
}
