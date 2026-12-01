using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Notifications;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum CandidateInterviewOutcome { Done, Unchanged, NotFound, PreconditionRequired, PreconditionFailed, Conflict }
public sealed record CandidateInterviewResult(CandidateInterviewOutcome Outcome, string? Code = null);

/// <summary>
/// The candidate answers an interview. Lock order: advisory(user) -> Job FOR SHARE -> Application FOR UPDATE -> Interview FOR UPDATE -> slots ->
/// notifications; the OrganizationId of the writes is copied from the locked application. Answers: 404 -> 428/412 -> 409. A repeat is idempotent
/// (no new notification). Declining never rejects the application. The application must be Active, at a stage of kind Interview, on a job that is not
/// Archived, and the interview must not have started.
/// </summary>
public sealed class CandidateInterviewService(ApplicationDbContext db, ICurrentTenant tenant, TimeProvider time, CandidateApplicationQueries applications,
    CandidateInterviewQueries queries)
{
    public Task<CandidateInterviewResult> ConfirmAsync(Guid userId, Guid interviewId, uint? ifMatch, string? ip, CancellationToken ct) =>
        RespondAsync(userId, interviewId, ifMatch, ip, confirm: true, ct);

    public Task<CandidateInterviewResult> DeclineAsync(Guid userId, Guid interviewId, uint? ifMatch, string? ip, CancellationToken ct) =>
        RespondAsync(userId, interviewId, ifMatch, ip, confirm: false, ct);

    private async Task<CandidateInterviewResult> RespondAsync(Guid userId, Guid interviewId, uint? ifMatch, string? ip, bool confirm, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(AdvisoryLocks.InterviewScope, userId, ct);
        var reference = await queries.FindOwnRefAsync(userId, interviewId, ct);                                  // 404: ownership through the application
        if (reference is null || !await applications.LockJobSharedAsync(reference.JobId, ct)) return new(CandidateInterviewOutcome.NotFound);
        var application = await applications.LockOwnAsync(userId, reference.ApplicationId, ct);
        if (application is null) return new(CandidateInterviewOutcome.NotFound);
        tenant.OrganizationId = application.OrganizationId;                                                      // server-resolved, never from the client
        var interview = await queries.LockInterviewAsync(interviewId, application.Id, ct);
        if (interview is null) return new(CandidateInterviewOutcome.NotFound);
        if (ifMatch is null) return new(CandidateInterviewOutcome.PreconditionRequired);                          // 428 / 412
        if (interview.RowVersion != ifMatch) return new(CandidateInterviewOutcome.PreconditionFailed);

        // 409: eligibility (an idempotent repeat on a settled state needs none)
        var settled = confirm ? interview.Status == InterviewStatus.Confirmed : interview.Status == InterviewStatus.DeclinedByCandidate;
        if (settled) return new(CandidateInterviewOutcome.Unchanged);
        if (application.Status != ApplicationStatus.Active) return Conflict("application_not_active");
        var jobStatus = await db.Jobs.AsNoTracking().Where(j => j.Id == application.JobId).Select(j => (JobStatus?)j.Status).FirstOrDefaultAsync(ct);
        if (jobStatus is null or JobStatus.Archived) return Conflict("job_archived");
        if (!await db.JobStages.AsNoTracking().AnyAsync(s => s.Id == application.CurrentStageId && s.JobId == application.JobId && s.Kind == StageKind.Interview, ct))
            return Conflict("stage_not_interview");
        try { if (confirm) interview.Confirm(now); else interview.Decline(now); }
        catch (InterviewStateException e) { return Conflict(e.Code); }

        if (!confirm) await InterviewLifecycle.ReleaseSlotsAsync(db, [interview.Id], ct);
        var type = confirm ? NotificationType.InterviewConfirmed : NotificationType.InterviewDeclined;
        var key = $"interview.{(confirm ? "confirmed" : "declined")}:{interview.Id:N}:v{interview.Version}";
        var payload = NotificationOutbox.Ids(("interviewId", interview.Id), ("applicationId", interview.ApplicationId));
        foreach (var p in await db.InterviewParticipants.AsNoTracking().Where(p => p.InterviewId == interview.Id).Select(p => p.UserId).ToListAsync(ct))
            await NotificationOutbox.EnqueueAsync(db, p, interview.OrganizationId, type, payload, key, now, ct);
        db.AuditEvents.Add(new AuditEvent(now, userId, interview.OrganizationId, confirm ? "interview.confirmed" : "interview.declined", "Interview", interview.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(CandidateInterviewOutcome.PreconditionFailed); }
        return new(CandidateInterviewOutcome.Done);
    }

    private static CandidateInterviewResult Conflict(string code) => new(CandidateInterviewOutcome.Conflict, code);
}
