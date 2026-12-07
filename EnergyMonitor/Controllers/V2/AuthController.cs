using System.Security.Claims;
using EnergyMonitor.Application.Interfaces;
using EnergyMonitor.Domain.Interfaces;
using EnergyMonitor.Infrastructure.Data;
using EnergyMonitor.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EnergyMonitor.Controllers.V2;

[ApiController]
[Route("api/v2/auth")]
public class AuthController : ControllerBase
{
    private readonly IAuthenticationService _auth;
    private readonly ITokenGenerator _tokenGen;
    private readonly IUserRepository _users;
    private readonly AppDbContext _db;
    private readonly IRolePermissionProvider _permissions;

    public AuthController(
        IAuthenticationService auth,
        ITokenGenerator tokenGen,
        IUserRepository users,
        AppDbContext db,
        IRolePermissionProvider permissions)
    {
        _auth = auth;
        _tokenGen = tokenGen;
        _users = users;
        _db = db;
        _permissions = permissions;
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var result = await _auth.LoginAsync(request.Username, request.Password, ct);
        if (!result.Success)
            return Unauthorized(new { error = result.Error ?? "نام کاربری یا رمز عبور اشتباه است" });

        var roleCode = result.Role ?? "";
        var roleName = await _db.Roles.AsNoTracking()
            .Where(r => r.Code == roleCode)
            .Select(r => r.Name)
            .FirstOrDefaultAsync(ct);

        return Ok(new LoginResponse
        {
            Token = result.Token!,
            UserId = result.UserId!.Value,
            Username = result.Username!,
            FullName = result.FullName ?? "",
            Role = roleCode,
            RoleName = roleName ?? roleCode,
            CenterId = result.CenterId,
            CenterIds = result.CenterIds,
            Permissions = _permissions.GetPermissions(roleCode).OrderBy(p => p).ToList()
        });
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Unauthorized();

        var user = await _users.GetByIdAsync(Guid.Parse(userId), ct);
        if (user is null) return NotFound(new { error = "کاربر یافت نشد" });

        var centerIds = user.UserCenters?.Select(uc => uc.CenterId).ToList() ?? new List<Guid>();
        if (user.CenterId.HasValue && !centerIds.Contains(user.CenterId.Value))
            centerIds.Insert(0, user.CenterId.Value);

        var roleCode = user.RoleCode ?? user.Role.ToString();
        var roleName = await _db.Roles.AsNoTracking()
            .Where(r => r.Code == roleCode)
            .Select(r => r.Name)
            .FirstOrDefaultAsync(ct);

        return Ok(new
        {
            user.Id,
            user.Username,
            user.FullName,
            Role = roleCode,
            RoleName = roleName ?? roleCode,
            user.CenterId,
            CenterIds = centerIds,
            Permissions = _permissions.GetPermissions(roleCode).OrderBy(p => p).ToList(),
            user.IsActive,
            user.LastLoginAt
        });
    }
}

public class LoginRequest
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public class LoginResponse
{
    public string Token { get; set; } = "";
    public Guid UserId { get; set; }
    public string Username { get; set; } = "";
    public string FullName { get; set; } = "";
    public string Role { get; set; } = "";
    public string RoleName { get; set; } = "";
    public Guid? CenterId { get; set; }
    public List<Guid> CenterIds { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
}
