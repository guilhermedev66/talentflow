using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Recruiter side of the assessments of ONE application. Resolution is org -> job -> application -> assignment with the composite predicate
/// and the tenant filter; the candidate's own application is a uniform 404 (<see cref="FeedbackControllerBase.ResolveAsync"/>). The answers
/// and the objective score exist ONLY in the detail route and only when all of these hold: the assignment is Submitted, the application is
/// Active or Hired (Rejected and Withdrawn hide them), and the caller is an OrganizationAdmin or already submitted their OWN evaluation for the
/// assessment stage (anti-anchoring, M5). Reading revealed answers is audited (ids only). Nothing here moves, rejects, orders or filters.
/// </summary>
[Authorize(Policy = "OrganizationRouteMember")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/applications/{applicationId:guid}/assessments")]
public sealed class ApplicationAssessmentsController(ApplicationDbContext db, TimeProvider time, AssessmentAssignmentService service) : FeedbackControllerBase(db, time)
{
    public sealed record AssignRequest(Guid? VersionId, int? DueInDays);
    public sealed record AssignmentSummary(Guid Id, Guid VersionId, string Title, int VersionNumber, string Status, DateTimeOffset AssignedAt, DateTimeOffset DueAt,
        DateTimeOffset? StartedAt, DateTimeOffset? SubmittedAt, DateTimeOffset? CancelledAt, DateTimeOffset? ExpiredAt);
    public sealed record AnswerView(Guid QuestionId, int Order, string Kind, string Prompt, IReadOnlyList<string> SelectedOptions, string? Text);
    public sealed record ResultView(int? ObjectiveScore, int? ObjectiveMax);
    public sealed record AssignmentDetail(AssignmentSummary Assignment, string Reveal, IReadOnlyList<AnswerView>? Answers, ResultView? Result);

    [HttpPost, EnableRateLimiting("assessment-assign")]
    public async Task<IActionResult> Assign(Guid orgId, Guid jobId, Guid applicationId, [FromBody] AssignRequest? request, CancellationToken ct)
    {
        if (request?.VersionId is not { } versionId || versionId == Guid.Empty) return this.Invalid("versionId", "versionId is required.");
        if (request.DueInDays is not { } days) return this.Invalid("dueInDays", "dueInDays is required.");
        try
        {
            var result = await service.AssignAsync(orgId, jobId, applicationId, versionId, days, this.UserId(), this.Ip(), ct);
            if (result.Outcome != AssignmentOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Assignment!.RowVersion);
            return StatusCode(StatusCodes.Status201Created, await SummaryAsync(result.Assignment, ct));
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
    }

    [HttpGet, EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> List(Guid orgId, Guid jobId, Guid applicationId, CancellationToken ct, [FromQuery] string? sort = null, [FromQuery] string? minScore = null)
    {
        // No sorting or filtering over assessments, ever (binding I5): the list has one fixed order.
        if (sort is not null) return this.Invalid("sort", "sort is not supported.");
        if (minScore is not null) return this.Invalid("minScore", "minScore is not supported.");
        var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
        if (ctx is null) return error!;
        var rows = await (from a in Db.AssessmentAssignments.AsNoTracking()
                          join v in Db.QuestionnaireVersions.AsNoTracking() on a.VersionId equals v.Id
                          where a.ApplicationId == applicationId && a.JobId == jobId
                          orderby a.AssignedAt, a.Id
                          select new AssignmentSummary(a.Id, a.VersionId, v.Title, v.Number, a.Status.ToString(), a.AssignedAt, a.DueAt, a.StartedAt, a.SubmittedAt,
                              a.CancelledAt, a.ExpiredAt)).ToListAsync(ct);
        return Ok(rows);   // neutral status only: no answers, no score
    }

    [HttpGet("{assignmentId:guid}"), EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> Get(Guid orgId, Guid jobId, Guid applicationId, Guid assignmentId, CancellationToken ct)
    {
        var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
        if (ctx is null) return error!;
        var assignment = await Db.AssessmentAssignments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == assignmentId && a.ApplicationId == applicationId && a.JobId == jobId, ct);
        if (assignment is null) return Missing();
        // Someone who is taking this very version (their own assignment, any application) must not read a PEER's prompts, answers or score of it.
        var reader = this.UserId();
        if (await Db.AssessmentAssignments.AsNoTracking().AnyAsync(a => a.VersionId == assignment.VersionId
                && Db.Applications.Any(x => x.Id == a.ApplicationId && x.CandidateUserId == reader), ct))
            return Missing();
        var summary = await SummaryAsync(assignment, ct);
        Response.Headers.ETag = AssessmentApiSupport.ETag(assignment.RowVersion);

        if (assignment.Status != AssignmentStatus.Submitted) return Ok(new AssignmentDetail(summary, "NotSubmitted", null, null));
        if (ctx.Application.Status is not (ApplicationStatus.Active or ApplicationStatus.Hired)) return Ok(new AssignmentDetail(summary, "Hidden", null, null));
        var actor = this.UserId();
        if (!ctx.IsAdmin && !await Db.Evaluations.AsNoTracking().AnyAsync(e => e.ApplicationId == applicationId && e.StageId == assignment.StageId && e.EvaluatorUserId == actor, ct))
            return Ok(new AssignmentDetail(summary, "PendingOwnEvaluation", null, null));

        var questions = await Db.Questions.AsNoTracking().Where(q => q.VersionId == assignment.VersionId).OrderBy(q => q.Order).ToListAsync(ct);
        var options = await Db.QuestionOptions.AsNoTracking().Where(o => o.VersionId == assignment.VersionId).ToDictionaryAsync(o => o.Id, ct);
        var answers = await Db.AssessmentAnswers.AsNoTracking().Where(a => a.AssignmentId == assignmentId).ToListAsync(ct);
        var answerIds = answers.Select(a => a.Id).ToList();
        var chosen = await Db.AssessmentAnswerOptions.AsNoTracking().Where(o => answerIds.Contains(o.AnswerId)).ToListAsync(ct);
        var result = await Db.AssessmentResults.AsNoTracking().FirstOrDefaultAsync(r => r.AssignmentId == assignmentId, ct);
        var views = questions.Select(q =>
        {
            var answer = answers.FirstOrDefault(a => a.QuestionId == q.Id);
            var texts = answer is null ? [] : chosen.Where(o => o.AnswerId == answer.Id).Select(o => options.TryGetValue(o.OptionId, out var op) ? op.Text : string.Empty).ToList();
            return new AnswerView(q.Id, q.Order, q.Kind.ToString(), q.Prompt, texts, answer?.Text);
        }).ToList();

        Db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), actor, orgId, "assessment.answers.read", "AssessmentAssignment", assignmentId.ToString(), this.Ip()));
        await Db.SaveChangesAsync(ct);
        return Ok(new AssignmentDetail(summary, "Visible", views, result is null ? null : new ResultView(result.ObjectiveScore, result.ObjectiveMax)));
    }

    [HttpPost("{assignmentId:guid}/cancel"), EnableRateLimiting("assessment-assign")]
    public async Task<IActionResult> Cancel(Guid orgId, Guid jobId, Guid applicationId, Guid assignmentId, CancellationToken ct)
    {
        var result = await service.CancelAsync(orgId, jobId, applicationId, assignmentId, this.IfMatch(), this.UserId(), this.Ip(), ct);
        if (result.Outcome != AssignmentOutcome.Done) return Map(result);
        Response.Headers.ETag = AssessmentApiSupport.ETag(result.Assignment!.RowVersion);
        return Ok(await SummaryAsync(result.Assignment, ct));
    }

    private async Task<AssignmentSummary> SummaryAsync(AssessmentAssignment a, CancellationToken ct)
    {
        var v = await Db.QuestionnaireVersions.AsNoTracking().Where(x => x.Id == a.VersionId).Select(x => new { x.Title, x.Number }).FirstAsync(ct);
        return new AssignmentSummary(a.Id, a.VersionId, v.Title, v.Number, a.Status.ToString(), a.AssignedAt, a.DueAt, a.StartedAt, a.SubmittedAt, a.CancelledAt, a.ExpiredAt);
    }

    private IActionResult Map(AssignmentResult result) => result.Outcome switch
    {
        AssignmentOutcome.NotFound => Missing(),
        AssignmentOutcome.PreconditionRequired => this.Precondition(required: true),
        AssignmentOutcome.PreconditionFailed => this.Precondition(required: false),
        _ => this.ConflictCode(result.Code ?? "conflict")
    };
}
