using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Invitations;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record ExpiredApplication(Guid Id, Guid OrganizationId, Guid JobId);
public sealed record PurgeResume(Guid Id, Guid ProfileId, Guid StorageKey, DateTimeOffset? PurgeLeaseUntil);

/// <summary>Retention-only cross-tenant data access; claims are always revalidated after acquiring locks in global order.</summary>
public sealed class RetentionMaintenanceQueries(ApplicationDbContext db)
{
    public Task<int> ExpireInvitationsAsync(DateTimeOffset now, CancellationToken ct) =>
        db.OrganizationInvitations.IgnoreQueryFilters().Where(i => i.Status == InvitationStatus.Pending && i.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InvitationStatus.Expired), ct);

    public Task<int> DeleteExpiredInvitationsAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        db.OrganizationInvitations.IgnoreQueryFilters().Where(i =>
                (i.Status == InvitationStatus.Accepted && i.AcceptedAt <= cutoff)
                || (i.Status == InvitationStatus.Revoked && i.RevokedAt <= cutoff)
                || (i.Status == InvitationStatus.Expired && i.ExpiresAt <= cutoff))
            .ExecuteDeleteAsync(ct);

    public async Task<IReadOnlyList<ExpiredApplication>> ExpiredApplicationsAsync(DateTimeOffset now, int batch, CancellationToken ct) =>
        await db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.RetainUntil != null && a.RetainUntil <= now)
            .OrderBy(a => a.RetainUntil).ThenBy(a => a.JobId).ThenBy(a => a.Id).Take(batch)
            .Select(a => new ExpiredApplication(a.Id, a.OrganizationId, a.JobId)).ToListAsync(ct);

    public async Task<bool> LockEligibleApplicationAsync(ExpiredApplication item, DateTimeOffset now, CancellationToken ct)
    {
        await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\"={item.OrganizationId} FOR SHARE")
            .SingleOrDefaultAsync(ct);
        await db.Jobs.FromSqlInterpolated($"SELECT *, xmin FROM \"Jobs\" WHERE \"Id\"={item.JobId} FOR SHARE")
            .IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        var app = await db.Applications.FromSqlInterpolated($"SELECT *, xmin FROM \"Applications\" WHERE \"Id\"={item.Id} FOR UPDATE SKIP LOCKED")
            .IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        return app is not null && app.OrganizationId == item.OrganizationId && app.JobId == item.JobId
            && app.RetainUntil is { } retainUntil && retainUntil <= now;
    }

    public async Task<IReadOnlyList<PurgeResume>> CandidateResumesAsync(DateTimeOffset now, int batch, CancellationToken ct) =>
        await db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().Where(r => r.DeletedAt != null &&
                (r.PurgeStatus == ResumePurgeStatus.PurgePending && (r.PurgeLeaseUntil == null || r.PurgeLeaseUntil < now)
                 || r.PurgeStatus == ResumePurgeStatus.Active && !db.Applications.IgnoreQueryFilters().Any(a => a.ResumeFileId == r.Id)))
            .OrderBy(r => r.DeletedAt).ThenBy(r => r.Id).Take(batch)
            .Select(r => new PurgeResume(r.Id, r.CandidateProfileId, r.StorageKey, r.PurgeLeaseUntil)).ToListAsync(ct);

    public async Task<PurgeResume?> ClaimResumeAsync(Guid id, DateTimeOffset now, DateTimeOffset lease, CancellationToken ct)
    {
        var profileId = await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id).Select(r => (Guid?)r.CandidateProfileId).SingleOrDefaultAsync(ct);
        if (profileId is null) return null;
        await db.CandidateProfiles.FromSqlInterpolated($"SELECT *, xmin FROM \"CandidateProfiles\" WHERE \"Id\"={profileId.Value} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        var resume = await db.ResumeFiles.FromSqlInterpolated($"SELECT * FROM \"ResumeFiles\" WHERE \"Id\"={id} FOR UPDATE SKIP LOCKED")
            .IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        if (resume is null || resume.DeletedAt is null) return null;
        var referenced = await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.ResumeFileId == id, ct);
        if (referenced) return null;
        if (resume.PurgeStatus == ResumePurgeStatus.PurgePending && resume.PurgeLeaseUntil >= now) return null;
        await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PurgeStatus, ResumePurgeStatus.PurgePending).SetProperty(r => r.PurgeLeaseUntil, lease), ct);
        return new PurgeResume(resume.Id, resume.CandidateProfileId, resume.StorageKey, lease);
    }

    public async Task CompleteResumePurgeAsync(Guid id, CancellationToken ct)
    {
        if (await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.ResumeFileId == id, ct)) return;
        await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id && r.PurgeStatus == ResumePurgeStatus.PurgePending).ExecuteDeleteAsync(ct);
    }

    public Task<bool> HasAnyApplicationReferenceAsync(Guid resumeId, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AnyAsync(a => a.ResumeFileId == resumeId, ct);
}
