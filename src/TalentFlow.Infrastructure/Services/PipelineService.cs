using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Notifications;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum PipelineOutcome { Done, Unchanged, NotFound, PreconditionRequired, PreconditionFailed, JobArchived, InvalidState }
public sealed record PipelineResult(PipelineOutcome Outcome, JobApplication? Application);

/// <summary>
/// Stage moves, rejection, hiring and reopening. Everything runs in ONE transaction with this lock order (see docs/SECURITY.md):
/// Job FOR SHARE -> Application FOR UPDATE (advisory(user) and ResumeFile are not needed here). AspNetUsers is NEVER locked.
/// The actor's membership (and admin role where required) and the organization are re-checked INSIDE the transaction. The tenant
/// comes from the request (X-Organization-Id validated by the tenant middleware), so every query below is tenant filtered.
/// Order of answers: 404 (hierarchy/membership) -> 428/412 (If-Match) -> state (409).
/// </summary>
public sealed class PipelineService(ApplicationDbContext db, TimeProvider time)
{
    public Task<PipelineResult> MoveAsync(Guid orgId, Guid jobId, Guid applicationId, Guid targetStageId, ReasonCode? reason, string? note,
        uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        RunAsync(orgId, jobId, applicationId, ifMatch, actor, adminOnly: false, "application.stage_changed", ct, async (app, job, now) =>
        {
            var stages = await StagesAsync(job.Id, [app.CurrentStageId, targetStageId], ct);
            if (!stages.TryGetValue(app.CurrentStageId, out var current) || !stages.TryGetValue(targetStageId, out var target)) return null;
            return app.MoveTo(Ref(current), Ref(target), reason, note, actor, now) ?? (object)PipelineOutcome.Unchanged;
        }, ip);

    public Task<PipelineResult> RejectAsync(Guid orgId, Guid jobId, Guid applicationId, ReasonCode? reason, string? note, uint? ifMatch,
        Guid actor, string? ip, CancellationToken ct) =>
        RunAsync(orgId, jobId, applicationId, ifMatch, actor, adminOnly: false, "application.rejected", ct,
            (app, _, now) => Task.FromResult<object?>(app.Reject(reason, note, actor, now)), ip);

    public Task<PipelineResult> HireAsync(Guid orgId, Guid jobId, Guid applicationId, uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        RunAsync(orgId, jobId, applicationId, ifMatch, actor, adminOnly: true, "application.hired", ct, async (app, job, now) =>
        {
            var current = await db.JobStages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == app.CurrentStageId && s.JobId == job.Id, ct);
            var hired = await db.JobStages.AsNoTracking().FirstOrDefaultAsync(s => s.JobId == job.Id && s.Kind == StageKind.Hired, ct);
            if (current is null || hired is null) return null;
            return app.Hire(Ref(current), Ref(hired), actor, now);
        }, ip);

    public Task<PipelineResult> ReopenAsync(Guid orgId, Guid jobId, Guid applicationId, ReasonCode? reason, string? note, uint? ifMatch,
        Guid actor, string? ip, CancellationToken ct) =>
        RunAsync(orgId, jobId, applicationId, ifMatch, actor, adminOnly: true, "application.reopened", ct,
            (app, _, now) => Task.FromResult<object?>(app.Reopen(reason, note, actor, now)), ip);

    /// <param name="action">Returns a <see cref="Transition"/>, <see cref="PipelineOutcome.Unchanged"/> (idempotent), or null (404).</param>
    private async Task<PipelineResult> RunAsync(Guid orgId, Guid jobId, Guid applicationId, uint? ifMatch, Guid actor, bool adminOnly, string auditAction,
        CancellationToken ct, Func<JobApplication, Job, DateTimeOffset, Task<object?>> action, string? ip)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // 1. Job FOR SHARE (a stage configuration change holds it FOR UPDATE).
        var job = await db.Jobs.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Jobs" WHERE "Id" = {jobId} AND "OrganizationId" = {orgId} FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        if (job is null) return new(PipelineOutcome.NotFound, null);
        // Organization and actor re-validated INSIDE the transaction.
        if (!await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)) return new(PipelineOutcome.NotFound, null);
        var allowed = adminOnly
            ? await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct)
            : await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null, ct);
        if (!allowed) return new(PipelineOutcome.NotFound, null);

        // 2. Application FOR UPDATE, always resolved through (id, job, org).
        var app = await db.Applications.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Applications" WHERE "Id" = {applicationId} AND "JobId" = {jobId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).FirstOrDefaultAsync(ct);
        if (app is null || app.IsOwnedBy(actor)) return new(PipelineOutcome.NotFound, null);   // own application (candidate later made a member): uniform 404

        if (ifMatch is null) return new(PipelineOutcome.PreconditionRequired, null);
        if (app.RowVersion != ifMatch) return new(PipelineOutcome.PreconditionFailed, null);
        if (job.Status == JobStatus.Archived) return new(PipelineOutcome.JobArchived, null);

        object? result;
        try { result = await action(app, job, now); }
        catch (ApplicationStateException) { return new(PipelineOutcome.InvalidState, null); }
        if (result is null) return new(PipelineOutcome.NotFound, null);                  // stage not in this job: uniform 404
        if (result is PipelineOutcome unchanged) return new(unchanged, app);             // same-stage move: idempotent, nothing written

        var transition = (Transition)result;
        // M6: a rejected or hired application leaves no open assessment behind (same transaction, after the Application lock; never touches Submitted).
        if (auditAction is "application.rejected" or "application.hired")
        {
            await AssessmentLifecycle.CancelOpenAssignmentsAsync(db, app.Id, now, ct);
            await InterviewLifecycle.CancelOpenInterviewsAsync(db, app, now, ct);   // M7: same transaction, after the Application lock
        }
        await EnqueueCandidateNotificationAsync(app, transition, auditAction, now, ct);
        db.ApplicationMovements.Add(transition.Movement);
        db.ApplicationEvents.Add(transition.Event);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, auditAction, "Application", app.Id.ToString(), ip));   // ids and codes only
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(PipelineOutcome.PreconditionFailed, null); }
        return new(PipelineOutcome.Done, app);
    }

    /// <summary>
    /// Outbox rows for the candidate, in the same transaction. A move only notifies when the destination stage is VISIBLE to the candidate (otherwise it
    /// would reveal a hidden stage); a rejection is the neutral ApplicationClosed (no reason, no note); the dedupe key is the movement id.
    /// </summary>
    private async Task EnqueueCandidateNotificationAsync(JobApplication app, Transition transition, string auditAction, DateTimeOffset now, CancellationToken ct)
    {
        var movement = transition.Movement;
        switch (auditAction)
        {
            case "application.stage_changed":
                var visible = movement.ToStageId is { } toStage && await db.JobStages.AsNoTracking().AnyAsync(s => s.Id == toStage && s.VisibleToCandidate, ct);
                if (!visible) return;
                await NotificationOutbox.EnqueueAsync(db, app.CandidateUserId, app.OrganizationId, NotificationType.StageChanged,
                    NotificationOutbox.Ids(("applicationId", app.Id), ("stageId", movement.ToStageId!.Value)), $"stage:{movement.Id:N}", now, ct);
                break;
            case "application.rejected":
                await NotificationOutbox.EnqueueAsync(db, app.CandidateUserId, app.OrganizationId, NotificationType.ApplicationClosed,
                    NotificationOutbox.Ids(("applicationId", app.Id)), $"closed:{movement.Id:N}", now, ct);
                break;
            case "application.hired":
                await NotificationOutbox.EnqueueAsync(db, app.CandidateUserId, app.OrganizationId, NotificationType.ApplicationHired,
                    NotificationOutbox.Ids(("applicationId", app.Id)), $"hired:{movement.Id:N}", now, ct);
                break;
        }
    }

    private async Task<Dictionary<Guid, JobStage>> StagesAsync(Guid jobId, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        await db.JobStages.AsNoTracking().Where(s => s.JobId == jobId && ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);

    private static StageRef Ref(JobStage stage) => new(stage.Id, stage.Order, stage.Kind);
}
