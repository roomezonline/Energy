using EnergyMonitor.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Services;

/// <summary>
/// Database-backed answer to "which centres may this account touch?".
///
/// Every list endpoint and every per-device endpoint must go through here instead of
/// trusting a centreId supplied by the caller. SuperAdmin gets <c>null</c> (= no filter);
/// everybody else gets an explicit list, so a bug can only ever return *less* data, never
/// another centre's data.
/// </summary>
public interface ICenterAccess
{
    /// <summary>null means "all centres" (SuperAdmin only).</summary>
    Task<List<Guid>?> AllowedCenterIdsAsync(CancellationToken ct = default);

    Task<bool> CanAccessCenterAsync(Guid centerId, CancellationToken ct = default);

    Task<Guid?> GetDeviceCenterAsync(string deviceId, CancellationToken ct = default);

    Task<bool> CanAccessDeviceAsync(string deviceId, CancellationToken ct = default);
}

public class CenterAccess : ICenterAccess
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _user;

    public CenterAccess(AppDbContext db, ICurrentUserService user)
    {
        _db = db;
        _user = user;
    }

    public async Task<List<Guid>?> AllowedCenterIdsAsync(CancellationToken ct = default)
    {
        if (_user.IsSuperAdmin) return null;

        var regionId = _user.RegionId;
        if (string.Equals(_user.RoleCode, "RegionalAdmin", StringComparison.OrdinalIgnoreCase))
        {
            if (!regionId.HasValue) return new List<Guid>();
            return await _db.Centers
                .Where(c => c.City != null && c.City.Province != null && c.City.Province.RegionId == regionId.Value)
                .Select(c => c.Id)
                .ToListAsync(ct);
        }

        var ids = new HashSet<Guid>();
        if (_user.CenterId.HasValue) ids.Add(_user.CenterId.Value);
        foreach (var id in _user.CenterIds) ids.Add(id);
        if (ids.Count > 0) return ids.ToList();

        // A global (non-centre-scoped) role sees every centre. Only a SuperAdmin can assign
        // such a role (enforced in UsersController), so a centre manager cannot escalate to
        // it. An unknown or centre-scoped role with no centre fails closed.
        var isCenterScoped = await _db.Roles
            .AsNoTracking()
            .Where(r => r.Code == _user.RoleCode)
            .Select(r => (bool?)r.IsCenterScoped)
            .FirstOrDefaultAsync(ct);
        return isCenterScoped == false ? null : new List<Guid>();
    }

    public async Task<bool> CanAccessCenterAsync(Guid centerId, CancellationToken ct = default)
    {
        if (_user.IsSuperAdmin) return true;
        var allowed = await AllowedCenterIdsAsync(ct);
        return allowed is null || allowed.Contains(centerId);
    }

    public async Task<Guid?> GetDeviceCenterAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        return await _db.Devices
            .AsNoTracking()
            .Where(d => d.DeviceId == deviceId)
            .Select(d => (Guid?)d.CenterId)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<bool> CanAccessDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        if (_user.IsSuperAdmin) return true;
        var centerId = await GetDeviceCenterAsync(deviceId, ct);
        return centerId.HasValue && await CanAccessCenterAsync(centerId.Value, ct);
    }
}
