using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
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
    public sealed record CreateOrganizationRequest([Required, StringLength(200)] string Name, [Required, StringLength(80)] string Slug);
    public sealed record AddMemberRequest(string? Email, string? Role);
    public sealed record ChangeRoleRequest(string? Role);
    public sealed record OrganizationResponse(Guid Id, string Name, string Slug, string Role, DateTimeOffset CreatedAt);
    public sealed record MemberResponse(Guid Id, Guid UserId, string Email, string DisplayName, string Role, DateTimeOffset CreatedAt);
    public sealed record MemberCreatedResponse(Guid MembershipId, string Role, string Email);

    [HttpPost, EnableRateLimiting("organization-create")]
    public async Task<IActionResult> Create(CreateOrganizationRequest request, CancellationToken ct)
    {
        var userId = UserId();
        Organization org;
        try { org = new Organization(request.Name, request.Slug, userId, time.GetUtcNow()); }
        catch (ArgumentException e) { ModelState.AddModelError("slug", e.Message); return ValidationProblem(ModelState); }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\" = {userId} FOR UPDATE").SingleOrDefaultAsync(ct);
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

    [HttpGet("{id:guid}/members")]
    public async Task<IActionResult> Members(Guid id, CancellationToken ct)
    {
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        var result = await (from m in db.Memberships
                            join u in users.Users on m.UserId equals u.Id
                            where m.OrganizationId == id && m.RemovedAt == null
                            orderby u.DisplayName
                            select new MemberResponse(m.Id, u.Id, u.Email!, u.DisplayName, m.Role.ToString(), m.CreatedAt)).ToListAsync(ct);
        return Ok(result);
    }

    [HttpPost("{id:guid}/members"), EnableRateLimiting("membership-write")]
    public async Task<IActionResult> AddMember(Guid id, AddMemberRequest request, CancellationToken ct)
    {
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        if (!TryRole(request.Role, out var role)) return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["role"] = ["Role must be Recruiter or OrganizationAdmin."] }));
        if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Length > 256 || !new EmailAddressAttribute().IsValid(request.Email))
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["email"] = ["A valid email is required."] }));
        var user = await users.FindByEmailAsync(request.Email);
        if (user is null || !user.IsActive) return NotFound();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(id, ct)) return NotFound();
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        if (await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.OrganizationId == id && m.RemovedAt == null, ct))
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "User is already a member.");
        var membership = new Membership(user.Id, id, role, time.GetUtcNow());
        db.Memberships.Add(membership);
        var auditEvent = new AuditEvent(time.GetUtcNow(), UserId(), id, "membership.created", "Membership", membership.Id.ToString(), Ip());
        db.AuditEvents.Add(auditEvent);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            db.Entry(membership).State = EntityState.Detached;
            db.Entry(auditEvent).State = EntityState.Detached;
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "User is already a member.");
        }
        await tx.CommitAsync(ct);
        return Created($"/api/organizations/{id}/members/{membership.Id}", new MemberCreatedResponse(membership.Id, role.ToString(), request.Email));
    }

    [HttpPatch("{id:guid}/members/{membershipId:guid}"), EnableRateLimiting("membership-write")]
    public async Task<IActionResult> ChangeRole(Guid id, Guid membershipId, ChangeRoleRequest request, CancellationToken ct)
    {
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        if (!TryRole(request.Role, out var role)) return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["role"] = ["Role must be Recruiter or OrganizationAdmin."] }));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(id, ct)) return NotFound();
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        var target = await db.Memberships.SingleOrDefaultAsync(m => m.Id == membershipId && m.OrganizationId == id && m.RemovedAt == null, ct);
        if (target is null) return NotFound();
        if (target.Role == OrganizationRole.OrganizationAdmin && role != OrganizationRole.OrganizationAdmin &&
            await db.Memberships.CountAsync(m => m.OrganizationId == id && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct) <= 1)
            return Problem(statusCode: 409, title: "The last organization admin cannot be demoted.");
        target.ChangeRole(role);
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), UserId(), id, "membership.role_changed", "Membership", target.Id.ToString(), Ip()));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Ok(new { target.Id, Role = target.Role.ToString() });
    }

    [HttpDelete("{id:guid}/members/{membershipId:guid}"), EnableRateLimiting("membership-write")]
    public async Task<IActionResult> Remove(Guid id, Guid membershipId, CancellationToken ct)
    {
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(id, ct)) return NotFound();
        if (!await IsOrganizationAdminAsync(id)) return NotFound();
        var target = await db.Memberships.SingleOrDefaultAsync(m => m.Id == membershipId && m.OrganizationId == id && m.RemovedAt == null, ct);
        if (target is null) return NotFound();
        if (target.Role == OrganizationRole.OrganizationAdmin &&
            await db.Memberships.CountAsync(m => m.OrganizationId == id && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct) <= 1)
            return Problem(statusCode: 409, title: "The last organization admin cannot be removed.");
        target.Remove(time.GetUtcNow());
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), UserId(), id, "membership.removed", "Membership", target.Id.ToString(), Ip()));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return NoContent();
    }

    private async Task<bool> IsOrganizationMemberAsync(Guid orgId) =>
        (await authorization.AuthorizeAsync(User, orgId, "OrganizationMember")).Succeeded;
    private async Task<bool> IsOrganizationAdminAsync(Guid orgId) =>
        (await authorization.AuthorizeAsync(User, orgId, "OrganizationAdmin")).Succeeded;
    private async Task<bool> LockOrganizationAsync(Guid id, CancellationToken ct) =>
        await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {id} AND \"IsActive\" = TRUE FOR UPDATE").SingleOrDefaultAsync(ct) is not null;
    private static bool TryRole(string? role, out OrganizationRole value)
    {
        value = default;
        return !string.IsNullOrWhiteSpace(role) && Enum.TryParse(role, true, out value) && Enum.IsDefined(value);
    }
    private Guid UserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
    private string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
