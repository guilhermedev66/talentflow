using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Api.Admin;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/organizations")]
public sealed class OrganizationsController(ApplicationDbContext db, UserManager<ApplicationUser> users,
    MembershipQueries membershipQueries, IAuthorizationService authorization, TimeProvider time) : ControllerBase
{
    private const int MaxMembers = 500;
    public sealed record CreateOrganizationRequest([Required, StringLength(200)] string Name, [Required, StringLength(80)] string Slug);
    public sealed record ChangeRoleRequest(string? Role);
    public sealed record OrganizationResponse(Guid Id, string Name, string Slug, string Role, DateTimeOffset CreatedAt);
    public sealed record MemberResponse(Guid Id, Guid UserId, string Email, string DisplayName, string Role, DateTimeOffset CreatedAt);

    [HttpPost, EnableRateLimiting("organization-create")]
    public async Task<IActionResult> Create(CreateOrganizationRequest request, CancellationToken ct)
    {
        var userId = UserId();
        Organization org;
        try { org = new Organization(request.Name, request.Slug, userId, time.GetUtcNow()); }
        catch (ArgumentException e) { ModelState.AddModelError("slug", e.Message); return ValidationProblem(ModelState); }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var creator = await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\" = {userId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (creator is null || !creator.IsActive) return Unauthorized();
        var count = await db.Organizations.CountAsync(x => x.CreatedByUserId == userId, ct);
        if (count >= 3) return Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Organization creation limit reached.");
        db.Organizations.Add(org);
        db.Memberships.Add(new Membership(userId, org.Id, OrganizationRole.OrganizationAdmin, time.GetUtcNow()));
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), userId, org.Id, "organization.created", "Organization", org.Id.ToString(), Ip()));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException) { await tx.RollbackAsync(ct); return Problem(statusCode: 409, title: "Organization slug already exists."); }
        return CreatedAtAction(nameof(Get), new { id = org.Id }, new OrganizationResponse(org.Id, org.Name, org.Slug, "OrganizationAdmin", org.CreatedAt));
    }

    [HttpGet]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var memberships = await membershipQueries.ListForUserAsync(UserId(), ct);
        var ids = memberships.Select(x => x.OrganizationId).ToArray();
        var organizations = await db.Organizations.Where(o => ids.Contains(o.Id) && o.IsActive).ToDictionaryAsync(o => o.Id, ct);
        return Ok(memberships.Where(m => organizations.ContainsKey(m.OrganizationId)).Select(m =>
        {
            var org = organizations[m.OrganizationId];
            return new OrganizationResponse(org.Id, org.Name, org.Slug, m.Role.ToString(), org.CreatedAt);
        }));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        if (!await IsOrganizationMemberAsync(id)) return NotFound();
        var result = await (from m in db.Memberships
                            join o in db.Organizations on m.OrganizationId equals o.Id
                            where o.Id == id && m.UserId == UserId() && m.RemovedAt == null && o.IsActive
                            select new OrganizationResponse(o.Id, o.Name, o.Slug, m.Role.ToString(), o.CreatedAt)).SingleOrDefaultAsync(ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// Admin-only listing (declarative policy, any denial is the uniform 404). Contract kept from M1: a JSON array including the e-mail, which
    /// is what an admin needs to tell members with the same display name apart. Only ACTIVE memberships of ACTIVE users, bounded and with a timeout.
    /// </summary>
    [HttpGet("{orgId:guid}/members"), Authorize(Policy = "OrganizationRouteAdmin"), EnableRateLimiting(AdminRateLimiting.MembersReadPolicy)]
    public async Task<IActionResult> Members(Guid orgId, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var result = await (from m in db.Memberships
                            join u in users.Users on m.UserId equals u.Id
                            where m.OrganizationId == orgId && m.RemovedAt == null && u.IsActive
                            orderby u.DisplayName, m.Id
                            select new MemberResponse(m.Id, u.Id, u.Email!, u.DisplayName, m.Role.ToString(), m.CreatedAt)).Take(MaxMembers).ToListAsync(ct);
        return Ok(result);
    }

    [HttpPatch("{orgId:guid}/members/{membershipId:guid}"), Authorize(Policy = "OrganizationRouteAdmin"), EnableRateLimiting(AdminRateLimiting.MembershipWritePolicy)]
    public async Task<IActionResult> ChangeRole(Guid orgId, Guid membershipId, ChangeRoleRequest request, CancellationToken ct)
    {
        if (!TryRole(request.Role, out var role)) return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["role"] = ["Role must be Recruiter or OrganizationAdmin."] }));
        // Lock order: Organizations first, then the memberships. The actor's admin role is re-validated UNDER the lock.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(orgId, ct)) return NotFound();
        if (!await IsOrganizationAdminAsync(orgId)) return NotFound();
        var target = await db.Memberships.SingleOrDefaultAsync(m => m.Id == membershipId && m.OrganizationId == orgId && m.RemovedAt == null, ct);
        if (target is null) return NotFound();
        if (target.Role == OrganizationRole.OrganizationAdmin && role != OrganizationRole.OrganizationAdmin &&
            !await AnotherActiveAdminExistsAsync(orgId, target.Id, ct))
            return Problem(statusCode: 409, title: "The last organization admin cannot be demoted.");
        target.ChangeRole(role);
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), UserId(), orgId, "admin.member.role_changed", "Membership", target.Id.ToString(), Ip()));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Ok(new { target.Id, Role = target.Role.ToString() });
    }

    /// <summary>Deactivates the membership (soft: RemovedAt), never the account. At least one active admin always remains (409 otherwise).</summary>
    [HttpDelete("{orgId:guid}/members/{membershipId:guid}"), Authorize(Policy = "OrganizationRouteAdmin"), EnableRateLimiting(AdminRateLimiting.MembershipWritePolicy)]
    public async Task<IActionResult> Remove(Guid orgId, Guid membershipId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(orgId, ct)) return NotFound();
        if (!await IsOrganizationAdminAsync(orgId)) return NotFound();
        var target = await db.Memberships.SingleOrDefaultAsync(m => m.Id == membershipId && m.OrganizationId == orgId && m.RemovedAt == null, ct);
        if (target is null) return NotFound();
        if (target.Role == OrganizationRole.OrganizationAdmin &&
            !await AnotherActiveAdminExistsAsync(orgId, target.Id, ct))
            return Problem(statusCode: 409, title: "The last organization admin cannot be removed.");
        target.Remove(time.GetUtcNow());
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), UserId(), orgId, "admin.member.deactivated", "Membership", target.Id.ToString(), Ip()));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return NoContent();
    }

    /// <summary>Is there an active admin (active membership AND active account) OTHER than <paramref name="targetMembershipId"/>? Asked this way the target itself, active or not, is never counted (M8 R1).</summary>
    private Task<bool> AnotherActiveAdminExistsAsync(Guid orgId, Guid targetMembershipId, CancellationToken ct) =>
        (from m in db.Memberships
         join u in db.Users on m.UserId equals u.Id
         where m.OrganizationId == orgId && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin && u.IsActive && m.Id != targetMembershipId
         select m.Id).AnyAsync(ct);

    private async Task<bool> IsOrganizationMemberAsync(Guid orgId) =>
        (await authorization.AuthorizeAsync(User, orgId, "OrganizationMember")).Succeeded;
    private async Task<bool> IsOrganizationAdminAsync(Guid orgId) =>
        (await authorization.AuthorizeAsync(User, orgId, "OrganizationAdmin")).Succeeded;
    private async Task<bool> LockOrganizationAsync(Guid id, CancellationToken ct) =>
        await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {id} AND \"IsActive\" = TRUE FOR UPDATE").SingleOrDefaultAsync(ct) is not null;
    private static bool TryRole(string? role, out OrganizationRole value)
    {
        value = default;
        return JobApiSupport.TryParseNamedEnum(role, out value);
    }
    private Guid UserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
    private string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
