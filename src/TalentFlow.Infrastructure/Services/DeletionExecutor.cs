using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Identity;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.Infrastructure.Services;

public sealed class DeletionExecutor(ApplicationDbContext db, DeletionMaintenanceQueries queries, IFileStorage storage,
    TimeProvider time, IConfiguration configuration, ILogger<DeletionExecutor> logger)
{
    public const int BatchSize = 10, MaxAttempts = 5;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        IReadOnlyList<DeletionClaim> poisonPills;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            poisonPills = await queries.FailExpiredPoisonPillsAsync(now, BatchSize, MaxAttempts, ct);
            foreach (var poison in poisonPills)
                db.AuditEvents.Add(new AuditEvent(now, poison.UserId, null, "candidate.deletion.execution_failed", "DataRequest", poison.RequestId.ToString(), null));
            if (poisonPills.Count > 0) await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        foreach (var poison in poisonPills)
            logger.LogCritical("Deletion request {RequestId} exhausted its retry limit with an expired lease.", poison.RequestId);

        var claims = await queries.ClaimAsync(now, now + Lease, BatchSize, MaxAttempts, ct);
        foreach (var claim in claims) await ExecuteAsync(claim, ct);
        return claims.Count;
    }

    private async Task ExecuteAsync(DeletionClaim claim, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var phase = "kill_switch";
        try
        {
            // Phase 0 is isolated: never hold organization/job/application locks while locking AspNetUsers.
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                await queries.KillSwitchAsync(claim.UserId, Guid.NewGuid().ToString("N"), now, ct);
                await queries.UpdateRequestAsync(claim.RequestId, DataRequestStatus.Executing, "kill_switch", now + Lease, null, null, null, ct);
                db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), claim.UserId, null,
                    "candidate.deletion.execution_started", "DataRequest", claim.RequestId.ToString(), null));
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }

            phase = "organization_cleanup";
            var orgIds = await queries.AllOrganizationIdsForUserAsync(claim.UserId, ct);
            foreach (var orgId in orgIds)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var org = await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\"={orgId} FOR UPDATE")
                    .SingleOrDefaultAsync(ct);
                if (org is not null)
                {
                    var admin = await queries.IsActiveAdminMemberAsync(orgId, claim.UserId, ct);
                    var hasOtherAdmin = await queries.HasOtherActiveAdminAsync(orgId, claim.UserId, ct);
                    if (admin && !hasOtherAdmin || org.CreatedByUserId == claim.UserId && !hasOtherAdmin)
                    {
                        var retentionMonths = ApplicationService.RetentionMonths(configuration);
                        await queries.DeactivateOrganizationAndCloseDataAsync(orgId, claim.UserId, now, retentionMonths, ct);
                        await queries.DeactivateAllOrganizationMembershipsAsync(orgId, now, ct);
                    }
                    else await queries.DeactivateOrganizationMembershipsAsync(orgId, claim.UserId, now, ct);
                }
                await tx.CommitAsync(ct);
            }

            phase = "application_cleanup";
            await queries.UpdateRequestAsync(claim.RequestId, DataRequestStatus.Executing, "memberships", time.GetUtcNow() + Lease, null, null, null, ct);
            while (true)
            {
                var applications = await queries.ApplicationsForUserAsync(claim.UserId, ct);
                if (applications.Count == 0) break;
                foreach (var app in applications)
                {
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    if (await queries.LockApplicationAsync(app, claim.UserId, ct))
                    {
                        await queries.DeleteApplicationTreeAsync(app.Id, ct);
                        await tx.CommitAsync(ct);
                    }
                    else await tx.RollbackAsync(ct);
                }
                if (!await queries.HasApplicationsForUserAsync(claim.UserId, ct)) break;
            }
            phase = "resume_cleanup";
            await queries.UpdateRequestAsync(claim.RequestId, DataRequestStatus.Executing, "applications", time.GetUtcNow() + Lease, null, null, null, ct);

            var normalizedEmail = await queries.GetNormalizedEmailAsync(claim.UserId, ct);
            await queries.DisableParticipantSlotsAsync(claim.UserId, now, ct);
            while (true)
            {
                var resumes = await queries.ResumesForUserAsync(claim.UserId, ct);
                if (resumes.Count == 0) break;
                foreach (var resume in resumes)
                {
                    await using (var tx = await db.Database.BeginTransactionAsync(ct))
                    {
                    await queries.ClaimResumeForDeletionAsync(resume.Id, time.GetUtcNow() + Lease, ct);
                        await tx.CommitAsync(ct);
                    }
                    await storage.DeleteAsync(resume.StorageKey, ct);
                    await using var finish = await db.Database.BeginTransactionAsync(ct);
                    if (!await queries.HasAnyApplicationReferenceAsync(resume.Id, ct)) await queries.DeleteResumeRowAsync(resume.Id, ct);
                    await finish.CommitAsync(ct);
                }
                if (!await queries.HasResumesForUserAsync(claim.UserId, ct)) break;
            }

            phase = "profile_cleanup";
            await queries.DeleteCandidateDataAsync(claim.UserId, normalizedEmail, now, ct);
            while (true)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (await queries.DeleteProfileAndExportRequestsAsync(claim.UserId, claim.RequestId, ct))
                { await tx.CommitAsync(ct); break; }
                await tx.RollbackAsync(ct);
                var remaining = await queries.ResumesForUserAsync(claim.UserId, ct);
                foreach (var resume in remaining)
                {
                    await using var fileTx = await db.Database.BeginTransactionAsync(ct);
                    await queries.ClaimResumeForDeletionAsync(resume.Id, time.GetUtcNow() + Lease, ct);
                    await fileTx.CommitAsync(ct);
                    await storage.DeleteAsync(resume.StorageKey, ct);
                    await using var finishTx = await db.Database.BeginTransactionAsync(ct);
                    if (!await queries.HasAnyApplicationReferenceAsync(resume.Id, ct)) await queries.DeleteResumeRowAsync(resume.Id, ct);
                    await finishTx.CommitAsync(ct);
                }
            }
            phase = "account_anonymization";
            var randomPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
            var passwordHash = new PasswordHasher<ApplicationUser>().HashPassword(new ApplicationUser { Id = claim.UserId }, randomPassword);
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var completedAt = time.GetUtcNow();
                await queries.AnonymizeAccountAsync(claim.UserId, Guid.NewGuid().ToString("N"), passwordHash, ct);
                await queries.UpdateRequestAsync(claim.RequestId, DataRequestStatus.Completed, "completed", null, null, null, completedAt, ct);
                db.AuditEvents.Add(new AuditEvent(completedAt, claim.UserId, null,
                    "candidate.deletion.execution_completed", "DataRequest", claim.RequestId.ToString(), null));
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            foreach (var entry in db.ChangeTracker.Entries<AuditEvent>().Where(entry => entry.State == EntityState.Added
                         && entry.Entity.Action == "candidate.deletion.execution_completed"
                         && entry.Entity.TargetId == claim.RequestId.ToString()).ToList())
                entry.State = EntityState.Detached;
            var code = e is StorageException se ? se.Code switch
            {
                "storage_key_error" => "storage_key_error",
                _ => "storage_io_error"
            } : e is TimeoutException ? "lock_timeout" : e is DbUpdateException or Npgsql.NpgsqlException
                ? "db_transient" : "unexpected_error";
            var permanent = claim.AttemptCount >= MaxAttempts;
            var retryAt = time.GetUtcNow() + TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, claim.AttemptCount)));
            await queries.UpdateRequestAsync(claim.RequestId, permanent ? DataRequestStatus.Failed : DataRequestStatus.Executing,
                $"failed_{phase}", null, permanent ? null : retryAt, code, null, CancellationToken.None);
            if (permanent)
            {
                db.AuditEvents.Add(new TalentFlow.Domain.AuditEvent(time.GetUtcNow(), claim.UserId, null,
                    "candidate.deletion.execution_failed", "DataRequest", claim.RequestId.ToString(), null));
                await db.SaveChangesAsync(CancellationToken.None);
                logger.LogCritical("Deletion request {RequestId} failed permanently with code {ErrorCode}.", claim.RequestId, code);
            }
            else logger.LogWarning("Deletion request {RequestId} will retry with code {ErrorCode}.", claim.RequestId, code);
        }
    }
}
