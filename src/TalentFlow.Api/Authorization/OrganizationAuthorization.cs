using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Authorization;

public sealed class OrganizationMemberRequirement : IAuthorizationRequirement;
public sealed class OrganizationAdminRequirement : IAuthorizationRequirement;

public sealed class OrganizationMemberHandler(ApplicationDbContext db, ICurrentTenant tenant)
    : AuthorizationHandler<OrganizationMemberRequirement, Guid>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, OrganizationMemberRequirement requirement, Guid routeOrgId)
    {
        if (tenant.OrganizationId != routeOrgId || !TryUserId(context.User, out var userId)) return;
        if (!await db.Organizations.AnyAsync(o => o.Id == routeOrgId && o.IsActive)) return;
        if (await db.Memberships.AnyAsync(m => m.OrganizationId == routeOrgId && m.UserId == userId && m.RemovedAt == null))
            context.Succeed(requirement);
    }

    internal static bool TryUserId(ClaimsPrincipal principal, out Guid userId) =>
        Guid.TryParse(principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

public sealed class OrganizationAdminHandler(ApplicationDbContext db, ICurrentTenant tenant)
    : AuthorizationHandler<OrganizationAdminRequirement, Guid>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, OrganizationAdminRequirement requirement, Guid routeOrgId)
    {
        if (tenant.OrganizationId != routeOrgId || !OrganizationMemberHandler.TryUserId(context.User, out var userId)) return;
        if (!await db.Organizations.AnyAsync(o => o.Id == routeOrgId && o.IsActive)) return;
        if (await db.Memberships.AnyAsync(m => m.OrganizationId == routeOrgId && m.UserId == userId &&
                m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin))
            context.Succeed(requirement);
    }
}
