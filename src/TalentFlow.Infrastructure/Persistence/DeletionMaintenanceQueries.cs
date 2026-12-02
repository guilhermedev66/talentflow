using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Notifications;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Identity;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record DeletionClaim(Guid RequestId, Guid UserId, int AttemptCount);
public sealed record DeletionApplication(Guid Id, Guid OrganizationId, Guid JobId, Guid ResumeFileId);
public sealed record DeletionResume(Guid Id, Guid StorageKey, Guid ProfileId);

/// <summary>Audited cross-tenant, set-based maintenance boundary. HTTP flows must not use this class.</summary>
public sealed class DeletionMaintenanceQueries(ApplicationDbContext db)
{
    public async Task<IReadOnlyList<DeletionClaim>> ClaimAsync(DateTimeOffset now, DateTimeOffset leaseUntil, int batch, int maxAttempts, CancellationToken ct)
    {
        var ids = await db.Database.SqlQuery<Guid>($"""
            WITH due AS (
                SELECT "Id" FROM "DataRequests"
                WHERE "Type" = 'Deletion' AND "AttemptCount" < {maxAttempts}
                  AND (("Status" = 'Pending' AND "ScheduledFor" <= {now})
                    OR ("Status" = 'Executing' AND ("LockedUntil" IS NULL OR "LockedUntil" < {now}) AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= {now})))
                ORDER BY "ScheduledFor", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            UPDATE "DataRequests" r SET "Status"='Executing', "LockedUntil"={leaseUntil},
                "ExecutionStartedAt"=COALESCE(r."ExecutionStartedAt", {now}), "AttemptCount"=r."AttemptCount"+1,
                "NextAttemptAt"=NULL, "LastErrorCode"=NULL
            FROM due WHERE r."Id"=due."Id" RETURNING r."Id" AS "Value"
            """).ToListAsync(ct);
        return await db.DataRequests.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new DeletionClaim(x.Id, x.UserId, x.AttemptCount)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DeletionClaim>> FailExpiredPoisonPillsAsync(DateTimeOffset now, int batch, int maxAttempts, CancellationToken ct)
    {
        var ids = await db.Database.SqlQuery<Guid>($"""
            WITH due AS (
                SELECT "Id" FROM "DataRequests"
                WHERE "Type"='Deletion' AND "Status"='Executing' AND "AttemptCount">={maxAttempts}
                  AND "LockedUntil" IS NOT NULL AND "LockedUntil" < {now}
                ORDER BY "LockedUntil", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            UPDATE "DataRequests" r SET "Status"='Failed', "LockedUntil"=NULL, "NextAttemptAt"=NULL,
                "Checkpoint"='failed_max_attempts', "LastErrorCode"=COALESCE(r."LastErrorCode", 'unexpected_error')
            FROM due WHERE r."Id"=due."Id" RETURNING r."Id" AS "Value"
            """).ToListAsync(ct);
        if (ids.Count == 0) return [];
        return await db.DataRequests.AsNoTracking().Where(r => ids.Contains(r.Id))
            .Select(r => new DeletionClaim(r.Id, r.UserId, r.AttemptCount)).ToListAsync(ct);
    }

    public Task<string?> GetNormalizedEmailAsync(Guid userId, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.NormalizedEmail).SingleOrDefaultAsync(ct);

    public async Task KillSwitchAsync(Guid userId, string securityStamp, DateTimeOffset now, CancellationToken ct)
    {
        await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\"={userId} FOR UPDATE").SingleOrDefaultAsync(ct);
        await db.Users.Where(u => u.Id == userId && u.IsActive).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.IsActive, false).SetProperty(u => u.SecurityStamp, securityStamp)
            .SetProperty(u => u.DisplayName, "Deleted User"), ct);
        await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        await db.CandidateProfiles.Where(p => p.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Visibility, TalentFlow.Domain.Candidates.ProfileVisibility.Private), ct);
        await db.EmailConfirmationTokens.Where(t => t.UserId == userId && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
    }

    public async Task<IReadOnlyList<Guid>> ActiveOrganizationIdsAsync(Guid userId, CancellationToken ct) =>
        await db.Memberships.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == userId && m.RemovedAt == null)
            .Select(m => m.OrganizationId).Distinct().OrderBy(x => x).ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> AllOrganizationIdsForUserAsync(Guid userId, CancellationToken ct) =>
        await db.Organizations.AsNoTracking().Where(o => o.CreatedByUserId == userId).Select(o => o.Id)
            .Union(db.Memberships.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == userId).Select(m => m.OrganizationId))
            .Distinct().OrderBy(x => x).ToListAsync(ct);

    public async Task<bool> HasOtherActiveAdminAsync(Guid orgId, Guid excludedUserId, CancellationToken ct) =>
        await (from m in db.Memberships.IgnoreQueryFilters()
               join u in db.Users on m.UserId equals u.Id
               where m.OrganizationId == orgId && m.UserId != excludedUserId && m.RemovedAt == null
                     && m.Role == OrganizationRole.OrganizationAdmin && u.IsActive
               select m.Id).AnyAsync(ct);

    public Task<bool> IsActiveAdminMemberAsync(Guid orgId, Guid userId, CancellationToken ct) =>
        db.Memberships.IgnoreQueryFilters().AnyAsync(m => m.OrganizationId == orgId && m.UserId == userId
            && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct);

    public async Task<bool> LockApplicationAsync(DeletionApplication item, Guid userId, CancellationToken ct)
    {
        await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\"={item.OrganizationId} FOR SHARE").SingleOrDefaultAsync(ct);
        await db.LockUserAsync(AdvisoryLocks.ApplyScope, userId, ct);
        await db.Jobs.FromSqlInterpolated($"SELECT *, xmin FROM \"Jobs\" WHERE \"Id\"={item.JobId} FOR SHARE").IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        var app = await db.Applications.FromSqlInterpolated($"SELECT *, xmin FROM \"Applications\" WHERE \"Id\"={item.Id} FOR UPDATE")
            .IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        return app is not null && app.CandidateUserId == userId && app.OrganizationId == item.OrganizationId;
    }

    public async Task DisableParticipantSlotsAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        // Short transaction (or the caller's own): cancelling the interviews and freeing their slots commit together, so a crash between the two
        // UPDATEs can never leave a Cancelled interview whose slots stay active (a retry would no longer find it among the open ones) (M8 R3).
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var leadInterviewIds = await db.Interviews.IgnoreQueryFilters()
            .Where(i => (i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed)
                && db.InterviewParticipants.IgnoreQueryFilters().Any(p => p.InterviewId == i.Id && p.UserId == userId && p.Role == ParticipantRole.Lead))
            .Select(i => i.Id).ToListAsync(ct);
        await db.Interviews.IgnoreQueryFilters().Where(i => leadInterviewIds.Contains(i.Id)
                && (i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InterviewStatus.Cancelled).SetProperty(i => i.CancelledAt, now)
                .SetProperty(i => i.UpdatedAt, now), ct);
        var cancelledInterviewIds = await db.Interviews.IgnoreQueryFilters()
            .Where(i => leadInterviewIds.Contains(i.Id) && i.Status == InterviewStatus.Cancelled)
            .Select(i => i.Id).ToListAsync(ct);
        await db.InterviewSlots.IgnoreQueryFilters().Where(s => s.IsActive
                && (s.UserId == userId || cancelledInterviewIds.Contains(s.InterviewId)))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    public async Task ClaimResumeForDeletionAsync(Guid id, DateTimeOffset lease, CancellationToken ct)
    {
        var profileId = await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id).Select(r => (Guid?)r.CandidateProfileId).SingleOrDefaultAsync(ct);
        if (profileId is null) return;
        await db.CandidateProfiles.FromSqlInterpolated($"SELECT *, xmin FROM \"CandidateProfiles\" WHERE \"Id\"={profileId.Value} FOR UPDATE").SingleOrDefaultAsync(ct);
        var resume = await db.ResumeFiles.FromSqlInterpolated($"SELECT * FROM \"ResumeFiles\" WHERE \"Id\"={id} FOR UPDATE").IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        if (resume is null) return;
        await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PurgeStatus, ResumePurgeStatus.PurgePending).SetProperty(r => r.PurgeLeaseUntil, lease), ct);
    }

    public async Task DeactivateOrganizationMembershipsAsync(Guid orgId, Guid userId, DateTimeOffset now, CancellationToken ct) =>
        await db.Memberships.IgnoreQueryFilters().Where(m => m.OrganizationId == orgId && m.UserId == userId && m.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.RemovedAt, now), ct);

    public async Task DeactivateAllOrganizationMembershipsAsync(Guid orgId, DateTimeOffset now, CancellationToken ct) =>
        await db.Memberships.IgnoreQueryFilters().Where(m => m.OrganizationId == orgId && m.RemovedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.RemovedAt, now), ct);

    public async Task DeactivateOrganizationAndCloseDataAsync(Guid orgId, Guid actorId, DateTimeOffset now, int retentionMonths, CancellationToken ct)
    {
        await db.Organizations.Where(o => o.Id == orgId && o.IsActive)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false), ct);
        // Keep a state history row for every job closed by this lifecycle operation.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "JobStatusHistories" ("Id","JobId","OrganizationId","From","To","ByUserId","At","Reason")
            SELECT gen_random_uuid(), j."Id", j."OrganizationId", j."Status", 'Closed', {actorId}, {now}, 'organization_deactivated'
            FROM "Jobs" j WHERE j."OrganizationId"={orgId} AND j."Status" IN ('Draft','Published','Paused')
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "Jobs" SET "Status"='Closed', "ClosedAt"={now}, "UpdatedAt"={now}
            WHERE "OrganizationId"={orgId} AND "Status" IN ('Draft','Published','Paused')
            """, ct);
        var retainUntil = now.AddMonths(retentionMonths);
        await db.Applications.IgnoreQueryFilters().Where(a => a.OrganizationId == orgId && a.RetainUntil == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, retainUntil), ct);
        var openAssignmentIds = db.AssessmentAssignments.IgnoreQueryFilters().Where(a => a.OrganizationId == orgId &&
                (a.Status == AssignmentStatus.Pending || a.Status == AssignmentStatus.InProgress))
            .Select(a => a.Id);
        var draftAnswerIds = db.AssessmentAnswers.IgnoreQueryFilters().Where(a => openAssignmentIds.Contains(a.AssignmentId)).Select(a => a.Id);
        await db.AssessmentAnswerOptions.IgnoreQueryFilters().Where(o => draftAnswerIds.Contains(o.AnswerId)).ExecuteDeleteAsync(ct);
        await db.AssessmentAnswers.IgnoreQueryFilters().Where(a => openAssignmentIds.Contains(a.AssignmentId)).ExecuteDeleteAsync(ct);
        await db.AssessmentAssignments.IgnoreQueryFilters().Where(a => openAssignmentIds.Contains(a.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AssignmentStatus.Cancelled).SetProperty(a => a.CancelledAt, now), ct);
        await db.Interviews.IgnoreQueryFilters().Where(i => i.OrganizationId == orgId &&
                (i.Status == InterviewStatus.Proposed || i.Status == InterviewStatus.Confirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InterviewStatus.Cancelled).SetProperty(i => i.CancelledAt, now).SetProperty(i => i.UpdatedAt, now), ct);
        await db.InterviewSlots.IgnoreQueryFilters().Where(s => s.OrganizationId == orgId && s.IsActive)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
        await db.OrganizationInvitations.IgnoreQueryFilters().Where(i => i.OrganizationId == orgId && i.Status == InvitationStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InvitationStatus.Revoked).SetProperty(i => i.RevokedAt, now)
                .SetProperty(i => i.RevokedByUserId, actorId), ct);
    }

    public async Task<IReadOnlyList<DeletionApplication>> ApplicationsForUserAsync(Guid userId, CancellationToken ct) =>
        await db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.CandidateUserId == userId)
            .OrderBy(a => a.JobId).ThenBy(a => a.Id)
            .Select(a => new DeletionApplication(a.Id, a.OrganizationId, a.JobId, a.ResumeFileId)).ToListAsync(ct);

    public Task<bool> HasApplicationsForUserAsync(Guid userId, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AnyAsync(a => a.CandidateUserId == userId, ct);

    public async Task DeleteApplicationTreeAsync(Guid appId, CancellationToken ct)
    {
        var answerIds = db.AssessmentAnswers.IgnoreQueryFilters().Where(x => x.AssignmentId != Guid.Empty
            && db.AssessmentAssignments.IgnoreQueryFilters().Any(a => a.Id == x.AssignmentId && a.ApplicationId == appId)).Select(x => x.Id);
        var assignmentIds = db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).Select(x => x.Id);
        await db.AssessmentAnswerOptions.IgnoreQueryFilters().Where(x => answerIds.Contains(x.AnswerId)).ExecuteDeleteAsync(ct);
        await db.AssessmentAnswers.IgnoreQueryFilters().Where(x => assignmentIds.Contains(x.AssignmentId)).ExecuteDeleteAsync(ct);
        await db.AssessmentResults.IgnoreQueryFilters().Where(x => assignmentIds.Contains(x.AssignmentId)).ExecuteDeleteAsync(ct);
        await db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).ExecuteDeleteAsync(ct);
        var interviewIds = db.Interviews.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).Select(x => x.Id);
        await db.InterviewSlots.IgnoreQueryFilters().Where(x => interviewIds.Contains(x.InterviewId)).ExecuteDeleteAsync(ct);
        await db.InterviewParticipants.IgnoreQueryFilters().Where(x => interviewIds.Contains(x.InterviewId)).ExecuteDeleteAsync(ct);
        await db.Interviews.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).ExecuteDeleteAsync(ct);
        await db.Evaluations.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).ExecuteDeleteAsync(ct);
        await db.ApplicationNotes.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).ExecuteDeleteAsync(ct);
        await db.ApplicationMovements.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).ExecuteDeleteAsync(ct);
        await db.ApplicationEvents.IgnoreQueryFilters().Where(x => x.ApplicationId == appId).ExecuteDeleteAsync(ct);
        // Organization-facing notifications follow their own 90-day terminal retention policy.
        // The candidate's recipient notifications are removed in DeleteCandidateDataAsync.
        await db.Applications.IgnoreQueryFilters().Where(x => x.Id == appId).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<DeletionResume>> ResumesForUserAsync(Guid userId, CancellationToken ct) =>
        await db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().Where(r => db.CandidateProfiles.Any(p => p.Id == r.CandidateProfileId && p.UserId == userId))
            .Select(r => new DeletionResume(r.Id, r.StorageKey, r.CandidateProfileId)).ToListAsync(ct);

    public Task<bool> HasResumesForUserAsync(Guid userId, CancellationToken ct) =>
        db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => db.CandidateProfiles.Any(p => p.Id == r.CandidateProfileId && p.UserId == userId), ct);

    public async Task DeleteResumeRowAsync(Guid resumeId, CancellationToken ct) =>
        await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == resumeId && r.PurgeStatus == ResumePurgeStatus.PurgePending).ExecuteDeleteAsync(ct);

    public Task<bool> HasAnyApplicationReferenceAsync(Guid resumeId, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AnyAsync(a => a.ResumeFileId == resumeId, ct);

    public async Task<bool> DeleteProfileAndExportRequestsAsync(Guid userId, Guid deletionRequestId, CancellationToken ct)
    {
        var profile = await db.CandidateProfiles.FromSqlInterpolated($"SELECT *, xmin FROM \"CandidateProfiles\" WHERE \"UserId\"={userId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (profile is not null && await db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.CandidateProfileId == profile.Id, ct)) return false;
        if (profile is not null) await db.CandidateProfiles.Where(p => p.Id == profile.Id).ExecuteDeleteAsync(ct); // six owned collections cascade
        await db.DataRequests.Where(r => r.UserId == userId && r.Id != deletionRequestId && r.Type == DataRequestType.Export).ExecuteDeleteAsync(ct);
        return true;
    }

    public async Task DeleteCandidateDataAsync(Guid userId, string? normalizedEmail, DateTimeOffset now, CancellationToken ct)
    {
        await db.JobFavorites.Where(x => x.CandidateUserId == userId).ExecuteDeleteAsync(ct);
        await db.NotificationPreferences.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Notifications.Where(x => x.RecipientUserId == userId).ExecuteDeleteAsync(ct);
        var placeholder = "DELETED-" + userId.ToString("N").ToUpperInvariant() + "@DELETED.INVALID";
        var display = "deleted-" + userId.ToString("N") + "@deleted.invalid";
        var subjectInvitations = db.OrganizationInvitations.IgnoreQueryFilters()
            .Where(i => i.AcceptedByUserId == userId || (normalizedEmail != null && i.NormalizedEmail == normalizedEmail));
        await subjectInvitations.Where(i => i.Status == InvitationStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Email, display).SetProperty(i => i.NormalizedEmail, placeholder)
                .SetProperty(i => i.Status, InvitationStatus.Revoked).SetProperty(i => i.RevokedAt, now), ct);
        await subjectInvitations.Where(i => i.Status != InvitationStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Email, display).SetProperty(i => i.NormalizedEmail, placeholder), ct);
        // M9: the subject's e-mail lives in clear text in EmailConfirmationTokens.NormalizedEmail; the account is anonymized, never deleted, so no cascade fires.
        await db.EmailConfirmationTokens.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.EmailOutbox.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.UserClaims.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.UserLogins.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.UserTokens.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.UserRoles.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
    }

    public async Task AnonymizeAccountAsync(Guid userId, string securityStamp, string passwordHash, CancellationToken ct)
    {
        var deleted = userId.ToString("N");
        var email = $"deleted-{deleted}@deleted.invalid";
        var normalized = email.ToUpperInvariant();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.UserName, email).SetProperty(u => u.NormalizedUserName, normalized)
            .SetProperty(u => u.Email, email).SetProperty(u => u.NormalizedEmail, normalized)
            .SetProperty(u => u.PhoneNumber, (string?)null).SetProperty(u => u.PasswordHash, passwordHash)
            .SetProperty(u => u.SecurityStamp, securityStamp).SetProperty(u => u.IsActive, false)
            .SetProperty(u => u.DisplayName, "Deleted User"), ct);
    }

    public Task UpdateRequestAsync(Guid requestId, DataRequestStatus status, string? checkpoint, DateTimeOffset? lockedUntil,
        DateTimeOffset? nextAttemptAt, string? errorCode, DateTimeOffset? completedAt, CancellationToken ct) =>
        db.DataRequests.Where(x => x.Id == requestId && (x.Status == DataRequestStatus.Executing || x.Status == DataRequestStatus.Failed))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.Checkpoint, checkpoint)
                .SetProperty(x => x.LockedUntil, lockedUntil).SetProperty(x => x.NextAttemptAt, nextAttemptAt)
                .SetProperty(x => x.LastErrorCode, errorCode).SetProperty(x => x.CompletedAt, completedAt), ct);
}
