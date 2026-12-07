using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Infrastructure.Data;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// Role &amp; permission administration. A role is a row here, so a SuperAdmin can define
/// a new role and choose its permissions without a redeploy (see /roles in the UI).
/// </summary>
[ApiController]
[Route("api/v2/roles")]
public class RolesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IRolePermissionProvider _permissions;

    public RolesController(AppDbContext db, ICurrentUserService currentUser, IRolePermissionProvider permissions)
    {
        _db = db;
        _currentUser = currentUser;
        _permissions = permissions;
    }

    [Authorize(Policy = PermissionCodes.RoleManage)]
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var roles = await _db.Roles
            .AsNoTracking()
            .Include(r => r.Permissions)
            .OrderByDescending(r => r.Rank)
            .ThenBy(r => r.Name)
            .ToListAsync(ct);

        var counts = await _db.Users
            .Where(u => u.RoleCode != null && u.RoleCode != "")
            .GroupBy(u => u.RoleCode!)
            .Select(g => new { Code = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Code, x => x.Count, StringComparer.OrdinalIgnoreCase, ct);

        return Ok(roles.Select(r => new
        {
            r.Id,
            r.Code,
            r.Name,
            r.Description,
            r.Rank,
            r.IsSystem,
            r.IsCenterScoped,
            Permissions = r.Permissions.Select(p => p.Permission).OrderBy(p => p).ToList(),
            UserCount = counts.GetValueOrDefault(r.Code, 0)
        }));
    }

    [Authorize(Policy = PermissionCodes.RoleManage)]
    [HttpGet("catalog")]
    public IActionResult GetCatalog() => Ok(new
    {
        groups = PermissionCatalog.All
            .GroupBy(p => p.Group)
            .Select(g => new
            {
                group = g.Key,
                items = g.Select(p => new { code = p.Code, title = p.Title })
            })
    });

    /// <summary>
    /// Roles the caller may hand to somebody else. Deliberately rank-limited: an account
    /// can never create a peer or a superior, which is what stops a centre manager from
    /// minting a second SuperAdmin for itself.
    /// </summary>
    [Authorize(Policy = PermissionCodes.UserManage)]
    [HttpGet("assignable")]
    public async Task<IActionResult> GetAssignable(CancellationToken ct)
    {
        var myRank = await MyRankAsync(ct);
        var roles = await _db.Roles.AsNoTracking()
            .Where(r => r.Rank < myRank)
            .OrderByDescending(r => r.Rank)
            .Select(r => new { r.Id, r.Code, r.Name, r.Rank, r.IsCenterScoped })
            .ToListAsync(ct);
        return Ok(roles);
    }

    [Authorize(Policy = PermissionCodes.RoleManage)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] RoleRequest dto, CancellationToken ct)
    {
        var code = (dto.Code ?? "").Trim();
        if (code.Length is < 2 or > 64)
            return BadRequest(new { error = "کد نقش باید بین ۲ تا ۶۴ کاراکتر باشد" });
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Za-z][A-Za-z0-9_]*$"))
            return BadRequest(new { error = "کد نقش فقط حروف انگلیسی، عدد و _ و با حرف شروع شود" });
        if (string.IsNullOrWhiteSpace(dto.Name))
            return BadRequest(new { error = "نام نقش الزامی است" });
        if (await _db.Roles.AnyAsync(r => r.Code == code, ct))
            return Conflict(new { error = "نقشی با این کد از قبل وجود دارد" });

        var myRank = await MyRankAsync(ct);
        var rank = Math.Clamp(dto.Rank <= 0 ? myRank - 1 : dto.Rank, 1, myRank - 1);
        if (rank >= myRank)
            return Forbid();

        var role = new Role
        {
            Code = code,
            Name = dto.Name.Trim(),
            Description = dto.Description,
            Rank = rank,
            IsSystem = false,
            IsCenterScoped = dto.IsCenterScoped
        };
        foreach (var p in Clean(dto.Permissions)) role.Permissions.Add(new RolePermission { Permission = p });

        _db.Roles.Add(role);
        await _db.SaveChangesAsync(ct);
        _permissions.Invalidate();
        return Ok(new { role.Id, role.Code });
    }

    [Authorize(Policy = PermissionCodes.RoleManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] RoleRequest dto, CancellationToken ct)
    {
        var role = await _db.Roles.Include(r => r.Permissions).FirstOrDefaultAsync(r => r.Id == id, ct);
        if (role is null) return NotFound();
        if (string.Equals(role.Code, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "نقش سوپر ادمین قابل تغییر نیست" });

        var myRank = await MyRankAsync(ct);
        if (role.Rank >= myRank) return Forbid();

        if (!string.IsNullOrWhiteSpace(dto.Name)) role.Name = dto.Name.Trim();
        role.Description = dto.Description;
        if (dto.Rank > 0 && dto.Rank < myRank) role.Rank = dto.Rank;
        role.IsCenterScoped = dto.IsCenterScoped;
        role.UpdatedAt = DateTime.UtcNow;

        // Replace the permission set wholesale: the client always posts the full matrix,
        // so a diff here would only add bugs.
        var desired = Clean(dto.Permissions).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in role.Permissions.ToList())
        {
            if (!desired.Contains(existing.Permission))
                role.Permissions.Remove(existing);
        }
        var current = role.Permissions.Select(p => p.Permission).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in desired.Where(p => !current.Contains(p)))
            role.Permissions.Add(new RolePermission { RoleId = role.Id, Permission = p });

        await _db.SaveChangesAsync(ct);
        _permissions.Invalidate();
        return Ok(new { role.Id });
    }

    [Authorize(Policy = PermissionCodes.RoleManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var role = await _db.Roles.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (role is null) return NotFound();
        if (role.IsSystem) return BadRequest(new { error = "نقش سیستمی قابل حذف نیست" });

        var inUse = await _db.Users.CountAsync(u => u.RoleCode == role.Code, ct);
        if (inUse > 0)
            return BadRequest(new { error = $"این نقش برای {inUse} کاربر استفاده می‌شود و قابل حذف نیست" });

        _db.Roles.Remove(role);
        await _db.SaveChangesAsync(ct);
        _permissions.Invalidate();
        return NoContent();
    }

    private async Task<int> MyRankAsync(CancellationToken ct)
    {
        if (_currentUser.IsSuperAdmin) return int.MaxValue;
        var code = _currentUser.RoleCode;
        var rank = await _db.Roles.AsNoTracking()
            .Where(r => r.Code == code)
            .Select(r => (int?)r.Rank)
            .FirstOrDefaultAsync(ct);
        return rank ?? 0;
    }

    private static IEnumerable<string> Clean(IEnumerable<string>? codes) =>
        (codes ?? Enumerable.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c) && PermissionCatalog.IsKnown(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);
}

public class RoleRequest
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public int Rank { get; set; }
    public bool IsCenterScoped { get; set; } = true;
    public List<string> Permissions { get; set; } = new();
}
