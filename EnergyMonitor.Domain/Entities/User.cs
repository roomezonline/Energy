using EnergyMonitor.Domain.Enums;

namespace EnergyMonitor.Domain.Entities;

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string? FullName { get; set; }

    /// <summary>Legacy column, kept in sync with <see cref="RoleCode"/> for old code paths.</summary>
    public UserRole Role { get; set; } = UserRole.Operator;

    /// <summary>
    /// Role code from the <see cref="Role"/> table (the real authorisation source).
    /// Null only for rows that predate the roles table and have not been migrated yet.
    /// </summary>
    public string? RoleCode { get; set; }
    public Role? RoleDefinition { get; set; }

    public Guid? CenterId { get; set; }
    public Center? Center { get; set; }
    public ICollection<UserCenter> UserCenters { get; set; } = new List<UserCenter>();
    public Guid? RegionId { get; set; }
    public Region? Region { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
