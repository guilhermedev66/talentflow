using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Api.Http;
using TalentFlow.Domain.Invitations;
using TalentFlow.Infrastructure.Notifications;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Invitations of one organization: OrganizationAdmin only (a Recruiter gets the uniform 404). The answer to a creation is the same whether or not an
/// account with that e-mail exists, never carries the token (it goes to the invitation delivery after the commit) and never a token hash. Only a
/// Recruiter can be invited; promotion to OrganizationAdmin is a later PATCH of the membership. Invitations replace the removed POST .../members.
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteAdmin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/organizations/{orgId:guid}/invitations")]
public sealed class InvitationsController(ApplicationDbContext db, InvitationService service, InvitationFeature feature) : ControllerBase
{
    private const long MaxBodyBytes = 32 * 1024;

    public sealed record CreateInvitationRequest(string? Email, string? Role);
    public sealed record InvitationView(Guid Id, string Email, string Role, string Status, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt);
    public sealed record InvitationPage(IReadOnlyList<InvitationView> Items, int Page, int PageSize, bool HasMore);

    private static InvitationView View(OrganizationInvitation i) => new(i.Id, i.Email, i.Role.ToString(), i.Status.ToString(), i.ExpiresAt, i.CreatedAt);

    [HttpPost, EnableRateLimiting("invitations-manage"), StrictQuery, RequestSizeLimit(MaxBodyBytes), BodyLimit(MaxBodyBytes)]
    public async Task<IActionResult> Create(Guid orgId, [FromBody] CreateInvitationRequest? request, CancellationToken ct)
    {
        if (!feature.Enabled) return this.NotFoundProblem();
        try
        {
            var result = await service.CreateAsync(orgId, this.UserId(), request?.Email, request?.Role ?? "Recruiter", this.Ip(), ct);
            return result.Outcome switch
            {
                InvitationOutcome.Done => StatusCode(StatusCodes.Status201Created, View(result.Invitation!)),
                InvitationOutcome.NotFound => this.NotFoundProblem(),
                _ => this.ConflictCode(result.Code ?? "conflict")
            };
        }
        catch (InvitationValidationException e) { return this.Invalid(e.Field, e.Message); }
    }

    [HttpGet, EnableRateLimiting("invitations-read"), StrictQuery("page", "pageSize")]
    public async Task<IActionResult> List(Guid orgId, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page < 1) return this.Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > 50) return this.Invalid("pageSize", "pageSize must be between 1 and 50.");
        if ((long)page * pageSize > 1000) return this.Invalid("page", "Requested page is too deep.");
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var rows = await db.OrganizationInvitations.AsNoTracking().Where(i => i.OrganizationId == orgId).OrderByDescending(i => i.CreatedAt).ThenBy(i => i.Id)
            .Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        return Ok(new InvitationPage(rows.Take(pageSize).Select(View).ToList(), page, pageSize, rows.Count > pageSize));
    }

    [HttpPost("{invitationId:guid}/revoke"), EnableRateLimiting("invitations-manage"), StrictQuery]
    public async Task<IActionResult> Revoke(Guid orgId, Guid invitationId, CancellationToken ct)
    {
        var result = await service.RevokeAsync(orgId, invitationId, this.UserId(), this.Ip(), ct);
        return result.Outcome switch
        {
            InvitationOutcome.Done => Ok(View(result.Invitation!)),
            InvitationOutcome.NotFound => this.NotFoundProblem(),
            _ => this.ConflictCode(result.Code ?? "conflict")
        };
    }
}

/// <summary>
/// Accepting an invitation. The token travels ONLY in the POST body (never URL or query). Any authenticated, active user whose e-mail matches can
/// accept; PlatformAdmin has no extra power here. Every failure (unknown, used, expired, revoked token, other e-mail, inactive organization) is the
/// SAME 404 answer. Extra fields in the body (organization, role, user) are ignored: everything comes from the invitation.
/// </summary>
[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/invitations")]
public sealed class InvitationAcceptController(InvitationAcceptService service, InvitationFeature feature) : ControllerBase
{
    public sealed record AcceptRequest(string? Token);

    [HttpPost("accept"), EnableRateLimiting("invitations-accept"), StrictQuery, RequestSizeLimit(32 * 1024), BodyLimit(32 * 1024)]
    public async Task<IActionResult> Accept([FromBody] AcceptRequest? request, CancellationToken ct)
    {
        if (!feature.Enabled) return Invalid();
        if (!OrganizationInvitation.IsPlausibleToken(request?.Token)) return this.Invalid("token", "token is invalid.");
        return await service.AcceptAsync(this.UserId(), request!.Token!, this.Ip(), ct) ? Ok(new { accepted = true }) : Invalid();
    }

    private IActionResult Invalid() => this.Coded(StatusCodes.Status404NotFound, "invitation_invalid", "Not Found");
}
