using System.Collections.Concurrent;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Infrastructure.Data;

namespace EnergyMonitor.Services;

/// <summary>
/// Resolves the permission set of a role code.
///
/// Permissions are read from the database (a role is a row, not an enum), but a request
/// must not pay a query per endpoint, so results are cached per code. The cache carries
/// the current <see cref="Version"/>; bumping it in <see cref="Invalidate"/> makes the
/// next request reload, which is how "edit a role" takes effect immediately instead of
/// waiting for every user to sign in again.
/// </summary>
public interface IRolePermissionProvider
{
    IReadOnlyCollection<string> GetPermissions(string? roleCode);
    void Invalidate();
}

public class RolePermissionProvider : IRolePermissionProvider
{
    private sealed record Entry(long Version, HashSet<string> Permissions);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static long _version = 1;

    private readonly AppDbContext _db;

    public RolePermissionProvider(AppDbContext db) => _db = db;

    public static long Version => Interlocked.Read(ref _version);

    public void Invalidate() => Interlocked.Increment(ref _version);

    public IReadOnlyCollection<string> GetPermissions(string? roleCode)
    {
        if (string.IsNullOrWhiteSpace(roleCode)) return Array.Empty<string>();

        // SuperAdmin is the owner of the permission table itself; it cannot lock itself out.
        if (string.Equals(roleCode, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return PermissionCatalog.AllCodes;

        var v = Version;
        if (Cache.TryGetValue(roleCode, out var hit) && hit.Version == v)
            return hit.Permissions;

        HashSet<string> set;
        try
        {
            set = _db.RolePermissions
                .Where(p => p.Role != null && p.Role.Code == roleCode)
                .Select(p => p.Permission)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // A database hiccup must never grant access.
            return Array.Empty<string>();
        }

        Cache[roleCode] = new Entry(v, set);
        return set;
    }
}
