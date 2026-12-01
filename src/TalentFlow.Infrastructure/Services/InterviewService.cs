using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Notifications;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum InterviewOutcome { Done, NotFound, PreconditionRequired, PreconditionFailed, Conflict }
public sealed record InterviewResult(InterviewOutcome Outcome, Interview? Interview = null, string? Code = null);
public sealed record ParticipantInput(Guid UserId, ParticipantRole Role);
/// <summary>The parsed request body. Produced lazily (a factory) so a malformed body never answers before the 404/428/412/409 checks.</summary>
public sealed record InterviewInput(DateTimeOffset StartsAt, int DurationMinutes, InterviewMode Mode, string? Location, string? MeetingUrl, IReadOnlyList<ParticipantInput> Participants);

/// <summary>Cancels what is still open when an application stops being a live candidate (reject, withdraw, hire). Call it INSIDE the movement's transaction.</summary>
public static class InterviewLifecycle
{
    /// <summary>
    /// State-conditioned and set-based (only Proposed/Confirmed rows change), the slots of those interviews are released in the same transaction and
    /// the candidate and the interviewers are notified through the outbox. The tenant must already be set on the context.
    /// </summary>
    public static async Task CancelOpenInterviewsAsync(ApplicationDbContext db, JobApplication application, DateTimeOffset now, CancellationToken ct)
    {
        var open = await db.Interviews.AsNoTracking().Where(i => i.ApplicationId == application.Id && (i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed))
            .Select(i => new { i.Id }).ToListAsync(ct);
        if (open.Count == 0) return;
        var ids = open.Select(o => o.Id).ToList();
        await db.Interviews.Where(i => ids.Contains(i.Id) && (i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InterviewStatus.Cancelled).SetProperty(i => i.CancelledAt, now).SetProperty(i => i.UpdatedAt, now), ct);
        await ReleaseSlotsAsync(db, ids, ct);
        var participants = await db.InterviewParticipants.AsNoTracking().Where(p => ids.Contains(p.InterviewId)).Select(p => new { p.InterviewId, p.UserId }).ToListAsync(ct);
        foreach (var id in ids)
        {
            var payload = NotificationOutbox.Ids(("interviewId", id), ("applicationId", application.Id));
            await NotificationOutbox.EnqueueAsync(db, application.CandidateUserId, application.OrganizationId, NotificationType.InterviewCancelled, payload, $"interview.cancelled:{id:N}", now, ct);
            foreach (var p in participants.Where(p => p.InterviewId == id))
                await NotificationOutbox.EnqueueAsync(db, p.UserId, application.OrganizationId, NotificationType.InterviewCancelled, payload, $"interview.cancelled:{id:N}", now, ct);
        }
    }

    public static Task ReleaseSlotsAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> interviewIds, CancellationToken ct) =>
        db.InterviewSlots.Where(s => interviewIds.Contains(s.InterviewId) && s.IsActive).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
}

/// <summary>
/// Recruiter side of interviews: create, reschedule, cancel, complete. Lock order (docs/SECURITY.md): Organizations FOR SHARE (create/reschedule; it
/// serializes against member removal and organization deactivation) -> Job FOR SHARE -> Application FOR UPDATE -> Interview FOR UPDATE -> slots ->
/// notifications. Answers: 404 -> 428/412 -> 409 -> 400. The candidate of the application gets 404; a member who is a competing candidate of the same
/// job gets 409 conflict_of_interest. Overlaps are decided by the GiST exclusion constraint on the slots (SQLSTATE 23P01 -> 409 interview_conflict).
/// </summary>
public sealed class InterviewService(ApplicationDbContext db, TimeProvider time)
{
    public async Task<InterviewResult> CreateAsync(Guid orgId, Guid jobId, Guid applicationId, Guid actor, Func<InterviewInput> inputFactory, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ctx = await LockHierarchyAsync(orgId, jobId, applicationId, actor, withOrganization: true, ct);
        if (ctx is null) return new(InterviewOutcome.NotFound);
        var (job, app) = ctx.Value;
        if (await HasConflictOfInterestAsync(jobId, applicationId, actor, ct)) return Conflict("conflict_of_interest");
        if (await EligibilityAsync(job, app, ct) is { } blocked) return Conflict(blocked);

        var counts = await db.Interviews.AsNoTracking().Where(i => i.ApplicationId == applicationId).Select(i => i.Status).ToListAsync(ct);
        if (counts.Count >= InterviewLimits.MaxTotalPerApplication
            || counts.Count(s => s is InterviewStatus.Proposed or InterviewStatus.Confirmed) >= InterviewLimits.MaxOpenPerApplication
            || await db.Interviews.CountAsync(i => i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed, ct) >= InterviewLimits.MaxOpenPerOrganization)
            return Conflict("limit_reached");

        var input = inputFactory();                                                                                              // 400 from here on
        var participants = input.Participants;
        var stageId = app.CurrentStageId;
        var interview = Interview.Create(app, stageId, actor, input.StartsAt, input.DurationMinutes, input.Mode, input.Location, input.MeetingUrl, now);
        await ValidateParticipantsAsync(orgId, jobId, app, participants, ct);
        await LockSlotOwnersAsync(participants.Select(p => p.UserId).Append(app.CandidateUserId), ct);
        db.Interviews.Add(interview);
        foreach (var p in participants)
        {
            db.InterviewParticipants.Add(new InterviewParticipant(interview, p.UserId, p.Role));
            db.InterviewSlots.Add(new InterviewSlot(interview, p.UserId, SlotKind.Participant));
        }
        db.InterviewSlots.Add(new InterviewSlot(interview, app.CandidateUserId, SlotKind.Candidate));
        await NotifyAsync(NotificationType.InterviewProposed, interview, app.CandidateUserId, participants.Select(p => p.UserId), now, ct);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "interview.created", "Interview", interview.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (Exception e) when (IsExclusionViolation(e)) { return Conflict("interview_conflict"); }
        return new(InterviewOutcome.Done, interview);
    }

    public async Task<InterviewResult> RescheduleAsync(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, uint? ifMatch, Guid actor,
        Func<InterviewInput> inputFactory, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ctx = await LockHierarchyAsync(orgId, jobId, applicationId, actor, withOrganization: true, ct);
        if (ctx is null) return new(InterviewOutcome.NotFound);
        var (job, app) = ctx.Value;
        var interview = await LockInterviewAsync(interviewId, applicationId, jobId, orgId, ct);
        if (interview is null) return new(InterviewOutcome.NotFound);
        if (ifMatch is null) return new(InterviewOutcome.PreconditionRequired);
        if (interview.RowVersion != ifMatch) return new(InterviewOutcome.PreconditionFailed);
        if (await HasConflictOfInterestAsync(jobId, applicationId, actor, ct)) return Conflict("conflict_of_interest");
        if (await EligibilityAsync(job, app, ct) is { } blocked) return Conflict(blocked);

        try { interview.EnsureReschedulable(); }                                                                                    // 409 BEFORE the body is parsed
        catch (InterviewStateException e) { return Conflict(e.Code); }
        var input = inputFactory();                                                                                                 // 400 from here on
        try { interview.Reschedule(input.StartsAt, input.DurationMinutes, input.Mode, input.Location, input.MeetingUrl, now); }
        catch (InterviewStateException e) { return Conflict(e.Code); }
        // Everybody who is still on the interview must still be allowed on it: an ACTIVE member of the organization (RemovedAt == null AND an active
        // account) who does not compete for this job.
        var participantIds = await db.InterviewParticipants.AsNoTracking().Where(p => p.InterviewId == interviewId).Select(p => p.UserId).ToListAsync(ct);
        var members = await db.Memberships.AsNoTracking().CountAsync(m => m.OrganizationId == orgId && m.RemovedAt == null && participantIds.Contains(m.UserId), ct);
        var active = await db.Users.AsNoTracking().CountAsync(u => participantIds.Contains(u.Id) && u.IsActive, ct);
        var competing = await db.Applications.AsNoTracking().AnyAsync(a => a.JobId == jobId && participantIds.Contains(a.CandidateUserId), ct);
        if (members != participantIds.Count || active != participantIds.Count || competing) throw new InterviewValidationException("participants", "participants are invalid.");
        var participants = participantIds.Select(id => new { UserId = id }).ToList();
        try
        {
            await LockSlotOwnersAsync(participantIds.Append(app.CandidateUserId), ct);
            await db.InterviewSlots.Where(s => s.InterviewId == interviewId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.StartsAt, interview.StartsAt).SetProperty(x => x.EndsAt, interview.EndsAt).SetProperty(x => x.IsActive, true), ct);
            await NotifyAsync(NotificationType.InterviewRescheduled, interview, app.CandidateUserId, participants.Select(p => p.UserId), now, ct);
            db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "interview.rescheduled", "Interview", interview.Id.ToString(), ip));
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { return new(InterviewOutcome.PreconditionFailed); }
        catch (Exception e) when (IsExclusionViolation(e)) { return Conflict("interview_conflict"); }
        return new(InterviewOutcome.Done, interview);
    }

    public Task<InterviewResult> CancelAsync(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        TransitionAsync(orgId, jobId, applicationId, interviewId, ifMatch, actor, ip, "interview.cancelled", requireActive: false, (i, now) => i.Cancel(now),
            NotificationType.InterviewCancelled, ct);

    public Task<InterviewResult> CompleteAsync(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, uint? ifMatch, Guid actor, string? ip, CancellationToken ct) =>
        TransitionAsync(orgId, jobId, applicationId, interviewId, ifMatch, actor, ip, "interview.completed", requireActive: true, (i, now) => i.Complete(now), null, ct);

    private async Task<InterviewResult> TransitionAsync(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, uint? ifMatch, Guid actor, string? ip, string audit,
        bool requireActive, Action<Interview, DateTimeOffset> change, NotificationType? notify, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ctx = await LockHierarchyAsync(orgId, jobId, applicationId, actor, withOrganization: false, ct);
        if (ctx is null) return new(InterviewOutcome.NotFound);
        var (job, app) = ctx.Value;
        var interview = await LockInterviewAsync(interviewId, applicationId, jobId, orgId, ct);
        if (interview is null) return new(InterviewOutcome.NotFound);
        if (ifMatch is null) return new(InterviewOutcome.PreconditionRequired);
        if (interview.RowVersion != ifMatch) return new(InterviewOutcome.PreconditionFailed);
        if (await HasConflictOfInterestAsync(jobId, applicationId, actor, ct)) return Conflict("conflict_of_interest");
        if (requireActive && job.Status == JobStatus.Archived) return Conflict("job_archived");
        if (requireActive && app.Status != ApplicationStatus.Active) return Conflict("application_not_active");
        try { change(interview, now); }
        catch (InterviewStateException e) { return Conflict(e.Code); }
        await InterviewLifecycle.ReleaseSlotsAsync(db, [interviewId], ct);
        if (notify is { } type)
        {
            var participants = await db.InterviewParticipants.AsNoTracking().Where(p => p.InterviewId == interviewId).Select(p => p.UserId).ToListAsync(ct);
            await NotifyAsync(type, interview, app.CandidateUserId, participants, now, ct);
        }
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, audit, "Interview", interview.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(InterviewOutcome.PreconditionFailed); }
        return new(InterviewOutcome.Done, interview);
    }

    // ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// [Organizations FOR SHARE] -> Job FOR SHARE -> Application FOR UPDATE, re-validating the organization and the actor's membership INSIDE the
    /// transaction. The candidate's own application is absent (null).
    /// </summary>
    private async Task<(Job Job, JobApplication Application)?> LockHierarchyAsync(Guid orgId, Guid jobId, Guid applicationId, Guid actor, bool withOrganization, CancellationToken ct)
    {
        if (withOrganization
            && await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {orgId} AND \"IsActive\" = TRUE FOR SHARE").AsNoTracking().FirstOrDefaultAsync(ct) is null)
            return null;
        var job = await db.Jobs.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Jobs" WHERE "Id" = {jobId} AND "OrganizationId" = {orgId} FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        if (job is null) return null;
        if (!await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)
            || !await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null, ct))
            return null;
        var app = await db.Applications.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Applications" WHERE "Id" = {applicationId} AND "JobId" = {jobId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        return app is null || app.IsOwnedBy(actor) ? null : (job, app);
    }

    private Task<Interview?> LockInterviewAsync(Guid interviewId, Guid applicationId, Guid jobId, Guid orgId, CancellationToken ct) =>
        db.Interviews.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Interviews" WHERE "Id" = {interviewId} AND "ApplicationId" = {applicationId} AND "JobId" = {jobId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).FirstOrDefaultAsync(ct);

    /// <summary>A member who is also a candidate of the same job never schedules, changes or cancels interviews of the competing candidates (M5 rule 12).</summary>
    private Task<bool> HasConflictOfInterestAsync(Guid jobId, Guid applicationId, Guid actor, CancellationToken ct) =>
        db.Applications.AsNoTracking().AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor && a.Id != applicationId, ct);

    /// <summary>Job Published/Paused/Closed, application Active and at a stage of kind Interview. Returns the 409 code, or null when allowed.</summary>
    private async Task<string?> EligibilityAsync(Job job, JobApplication app, CancellationToken ct)
    {
        if (job.Status == JobStatus.Archived) return "job_archived";
        if (job.Status is not (JobStatus.Published or JobStatus.Paused or JobStatus.Closed)) return "job_not_open";
        if (app.Status != ApplicationStatus.Active) return "application_not_active";
        var atInterview = await db.JobStages.AsNoTracking().AnyAsync(s => s.Id == app.CurrentStageId && s.JobId == job.Id && s.Kind == StageKind.Interview, ct);
        return atInterview ? null : "stage_not_interview";
    }

    /// <summary>
    /// One generic error for every bad participant: unknown, other organization, removed, inactive, duplicated, the candidate of the application, or a
    /// member competing for the same job. 1 to 6 people with exactly one Lead.
    /// </summary>
    private async Task ValidateParticipantsAsync(Guid orgId, Guid jobId, JobApplication app, IReadOnlyList<ParticipantInput> participants, CancellationToken ct)
    {
        static InterviewValidationException Invalid() => new("participants", "participants are invalid.");
        if (participants.Count is < 1 or > InterviewLimits.MaxParticipants) throw Invalid();
        var ids = participants.Select(p => p.UserId).ToList();
        if (ids.Distinct().Count() != ids.Count || ids.Contains(app.CandidateUserId) || participants.Any(p => !Enum.IsDefined(p.Role))
            || participants.Count(p => p.Role == ParticipantRole.Lead) != 1) throw Invalid();
        var members = await db.Memberships.AsNoTracking().CountAsync(m => m.OrganizationId == orgId && m.RemovedAt == null && ids.Contains(m.UserId), ct);
        if (members != ids.Count) throw Invalid();
        if (await db.Applications.AsNoTracking().AnyAsync(a => a.JobId == jobId && ids.Contains(a.CandidateUserId), ct)) throw Invalid();
        var active = await db.Users.AsNoTracking().CountAsync(u => ids.Contains(u.Id) && u.IsActive, ct);
        if (active != ids.Count) throw Invalid();
    }

    private async Task NotifyAsync(NotificationType type, Interview interview, Guid candidateUserId, IEnumerable<Guid> participantUserIds, DateTimeOffset now, CancellationToken ct)
    {
        var key = type switch
        {
            NotificationType.InterviewProposed => $"interview.proposed:{interview.Id:N}:v{interview.Version}",
            NotificationType.InterviewRescheduled => $"interview.rescheduled:{interview.Id:N}:v{interview.Version}",
            _ => $"interview.cancelled:{interview.Id:N}"
        };
        var payload = NotificationOutbox.Ids(("interviewId", interview.Id), ("applicationId", interview.ApplicationId));
        foreach (var recipient in participantUserIds.Append(candidateUserId).Distinct())
            await NotificationOutbox.EnqueueAsync(db, recipient, interview.OrganizationId, type, payload, key, now, ct);
    }

    /// <summary>
    /// Everybody whose calendar this write touches is locked (transaction-scoped advisory lock, ascending id order) BEFORE the slots are written. Two
    /// concurrent writers for the same person then take turns, and the exclusion constraint answers 23P01 deterministically; without it PostgreSQL may
    /// instead abort one of two conflicting exclusion-constraint inserts with a deadlock (40P01).
    /// </summary>
    private async Task LockSlotOwnersAsync(IEnumerable<Guid> userIds, CancellationToken ct)
    {
        foreach (var id in userIds.Distinct().Order()) await db.LockUserAsync(AdvisoryLocks.SlotScope, id, ct);
    }

    /// <summary>23P01 (the overlap) and, as a safety net, 40P01 (a deadlock between two conflicting slot writes): both mean "someone else holds that time".</summary>
    private static bool IsExclusionViolation(Exception e) =>
        e is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation or PostgresErrorCodes.DeadlockDetected }
        || e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation or PostgresErrorCodes.DeadlockDetected };

    private static InterviewResult Conflict(string code) => new(InterviewOutcome.Conflict, null, code);
}
