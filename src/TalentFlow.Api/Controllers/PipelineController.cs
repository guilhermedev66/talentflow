using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Applications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Kanban view of one job's pipeline for recruiters. Cards come from the Core snapshot only (name, city, dates, status): never a user id,
/// e-mail, phone or Details. Ordering is only by dates, never by evaluations. Constant query count: stages, one grouped count, and at
/// most one card query per stage (at most 12).
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/pipeline")]
public sealed class PipelineController(ApplicationDbContext db) : ControllerBase
{
    private const int MaxPageSize = 50, MaxDepth = 1000, CountCap = 1000;

    public sealed record Card(Guid ApplicationId, string? FullName, string? Headline, string? City, string? State, string? Country, DateTimeOffset AppliedAt,
        DateTimeOffset StageEnteredAt, string Status);
    public sealed record StageColumn(Guid Id, string Name, int Order, string Kind, bool VisibleToCandidate, int Count, bool CountCapped, bool HasMore,
        IReadOnlyList<Card> Cards);
    public sealed record KanbanResponse(IReadOnlyList<StageColumn> Stages, int Page, int PageSize);

    [HttpGet, EnableRateLimiting("pipeline-read")]
    public async Task<IActionResult> Kanban(Guid jobId, [FromQuery] string? status, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        [FromQuery] string? sort, [FromQuery] string? minScore, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (!await db.Jobs.AsNoTracking().AnyAsync(j => j.Id == jobId, ct)) return Missing();
        if (page < 1) return Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > MaxPageSize) return Invalid("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");
        if ((long)page * pageSize > MaxDepth) return Invalid("page", "Requested page is too deep.");
        var actor = Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var statusFilter = ApplicationStatus.Active;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!JobApiSupport.TryParseNamedEnum(status, out statusFilter)) return Invalid("status", "status is invalid.");
        }
        // Ordering allowlist: dates only. Never by (or filtered on) evaluations, scores or recommendations (anti-anchoring).
        var byApplied = false;
        if (sort is not null)
        {
            if (string.Equals(sort, "appliedAt", StringComparison.OrdinalIgnoreCase)) byApplied = true;
            else if (!string.Equals(sort, "stageEnteredAt", StringComparison.OrdinalIgnoreCase)) return Invalid("sort", "sort is invalid.");
        }
        if (minScore is not null) return Invalid("minScore", "minScore is not supported.");
        if (from is not null && to is not null && from > to) return Invalid("from", "from cannot be after to.");

        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var stages = await db.JobStages.AsNoTracking().Where(s => s.JobId == jobId).OrderBy(s => s.Order).ToListAsync(ct);

        IQueryable<JobApplication> Filtered()
        {
            // The caller's own application (a candidate added later as member) is never part of this view: no hidden stage, no internal status.
            var query = db.Applications.AsNoTracking().Where(a => a.JobId == jobId && a.Status == statusFilter && a.CandidateUserId != actor);
            if (from is { } f) query = query.Where(a => a.AppliedAt >= f);
            if (to is { } t) query = query.Where(a => a.AppliedAt <= t);
            return query;
        }

        // ONE grouped query for every column count (each capped at 1000 by the data volume of one job; reported as capped above that).
        var counts = await Filtered().GroupBy(a => a.CurrentStageId).Select(g => new { StageId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.StageId, x => x.Count, ct);

        var columns = new List<StageColumn>(stages.Count);
        foreach (var stage in stages)
        {
            var total = counts.GetValueOrDefault(stage.Id);
            var rows = total == 0
                ? []
                : await Filtered().Where(a => a.CurrentStageId == stage.Id)
                    .OrderByDescending(a => byApplied ? a.AppliedAt : a.StageEnteredAt).ThenByDescending(a => byApplied ? a.StageEnteredAt : a.AppliedAt).ThenBy(a => a.Id)
                    .Skip((page - 1) * pageSize).Take(pageSize + 1)
                    .Select(a => new { a.Id, a.CoreSnapshot, a.AppliedAt, a.StageEnteredAt, a.Status }).ToListAsync(ct);
            var cards = rows.Take(pageSize).Select(a =>
            {
                var core = CoreSummary(a.CoreSnapshot);
                return new Card(a.Id, core.FullName, core.Headline, core.City, core.State, core.Country, a.AppliedAt, a.StageEnteredAt, a.Status.ToString());
            }).ToList();
            columns.Add(new StageColumn(stage.Id, stage.Name, stage.Order, stage.Kind.ToString(), stage.VisibleToCandidate,
                Math.Min(total, CountCap), total > CountCap, rows.Count > pageSize, cards));
        }
        return Ok(new KanbanResponse(columns, page, pageSize));
    }

    private IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found",
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    private IActionResult Invalid(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));

    private static (string? FullName, string? Headline, string? City, string? State, string? Country) CoreSummary(string coreJson)
    {
        try
        {
            using var document = JsonDocument.Parse(coreJson);
            string? Text(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            return (Text("fullName"), Text("headline"), Text("city"), Text("state"), Text("country"));
        }
        catch (JsonException) { return (null, null, null, null, null); }
    }
}
