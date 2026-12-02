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
    public Task<int> ExpireInvitationsAsync(DateTimeOffset now, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "OrganizationInvitations"
                WHERE "Status" = 'Pending' AND "ExpiresAt" <= {now}
                ORDER BY "ExpiresAt", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            UPDATE "OrganizationInvitations" i SET "Status" = 'Expired'
            FROM due WHERE i."Id" = due."Id"
            """, ct);

    public Task<int> DeleteExpiredInvitationsAsync(DateTimeOffset cutoff, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "OrganizationInvitations"
                WHERE ("Status" = 'Accepted' AND "AcceptedAt" <= {cutoff})
                   OR ("Status" = 'Revoked' AND "RevokedAt" <= {cutoff})
                   OR ("Status" = 'Expired' AND "ExpiresAt" <= {cutoff})
                ORDER BY "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "OrganizationInvitations" i USING due WHERE i."Id" = due."Id"
            """, ct);

    public Task<int> MarkStuckNotificationsDeadAsync(DateTimeOffset now, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "Notifications"
                WHERE "CreatedAt" <= {now.AddDays(-7)} AND "DeliveryStatus" IN ('Pending','Failed')
                ORDER BY "CreatedAt", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            UPDATE "Notifications" n SET "DeliveryStatus"='Dead', "TerminalAt"={now}, "LockedUntil"=NULL
            FROM due WHERE n."Id"=due."Id"
            """, ct);

    public Task<int> MarkExpiredProcessingNotificationsDeadAsync(DateTimeOffset now, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "Notifications"
                WHERE "DeliveryStatus"='Processing' AND "LockedUntil" < {now}
                  AND "CreatedAt" <= {now.AddDays(-7)} AND "Attempts" >= 5
                ORDER BY "LockedUntil", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            UPDATE "Notifications" n SET "DeliveryStatus"='Dead', "TerminalAt"={now}, "LockedUntil"=NULL
            FROM due WHERE n."Id"=due."Id"
            """, ct);

    public Task<int> DeleteTerminalNotificationsAsync(DateTimeOffset cutoff, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "Notifications" WHERE "TerminalAt" IS NOT NULL AND "TerminalAt" <= {cutoff}
                ORDER BY "TerminalAt", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "Notifications" n USING due WHERE n."Id"=due."Id"
            """, ct);

    public Task<int> ClearAuditEventIpsAsync(DateTimeOffset cutoff, DateTimeOffset now, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "AuditEvents" WHERE "Ip" IS NOT NULL AND "At" <= {cutoff}
                ORDER BY "At", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            ), cleared AS (
                UPDATE "AuditEvents" a SET "Ip"=NULL FROM due WHERE a."Id"=due."Id" RETURNING a."Id"
            )
            INSERT INTO "AuditEvents" ("Id","At","ActorUserId","OrganizationId","Action","TargetType","TargetId","Ip")
            SELECT gen_random_uuid(), {now}, NULL, NULL, 'retention.ip.cleared', 'AuditEvent', "Id"::text, NULL FROM cleared
            """, ct);

    public Task<int> ClearRefreshTokenIpsAsync(DateTimeOffset cutoff, DateTimeOffset now, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "RefreshTokens" WHERE "CreatedByIp" IS NOT NULL AND "CreatedAt" <= {cutoff}
                ORDER BY "CreatedAt", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            ), cleared AS (
                UPDATE "RefreshTokens" r SET "CreatedByIp"=NULL FROM due WHERE r."Id"=due."Id" RETURNING r."Id"
            )
            INSERT INTO "AuditEvents" ("Id","At","ActorUserId","OrganizationId","Action","TargetType","TargetId","Ip")
            SELECT gen_random_uuid(), {now}, NULL, NULL, 'retention.ip.cleared', 'RefreshToken', "Id"::text, NULL FROM cleared
            """, ct);

    public Task<int> DeleteExpiredRefreshTokensAsync(DateTimeOffset cutoff, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS MATERIALIZED (
                SELECT "Id" FROM "RefreshTokens" WHERE "ExpiresAt" <= {cutoff}
                ORDER BY "ExpiresAt", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            ), unlinked AS (
                UPDATE "RefreshTokens" r SET "ReplacedById"=NULL
                WHERE r."ReplacedById" IN (SELECT "Id" FROM due) OR r."Id" IN (SELECT "Id" FROM due)
                RETURNING r."Id"
            )
            DELETE FROM "RefreshTokens" r USING due WHERE r."Id"=due."Id"
            """, ct);

    public Task<int> DeleteOldAuditEventsAsync(DateTimeOffset cutoff, int batch, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT "Id" FROM "AuditEvents" WHERE "At" <= {cutoff}
                ORDER BY "At", "Id" LIMIT {batch} FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "AuditEvents" a USING due WHERE a."Id"=due."Id"
            """, ct);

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

    public async Task<bool> CompleteResumePurgeAsync(Guid id, CancellationToken ct)
    {
        if (await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.ResumeFileId == id, ct)) return false;
        return await db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id && r.PurgeStatus == ResumePurgeStatus.PurgePending)
            .ExecuteDeleteAsync(ct) > 0;
    }

    public Task<bool> HasAnyApplicationReferenceAsync(Guid resumeId, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AnyAsync(a => a.ResumeFileId == resumeId, ct);
}
