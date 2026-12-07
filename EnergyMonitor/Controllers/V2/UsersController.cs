using System.ComponentModel.DataAnnotations;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Domain.Entities;
using EnergyMonitor.Domain.Enums;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Domain.Security;
using EnergyMonitor.Infrastructure.Data;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

/// <summary>
/// User administration. SuperAdmin manages everybody; a centre manager manages only the
/// accounts of its own centre, and only with roles ranked strictly below its own.
/// </summary>
[Authorize(Policy = PermissionCodes.UserManage)]
[ApiController]
[Route("api/v2/users")]
public class UsersController : ControllerBase
{
    private readonly IUserRepository _users;
    private readonly ICenterRepository _centers;
    private readonly AppDbContext _db;
    private readonly IUnitOfWork _uow;
    private readonly IPasswordHasher _hasher;
    private readonly ICurrentUserService _currentUser;
    private readonly ICenterAccess _access;

    public UsersController(
        IUserRepository users,
        ICenterRepository centers,
        AppDbContext db,
        IUnitOfWork uow,
        IPasswordHasher hasher,
        ICurrentUserService currentUser,
        ICenterAccess access)
    {
        _users = users;
        _centers = centers;
        _db = db;
        _uow = uow;
        _hasher = hasher;
        _currentUser = currentUser;
        _access = access;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var list = await _users.GetAllAsync(ct);
        var myRank = await MyRankAsync(ct);

        if (!_currentUser.IsSuperAdmin)
        {
            // Covers both the single-centre manager and a regional manager: the allowed set
            // is the same one every other endpoint uses, so user administration cannot
            // reach further than the account itself can.
            var allowed = await _access.AllowedCenterIdsAsync(ct);
            if (allowed is not null)
                list = list.Where(u => u.CenterId.HasValue && allowed.Contains(u.CenterId.Value)).ToList();
        }

        var roleRanks = await _db.Roles.AsNoTracking()
            .ToDictionaryAsync(r => r.Code, r => r.Rank, StringComparer.OrdinalIgnoreCase, ct);

        var result = list
            .Where(u => _currentUser.IsSuperAdmin || RankOf(u, roleRanks) < myRank)
            .OrderByDescending(u => RankOf(u, roleRanks))
            .ThenBy(u => u.Username)
            .Select(u => new UserListItem
            {
                Id = u.Id,
                Username = u.Username,
                FullName = u.FullName,
                Role = u.RoleCode ?? u.Role.ToString(),
                CenterId = u.CenterId,
                CenterIds = u.UserCenters?.Select(uc => uc.CenterId).ToList() ?? new List<Guid>(),
                RegionId = u.RegionId,
                IsActive = u.IsActive,
                LastLoginAt = u.LastLoginAt,
                CreatedAt = u.CreatedAt
            })
            .ToList();

        // Fill the display name in one extra query instead of N+1 in the client.
        var roleNames = await _db.Roles.AsNoTracking()
            .ToDictionaryAsync(r => r.Code, r => r.Name, StringComparer.OrdinalIgnoreCase, ct);
        foreach (var item in result)
            item.RoleName = roleNames.GetValueOrDefault(item.Role, item.Role);

        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var user = await _users.GetByIdAsync(id, ct);
        if (user is null) return NotFound();
        if (!await CanManageAsync(user, ct)) return Forbid();

        var role = await _db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Code == (user.RoleCode ?? user.Role.ToString()), ct);

        return Ok(new UserListItem
        {
            Id = user.Id,
            Username = user.Username,
            FullName = user.FullName,
            Role = role?.Code ?? user.Role.ToString(),
            RoleName = role?.Name ?? user.Role.ToString(),
            CenterId = user.CenterId,
            CenterIds = user.UserCenters?.Select(uc => uc.CenterId).ToList() ?? new List<Guid>(),
            RegionId = user.RegionId,
            IsActive = user.IsActive,
            LastLoginAt = user.LastLoginAt,
            CreatedAt = user.CreatedAt
        });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateUserRequest dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Username) || string.IsNullOrWhiteSpace(dto.Password))
            return BadRequest(new { error = "نام کاربری و رمز عبور الزامی است" });
        if (dto.Password.Length < 6)
            return BadRequest(new { error = "رمز عبور باید حداقل ۶ کاراکتر باشد" });
        if (await _users.AnyAsync(x => x.Username == dto.Username, ct))
            return Conflict(new { error = "نام کاربری تکراری است" });

        var (role, error) = await ResolveRoleAsync(dto.Role, ct);
        if (role is null) return BadRequest(new { error });

        var centerError = await ValidateCenterAsync(role, dto.CenterId, dto.CenterIds, ct);
        if (centerError is not null) return BadRequest(new { error = centerError });

        var centerId = role.IsCenterScoped ? EffectiveCenter(dto.CenterId, dto.CenterIds) : null;

        var user = new User
        {
            Username = dto.Username.Trim(),
            PasswordHash = _hasher.Hash(dto.Password),
            FullName = dto.FullName,
            Role = LegacyEnum(role.Code),
            RoleCode = role.Code,
            CenterId = centerId,
            IsActive = dto.IsActive
        };
        if (centerId.HasValue)
            user.UserCenters = new List<UserCenter> { new() { CenterId = centerId.Value } };

        _users.Add(user);
        await _uow.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { id = user.Id }, new { user.Id });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateUserRequest dto, CancellationToken ct)
    {
        var user = await _users.GetByIdAsync(id, ct);
        if (user is null) return NotFound();
        if (!await CanManageAsync(user, ct)) return Forbid();

        var dup = await _users.FirstOrDefaultAsync(x => x.Username == dto.Username && x.Id != id, ct);
        if (dup is not null)
            return Conflict(new { error = "نام کاربری تکراری است" });

        var (role, error) = await ResolveRoleAsync(dto.Role, ct);
        if (role is null) return BadRequest(new { error });

        var centerError = await ValidateCenterAsync(role, dto.CenterId, dto.CenterIds, ct);
        if (centerError is not null) return BadRequest(new { error = centerError });

        // A manager cannot demote itself below its own role or lock itself out.
        if (user.Id == _currentUser.UserId && !string.Equals(role.Code, _currentUser.RoleCode, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "نمی‌توانید نقش خودتان را تغییر دهید" });

        user.Username = dto.Username.Trim();
        user.FullName = dto.FullName;
        user.Role = LegacyEnum(role.Code);
        user.RoleCode = role.Code;
        user.CenterId = role.IsCenterScoped ? EffectiveCenter(dto.CenterId, dto.CenterIds) : null;
        user.IsActive = dto.IsActive;

        user.UserCenters.Clear();
        if (user.CenterId.HasValue)
            user.UserCenters.Add(new UserCenter { CenterId = user.CenterId.Value });

        if (!string.IsNullOrEmpty(dto.Password))
        {
            if (dto.Password.Length < 6)
                return BadRequest(new { error = "رمز عبور باید حداقل ۶ کاراکتر باشد" });
            user.PasswordHash = _hasher.Hash(dto.Password);
        }

        _users.Update(user);
        await _uow.SaveChangesAsync(ct);
        return Ok(new { user.Id });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var user = await _users.GetByIdAsync(id, ct);
        if (user is null) return NotFound();
        if (user.Id == _currentUser.UserId)
            return BadRequest(new { error = "حذف حساب خودتان مجاز نیست" });
        if (!await CanManageAsync(user, ct)) return Forbid();

        _users.Remove(user);
        await _uow.SaveChangesAsync(ct);
        return NoContent();
    }

    // ------------------------------------------------------------------
    //  Scope helpers
    // ------------------------------------------------------------------

    private async Task<bool> CanManageAsync(User target, CancellationToken ct)
    {
        var myRank = await MyRankAsync(ct);
        var roles = await _db.Roles.AsNoTracking()
            .ToDictionaryAsync(r => r.Code, r => r.Rank, StringComparer.OrdinalIgnoreCase, ct);
        if (RankOf(target, roles) >= myRank) return false;
        if (_currentUser.IsSuperAdmin) return true;
        if (!target.CenterId.HasValue) return false;
        return await _access.CanAccessCenterAsync(target.CenterId.Value, ct);
    }

    private async Task<(Role? role, string? error)> ResolveRoleAsync(string? roleCode, CancellationToken ct)
    {
        var code = (roleCode ?? "").Trim();
        var role = await _db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Code == code, ct);
        if (role is null) return (null, "نقش انتخابی وجود ندارد");
        if (string.Equals(role.Code, "SuperAdmin", StringComparison.OrdinalIgnoreCase) && !_currentUser.IsSuperAdmin)
            return (null, "ساخت یا تغییر سوپر ادمین فقط توسط سوپر ادمین مجاز است");

        var myRank = await MyRankAsync(ct);
        if (role.Rank >= myRank) return (null, "نمی‌توانید نقشی هم‌رده یا بالاتر از خودتان بدهید");
        return (role, null);
    }

    private async Task<string?> ValidateCenterAsync(Role role, Guid? centerId, List<Guid>? centerIds, CancellationToken ct)
    {
        if (!role.IsCenterScoped)
        {
            // Global roles (SuperAdmin / RegionalAdmin) are SuperAdmin-only and carry no centre.
            return _currentUser.IsSuperAdmin ? null : "این نقش فقط توسط سوپر ادمین قابل واگذاری است";
        }

        var effective = EffectiveCenter(centerId, centerIds);
        if (!effective.HasValue) return "برای این نقش انتخاب مرکز الزامی است";
        if (!await _centers.AnyAsync(x => x.Id == effective.Value, ct)) return "مرکز انتخابی یافت نشد";

        if (!_currentUser.IsSuperAdmin && !await _access.CanAccessCenterAsync(effective.Value, ct))
            return "فقط می‌توانید برای مراکز مجاز خودتان کاربر بسازید";
        return null;
    }

    private Guid? EffectiveCenter(Guid? centerId, List<Guid>? centerIds)
    {
        if (!_currentUser.IsSuperAdmin && _currentUser.CenterId.HasValue)
            return _currentUser.CenterId;          // force own centre for centre managers
        if (centerId.HasValue && centerId.Value != Guid.Empty) return centerId;
        var first = (centerIds ?? new List<Guid>()).FirstOrDefault(id => id != Guid.Empty);
        return first == Guid.Empty ? null : first;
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

    private static int RankOf(User u, IReadOnlyDictionary<string, int> ranks)
        => ranks.TryGetValue(u.RoleCode ?? u.Role.ToString(), out var r) ? r : 0;

    private static UserRole LegacyEnum(string code)
        => Enum.TryParse<UserRole>(code, true, out var value) ? value : UserRole.Viewer;
}

public class UserListItem
{
    public Guid Id { get; set; }
    public string Username { get; set; } = "";
    public string? FullName { get; set; }
    public string Role { get; set; } = "";
    public string? RoleName { get; set; }
    public Guid? CenterId { get; set; }
    public List<Guid> CenterIds { get; set; } = new();
    public Guid? RegionId { get; set; }
    public bool IsActive { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class CreateUserRequest
{
    [Required] public string Username { get; set; } = "";
    [Required] public string Password { get; set; } = "";
    public string? FullName { get; set; }
    /// <summary>Role code from the Roles table (kept as "Role" for API compatibility).</summary>
    [Required] public string Role { get; set; } = "Operator";
    public Guid? CenterId { get; set; }
    public List<Guid> CenterIds { get; set; } = new();
    public bool IsActive { get; set; } = true;
}

public class UpdateUserRequest
{
    [Required] public string Username { get; set; } = "";
    public string? Password { get; set; }
    public string? FullName { get; set; }
    [Required] public string Role { get; set; } = "Operator";
    public Guid? CenterId { get; set; }
    public List<Guid> CenterIds { get; set; } = new();
    public bool IsActive { get; set; } = true;
}
