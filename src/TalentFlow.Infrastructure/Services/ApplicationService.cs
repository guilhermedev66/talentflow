using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum ApplyOutcome
{
    Created, Replayed, JobNotOpen, SelfApplication, AlreadyApplied, AlreadyWithdrawn, IdempotencyMismatch, DailyLimit, ProfileRequired, ResumeRequired
}

public sealed record ApplyInput(string? CoverLetter, bool ShareContactInfo, bool ShareProfileDetails);
public sealed record ApplyResult(ApplyOutcome Outcome, JobApplication? Application);

public enum WithdrawOutcome { Withdrawn, AlreadyWithdrawn, NotFound, PreconditionRequired, PreconditionFailed, NotWithdrawable }
public sealed record WithdrawResult(WithdrawOutcome Outcome, JobApplication? Application);

/// <summary>
/// Applying and withdrawing. Lock order is always Job (FOR SHARE) -> Application. The tenant is set from the JOB (never from the
/// client) only right before the tenant-scoped rows are written.
/// </summary>
public sealed class ApplicationService(ApplicationDbContext db, CandidateApplicationQueries queries, MembershipQueries memberships,
    ICurrentTenant tenant, TimeProvider time)
{
    public static string BodyHash(string? coverLetter, bool shareContact, bool shareDetails) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"v1|{coverLetter?.Trim()}|{shareContact}|{shareDetails}")));

    public async Task<ApplyResult> ApplyAsync(Guid userId, Guid jobId, ApplyInput input, string? idempotencyKey, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        string? cover;
        try { cover = TextRules.Optional(input.CoverLetter, "coverLetter", JobApplication.MaxCoverLetter, multiline: true); }
        catch (CandidateValidationException e) { throw new ApplicationValidationException(e.Field, e.Message); }
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        if (key is { Length: > JobApplication.MaxIdempotencyKeyLength } || key?.Any(char.IsControl) == true)
            throw new ApplicationValidationException("idempotencyKey", "Idempotency-Key is invalid.");
        var bodyHash = BodyHash(cover, input.ShareContactInfo, input.ShareProfileDetails);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Lock order: advisory(user) -> Job (FOR SHARE) -> ResumeFile (FOR SHARE) -> Application (insert). The transaction-scoped advisory
        // lock serializes this candidate's applies, so the daily cap cannot be exceeded by simultaneous requests to different jobs. It is
        // NOT a row lock on AspNetUsers, so it cannot deadlock with job transitions (which take FOR KEY SHARE there through FKs) and it
        // does not block refresh/logout.
        await db.LockUserAsync(AdvisoryLocks.ApplyScope, userId, ct);

        // An exact replay of the caller's OWN Idempotency-Key is resolved before the job is required to be open, so a retry after a
        // timeout still recovers the application even if the job closed in the meantime. This only ever reads the caller's own row
        // (filtered by user and job) and creates nothing.
        if (key is not null)
        {
            var own = await queries.FindOwnAsync(userId, jobId, ct);
            if (own is not null && own.IdempotencyKey == key) return Resolve(own, key, bodyHash, now);
        }

        if (!await queries.LockJobSharedAsync(jobId, ct)) return new(ApplyOutcome.JobNotOpen, null);
        var job = await queries.GetOpenJobAsync(jobId, now, ct);
        if (job is null) return new(ApplyOutcome.JobNotOpen, null);

        // Anyone with an active membership in the job's organization cannot apply to its jobs.
        if ((await memberships.ListForUserAsync(userId, ct)).Any(m => m.OrganizationId == job.OrganizationId))
            return new(ApplyOutcome.SelfApplication, null);

        var existing = await queries.FindOwnAsync(userId, jobId, ct);
        if (existing is not null) return Resolve(existing, key, bodyHash, now);

        if (await queries.CountSinceAsync(userId, now.AddHours(-24), ct) >= JobApplication.MaxPerCandidatePerDay)
            return new(ApplyOutcome.DailyLimit, null);

        var profile = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile is null || string.IsNullOrWhiteSpace(profile.FullName)) return new(ApplyOutcome.ProfileRequired, null);
        // The query filter already hides deleted resumes; an infected resume is never current (see ResumeFile.ApplyScanResult).
        // Shared row lock on the resume read: a concurrent DELETE of that resume (FOR UPDATE) waits for this transaction, so the binary can
        // never be purged under an application that is being created.
        var resume = await db.ResumeFiles.FromSqlInterpolated($"""
                SELECT * FROM "ResumeFiles" WHERE "CandidateProfileId" = {profile.Id} AND "IsCurrent" = TRUE AND "DeletedAt" IS NULL
                AND "ScanStatus" <> 'Infected' FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        if (resume is null) return new(ApplyOutcome.ResumeRequired, null);

        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var details = input.ShareProfileDetails;
        var snapshot = ApplicationSnapshotBuilder.Build(profile, cover, email, details, input.ShareContactInfo,
            details ? await db.Educations.AsNoTracking().Where(x => x.CandidateProfileId == profile.Id).OrderBy(x => x.StartDate).ToListAsync(ct) : [],
            details ? await db.WorkExperiences.AsNoTracking().Where(x => x.CandidateProfileId == profile.Id).OrderBy(x => x.StartDate).ToListAsync(ct) : [],
            details ? await db.Certifications.AsNoTracking().Where(x => x.CandidateProfileId == profile.Id).OrderBy(x => x.IssuedOn).ToListAsync(ct) : [],
            details ? await db.Skills.AsNoTracking().Where(x => x.CandidateProfileId == profile.Id).OrderBy(x => x.Name).ToListAsync(ct) : [],
            details ? await db.LanguageProficiencies.AsNoTracking().Where(x => x.CandidateProfileId == profile.Id).OrderBy(x => x.Language).ToListAsync(ct) : [],
            details ? await db.ProfessionalLinks.AsNoTracking().Where(x => x.CandidateProfileId == profile.Id).OrderBy(x => x.Type).ToListAsync(ct) : []);

        var entryStage = await queries.GetEntryStageIdAsync(job.Id, ct);
        if (entryStage is null) return new(ApplyOutcome.JobNotOpen, null);   // a job without a pipeline cannot take applications
        var application = new JobApplication(job.Id, job.OrganizationId, userId, job.Title, job.OrganizationName, cover, snapshot, details,
            input.ShareContactInfo, resume, key, key is null ? null : bodyHash, null, entryStage.Value, now);
        tenant.OrganizationId = job.OrganizationId;   // server-resolved from the job, only now that the tenant-scoped rows are written
        db.Applications.Add(application);
        db.ApplicationEvents.Add(application.NewAppliedEvent());
        db.AuditEvents.Add(new AuditEvent(now, userId, job.OrganizationId, "application.created", "Application", application.Id.ToString(), ip));
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Concurrent identical request won the unique index: resolve against the winner.
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var winner = await queries.FindOwnAsync(userId, jobId, ct);
            return winner is null ? new(ApplyOutcome.AlreadyApplied, null) : Resolve(winner, key, bodyHash, now);
        }
        return new(ApplyOutcome.Created, application);
    }

    public async Task<WithdrawResult> WithdrawAsync(Guid userId, Guid applicationId, uint? ifMatch, string? reason, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var application = await queries.LockOwnAsync(userId, applicationId, ct);
        if (application is null) return new(WithdrawOutcome.NotFound, null);                       // 1. ownership
        if (ifMatch is null) return new(WithdrawOutcome.PreconditionRequired, null);                 // 2. precondition
        if (application.RowVersion != ifMatch) return new(WithdrawOutcome.PreconditionFailed, null);
        ApplicationEvent? withdrawn;
        try { withdrawn = application.Withdraw(reason, now); }                                       // 3. state
        catch (ApplicationStateException) { return new(WithdrawOutcome.NotWithdrawable, null); }
        if (withdrawn is null) return new(WithdrawOutcome.AlreadyWithdrawn, application);
        tenant.OrganizationId = application.OrganizationId;
        await AssessmentLifecycle.CancelOpenAssignmentsAsync(db, application.Id, now, ct);   // M6: no open assessment survives a withdrawal
        await InterviewLifecycle.CancelOpenInterviewsAsync(db, application, now, ct);         // M7: nor an open interview
        db.ApplicationEvents.Add(withdrawn);
        db.AuditEvents.Add(new AuditEvent(now, userId, application.OrganizationId, "application.withdrawn", "Application", application.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(WithdrawOutcome.PreconditionFailed, null); }
        return new(WithdrawOutcome.Withdrawn, application);
    }

    public static int RetentionMonths(IConfiguration configuration) =>
        int.TryParse(configuration["Retention:ApplicationMonths"], out var months) && months is > 0 and <= 120 ? months : 12;

    private static ApplyResult Resolve(JobApplication existing, string? key, string bodyHash, DateTimeOffset now)
    {
        if (key is not null && existing.IdempotencyKey == key)
        {
            if (!existing.SameBodyAs(bodyHash)) return new(ApplyOutcome.IdempotencyMismatch, null);
            if (now - existing.AppliedAt <= JobApplication.IdempotencyWindow) return new(ApplyOutcome.Replayed, existing);
        }
        return new(existing.Status == ApplicationStatus.Withdrawn ? ApplyOutcome.AlreadyWithdrawn : ApplyOutcome.AlreadyApplied, existing);
    }
}
