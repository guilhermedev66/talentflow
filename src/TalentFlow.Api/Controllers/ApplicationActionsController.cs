using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Pipeline actions on one application: move, reject, hire (admin only) and reopen (admin only). Authorization is declarative
/// (OrganizationRouteMember on the class, OrganizationRouteAdmin on hire/reopen: a Recruiter gets the uniform 404). All business
/// rules live in the domain and in <see cref="PipelineService"/>; this controller only maps HTTP. Answers never echo submitted
/// values (notes, reasons) and nothing here is logged.
/// </summary>
[ApiController]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/applications/{applicationId:guid}")]
[Authorize(Policy = "OrganizationRouteMember")]
public sealed class ApplicationActionsController(PipelineService pipeline) : ControllerBase
{
    public sealed record MoveRequest(Guid? TargetStageId, string? ReasonCode, string? Note);
    public sealed record ReasonRequest(string? ReasonCode, string? Note);
    public sealed record ApplicationStateResponse(Guid ApplicationId, string Status, Guid CurrentStageId, DateTimeOffset StageEnteredAt);

    [HttpPost("move"), EnableRateLimiting("pipeline-move")]
    public async Task<IActionResult> Move(Guid orgId, Guid jobId, Guid applicationId, [FromBody] MoveRequest? request, CancellationToken ct)
    {
        if (request?.TargetStageId is not { } target || target == Guid.Empty)
            return Invalid("targetStageId", "targetStageId is required.");
        return await RunAsync(() => pipeline.MoveAsync(orgId, jobId, applicationId, target, ParseReason(request.ReasonCode), request.Note,
            IfMatch(), UserId(), Ip(), ct));
    }

    [HttpPost("reject"), EnableRateLimiting("pipeline-move")]
    public async Task<IActionResult> Reject(Guid orgId, Guid jobId, Guid applicationId, [FromBody] ReasonRequest? request, CancellationToken ct) =>
        await RunAsync(() => pipeline.RejectAsync(orgId, jobId, applicationId, ParseReason(request?.ReasonCode), request?.Note,
            IfMatch(), UserId(), Ip(), ct));

    [HttpPost("hire"), EnableRateLimiting("pipeline-move"), Authorize(Policy = "OrganizationRouteAdmin")]
    public async Task<IActionResult> Hire(Guid orgId, Guid jobId, Guid applicationId, CancellationToken ct) =>
        await RunAsync(() => pipeline.HireAsync(orgId, jobId, applicationId, IfMatch(), UserId(), Ip(), ct));

    [HttpPost("reopen"), EnableRateLimiting("pipeline-move"), Authorize(Policy = "OrganizationRouteAdmin")]
    public async Task<IActionResult> Reopen(Guid orgId, Guid jobId, Guid applicationId, [FromBody] ReasonRequest? request, CancellationToken ct) =>
        await RunAsync(() => pipeline.ReopenAsync(orgId, jobId, applicationId, ParseReason(request?.ReasonCode), request?.Note,
            IfMatch(), UserId(), Ip(), ct));

    private async Task<IActionResult> RunAsync(Func<Task<PipelineResult>> action)
    {
        PipelineResult result;
        try { result = await action(); }
        catch (JobValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationValidationException e) { return Invalid(e.Field, e.Message); }
        catch (CandidateValidationException e) { return Invalid(e.Field, e.Message); }

        switch (result.Outcome)
        {
            case PipelineOutcome.Done:
            case PipelineOutcome.Unchanged:
                var app = result.Application!;
                Response.Headers.ETag = JobApiSupport.ETag(app.RowVersion);
                return Ok(new ApplicationStateResponse(app.Id, app.Status.ToString(), app.CurrentStageId, app.StageEnteredAt));
            case PipelineOutcome.NotFound:
                return Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found", type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");
            case PipelineOutcome.PreconditionRequired:
                return Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match is required.");
            case PipelineOutcome.PreconditionFailed:
                return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The application was modified.");
            case PipelineOutcome.JobArchived:
                return CodeProblem(StatusCodes.Status409Conflict, "The job is archived.", "job_archived");
            default:
                return CodeProblem(StatusCodes.Status409Conflict, "This transition is not allowed.", "invalid_transition");
        }
    }

    /// <summary>Absent header -> null (428 after the hierarchy check); present but malformed -> a value that can never match (412).</summary>
    private uint? IfMatch()
    {
        if (!Request.Headers.TryGetValue("If-Match", out var header) || header.Count == 0) return null;
        return JobApiSupport.TryParseIfMatch(header.ToString(), out var version) ? version : uint.MaxValue;
    }

    /// <summary>Strict, case-insensitive named enum; absent = null; numeric or unknown values are rejected without echo.</summary>
    private static ReasonCode? ParseReason(string? value) => JobApiSupport.ParseOptionalEnum<ReasonCode>(value, "reasonCode");

    private IActionResult Invalid(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));

    private IActionResult CodeProblem(int status, string title, string code)
    {
        var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, status, title);
        problem.Extensions["code"] = code;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }

    private Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();
}
