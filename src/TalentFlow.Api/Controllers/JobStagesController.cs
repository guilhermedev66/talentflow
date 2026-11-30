using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Pipeline stages of a job. Authorization is the declarative OrganizationRouteMember policy (denied => uniform 404). Mutations need
/// the JOB's If-Match (428/412) and are only possible while the job is Draft or Paused (see <see cref="JobStageService"/>).
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/stages")]
public sealed class JobStagesController(ApplicationDbContext db, JobStageService stages) : ControllerBase
{
    public sealed record StageResponse(Guid Id, string Name, int Order, string Kind, bool VisibleToCandidate, int ApplicationCount);
    public sealed record AddStageRequest(string? Name, string? Kind, bool VisibleToCandidate, int Position);
    public sealed record UpdateStageRequest(string? Name, bool? VisibleToCandidate);
    public sealed record ReorderRequest(List<Guid>? StageIds);

    [HttpGet, EnableRateLimiting("pipeline-read")]
    public async Task<IActionResult> List(Guid orgId, Guid jobId, CancellationToken ct)
    {
        var version = await db.Jobs.AsNoTracking().Where(j => j.Id == jobId && j.OrganizationId == orgId).Select(j => (uint?)j.RowVersion).FirstOrDefaultAsync(ct);
        if (version is null) return Missing();
        var rows = await db.JobStages.AsNoTracking().Where(s => s.JobId == jobId).OrderBy(s => s.Order).ToListAsync(ct);
        // One aggregated query for all counts (no N+1).
        var counts = await db.Applications.AsNoTracking().Where(a => a.JobId == jobId).GroupBy(a => a.CurrentStageId)
            .Select(g => new { StageId = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.StageId, x => x.Count, ct);
        Response.Headers.ETag = JobApiSupport.ETag(version.Value);
        return Ok(rows.Select(s => ToResponse(s, counts.GetValueOrDefault(s.Id))).ToList());
    }

    [HttpPost, EnableRateLimiting("pipeline-stage-config")]
    public async Task<IActionResult> Add(Guid orgId, Guid jobId, AddStageRequest request, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        StageKind kind;
        try { kind = JobApiSupport.ParseEnum<StageKind>(request.Kind, "kind"); }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        return await Run(() => stages.AddAsync(orgId, jobId, request.Name, kind, request.VisibleToCandidate, request.Position, expected, UserId(), Ip(), ct), created: true);
    }

    [HttpPut("{stageId:guid}"), EnableRateLimiting("pipeline-stage-config")]
    public async Task<IActionResult> Update(Guid orgId, Guid jobId, Guid stageId, UpdateStageRequest request, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        return await Run(() => stages.UpdateAsync(orgId, jobId, stageId, request.Name, request.VisibleToCandidate, expected, UserId(), Ip(), ct));
    }

    [HttpDelete("{stageId:guid}"), EnableRateLimiting("pipeline-stage-config")]
    public async Task<IActionResult> Remove(Guid orgId, Guid jobId, Guid stageId, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        return await Run(() => stages.RemoveAsync(orgId, jobId, stageId, expected, UserId(), Ip(), ct), noContent: true);
    }

    [HttpPut("order"), EnableRateLimiting("pipeline-stage-config")]
    public async Task<IActionResult> Reorder(Guid orgId, Guid jobId, ReorderRequest request, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        if (request.StageIds is null) return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["stageIds"] = ["stageIds is required."] }));
        return await Run(() => stages.ReorderAsync(orgId, jobId, request.StageIds, expected, UserId(), Ip(), ct));
    }

    private async Task<IActionResult> Run(Func<Task<StageResult>> action, bool created = false, bool noContent = false)
    {
        StageResult result;
        try { result = await action(); }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        switch (result.Outcome)
        {
            case StageOutcome.Done:
                Response.Headers.ETag = JobApiSupport.ETag(result.JobVersion);
                if (noContent) return NoContent();
                var counts = await CountsAsync(result.Stages.Select(s => s.Id).ToList());
                var body = result.Stages.Select(s => ToResponse(s, counts.GetValueOrDefault(s.Id))).ToList();
                return created ? StatusCode(StatusCodes.Status201Created, body) : Ok(body);
            case StageOutcome.NotFound: return Missing();
            case StageOutcome.PreconditionRequired: return Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match header is required.");
            case StageOutcome.PreconditionFailed: return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The job was modified by another request.");
            case StageOutcome.NotConfigurable: return Coded("job_not_configurable", "Stages can only be configured while the job is Draft or Paused.");
            case StageOutcome.StageInUse: return Coded("stage_in_use", "This stage cannot be removed.");
            case StageOutcome.JobHasApplications: return Coded("job_has_applications", "Stages cannot be reordered once the job has applications.");
            default: return Problem(statusCode: StatusCodes.Status409Conflict, title: "The request conflicts with the current state.");
        }
    }

    private async Task<Dictionary<Guid, int>> CountsAsync(IReadOnlyCollection<Guid> stageIds) =>
        await db.Applications.AsNoTracking().Where(a => stageIds.Contains(a.CurrentStageId)).GroupBy(a => a.CurrentStageId)
            .Select(g => new { StageId = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.StageId, x => x.Count);

    private static StageResponse ToResponse(JobStage s, int count) => new(s.Id, s.Name, s.Order, s.Kind.ToString(), s.VisibleToCandidate, count);

    private IActionResult? RequireIfMatch(out uint expected)
    {
        expected = 0;
        if (!Request.Headers.TryGetValue("If-Match", out var header) || string.IsNullOrWhiteSpace(header.ToString()))
            return Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match header is required.");
        return JobApiSupport.TryParseIfMatch(header.ToString(), out expected)
            ? null
            : Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The job was modified by another request.");
    }

    private IActionResult Coded(string code, string title) => Problem(statusCode: StatusCodes.Status409Conflict, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = code });

    private IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found", type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");
    private Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
