using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>Shared DTOs and helpers of the candidate side of M4. Responses never carry the other side's identifiers.</summary>
internal static class ApplicationDtos
{
    public sealed record ConsentDto(bool ShareContactInfo, bool ShareProfileDetails, DateTimeOffset ConsentAt, string Version);
    public sealed record ApplicationSummaryDto(Guid Id, Guid JobId, string JobTitle, string OrganizationName, string Status,
        DateTimeOffset AppliedAt, DateTimeOffset? WithdrawnAt, string? CurrentStage = null);
    public sealed record ApplicationCreatedDto(Guid Id, Guid JobId, string JobTitle, string OrganizationName, string Status,
        DateTimeOffset AppliedAt, ConsentDto Consent);
    public sealed record ResumeRefDto(string ContentType, long SizeBytes);
    public sealed record SnapshotDto(JsonElement? Core, JsonElement? Details, JsonElement? Contact);
    public sealed record TimelineDto(string Type, DateTimeOffset At, string? StageName);
    public sealed record ApplicationDetailDto(Guid Id, Guid JobId, string JobTitle, string OrganizationName, string Status, string? CurrentStage,
        DateTimeOffset AppliedAt, DateTimeOffset? WithdrawnAt, string? WithdrawReason, string? CoverLetter, ConsentDto Consent,
        ResumeRefDto Resume, SnapshotDto Snapshot, IReadOnlyList<TimelineDto> Timeline);
    public sealed record ApplicationPageDto(IReadOnlyList<ApplicationSummaryDto> Items, int Page, int PageSize, bool HasMore);

    /// <summary>Summary of an entity the caller just changed or created; the status is the EXTERNAL one (Rejected is shown as Closed).</summary>
    public static ApplicationSummaryDto Summary(JobApplication a) =>
        new(a.Id, a.JobId, a.JobTitleSnapshot, a.OrganizationNameSnapshot, a.ExternalStatus, a.AppliedAt, a.WithdrawnAt);

    public static ApplicationSummaryDto Summary(CandidateApplicationSummary a) =>
        new(a.Id, a.JobId, a.JobTitle, a.OrganizationName, a.Status, a.AppliedAt, a.WithdrawnAt, a.CurrentStage);

    public static ConsentDto Consent(JobApplication a) => new(a.ShareContactInfo, a.ShareProfileDetails, a.ConsentAt, a.ConsentVersion);

    /// <summary>Safe parse of a stored snapshot part; null on any failure or when absent.</summary>
    public static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Applying to a job. Requires an authenticated Candidate; the body can never carry a snapshot, organization, status or user id.</summary>
[Route("api/jobs/{jobId:guid}/applications")]
public sealed class JobApplyController(Infrastructure.Persistence.ApplicationDbContext db, TimeProvider time, ApplicationService applications)
    : CandidateControllerBase(db, time)
{
    public sealed record ApplyRequest(string? CoverLetter, bool ShareContactInfo, bool ShareProfileDetails);

    [HttpPost, EnableRateLimiting("application-apply")]
    public async Task<IActionResult> Apply(Guid jobId, CancellationToken ct, [FromBody] ApplyRequest? request = null,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
    {
        ApplyResult result;
        try
        {
            result = await applications.ApplyAsync(UserId(), jobId,
                new ApplyInput(request?.CoverLetter, request?.ShareContactInfo ?? false, request?.ShareProfileDetails ?? false),
                idempotencyKey, Ip(), ct);
        }
        catch (ApplicationValidationException e) { return Validation(e.Field, e.Message); }
        catch (CandidateValidationException e) { return Invalid(e); }

        switch (result.Outcome)
        {
            case ApplyOutcome.Created:
            case ApplyOutcome.Replayed:
                var app = result.Application!;
                Response.Headers.ETag = JobApiSupport.ETag(app.RowVersion);
                var dto = new ApplicationDtos.ApplicationCreatedDto(app.Id, app.JobId, app.JobTitleSnapshot, app.OrganizationNameSnapshot,
                    app.ExternalStatus, app.AppliedAt, ApplicationDtos.Consent(app));
                return result.Outcome == ApplyOutcome.Created
                    ? Created($"/api/candidates/me/applications/{app.Id}", dto)
                    : Ok(dto);
            case ApplyOutcome.JobNotOpen: return Missing();
            case ApplyOutcome.SelfApplication: return Coded(409, "Applying to a job of your own organization is not allowed.", "self_application");
            case ApplyOutcome.AlreadyApplied: return Coded(409, "An application for this job already exists.", "application_already_exists");
            case ApplyOutcome.AlreadyWithdrawn: return Coded(409, "The application for this job was withdrawn and cannot be recreated.", "application_withdrawn");
            case ApplyOutcome.IdempotencyMismatch: return Coded(422, "The Idempotency-Key was already used with a different request.", "idempotency_key_reused");
            case ApplyOutcome.DailyLimit: return Coded(429, "Daily application limit reached.", "daily_limit");
            case ApplyOutcome.ProfileRequired: return Coded(409, "A complete profile is required to apply.", "profile_required");
            case ApplyOutcome.ResumeRequired: return Coded(409, "A current resume is required to apply.", "resume_required");
            default: return Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Unexpected error.");
        }
    }

    private IActionResult Validation(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));

    private IActionResult Coded(int status, string title, string code)
    {
        var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, status, title);
        problem.Extensions["code"] = code;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}

/// <summary>The candidate's own applications. Reads go only through CandidateApplicationQueries, always filtered by the token subject.</summary>
[Route("api/candidates/me/applications")]
public sealed class CandidateApplicationsController(Infrastructure.Persistence.ApplicationDbContext db, TimeProvider time,
    CandidateApplicationQueries queries, ApplicationService applications) : CandidateControllerBase(db, time)
{
    private const int MaxPageSize = 50, MaxDepth = 1000;

    private enum ExternalStatusFilter { Active = 1, Withdrawn = 2, Hired = 3, Closed = 4 }

    public sealed record WithdrawRequest(string? Reason);

    [HttpGet, EnableRateLimiting("application-read-candidate")]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] string? status = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        ApplicationStatus? filter;
        try
        {
            if (page < 1) throw new JobValidationException("page", "page must be at least 1.");
            if (pageSize is < 1 or > MaxPageSize) throw new JobValidationException("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");
            if ((long)page * pageSize > MaxDepth) throw new JobValidationException("page", "Requested page is too deep.");
            // External names: Active, Withdrawn, Hired, Closed (Closed is the candidate-facing name of a rejection).
            filter = JobApiSupport.ParseOptionalEnum<ExternalStatusFilter>(status, "status") switch
            {
                null => null,
                ExternalStatusFilter.Active => ApplicationStatus.Active,
                ExternalStatusFilter.Withdrawn => ApplicationStatus.Withdrawn,
                ExternalStatusFilter.Hired => ApplicationStatus.Hired,
                _ => ApplicationStatus.Rejected
            };
        }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }

        var result = await queries.ListOwnViewAsync(UserId(), filter, page, pageSize, ct);
        return Ok(new ApplicationDtos.ApplicationPageDto(result.Items.Select(i => ApplicationDtos.Summary(i)).ToList(), result.Page, result.PageSize, result.HasMore));
    }

    [HttpGet("{id:guid}"), EnableRateLimiting("application-read-candidate")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var a = await queries.GetOwnViewAsync(UserId(), id, ct);
        if (a is null) return Missing();
        Response.Headers.ETag = JobApiSupport.ETag(a.RowVersion);
        var summary = a.Summary;
        return Ok(new ApplicationDtos.ApplicationDetailDto(summary.Id, summary.JobId, summary.JobTitle, summary.OrganizationName, summary.Status,
            summary.CurrentStage, summary.AppliedAt, summary.WithdrawnAt, a.WithdrawReason, a.CoverLetter,
            new ApplicationDtos.ConsentDto(a.ShareContactInfo, a.ShareProfileDetails, a.ConsentAt, a.ConsentVersion),
            new ApplicationDtos.ResumeRefDto(a.ResumeContentType, a.ResumeSizeBytes),
            new ApplicationDtos.SnapshotDto(ApplicationDtos.Parse(a.CoreSnapshot), ApplicationDtos.Parse(a.DetailsSnapshot), ApplicationDtos.Parse(a.ContactSnapshot)),
            a.Timeline.Select(t => new ApplicationDtos.TimelineDto(t.Type, t.At, t.StageName)).ToList()));
    }

    [HttpPost("{id:guid}/withdraw"), EnableRateLimiting("application-withdraw")]
    public async Task<IActionResult> Withdraw(Guid id, CancellationToken ct, [FromBody] WithdrawRequest? request = null)
    {
        // Absent header -> null (428 after the ownership check); present but malformed -> a value that can never match (412).
        uint? ifMatch = null;
        if (Request.Headers.TryGetValue("If-Match", out var header) && header.Count > 0)
            ifMatch = JobApiSupport.TryParseIfMatch(header.ToString(), out var version) ? version : uint.MaxValue;

        WithdrawResult result;
        try { result = await applications.WithdrawAsync(UserId(), id, ifMatch, request?.Reason, Ip(), ct); }
        catch (ApplicationValidationException e)
        {
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [e.Field] = [e.Message] }));
        }

        switch (result.Outcome)
        {
            case WithdrawOutcome.Withdrawn:
            case WithdrawOutcome.AlreadyWithdrawn:
                Response.Headers.ETag = JobApiSupport.ETag(result.Application!.RowVersion);
                return Ok(ApplicationDtos.Summary(result.Application!));
            case WithdrawOutcome.NotFound: return Missing();
            case WithdrawOutcome.PreconditionRequired:
                return Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match header is required.");
            case WithdrawOutcome.NotWithdrawable:
            {
                // Rejected or Hired: terminal states owned by the organization; the candidate can no longer withdraw.
                var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, StatusCodes.Status409Conflict, "This application can no longer be withdrawn.");
                problem.Extensions["code"] = "not_withdrawable";
                return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict, ContentTypes = { "application/problem+json" } };
            }
            default:
                return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The application was modified; reload and retry.");
        }
    }
}
