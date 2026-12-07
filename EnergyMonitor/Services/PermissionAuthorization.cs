using Microsoft.AspNetCore.Authorization;

namespace EnergyMonitor.Services;

/// <summary>
/// A policy requirement that maps 1:1 to a code in
/// <see cref="EnergyMonitor.Domain.Security.PermissionCodes"/>.
/// </summary>
public sealed class PermissionRequirement : IAuthorizationRequirement
{
    public PermissionRequirement(string permission) => Permission = permission;
    public string Permission { get; }
}

public sealed class PermissionAuthorizationHandler : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User?.Identity?.IsAuthenticated != true)
            return Task.CompletedTask;

        var current = (context.Resource as HttpContext)?.RequestServices
            .GetService(typeof(ICurrentUserService)) as ICurrentUserService;

        if (current is not null && current.HasPermission(requirement.Permission))
            context.Succeed(requirement);

        return Task.CompletedTask;
    }
}
