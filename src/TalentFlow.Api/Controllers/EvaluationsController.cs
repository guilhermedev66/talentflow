using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>Everything the feedback controllers (evaluations and notes) resolve before they act, always inside the caller's tenant.</summary>
public sealed record FeedbackContext(Job Job, JobApplication Application, bool IsAdmin);

/// <summary>
/// Shared plumbing for the internal-feedback controllers. The hierarchy org -> job -> application is resolved with the composite
/// predicates and the normal tenant filter; writes take Job FOR SHARE then Application FOR SHARE (stage moves take the application
/// FOR UPDATE, so they serialize). Organization and membership are re-checked inside the transaction. AspNetUsers is never locked.
/// </summary>
[ApiController]
public abstract class FeedbackControllerBase(ApplicationDbContext db, TimeProvider time) : ControllerBase
{
    protected ApplicationDbContext Db { get; } = db;
    protected TimeProvider Time { get; } = time;

    protected Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    protected string? Ip() => HttpContext.Connection.RemoteIpAddress?.ToString();

    protected IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found",
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    protected IActionResult Conflict(string code, string title) => Problem(statusCode: StatusCodes.Status409Conflict, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = code });

    protected IActionResult Invalid(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));

    /// <summary>Resolves job and application and re-validates organization and actor membership. A miss anywhere is a uniform 404.</summary>
    protected async Task<(FeedbackContext? Context, IActionResult? Error)> ResolveAsync(Guid orgId, Guid jobId, Guid applicationId, bool lockShared, CancellationToken ct,
        bool hideOwnApplication = true)
    {
        var actor = UserId();
        Job? job;
        if (lockShared)
            job = await Db.Jobs.FromSqlInterpolated($"""
                    SELECT *, xmin FROM "Jobs" WHERE "Id" = {jobId} AND "OrganizationId" = {orgId} FOR SHARE
                    """).AsNoTracking().FirstOrDefaultAsync(ct);
        else
            job = await Db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId && j.OrganizationId == orgId, ct);
        if (job is null) return (null, Missing());

        if (!await Db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)) return (null, Missing());
        var role = await Db.Memberships.AsNoTracking().Where(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null)
            .Select(m => (OrganizationRole?)m.Role).FirstOrDefaultAsync(ct);
        if (role is null) return (null, Missing());

        JobApplication? app;
        if (lockShared)
            app = await Db.Applications.FromSqlInterpolated($"""
                    SELECT *, xmin FROM "Applications" WHERE "Id" = {applicationId} AND "JobId" = {jobId} AND "OrganizationId" = {orgId} FOR SHARE
                    """).AsNoTracking().FirstOrDefaultAsync(ct);
        else
            app = await Db.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId && a.JobId == jobId && a.OrganizationId == orgId, ct);
        // The candidate's own application is absent for every recruiter route (uniform 404). Only the two create routes opt out: they answer
        // their documented 409 conflict_of_interest right after this call.
        if (app is null || (hideOwnApplication && app.IsOwnedBy(actor))) return (null, Missing());
        return (new FeedbackContext(job, app, role == OrganizationRole.OrganizationAdmin), null);
    }

    /// <summary>Display names, only for ACTIVE members of the same organization. Never user ids.</summary>
    protected async Task<Dictionary<Guid, string>> DisplayNamesAsync(Guid orgId, IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
        await (from m in Db.Memberships.AsNoTracking()
               join u in Db.Users.AsNoTracking() on m.UserId equals u.Id
               where m.OrganizationId == orgId && m.RemovedAt == null && userIds.Contains(m.UserId)
               select new { u.Id, u.DisplayName }).ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct);

    protected static bool IsUniqueViolation(DbUpdateException e) =>
        e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };
}

[Authorize(Policy = "OrganizationRouteMember")]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/applications/{applicationId:guid}/evaluations")]
public sealed class EvaluationsController(ApplicationDbContext db, TimeProvider time) : FeedbackControllerBase(db, time)
{
    public sealed record CriterionDto(string? Criterion, int Score);
    public sealed record EvaluationRequest(Guid StageId, string? Recommendation, List<CriterionDto>? CriteriaScores, string? Comment);
    public sealed record EvaluationUpdateRequest(string? Recommendation, List<CriterionDto>? CriteriaScores, string? Comment);
    public sealed record EvaluatorInfo(string? DisplayName);
    public sealed record EvaluationItem(Guid Id, Guid StageId, string? StageName, string Recommendation, IReadOnlyList<CriterionDto> CriteriaScores,
        string? Comment, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool IsMine, EvaluatorInfo Evaluator);
    public sealed record RecommendationCounts(int StrongNo, int No, int Yes, int StrongYes);
    public sealed record StageSummary(Guid StageId, string? StageName, RecommendationCounts Counts);
    public sealed record EvaluationListResponse(IReadOnlyList<EvaluationItem> Items, IReadOnlyList<StageSummary> Summary);

    [HttpGet, EnableRateLimiting("pipeline-read")]
    public async Task<IActionResult> List(Guid orgId, Guid jobId, Guid applicationId, CancellationToken ct)
    {
        var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
        if (ctx is null) return error!;
        var me = UserId();
        var all = await Db.Evaluations.AsNoTracking()
            .Where(e => e.ApplicationId == applicationId && e.JobId == jobId && e.OrganizationId == orgId).ToListAsync(ct);

        // Anti-anchoring: other evaluators are visible for a stage only after the caller submitted their own for THAT stage.
        // OrganizationAdmin sees everything. The same visibility applies to the counts; there is no aggregate score and no ordering by it.
        var mineStages = all.Where(e => e.EvaluatorUserId == me).Select(e => e.StageId).ToHashSet();
        var visible = all.Where(e => ctx.IsAdmin || e.EvaluatorUserId == me || mineStages.Contains(e.StageId))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToList();

        var stageIds = visible.Select(e => e.StageId).Distinct().ToList();
        var stageNames = await Db.JobStages.AsNoTracking().Where(s => s.JobId == jobId && stageIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var names = await DisplayNamesAsync(orgId, visible.Select(e => e.EvaluatorUserId).Distinct().ToList(), ct);

        var items = visible.Select(e => new EvaluationItem(e.Id, e.StageId, stageNames.GetValueOrDefault(e.StageId), e.Recommendation.ToString(),
            e.Scores().Select(s => new CriterionDto(s.Criterion, s.Score)).ToList(), e.Comment, e.CreatedAt, e.UpdatedAt, e.EvaluatorUserId == me,
            new EvaluatorInfo(names.GetValueOrDefault(e.EvaluatorUserId)))).ToList();
        var summary = visible.GroupBy(e => e.StageId).Select(g => new StageSummary(g.Key, stageNames.GetValueOrDefault(g.Key), new RecommendationCounts(
            g.Count(x => x.Recommendation == Recommendation.StrongNo), g.Count(x => x.Recommendation == Recommendation.No),
            g.Count(x => x.Recommendation == Recommendation.Yes), g.Count(x => x.Recommendation == Recommendation.StrongYes)))).ToList();
        return Ok(new EvaluationListResponse(items, summary));
    }

    [HttpPost, EnableRateLimiting("pipeline-feedback")]
    public async Task<IActionResult> Create(Guid orgId, Guid jobId, Guid applicationId, EvaluationRequest request, CancellationToken ct)
    {
        var actor = UserId();
        try
        {
            var recommendation = JobApiSupport.ParseEnum<Recommendation>(request.Recommendation, "recommendation");
            await using var tx = await Db.Database.BeginTransactionAsync(ct);
            var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: true, ct, hideOwnApplication: false);
            if (ctx is null) return error!;
            if (ctx.Job.Status == JobStatus.Archived) return Conflict("job_archived", "The job is archived.");
            if (request.StageId == Guid.Empty || !await Db.JobStages.AnyAsync(s => s.Id == request.StageId && s.JobId == jobId, ct)) return Missing();
            // A user who also applied to THIS job (legacy data) can never evaluate it.
            if (await Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor, ct)) return Conflict("conflict_of_interest", "This action is not allowed.");
            if (await Db.Evaluations.AnyAsync(e => e.ApplicationId == applicationId && e.StageId == request.StageId && e.EvaluatorUserId == actor, ct))
                return Conflict("evaluation_exists", "An evaluation for this stage already exists.");

            var now = Time.GetUtcNow();
            var evaluation = new Evaluation(ctx.Application, request.StageId, actor, recommendation, Scores(request.CriteriaScores), request.Comment, now);
            Db.Evaluations.Add(evaluation);
            Db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "evaluation.created", "Evaluation", evaluation.Id.ToString(), Ip()));   // ids only
            try { await Db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
            catch (DbUpdateException e) when (IsUniqueViolation(e))
            {
                await tx.RollbackAsync(ct);
                Db.ChangeTracker.Clear();
                return Conflict("evaluation_exists", "An evaluation for this stage already exists.");
            }
            Response.Headers.ETag = JobApiSupport.ETag(evaluation.RowVersion);
            return Created($"/api/organizations/{orgId}/jobs/{jobId}/applications/{applicationId}/evaluations/{evaluation.Id}", ToItem(evaluation, actor, null));
        }
        catch (JobValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationStateException) { return Conflict("invalid_state", "The application does not accept evaluations."); }
    }

    [HttpPut("{evaluationId:guid}"), EnableRateLimiting("pipeline-feedback")]
    public async Task<IActionResult> Update(Guid orgId, Guid jobId, Guid applicationId, Guid evaluationId, EvaluationUpdateRequest request, CancellationToken ct)
    {
        var actor = UserId();
        try
        {
            var recommendation = JobApiSupport.ParseEnum<Recommendation>(request.Recommendation, "recommendation");
            await using var tx = await Db.Database.BeginTransactionAsync(ct);
            var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: true, ct);
            if (ctx is null) return error!;
            var evaluation = await Db.Evaluations.FromSqlInterpolated($"""
                    SELECT *, xmin FROM "Evaluations" WHERE "Id" = {evaluationId} AND "ApplicationId" = {applicationId} AND "JobId" = {jobId}
                    AND "OrganizationId" = {orgId} FOR UPDATE
                    """).FirstOrDefaultAsync(ct);
            if (evaluation is null || evaluation.EvaluatorUserId != actor) return Missing();          // only the author; others get 404
            if (!JobApiSupport.TryParseIfMatch(Request.Headers.IfMatch.ToString(), out var version))
                return string.IsNullOrWhiteSpace(Request.Headers.IfMatch.ToString())
                    ? Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match is required.")
                    : Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource has changed.");
            if (evaluation.RowVersion != version) return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource has changed.");
            if (await Db.Applications.AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor, ct)) return Conflict("conflict_of_interest", "This action is not allowed.");
            if (ctx.Job.Status == JobStatus.Archived) return Conflict("job_archived", "The job is archived.");

            var now = Time.GetUtcNow();
            evaluation.Update(ctx.Application, recommendation, Scores(request.CriteriaScores), request.Comment, now);
            Db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "evaluation.updated", "Evaluation", evaluation.Id.ToString(), Ip()));
            try { await Db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The resource has changed."); }
            Response.Headers.ETag = JobApiSupport.ETag(evaluation.RowVersion);
            return Ok(ToItem(evaluation, actor, null));
        }
        catch (JobValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationValidationException e) { return Invalid(e.Field, e.Message); }
        catch (ApplicationStateException) { return Conflict("invalid_state", "The application does not accept evaluations."); }
    }

    private static List<CriterionScore>? Scores(List<CriterionDto>? items) => items?.Select(i => new CriterionScore(i.Criterion ?? string.Empty, i.Score)).ToList();

    private static EvaluationItem ToItem(Evaluation e, Guid me, string? stageName) => new(e.Id, e.StageId, stageName, e.Recommendation.ToString(),
        e.Scores().Select(s => new CriterionDto(s.Criterion, s.Score)).ToList(), e.Comment, e.CreatedAt, e.UpdatedAt, e.EvaluatorUserId == me, new EvaluatorInfo(null));
}
