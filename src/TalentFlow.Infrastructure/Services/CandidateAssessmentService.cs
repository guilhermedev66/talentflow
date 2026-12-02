using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum CandidateAssessmentOutcome
{
    Done, Unchanged, Replayed, NotFound, PreconditionRequired, PreconditionFailed, IdempotencyMismatch, Conflict
}

public sealed record CandidateAssessmentResult(CandidateAssessmentOutcome Outcome, AssessmentAssignment? Assignment = null, string? Code = null);

/// <summary>
/// The candidate's side: read, start, save a draft, submit. Lock order (docs/SECURITY.md): advisory(user) -> Job FOR SHARE -> Application FOR UPDATE
/// -> Assignment FOR UPDATE. AspNetUsers is never locked. Answers: 404 -> 428/412 -> 409 -> 400. Every instant comes from the server clock.
/// The candidate never receives a score, points or the answer key; <c>OrganizationId</c> of every write is copied from the locked application.
/// </summary>
public sealed class CandidateAssessmentService(ApplicationDbContext db, ICurrentTenant tenant, TimeProvider time,
    CandidateApplicationQueries applications, CandidateAssessmentQueries queries)
{
    // ----- reads (with the lazy expiry check) -----

    public async Task<CandidateAssessmentDetail?> GetAsync(Guid userId, Guid assignmentId, CancellationToken ct)
    {
        if (await queries.FindOwnRefAsync(userId, assignmentId, ct) is null) return null;
        await queries.ExpireIfDueAsync(assignmentId, time.GetUtcNow(), ct);
        return await queries.GetOwnAsync(userId, assignmentId, ct);
    }

    public async Task<CandidateAssessmentPage> ListAsync(Guid userId, int page, int pageSize, CancellationToken ct)
    {
        await queries.ExpireOwnDueAsync(userId, time.GetUtcNow(), 50, ct);   // only THIS candidate's rows; the global batch belongs to AssessmentExpiryService (M6 O1)
        return await queries.ListOwnAsync(userId, page, pageSize, ct);
    }

    // ----- start (idempotent) -----

    public Task<CandidateAssessmentResult> StartAsync(Guid userId, Guid assignmentId, bool acceptNotice, string? ip, CancellationToken ct) =>
        RunAsync(userId, assignmentId, ct, async ctx =>
        {
            var version = await queries.GetVersionAsync(ctx.Assignment.VersionId, ct);
            var started = ctx.Assignment.Start(version?.TimeLimitMinutes, acceptNotice, ctx.Now);
            if (!started) return new CandidateAssessmentResult(CandidateAssessmentOutcome.Unchanged, ctx.Assignment);
            db.AuditEvents.Add(new AuditEvent(ctx.Now, userId, ctx.Application.OrganizationId, "assessment.started", "AssessmentAssignment", ctx.Assignment.Id.ToString(), ip));
            return null;
        });

    // ----- draft -----

    public Task<CandidateAssessmentResult> SaveDraftAsync(Guid userId, Guid assignmentId, uint? ifMatch, IReadOnlyList<AnswerInput>? answers, CancellationToken ct) =>
        RunAsync(userId, assignmentId, ct, async ctx =>
        {
            ctx.Assignment.EnsureAnswerable(ctx.Now);
            var frozen = await queries.LoadFrozenAsync(ctx.Assignment.VersionId, ct);
            var valid = AnswerRules.Validate(frozen, answers, complete: false);
            ctx.Assignment.SaveDraft(ctx.Now);
            await ReplaceAnswersAsync(ctx, valid, ct);
            return null;
        }, ifMatch, requireIfMatch: true);

    // ----- submit (single, idempotent per key) -----

    public Task<CandidateAssessmentResult> SubmitAsync(Guid userId, Guid assignmentId, string? idempotencyKey, IReadOnlyList<AnswerInput>? answers, string? ip, CancellationToken ct)
    {
        var bodyHash = HashBody(answers);
        return RunAsync(userId, assignmentId, ct, async ctx =>
        {
            var a = ctx.Assignment;
            ctx.Assignment.EnsureAnswerable(ctx.Now);
            var frozen = await queries.LoadFrozenAsync(a.VersionId, ct);
            var input = answers ?? await SavedDraftAsync(a.Id, ct);
            var valid = AnswerRules.Validate(frozen, input, complete: true);
            a.Submit(ctx.Now, idempotencyKey, bodyHash);
            await ReplaceAnswersAsync(ctx, valid, ct);
            var (score, max) = AssessmentScoring.Compute(frozen, valid);   // once, here, from the frozen version only
            db.AssessmentResults.Add(new AssessmentResult(a, score, max, ctx.Now));
            db.AuditEvents.Add(new AuditEvent(ctx.Now, userId, ctx.Application.OrganizationId, "assessment.submitted", "AssessmentAssignment", a.Id.ToString(), ip));
            return null;
        }, replayKey: idempotencyKey, replayHash: bodyHash);
    }

    // ---------------------------------------------------------------------------------------------------------------------------

    private sealed record Context(JobApplication Application, AssessmentAssignment Assignment, DateTimeOffset Now);

    /// <summary>
    /// Shared transaction: locks, ownership, preconditions, eligibility (application Active, at an Assessment stage, job not archived), lazy
    /// expiry, then <paramref name="work"/>. <paramref name="work"/> returns a final result or null to save and report Done.
    /// </summary>
    private async Task<CandidateAssessmentResult> RunAsync(Guid userId, Guid assignmentId, CancellationToken ct, Func<Context, Task<CandidateAssessmentResult?>> work,
        uint? ifMatch = null, bool requireIfMatch = false, string? replayKey = null, string? replayHash = null)
    {
        var now = Micros(time.GetUtcNow());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(AdvisoryLocks.AssessmentScope, userId, ct);

        var reference = await queries.FindOwnRefAsync(userId, assignmentId, ct);                         // 404: ownership, through the application
        if (reference is null || !await applications.LockJobSharedAsync(reference.JobId, ct)) return new(CandidateAssessmentOutcome.NotFound);
        var application = await applications.LockOwnAsync(userId, reference.ApplicationId, ct);
        if (application is null) return new(CandidateAssessmentOutcome.NotFound);
        tenant.OrganizationId = application.OrganizationId;                                               // server-resolved, never from the client
        var assignment = await queries.LockAssignmentAsync(assignmentId, application.Id, ct);
        if (assignment is null) return new(CandidateAssessmentOutcome.NotFound);

        // Idempotent submit replay is decided before anything else about state.
        if (assignment.Status == AssignmentStatus.Submitted && replayKey is not null)
        {
            if (assignment.IsReplay(replayKey, now))
                return assignment.SameBodyAs(replayHash)
                    ? new(CandidateAssessmentOutcome.Replayed, assignment)
                    : new(CandidateAssessmentOutcome.IdempotencyMismatch);
        }
        if (requireIfMatch)                                                                                // 428/412
        {
            if (ifMatch is null) return new(CandidateAssessmentOutcome.PreconditionRequired);
            if (assignment.RowVersion != ifMatch) return new(CandidateAssessmentOutcome.PreconditionFailed);
        }

        // 409: eligibility and lazy expiry. An expiry found here is persisted (and the draft removed) before answering.
        if (assignment.IsOpen && assignment.IsPastDeadline(now))
        {
            assignment.Expire(now);
            await queries.DeleteAnswersAsync(assignment.Id, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Conflict("assessment_expired");
        }
        if (assignment.Status == AssignmentStatus.Submitted) return Conflict("assessment_already_submitted");
        if (assignment.Status == AssignmentStatus.Expired) return Conflict("assessment_expired");
        if (assignment.Status == AssignmentStatus.Cancelled) return Conflict("assessment_not_open");
        if (application.Status != ApplicationStatus.Active) return Conflict("application_not_active");
        var job = await db.Jobs.AsNoTracking().Where(j => j.Id == application.JobId).Select(j => (JobStatus?)j.Status).FirstOrDefaultAsync(ct);
        if (job is null or JobStatus.Archived) return Conflict("job_archived");
        var atAssessment = await db.JobStages.AsNoTracking().AnyAsync(s => s.Id == application.CurrentStageId && s.JobId == application.JobId && s.Kind == StageKind.Assessment, ct);
        if (!atAssessment) return Conflict("stage_not_assessment");

        CandidateAssessmentResult? final;
        try { final = await work(new Context(application, assignment, now)); }
        catch (AssessmentStateException e) { return Conflict(e.Code); }
        if (final is not null) { await tx.CommitAsync(ct); return final; }
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(CandidateAssessmentOutcome.PreconditionFailed); }
        return new(CandidateAssessmentOutcome.Done, assignment);
    }

    private async Task ReplaceAnswersAsync(Context ctx, IReadOnlyList<ValidatedAnswer> valid, CancellationToken ct)
    {
        await queries.DeleteAnswersAsync(ctx.Assignment.Id, ct);
        foreach (var v in valid)
        {
            var answer = new AssessmentAnswer(ctx.Assignment, v.QuestionId, v.Text, ctx.Now);
            db.AssessmentAnswers.Add(answer);
            foreach (var optionId in v.OptionIds) db.AssessmentAnswerOptions.Add(new AssessmentAnswerOption(answer, optionId));
        }
    }

    private async Task<IReadOnlyList<AnswerInput>> SavedDraftAsync(Guid assignmentId, CancellationToken ct)
    {
        var answers = await db.AssessmentAnswers.AsNoTracking().Where(a => a.AssignmentId == assignmentId).ToListAsync(ct);
        var ids = answers.Select(a => a.Id).ToList();
        var chosen = await db.AssessmentAnswerOptions.AsNoTracking().Where(o => ids.Contains(o.AnswerId)).ToListAsync(ct);
        return answers.Select(a => new AnswerInput(a.QuestionId, chosen.Where(o => o.AnswerId == a.Id).Select(o => o.OptionId).ToList(), a.Text)).ToList();
    }

    /// <summary>Canonical digest of the submitted body (order independent). A submit without a body hashes the constant "draft".</summary>
    private static string HashBody(IReadOnlyList<AnswerInput>? answers)
    {
        var text = answers is null
            ? "draft"
            : string.Join('\n', answers.Where(a => a is not null).OrderBy(a => a.QuestionId).Select(a =>
                $"{a.QuestionId:N}|{string.Join(',', (a.SelectedOptionIds ?? []).OrderBy(x => x).Select(x => x.ToString("N")))}|{a.Text}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>PostgreSQL keeps microseconds; truncating up front makes the value stored and the value answered identical (replays are byte-equal).</summary>
    private static DateTimeOffset Micros(DateTimeOffset value) => new(value.Ticks - value.Ticks % 10, value.Offset);

    private static CandidateAssessmentResult Conflict(string code) => new(CandidateAssessmentOutcome.Conflict, null, code);
}
