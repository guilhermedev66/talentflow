using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.Infrastructure.Services;

public sealed class RetentionPurger(ApplicationDbContext db, RetentionMaintenanceQueries retention,
    DeletionMaintenanceQueries deletion, IFileStorage storage, TimeProvider time, ILogger<RetentionPurger> logger)
{
    public const int BatchSize = 50;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var apps = await retention.ExpiredApplicationsAsync(now, BatchSize, ct);
        var removed = 0;
        foreach (var app in apps)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await retention.LockEligibleApplicationAsync(app, now, ct)) { await tx.RollbackAsync(ct); continue; }
            await deletion.DeleteApplicationTreeAsync(app.Id, ct);
            await tx.CommitAsync(ct);
            db.AuditEvents.Add(new AuditEvent(now, null, app.OrganizationId, "retention.application.purged", "Application", app.Id.ToString(), null));
            await db.SaveChangesAsync(ct);
            removed++;
        }

        var resumeCandidates = await retention.CandidateResumesAsync(now, BatchSize, ct);
        foreach (var candidate in resumeCandidates)
        {
            PurgeResume? claimed;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                claimed = await retention.ClaimResumeAsync(candidate.Id, now, now + Lease, ct);
                if (claimed is null) { await tx.RollbackAsync(ct); continue; }
                await tx.CommitAsync(ct);
            }
            try { await storage.DeleteAsync(claimed.StorageKey, ct); }
            catch (Exception e) { logger.LogWarning("Resume purge {ResumeId} failed with {ErrorCode}.", claimed.Id, e is StorageException se ? se.Code : "storage_io_error"); continue; }
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                if (!await retention.HasAnyApplicationReferenceAsync(claimed.Id, ct))
                    await retention.CompleteResumePurgeAsync(claimed.Id, ct);
                await tx.CommitAsync(ct);
            }
            db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), null, null, "retention.resume.purged", "ResumeFile", claimed.Id.ToString(), null));
            await db.SaveChangesAsync(ct);
            removed++;
        }
        return removed;
    }
}
