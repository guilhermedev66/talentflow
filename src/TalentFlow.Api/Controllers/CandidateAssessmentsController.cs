using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Domain.Assessments;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// The candidate's own assessments. The caller is resolved ONLY from the token subject; there is no organization in the route and
/// X-Organization-Id is ignored (a candidate has no tenant). Everything is read through <see cref="CandidateAssessmentQueries"/> with the owner
/// condition through the application. The candidate never receives the answer key, points, a score or any organization/version id; before
/// the start only metadata is returned, the questions exist only while the assignment is InProgress.
/// </summary>
[ApiController]
[Authorize(Roles = "Candidate")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/candidates/me/assessments")]
public sealed class CandidateAssessmentsController(CandidateAssessmentService service) : ControllerBase
{
    private const int MaxPageSize = 50, MaxDepth = 1000;

    public sealed record StartRequest(bool AcceptNotice);
    public sealed record AnswerDto(Guid QuestionId, List<Guid>? SelectedOptionIds, string? Text);
    public sealed record AnswersRequest(List<AnswerDto>? Answers);

    public sealed record AssessmentDto(Guid Id, Guid ApplicationId, string JobTitle, string OrganizationName, string Title, string Status, DateTimeOffset AssignedAt,
        DateTimeOffset DueAt, DateTimeOffset? StartedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? SubmittedAt, int? TimeLimitMinutes, int QuestionCount);
    public sealed record AssessmentPageDto(IReadOnlyList<AssessmentDto> Items, int Page, int PageSize, bool HasMore);
    public sealed record DetailDto(AssessmentDto Assessment, string NoticeVersion, IReadOnlyList<CandidateQuestion>? Questions, IReadOnlyList<CandidateAnswer>? Answers);

    [HttpGet, EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page < 1) return this.Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > MaxPageSize) return this.Invalid("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");
        if ((long)page * pageSize > MaxDepth) return this.Invalid("page", "Requested page is too deep.");
        var result = await service.ListAsync(this.UserId(), page, pageSize, ct);
        return Ok(new AssessmentPageDto(result.Items.Select(Map).ToList(), result.Page, result.PageSize, result.HasMore));
    }

    [HttpGet("{assignmentId:guid}"), EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> Get(Guid assignmentId, CancellationToken ct)
    {
        var detail = await service.GetAsync(this.UserId(), assignmentId, ct);
        return detail is null ? this.NotFoundProblem() : Detail(detail);
    }

    /// <summary>Starts the clock (idempotent: a repeat returns the same times). The notice must be accepted.</summary>
    [HttpPost("{assignmentId:guid}/start"), EnableRateLimiting("assessment-candidate")]
    public async Task<IActionResult> Start(Guid assignmentId, CancellationToken ct, [FromBody] StartRequest? request = null)
    {
        try
        {
            var result = await service.StartAsync(this.UserId(), assignmentId, request?.AcceptNotice ?? false, this.Ip(), ct);
            if (result.Outcome is not (CandidateAssessmentOutcome.Done or CandidateAssessmentOutcome.Unchanged)) return Map(result);
            var detail = await service.GetAsync(this.UserId(), assignmentId, ct);
            return detail is null ? this.NotFoundProblem() : Detail(detail);
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
    }

    /// <summary>Saves the draft (replaces all saved answers). If-Match required. The recruiter never sees drafts.</summary>
    [HttpPut("{assignmentId:guid}/answers"), EnableRateLimiting("assessment-candidate"), RequestSizeLimit(AssessmentLimits.MaxRequestBytes)]
    public async Task<IActionResult> SaveDraft(Guid assignmentId, [FromBody] AnswersRequest? request, CancellationToken ct)
    {
        try
        {
            var result = await service.SaveDraftAsync(this.UserId(), assignmentId, this.IfMatch(), ToInput(request?.Answers) ?? [], ct);
            if (result.Outcome != CandidateAssessmentOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Assignment!.RowVersion);
            return Ok(new { status = result.Assignment.Status.ToString(), savedAt = result.Assignment.DraftSavedAt });
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
    }

    /// <summary>Single submission. Idempotency-Key (optional, 24 h) gives a replay of the original answer. The answer never contains a score.</summary>
    [HttpPost("{assignmentId:guid}/submit"), EnableRateLimiting("assessment-candidate"), RequestSizeLimit(AssessmentLimits.MaxRequestBytes)]
    public async Task<IActionResult> Submit(Guid assignmentId, CancellationToken ct, [FromBody] AnswersRequest? request = null,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey = null)
    {
        if (idempotencyKey is { Length: > AssessmentLimits.MaxIdempotencyKeyLength }) return this.Invalid("idempotencyKey", "Idempotency-Key is too long.");
        try
        {
            var result = await service.SubmitAsync(this.UserId(), assignmentId, string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim(),
                ToInput(request?.Answers), this.Ip(), ct);
            if (result.Outcome is not (CandidateAssessmentOutcome.Done or CandidateAssessmentOutcome.Replayed)) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Assignment!.RowVersion);
            return Ok(new { status = result.Assignment.Status.ToString(), submittedAt = result.Assignment.SubmittedAt });
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
    }

    private IActionResult Detail(CandidateAssessmentDetail d)
    {
        Response.Headers.ETag = AssessmentApiSupport.ETag(d.RowVersion);
        return Ok(new DetailDto(Map(d.Summary), d.NoticeVersion, d.Questions, d.Answers));
    }

    private IActionResult Map(CandidateAssessmentResult result) => result.Outcome switch
    {
        CandidateAssessmentOutcome.NotFound => this.NotFoundProblem(),
        CandidateAssessmentOutcome.PreconditionRequired => this.Precondition(required: true),
        CandidateAssessmentOutcome.PreconditionFailed => this.Precondition(required: false),
        CandidateAssessmentOutcome.IdempotencyMismatch => this.Coded(StatusCodes.Status422UnprocessableEntity, "idempotency_key_reused",
            "The Idempotency-Key was already used with a different request."),
        _ => this.ConflictCode(result.Code ?? "conflict")
    };

    private static AssessmentDto Map(CandidateAssessmentSummary s) => new(s.Id, s.ApplicationId, s.JobTitle, s.OrganizationName, s.Title, s.Status, s.AssignedAt, s.DueAt,
        s.StartedAt, s.ExpiresAt, s.SubmittedAt, s.TimeLimitMinutes, s.QuestionCount);

    private static IReadOnlyList<AnswerInput>? ToInput(List<AnswerDto>? answers) =>
        answers?.Select(a => new AnswerInput(a?.QuestionId ?? Guid.Empty, a?.SelectedOptionIds, a?.Text)).ToList();
}
