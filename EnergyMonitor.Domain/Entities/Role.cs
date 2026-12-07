namespace EnergyMonitor.Domain.Entities;

/// <summary>
/// A named set of permissions. Built-in roles are seeded on startup with their
/// <see cref="Code"/> equal to the legacy <see cref="Enums.UserRole"/> names, so old
/// tokens and old rows keep working; a SuperAdmin may add further roles at runtime.
/// </summary>
public class Role
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Stable machine name (also written into the JWT role claim).</summary>
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Authority level. A user may only manage users strictly below their own rank.</summary>
    public int Rank { get; set; }

    /// <summary>Built-in roles cannot be deleted or renamed.</summary>
    public bool IsSystem { get; set; }

    /// <summary>A centre-scoped role must be attached to exactly one centre.</summary>
    public bool IsCenterScoped { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    public ICollection<RolePermission> Permissions { get; set; } = new List<RolePermission>();
}
