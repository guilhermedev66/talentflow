using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record OpenJob(Guid Id, Guid OrganizationId, string Title, string OrganizationName);
public sealed record ApplicationPage(IReadOnlyList<JobApplication> Items, int Page, int PageSize, bool HasMore);
public sealed record RecruiterResume(JobApplication Application, ResumeFile Resume);
public sealed record ScanTarget(Guid Id, Guid StorageKey, int Attempts, string Sha256, long SizeBytes);

// ---- candidate-facing projections (M5): explicit fields only; never ReasonCode, Note, actor, evaluations or notes ----
public sealed record TimelineEntry(string Type, DateTimeOffset At, string? StageName);
public sealed record CandidateApplicationSummary(Guid Id, Guid JobId, string JobTitle, string OrganizationName, string Status,
    DateTimeOffset AppliedAt, DateTimeOffset? WithdrawnAt, string? CurrentStage);
public sealed record CandidateApplicationSummaryPage(IReadOnlyList<CandidateApplicationSummary> Items, int Page, int PageSize, bool HasMore);
public sealed record CandidateApplicationDetail(CandidateApplicationSummary Summary, string? WithdrawReason, string? CoverLetter,
    bool ShareContactInfo, bool ShareProfileDetails, DateTimeOffset ConsentAt, string ConsentVersion, string ResumeContentType, long ResumeSizeBytes,
    string CoreSnapshot, string? DetailsSnapshot, string? ContactSnapshot, uint RowVersion, IReadOnlyList<TimelineEntry> Timeline);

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

    /// <summary>The job's Application (entry) stage; the initial stage of a new application is always set from here on the server.</summary>
    public Task<Guid?> GetEntryStageIdAsync(Guid jobId, CancellationToken ct) =>
        db.JobStages.IgnoreQueryFilters().AsNoTracking().Where(s => s.JobId == jobId && s.Kind == StageKind.Application)
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);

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
        var resume = await db.ResumeFiles.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == app.ResumeFileId && r.PurgeStatus == ResumePurgeStatus.Active, ct);
        return resume is null ? null : new RecruiterResume(app, resume);
    }

    /// <summary>True when any application row, including an expired row not yet purged, still references this resume.</summary>
    public Task<bool> IsResumeRetainedAsync(Guid resumeId, DateTimeOffset now, CancellationToken ct) =>
        db.Applications.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(a => a.ResumeFileId == resumeId, ct);

    // ===================== candidate-facing views (projection, external status, safe timeline) =====================

    private sealed record Row(Guid Id, Guid JobId, string JobTitle, string OrganizationName, ApplicationStatus Status, DateTimeOffset AppliedAt,
        DateTimeOffset? WithdrawnAt, Guid CurrentStageId);

    /// <summary>The status the candidate sees: Rejected is shown as Closed, with no reason.</summary>
    public static string ExternalStatus(ApplicationStatus status) => status switch
    {
        ApplicationStatus.Rejected => "Closed",
        ApplicationStatus.Hired => "Hired",
        ApplicationStatus.Withdrawn => "Withdrawn",
        _ => "Active"
    };

    /// <summary>The caller's own applications as summaries. The status filter uses INTERNAL statuses (Closed maps to Rejected).</summary>
    public async Task<CandidateApplicationSummaryPage> ListOwnViewAsync(Guid userId, ApplicationStatus? status, int page, int pageSize, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var query = db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.CandidateUserId == userId);
        if (status is { } s) query = query.Where(a => a.Status == s);
        var rows = await query.OrderByDescending(a => a.AppliedAt).ThenBy(a => a.Id).Skip((page - 1) * pageSize).Take(pageSize + 1)
            .Select(a => new Row(a.Id, a.JobId, a.JobTitleSnapshot, a.OrganizationNameSnapshot, a.Status, a.AppliedAt, a.WithdrawnAt, a.CurrentStageId))
            .ToListAsync(ct);
        var pageRows = rows.Take(pageSize).ToList();
        var names = await CurrentStageNamesAsync(pageRows, ct);
        var items = pageRows.Select(r => ToSummary(r, names.GetValueOrDefault(r.Id))).ToList();
        return new CandidateApplicationSummaryPage(items, page, pageSize, rows.Count > pageSize);
    }

    /// <summary>One of the caller's own applications (null for anyone else's) with its safe timeline.</summary>
    public async Task<CandidateApplicationDetail?> GetOwnViewAsync(Guid userId, Guid id, CancellationToken ct)
    {
        var raw = await db.Applications.IgnoreQueryFilters().AsNoTracking().Where(a => a.Id == id && a.CandidateUserId == userId)
            .Select(a => new
            {
                Row = new Row(a.Id, a.JobId, a.JobTitleSnapshot, a.OrganizationNameSnapshot, a.Status, a.AppliedAt, a.WithdrawnAt, a.CurrentStageId),
                a.WithdrawReason, a.CoverLetter, a.ShareContactInfo, a.ShareProfileDetails, a.ConsentAt, a.ConsentVersion, a.ResumeContentType,
                a.ResumeSizeBytes, a.CoreSnapshot, a.DetailsSnapshot, a.ContactSnapshot, a.RowVersion
            }).FirstOrDefaultAsync(ct);
        if (raw is null) return null;

        var names = await CurrentStageNamesAsync([raw.Row], ct);
        var summary = ToSummary(raw.Row, names.GetValueOrDefault(raw.Row.Id));

        // Timeline: Applied, Withdrawn, Hired, Closed (a rejection) and stage changes ONLY to stages visible to the candidate.
        // Reopened is omitted. Nothing here carries a reason, note, actor or evaluation.
        var events = await (from e in db.ApplicationEvents.IgnoreQueryFilters().AsNoTracking()
                            where e.ApplicationId == raw.Row.Id
                            join st in db.JobStages.IgnoreQueryFilters().AsNoTracking() on e.StageId equals st.Id into stages
                            from st in stages.DefaultIfEmpty()
                            orderby e.At
                            select new { e.Type, e.At, StageName = st == null ? null : st.Name, Visible = st != null && st.VisibleToCandidate }).ToListAsync(ct);
        var timeline = new List<TimelineEntry>();
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case ApplicationEventType.Applied: timeline.Add(new TimelineEntry("Applied", e.At, null)); break;
                case ApplicationEventType.Withdrawn: timeline.Add(new TimelineEntry("Withdrawn", e.At, null)); break;
                case ApplicationEventType.Hired: timeline.Add(new TimelineEntry("Hired", e.At, null)); break;
                case ApplicationEventType.Rejected: timeline.Add(new TimelineEntry("Closed", e.At, null)); break;
                case ApplicationEventType.StageChanged when e.Visible: timeline.Add(new TimelineEntry("StageChanged", e.At, e.StageName)); break;
            }
        }
        return new CandidateApplicationDetail(summary, raw.WithdrawReason, raw.CoverLetter, raw.ShareContactInfo, raw.ShareProfileDetails, raw.ConsentAt,
            raw.ConsentVersion, raw.ResumeContentType, raw.ResumeSizeBytes, raw.CoreSnapshot, raw.DetailsSnapshot, raw.ContactSnapshot, raw.RowVersion, timeline);
    }

    private static CandidateApplicationSummary ToSummary(Row r, string? currentStage) =>
        new(r.Id, r.JobId, r.JobTitle, r.OrganizationName, ExternalStatus(r.Status), r.AppliedAt, r.WithdrawnAt, currentStage);

    /// <summary>
    /// Per application: the current stage name if that stage is visible to the candidate, otherwise the most recent VISIBLE stage the
    /// application was in (latest visible StageChanged destination, else the job's visible entry stage), otherwise nothing. Batched: three
    /// queries for the whole page, never one per application.
    /// </summary>
    private async Task<Dictionary<Guid, string?>> CurrentStageNamesAsync(IReadOnlyList<Row> rows, CancellationToken ct)
    {
        var result = new Dictionary<Guid, string?>();
        if (rows.Count == 0) return result;
        var stageIds = rows.Select(r => r.CurrentStageId).Distinct().ToList();
        var current = await db.JobStages.IgnoreQueryFilters().AsNoTracking().Where(s => stageIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name, s.VisibleToCandidate }).ToDictionaryAsync(s => s.Id, ct);

        var hidden = rows.Where(r => !(current.TryGetValue(r.CurrentStageId, out var c) && c.VisibleToCandidate)).ToList();
        foreach (var r in rows.Except(hidden)) result[r.Id] = current[r.CurrentStageId].Name;
        if (hidden.Count == 0) return result;

        var hiddenIds = hidden.Select(r => r.Id).ToList();
        var recent = await (from e in db.ApplicationEvents.IgnoreQueryFilters().AsNoTracking()
                            join st in db.JobStages.IgnoreQueryFilters().AsNoTracking() on e.StageId equals st.Id
                            where hiddenIds.Contains(e.ApplicationId) && e.Type == ApplicationEventType.StageChanged && st.VisibleToCandidate
                            orderby e.At descending
                            select new { e.ApplicationId, st.Name }).ToListAsync(ct);
        var latest = recent.GroupBy(x => x.ApplicationId).ToDictionary(g => g.Key, g => g.First().Name);

        var jobIds = hidden.Select(r => r.JobId).Distinct().ToList();
        var entry = await db.JobStages.IgnoreQueryFilters().AsNoTracking()
            .Where(s => jobIds.Contains(s.JobId) && s.Kind == StageKind.Application && s.VisibleToCandidate)
            .Select(s => new { s.JobId, s.Name }).ToDictionaryAsync(s => s.JobId, s => s.Name, ct);

        foreach (var r in hidden)
            result[r.Id] = latest.GetValueOrDefault(r.Id) ?? entry.GetValueOrDefault(r.JobId);
        return result;
    }

    // ----- malware scanning (includes soft-deleted resumes that an application still references) -----

    public async Task<IReadOnlyList<Guid>> PendingScanIdsAsync(int take, CancellationToken ct) =>
        await db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().Where(r => r.ScanStatus == ScanStatus.Pending && r.PurgeStatus == ResumePurgeStatus.Active
                && (r.DeletedAt == null || db.Applications.IgnoreQueryFilters().Any(a => a.ResumeFileId == r.Id)))
            .OrderBy(r => r.UploadedAt).Select(r => r.Id).Take(take).ToListAsync(ct);

    public Task<ScanTarget?> ScanTargetAsync(Guid resumeId, CancellationToken ct) =>
        db.ResumeFiles.IgnoreQueryFilters().AsNoTracking().Where(r => r.Id == resumeId && r.ScanStatus == ScanStatus.Pending
                && r.PurgeStatus == ResumePurgeStatus.Active && (r.DeletedAt == null || db.Applications.IgnoreQueryFilters().Any(a => a.ResumeFileId == r.Id)))
            .Select(r => new ScanTarget(r.Id, r.StorageKey, r.ScanAttempts, r.Sha256, r.SizeBytes)).FirstOrDefaultAsync(ct);

    public async Task RecordScanAsync(Guid resumeId, bool? infected, string? scannedSha256, DateTimeOffset now, CancellationToken ct)
    {
        var resume = await db.ResumeFiles.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == resumeId && r.ScanStatus == ScanStatus.Pending && r.PurgeStatus == ResumePurgeStatus.Active, ct);
        if (resume is null) return;
        if (infected is { } flag && scannedSha256 is not null) resume.ApplyScanResult(flag, scannedSha256, now);
        else resume.RecordScanFailure(now);
        await db.SaveChangesAsync(ct);
    }
}
