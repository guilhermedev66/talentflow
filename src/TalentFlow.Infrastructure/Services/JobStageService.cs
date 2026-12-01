using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum StageOutcome { Done, NotFound, PreconditionRequired, PreconditionFailed, NotConfigurable, StageInUse, JobHasApplications, Conflict }

/// <param name="Stages">The resulting stages, ordered by position.</param>
public sealed record StageResult(StageOutcome Outcome, JobStage? Stage, IReadOnlyList<JobStage> Stages, uint JobVersion);

/// <summary>
/// Pipeline (stage) configuration of a job. Every mutation: one transaction, the JOB row locked FOR UPDATE (movements hold it FOR SHARE,
/// so configuration and movements never interleave), organization and actor membership re-checked inside the lock, If-Match against the
/// job version (404 -> 428/412 -> state), only while the job is Draft or Paused, the invariants of
/// <see cref="StageConfiguration"/> validated on the resulting state, and the job touched so its ETag advances.
/// Position changes use two phases (shift to +1000, then final values) because of the unique index (JobId, Order).
/// AspNetUsers is never locked.
/// </summary>
public sealed class JobStageService(ApplicationDbContext db, TimeProvider time)
{
    private const int TempShift = 1000;

    public async Task<StageResult> AddAsync(Guid orgId, Guid jobId, string? name, StageKind kind, bool visibleToCandidate, int position,
        uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        await RunAsync(orgId, jobId, ifMatch, actor, ip, "job.stage.created", ct, async (job, stages) =>
        {
            if (kind is not (StageKind.Custom or StageKind.ResumeScreening or StageKind.Assessment or StageKind.Interview))
                throw new JobValidationException("kind", "kind is invalid.");
            if (position < 2 || position > stages.Count) throw new JobValidationException("position", "position is out of range.");
            var created = new JobStage(job, name, position, kind, visibleToCandidate);   // validates the name

            var resulting = stages.Select(s => new StageSpec(s.Name, s.Order >= position ? s.Order + 1 : s.Order, s.Kind))
                .Append(new StageSpec(created.Name, position, created.Kind)).ToList();
            StageConfiguration.Validate(resulting);

            var later = stages.Where(s => s.Order >= position).ToList();
            foreach (var s in later) s.SetOrder(s.Order + TempShift);
            await db.SaveChangesAsync(ct);                       // phase 1: free the slot
            foreach (var s in later) s.SetOrder(s.Order - TempShift + 1);
            db.JobStages.Add(created);                           // phase 2 happens with the final save
            return created;
        }, afterSave: null);

    public async Task<StageResult> UpdateAsync(Guid orgId, Guid jobId, Guid stageId, string? name, bool? visibleToCandidate,
        uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        await RunAsync(orgId, jobId, ifMatch, actor, ip, "job.stage.renamed", ct, (job, stages) =>
        {
            var stage = stages.FirstOrDefault(s => s.Id == stageId);
            if (stage is null) return Task.FromResult<JobStage?>(null);
            if (name is null && visibleToCandidate is null) throw new JobValidationException("name", "Nothing to update.");
            if (name is not null)
            {
                var probe = new JobStage(job, name, stage.Order, stage.Kind, stage.VisibleToCandidate);   // validates the name
                StageConfiguration.Validate(stages.Select(s => s.Id == stageId ? new StageSpec(probe.Name, s.Order, s.Kind) : new StageSpec(s.Name, s.Order, s.Kind)).ToList());
                stage.Rename(probe.Name);
            }
            if (visibleToCandidate is { } v) stage.SetVisibleToCandidate(v);
            return Task.FromResult<JobStage?>(stage);
        }, afterSave: null, stageId);

    public async Task<StageResult> RemoveAsync(Guid orgId, Guid jobId, Guid stageId, uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        await RunAsync(orgId, jobId, ifMatch, actor, ip, "job.stage.removed", ct, async (job, stages) =>
        {
            var stage = stages.FirstOrDefault(s => s.Id == stageId);
            if (stage is null) return null;
            if (stage.IsFixed || await IsReferencedAsync(stageId, ct)) throw new StageInUseException();

            var remaining = stages.Where(s => s.Id != stageId).ToList();
            StageConfiguration.Validate(remaining.Select(s => new StageSpec(s.Name, s.Order > stage.Order ? s.Order - 1 : s.Order, s.Kind)).ToList());
            var later = remaining.Where(s => s.Order > stage.Order).ToList();
            foreach (var s in later) s.SetOrder(s.Order + TempShift);
            db.JobStages.Remove(stage);
            await db.SaveChangesAsync(ct);                       // phase 1: delete and park the later stages
            foreach (var s in later) s.SetOrder(s.Order - TempShift - 1);
            return stage;
        }, afterSave: null, stageId);

    public async Task<StageResult> ReorderAsync(Guid orgId, Guid jobId, IReadOnlyList<Guid> stageIds, uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        await RunAsync(orgId, jobId, ifMatch, actor, ip, "job.stage.reordered", ct, async (job, stages) =>
        {
            if (await db.Applications.AnyAsync(a => a.JobId == jobId, ct)) throw new HasApplicationsException();
            if (stageIds.Count != stages.Count || stageIds.Distinct().Count() != stageIds.Count || stageIds.Any(id => stages.All(s => s.Id != id)))
                throw new JobValidationException("stageIds", "stageIds must list every stage of the job exactly once.");
            var byId = stages.ToDictionary(s => s.Id);
            StageConfiguration.Validate(stageIds.Select((id, i) => new StageSpec(byId[id].Name, i + 1, byId[id].Kind)).ToList());
            foreach (var s in stages) s.SetOrder(s.Order + TempShift);
            await db.SaveChangesAsync(ct);                       // phase 1
            for (var i = 0; i < stageIds.Count; i++) byId[stageIds[i]].SetOrder(i + 1);
            return stages[0];
        }, afterSave: null);

    private sealed class StageInUseException : Exception;
    private sealed class HasApplicationsException : Exception;

    private async Task<bool> IsReferencedAsync(Guid stageId, CancellationToken ct) =>
        await db.Applications.AnyAsync(a => a.CurrentStageId == stageId, ct)
        || await db.ApplicationMovements.AnyAsync(m => m.FromStageId == stageId || m.ToStageId == stageId, ct)
        || await db.ApplicationEvents.AnyAsync(e => e.StageId == stageId, ct)
        || await db.Evaluations.AnyAsync(e => e.StageId == stageId, ct)
        || await db.AssessmentAssignments.AnyAsync(a => a.StageId == stageId, ct)
        || await db.Interviews.AnyAsync(i => i.StageId == stageId, ct);   // M7   // M6: the stage an assessment was assigned from

    private async Task<StageResult> RunAsync(Guid orgId, Guid jobId, uint? ifMatch, Guid actor, string? ip, string auditAction, CancellationToken ct,
        Func<Job, List<JobStage>, Task<JobStage?>> mutate, Func<Task>? afterSave, Guid? stageId = null)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.Jobs.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Jobs" WHERE "Id" = {jobId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).SingleOrDefaultAsync(ct);
        if (job is null) return Fail(StageOutcome.NotFound);
        if (!await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)
            || !await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null, ct))
            return Fail(StageOutcome.NotFound);
        var stages = await db.JobStages.Where(s => s.JobId == jobId).OrderBy(s => s.Order).ToListAsync(ct);
        if (stageId is { } sid && stages.All(s => s.Id != sid)) return Fail(StageOutcome.NotFound);   // stage not in this job: 404 before 428/412/409
        if (ifMatch is null) return Fail(StageOutcome.PreconditionRequired);
        if (job.RowVersion != ifMatch) return Fail(StageOutcome.PreconditionFailed);
        if (job.Status is not (JobStatus.Draft or JobStatus.Paused)) return Fail(StageOutcome.NotConfigurable);

        JobStage? changed;
        try { changed = await mutate(job, stages); }
        catch (StageInUseException) { return Fail(StageOutcome.StageInUse); }
        catch (HasApplicationsException) { return Fail(StageOutcome.JobHasApplications); }
        if (changed is null) return Fail(StageOutcome.NotFound);             // stage not in this job: uniform 404

        job.Touch(now);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, auditAction, "JobStage", changed.Id.ToString(), ip));   // ids only
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { await tx.RollbackAsync(ct); return Fail(StageOutcome.PreconditionFailed); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { await tx.RollbackAsync(ct); return Fail(StageOutcome.Conflict); }
        if (afterSave is not null) await afterSave();
        var result = db.JobStages.Local.Where(s => s.JobId == jobId && db.Entry(s).State != EntityState.Detached).OrderBy(s => s.Order).ToList();
        return new StageResult(StageOutcome.Done, changed, result, job.RowVersion);

        static StageResult Fail(StageOutcome outcome) => new(outcome, null, [], 0);
    }
}
