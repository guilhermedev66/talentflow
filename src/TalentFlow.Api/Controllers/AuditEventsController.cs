using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Api.Admin;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Read-only audit trail of ONE organization for its OrganizationAdmin (declarative policy; anything else is the uniform 404). Only allowlisted
/// organizational actions of this organization are returned, never an IP, a free text or a global event. Window: at most 90 days, explicit UTC
/// offsets; paging: signed opaque keyset cursor. Each successful request is audited ONCE as admin.audit.read on the organization (never the cursor).
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteAdmin")]
[Route("api/organizations/{orgId:guid}/audit-events")]
public sealed class AuditEventsController(ApplicationDbContext db, TimeProvider time, IConfiguration configuration) : ControllerBase
{
    public const int DefaultPageSize = 25, MaxPageSize = 50;
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(90);

    public sealed record AuditEventItem(DateTimeOffset At, string Action, string? TargetType, string? TargetId, Guid? ActorUserId);
    public sealed record AuditEventsResponse(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<AuditEventItem> Items, string? NextCursor);

    [HttpGet, EnableRateLimiting(AdminRateLimiting.AuditReadPolicy)]
    public async Task<IActionResult> List(Guid orgId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        foreach (var key in Request.Query.Keys)
            if (key is not ("from" or "to" or "cursor" or "pageSize")) return Invalid("query", "Unsupported query parameter.");
        foreach (var key in new[] { "from", "to", "cursor", "pageSize" })
            if (Request.Query[key].Count > 1) return Invalid(key, $"{key} must be provided once.");

        var now = time.GetUtcNow();
        DateTimeOffset to = now, from;
        if (Request.Query.ContainsKey("to") && !TryInstant(Request.Query["to"], out to)) return Invalid("to", "to must be an ISO-8601 instant with an explicit offset.");
        if (Request.Query.ContainsKey("from"))
        {
            if (!TryInstant(Request.Query["from"], out from)) return Invalid("from", "from must be an ISO-8601 instant with an explicit offset.");
        }
        else from = to - MaxWindow;
        if (from > to) return Invalid("from", "from cannot be after to.");
        if (to - from > MaxWindow) return Invalid("from", "The window cannot exceed 90 days.");

        var pageSize = DefaultPageSize;
        if (Request.Query.ContainsKey("pageSize") && (!int.TryParse(Request.Query["pageSize"], NumberStyles.None, CultureInfo.InvariantCulture, out pageSize) || pageSize is < 1 or > MaxPageSize))
            return Invalid("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");

        var secret = configuration["Jwt:SigningKey"];
        if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Signing key is not configured.");
        var cursorKey = AuditCursor.DeriveKey(secret);
        DateTimeOffset? afterAt = null; Guid afterId = default;
        if (Request.Query.ContainsKey("cursor"))
        {
            if (!AuditCursor.TryParse(cursorKey, Request.Query["cursor"], orgId, from, to, out var cursorAt, out afterId)) return Invalid("cursor", "cursor is invalid.");
            afterAt = cursorAt;
        }

        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var actor = Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var allowed = AuditAllowlist.Actions;
        // An admin who also has an application in this organization never reads events about their own application.
        var ownApplicationIds = await db.Applications.AsNoTracking().Where(a => a.OrganizationId == orgId && a.CandidateUserId == actor)
            .Select(a => a.Id).ToListAsync(ct);
        var ownApplicationTargets = ownApplicationIds.Select(id => id.ToString()).ToList();
        var ownEvaluationTargets = ownApplicationIds.Count == 0 ? [] : (await db.Evaluations.AsNoTracking()
            .Where(x => x.OrganizationId == orgId && ownApplicationIds.Contains(x.ApplicationId)).Select(x => x.Id).ToListAsync(ct))
            .Select(id => id.ToString()).ToList();
        var ownNoteTargets = ownApplicationIds.Count == 0 ? [] : (await db.ApplicationNotes.AsNoTracking()
            .Where(x => x.OrganizationId == orgId && ownApplicationIds.Contains(x.ApplicationId)).Select(x => x.Id).ToListAsync(ct))
            .Select(id => id.ToString()).ToList();
        var ownAssignmentTargets = ownApplicationIds.Count == 0 ? [] : (await db.AssessmentAssignments.AsNoTracking()
            .Where(x => x.OrganizationId == orgId && ownApplicationIds.Contains(x.ApplicationId)).Select(x => x.Id).ToListAsync(ct))
            .Select(id => id.ToString()).ToList();
        var ownInterviewTargets = ownApplicationIds.Count == 0 ? [] : (await db.Interviews.AsNoTracking()
            .Where(x => x.OrganizationId == orgId && ownApplicationIds.Contains(x.ApplicationId)).Select(x => x.Id).ToListAsync(ct))
            .Select(id => id.ToString()).ToList();

        var query = db.AuditEvents.AsNoTracking().Where(e => e.OrganizationId == orgId && allowed.Contains(e.Action) && e.At >= from && e.At <= to);
        if (ownApplicationIds.Count > 0)
            query = query.Where(e =>
                !(e.TargetType == "Application" && e.TargetId != null && ownApplicationTargets.Contains(e.TargetId))
                && !(e.TargetType == "Evaluation" && e.TargetId != null && ownEvaluationTargets.Contains(e.TargetId))
                && !(e.TargetType == "ApplicationNote" && e.TargetId != null && ownNoteTargets.Contains(e.TargetId))
                && !(e.TargetType == "AssessmentAssignment" && e.TargetId != null && ownAssignmentTargets.Contains(e.TargetId))
                && !(e.TargetType == "Interview" && e.TargetId != null && ownInterviewTargets.Contains(e.TargetId))
                // Deleted notes have no row left to resolve their application, so suppress this event class for conflicted admins.
                && !(e.Action == "note.deleted" && e.TargetType == "ApplicationNote"));
        if (afterAt is { } cAt) query = query.Where(e => e.At < cAt || (e.At == cAt && e.Id.CompareTo(afterId) < 0));
        var rows = await query.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(pageSize + 1)
            .Select(e => new { e.Id, e.At, e.Action, e.TargetType, e.TargetId, e.ActorUserId }).ToListAsync(ct);

        var page = rows.Take(pageSize).ToList();
        var next = rows.Count > pageSize ? AuditCursor.Create(cursorKey, orgId, from, to, page[^1].At, page[^1].Id) : null;

        // One audit record per request (org id only: never the client's cursor or filters).
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "admin.audit.read", "Organization", orgId.ToString(), null));
        await db.SaveChangesAsync(ct);

        return Ok(new AuditEventsResponse(from, to, page.Select(r => new AuditEventItem(r.At, r.Action, r.TargetType, r.TargetId, r.ActorUserId)).ToList(), next));
    }

    /// <summary>ISO-8601 with an EXPLICIT offset (Z or ±HH:MM): a value without one is rejected instead of guessed.</summary>
    private static bool TryInstant(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrEmpty(text) || text.Length > 40) return false;
        var hasOffset = text.EndsWith('Z') || text.EndsWith('z') || (text.Length > 6 && (text[^6] is '+' or '-') && text[^3] == ':');
        if (!hasOffset || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return false;
        value = value.ToUniversalTime();
        return true;
    }

    private IActionResult Invalid(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));
}
