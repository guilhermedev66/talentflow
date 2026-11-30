using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Shared plumbing for /api/candidates/me/**. Ownership is resolved ONLY from the token subject: no endpoint accepts a
/// candidate or user id from the client. Only the global Candidate role is allowed (PlatformAdmin receives 403).
/// Child resources are always queried with the composite predicate (Id, CandidateProfileId); a miss is a uniform 404.
/// </summary>
[ApiController]
[Authorize(Roles = "Candidate")]
public abstract class CandidateControllerBase(ApplicationDbContext db, TimeProvider time) : ControllerBase
{
    protected ApplicationDbContext Db { get; } = db;
    protected TimeProvider Time { get; } = time;

    protected Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    protected string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();
    protected DateOnly Today() => DateOnly.FromDateTime(Time.GetUtcNow().UtcDateTime);

    /// <summary>The caller's profile id (read only, no lock), or null when the caller has no profile yet.</summary>
    protected Task<Guid?> ProfileIdAsync(CancellationToken ct)
    {
        var userId = UserId();
        return Db.CandidateProfiles.AsNoTracking().Where(p => p.UserId == userId).Select(p => (Guid?)p.Id).SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// Locks the caller's profile row (SELECT ... FOR UPDATE) inside the current transaction and returns it tracked.
    /// Serializes collection limits, resume limits and set-current. Null when the caller has no profile.
    /// </summary>
    protected Task<CandidateProfile?> LockProfileAsync(CancellationToken ct)
    {
        var userId = UserId();
        return Db.CandidateProfiles.FromSqlInterpolated($"SELECT *, xmin FROM \"CandidateProfiles\" WHERE \"UserId\" = {userId} FOR UPDATE").SingleOrDefaultAsync(ct);
    }

    protected IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found",
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    /// <summary>Validation failure that carries only the field name and a generic message, never the submitted value.</summary>
    protected IActionResult Invalid(CandidateValidationException e) => ValidationProblem(new ValidationProblemDetails(
        new Dictionary<string, string[]> { [e.Field] = [e.Message] }));

    protected IActionResult LimitReached(string what) => Problem(statusCode: StatusCodes.Status409Conflict, title: $"{what} limit reached.");

    protected void Audit(string action, string? targetType, string? targetId) =>
        Db.AuditEvents.Add(new AuditEvent(Time.GetUtcNow(), UserId(), null, action, targetType, targetId, Ip()));
}
