using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Authorization;

/// <summary>
/// Declarative organization policy for routes shaped /api/organizations/{orgId}/...: usable as [Authorize(Policy = ...)].
/// The organization id comes from the ROUTE and must equal the tenant resolved by the tenant middleware (X-Organization-Id),
/// the organization must be active and the caller an active member (or an OrganizationAdmin). Fails closed.
/// </summary>
public sealed class OrganizationRouteRequirement(bool adminOnly) : IAuthorizationRequirement
{
    public bool AdminOnly { get; } = adminOnly;
}

public sealed class OrganizationRouteHandler(ApplicationDbContext db, ICurrentTenant tenant)
    : AuthorizationHandler<OrganizationRouteRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, OrganizationRouteRequirement requirement)
    {
        if (context.Resource is not HttpContext http) return;
        if (!Guid.TryParse(http.GetRouteValue("orgId")?.ToString(), out var orgId)) return;
        if (tenant.OrganizationId != orgId || !OrganizationMemberHandler.TryUserId(context.User, out var userId)) return;
        var ct = http.RequestAborted;
        if (!await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)) return;
        var isMember = requirement.AdminOnly
            ? await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == userId && m.RemovedAt == null
                && m.Role == OrganizationRole.OrganizationAdmin, ct)
            : await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == userId && m.RemovedAt == null, ct);
        if (isMember) context.Succeed(requirement);
    }
}

/// <summary>
/// Maps a denied organization policy to a uniform 404 (no existence or role oracle), keeping 401 for unauthenticated callers.
/// </summary>
public sealed class OrganizationNotFoundResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden && policy.Requirements.OfType<OrganizationRouteRequirement>().Any())
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            var problems = context.RequestServices.GetRequiredService<IProblemDetailsService>();
            await problems.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = context,
                ProblemDetails = new ProblemDetails
                {
                    Status = StatusCodes.Status404NotFound,
                    Title = "Not Found",
                    Type = "https://tools.ietf.org/html/rfc9110#section-15.5.5"
                }
            });
            return;
        }
        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}
