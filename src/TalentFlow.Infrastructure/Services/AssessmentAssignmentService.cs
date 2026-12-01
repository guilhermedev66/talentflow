using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum AssignmentOutcome { Done, NotFound, PreconditionRequired, PreconditionFailed, Conflict }
public sealed record AssignmentResult(AssignmentOutcome Outcome, AssessmentAssignment? Assignment = null, string? Code = null);

/// <summary>Cancels what is still open when an application stops being a live candidate (reject, withdraw, hire). Call it INSIDE the movement's transaction.</summary>
public static class AssessmentLifecycle
{
    /// <summary>
    /// Set-based and state-conditioned: only Pending/InProgress rows change, so a Submitted assignment can never be touched. The tenant must
    /// already be set on the context. Saved draft answers of the cancelled assignments are deleted (data minimization).
    /// </summary>
    public static async Task CancelOpenAssignmentsAsync(ApplicationDbContext db, Guid applicationId, DateTimeOffset now, CancellationToken ct)
    {
        var ids = await db.AssessmentAssignments.Where(a => a.ApplicationId == applicationId && (a.Status == AssignmentStatus.Pending || a.Status == AssignmentStatus.InProgress))
            .Select(a => a.Id).ToListAsync(ct);
        if (ids.Count == 0) return;
        await db.AssessmentAssignments.Where(a => ids.Contains(a.Id) && (a.Status == AssignmentStatus.Pending || a.Status == AssignmentStatus.InProgress))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AssignmentStatus.Cancelled).SetProperty(a => a.CancelledAt, now), ct);
        await DeleteDraftAnswersAsync(db, ids, ct);
    }

    public static async Task DeleteDraftAnswersAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> assignmentIds, CancellationToken ct)
    {
        await db.AssessmentAnswerOptions.Where(o => db.AssessmentAnswers.Any(a => a.Id == o.AnswerId && assignmentIds.Contains(a.AssignmentId))).ExecuteDeleteAsync(ct);
        await db.AssessmentAnswers.Where(a => assignmentIds.Contains(a.AssignmentId)).ExecuteDeleteAsync(ct);
    }
}

/// <summary>
/// Recruiter side of assignments: assign and cancel. Lock order: Job FOR SHARE -> Application FOR UPDATE -> Questionnaire FOR SHARE ->
/// Version FOR SHARE -> Assignment. Order of answers: 404 -> 428/412 -> 409 -> 400. A member who is the candidate of the application gets 404.
/// </summary>
public sealed class AssessmentAssignmentService(ApplicationDbContext db, TimeProvider time)
{
    public async Task<AssignmentResult> AssignAsync(Guid orgId, Guid jobId, Guid applicationId, Guid versionId, int dueInDays, Guid actor, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (job, app) = await LockHierarchyAsync(orgId, jobId, applicationId, actor, ct);
        if (job is null || app is null) return new(AssignmentOutcome.NotFound);

        // The version is resolved by the tenant filter: another organization's id is a plain 404, never a 400.
        var known = await db.QuestionnaireVersions.AsNoTracking().Where(v => v.Id == versionId).Select(v => new { v.QuestionnaireId }).FirstOrDefaultAsync(ct);
        if (known is null) return new(AssignmentOutcome.NotFound);
        var questionnaire = await db.Questionnaires.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Questionnaires" WHERE "Id" = {known.QuestionnaireId} AND "OrganizationId" = {orgId} FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        var version = questionnaire is null ? null : await db.QuestionnaireVersions.FromSqlInterpolated($"""
                SELECT *, xmin FROM "QuestionnaireVersions" WHERE "Id" = {versionId} AND "QuestionnaireId" = {known.QuestionnaireId} AND "OrganizationId" = {orgId} FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        if (questionnaire is null || version is null) return new(AssignmentOutcome.NotFound);
        // Conflict of interest: whoever is taking ANY version of this questionnaire never assigns it as a recruiter (decided under the questionnaire lock).
        if (await db.TakesQuestionnaireAsync(actor, known.QuestionnaireId, ct)) return new(AssignmentOutcome.NotFound);

        if (job.Status == JobStatus.Archived) return Conflict("job_archived");
        if (job.Status is not (JobStatus.Published or JobStatus.Paused or JobStatus.Closed)) return Conflict("job_not_open");
        if (app.Status != ApplicationStatus.Active) return Conflict("application_not_active");
        var stage = await db.JobStages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == app.CurrentStageId && s.JobId == jobId, ct);
        if (stage is null || stage.Kind != StageKind.Assessment) return Conflict("stage_not_assessment");
        if (questionnaire.ArchivedAt is not null) return Conflict("questionnaire_archived");
        if (version.Status != QuestionnaireVersionStatus.Published) return Conflict("version_not_published");

        var history = await db.AssessmentAssignments.AsNoTracking().Where(a => a.ApplicationId == applicationId)
            .Select(a => new { a.VersionId, a.Status, a.StartedAt }).ToListAsync(ct);
        if (history.Count >= AssessmentLimits.MaxAssignmentsPerApplication) return Conflict("limit_reached");
        if (history.Any(h => h.VersionId == versionId && h.Status is AssignmentStatus.Pending or AssignmentStatus.InProgress or AssignmentStatus.Submitted))
            return Conflict("already_assigned");
        if (history.Any(h => h.VersionId == versionId && h.StartedAt is not null)) return Conflict("reassign_not_allowed");   // a started attempt needs a NEW version
        if (await db.AssessmentAssignments.CountAsync(a => a.Status == AssignmentStatus.Pending || a.Status == AssignmentStatus.InProgress, ct)
            >= AssessmentLimits.MaxOpenAssignmentsPerOrganization)
            return Conflict("limit_reached");

        var assignment = AssessmentAssignment.Create(app, stage.Id, version, actor, dueInDays, now);
        db.AssessmentAssignments.Add(assignment);
        await NotificationOutbox.EnqueueAsync(db, app.CandidateUserId, app.OrganizationId, TalentFlow.Domain.Notifications.NotificationType.AssessmentAssigned,
            NotificationOutbox.Ids(("applicationId", app.Id), ("assignmentId", assignment.Id)), $"assessment:{assignment.Id:N}", now, ct);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.assigned", "AssessmentAssignment", assignment.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return Conflict("already_assigned"); }
        return new(AssignmentOutcome.Done, assignment);
    }

    public async Task<AssignmentResult> CancelAsync(Guid orgId, Guid jobId, Guid applicationId, Guid assignmentId, uint? ifMatch, Guid actor, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var (job, app) = await LockHierarchyAsync(orgId, jobId, applicationId, actor, ct);
        if (job is null || app is null) return new(AssignmentOutcome.NotFound);
        var assignment = await db.AssessmentAssignments.FromSqlInterpolated($"""
                SELECT *, xmin FROM "AssessmentAssignments" WHERE "Id" = {assignmentId} AND "ApplicationId" = {applicationId} AND "JobId" = {jobId}
                AND "OrganizationId" = {orgId} FOR UPDATE
                """).FirstOrDefaultAsync(ct);
        if (assignment is null) return new(AssignmentOutcome.NotFound);
        if (ifMatch is null) return new(AssignmentOutcome.PreconditionRequired);
        if (assignment.RowVersion != ifMatch) return new(AssignmentOutcome.PreconditionFailed);
        try { assignment.Cancel(now); }
        catch (AssessmentStateException e) { return Conflict(e.Code); }
        await AssessmentLifecycle.DeleteDraftAnswersAsync(db, [assignment.Id], ct);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.cancelled", "AssessmentAssignment", assignment.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(AssignmentOutcome.PreconditionFailed); }
        return new(AssignmentOutcome.Done, assignment);
    }

    /// <summary>Job FOR SHARE -> Application FOR UPDATE, re-checking organization and membership inside the transaction. Own application = absent.</summary>
    private async Task<(Job? Job, JobApplication? Application)> LockHierarchyAsync(Guid orgId, Guid jobId, Guid applicationId, Guid actor, CancellationToken ct)
    {
        var job = await db.Jobs.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Jobs" WHERE "Id" = {jobId} AND "OrganizationId" = {orgId} FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        if (job is null) return (null, null);
        if (!await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)
            || !await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null, ct))
            return (null, null);
        var app = await db.Applications.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Applications" WHERE "Id" = {applicationId} AND "JobId" = {jobId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        return app is null || app.IsOwnedBy(actor) ? (null, null) : (job, app);
    }

    private static AssignmentResult Conflict(string code) => new(AssignmentOutcome.Conflict, null, code);
}
