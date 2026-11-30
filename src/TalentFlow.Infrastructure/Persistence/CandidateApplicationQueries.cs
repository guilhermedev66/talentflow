using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record OpenJob(Guid Id, Guid OrganizationId, string Title, string OrganizationName);
public sealed record ApplicationPage(IReadOnlyList<JobApplication> Items, int Page, int PageSize, bool HasMore);
public sealed record RecruiterResume(JobApplication Application, ResumeFile Resume);
public sealed record ScanTarget(Guid Id, Guid StorageKey, int Attempts);

/// <summary>
/// The ONLY place (besides MembershipQueries and PublicJobQueries) that bypasses the tenant query filter, introduced in M4.
/// Everything here is either filtered by the caller's own user id (candidate reads/locks) or tied to one explicit application
/// (resume lookup for a recruiter whose tenant was already resolved by the tenant middleware).
/// </summary>
public sealed class CandidateApplicationQueries(ApplicationDbContext db)
{
    public const int MaxPageSize = 50, MaxDepth = 1000;

    /// <summary>Takes a shared row lock on the job (SELECT ... FOR SHARE) so its status cannot change until the transaction ends.</summary>
    public async Task<bool> LockJobSharedAsync(Guid jobId, CancellationToken ct) =>
        await db.Jobs.FromSqlInterpolated($"SELECT * FROM \"Jobs\" WHERE \"Id\" = {jobId} FOR SHARE").IgnoreQueryFilters()
            .Select(j => (Guid?)j.Id).FirstOrDefaultAsync(ct) is not null;

    /// <summary>The job, only if it is currently open to applications: Published, not expired, organization active.</summary>
    public Task<OpenJob?> GetOpenJobAsync(Guid jobId, DateTimeOffset now, CancellationToken ct) =>
        (from job in db.Jobs.IgnoreQueryFilters().AsNoTracking()
         join org in db.Organizations.AsNoTracking() on job.OrganizationId equals org.Id
         where job.Id == jobId && org.IsActive && job.Status == JobStatus.Published && (job.ClosesAt == null || job.ClosesAt > now)
         select new OpenJob(job.Id, job.OrganizationId, job.Title, org.Name)).FirstOrDefaultAsync(ct);

    public Task<JobApplication?> FindOwnAsync(Guid userId, Guid jobId, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.CandidateUserId == userId && a.JobId == jobId).FirstOrDefaultAsync(ct);

    public Task<int> CountSinceAsync(Guid userId, DateTimeOffset since, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AsNoTracking().CountAsync(a => a.CandidateUserId == userId && a.AppliedAt >= since, ct);

    public async Task<ApplicationPage> ListOwnAsync(Guid userId, ApplicationStatus? status, int page, int pageSize, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var query = db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.CandidateUserId == userId);
        if (status is { } s) query = query.Where(a => a.Status == s);
        var rows = await query.OrderByDescending(a => a.AppliedAt).ThenBy(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        return new ApplicationPage(rows.Take(pageSize).ToList(), page, pageSize, rows.Count > pageSize);
    }

    /// <summary>The caller's own application (404 for anyone else's) and its immutable history.</summary>
    public async Task<(JobApplication Application, IReadOnlyList<ApplicationEvent> Events)?> GetOwnAsync(Guid userId, Guid id, CancellationToken ct)
    {
        var app = await db.Applications.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.CandidateUserId == userId, ct);
        if (app is null) return null;
        var events = await db.ApplicationEvents.IgnoreQueryFilters().AsNoTracking().Where(e => e.ApplicationId == app.Id).OrderBy(e => e.At).ToListAsync(ct);
        return (app, events);
    }

    /// <summary>Tracked and row-locked (FOR UPDATE) application owned by the caller; the caller sets the tenant before saving.</summary>
    public Task<JobApplication?> LockOwnAsync(Guid userId, Guid id, CancellationToken ct) =>
        db.Applications.FromSqlInterpolated($"SELECT *, xmin FROM \"Applications\" WHERE \"Id\" = {id} AND \"CandidateUserId\" = {userId} FOR UPDATE")
            .IgnoreQueryFilters().FirstOrDefaultAsync(ct);

    /// <summary>
    /// For a recruiter: the application plus the referenced resume (even if the candidate soft-deleted it, because the binary is retained).
    /// Applications go through the normal tenant filter, so the tenant resolved from the route must own the application and the job.
    /// </summary>
    public async Task<RecruiterResume?> GetRecruiterResumeAsync(Guid jobId, Guid applicationId, CancellationToken ct)
    {
        var app = await db.Applications.AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId && a.JobId == jobId, ct);
        if (app is null) return null;
        var resume = await db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(r => r.Id == app.ResumeFileId, ct);
        return resume is null ? null : new RecruiterResume(app, resume);
    }

    /// <summary>True when any application still within its retention references this resume; its binary must then be kept (purge is M8).</summary>
    public Task<bool> IsResumeRetainedAsync(Guid resumeId, DateTimeOffset now, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(a => a.ResumeFileId == resumeId && (a.RetainUntil == null || a.RetainUntil > now), ct);

    // ----- malware scanning (includes soft-deleted resumes that an application still references) -----

    public async Task<IReadOnlyList<Guid>> PendingScanIdsAsync(int take, CancellationToken ct) =>
        await db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().Where(r => r.ScanStatus == ScanStatus.Pending)
            .OrderBy(r => r.UploadedAt).Select(r => r.Id).Take(take).ToListAsync(ct);

    public Task<ScanTarget?> ScanTargetAsync(Guid resumeId, CancellationToken ct) =>
        db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().Where(r => r.Id == resumeId && r.ScanStatus == ScanStatus.Pending)
            .Select(r => new ScanTarget(r.Id, r.StorageKey, r.ScanAttempts)).FirstOrDefaultAsync(ct);

    public async Task RecordScanAsync(Guid resumeId, bool? infected, string? scannedSha256, DateTimeOffset now, CancellationToken ct)
    {
        var resume = await db.ResumeFiles.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == resumeId && r.ScanStatus == ScanStatus.Pending, ct);
        if (resume is null) return;
        if (infected is { } flag && scannedSha256 is not null) resume.ApplyScanResult(flag, scannedSha256, now);
        else resume.RecordScanFailure(now);
        await db.SaveChangesAsync(ct);
    }
}
