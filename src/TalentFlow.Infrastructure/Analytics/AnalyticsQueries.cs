using System.Data;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Application.Analytics;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Analytics;

/// <summary>Raised when a job has more history than analytics is willing to load in one request (fail closed, nothing partial is returned).</summary>
public sealed class AnalyticsTooLargeException : Exception;

public sealed record OverviewCounts(int Applications, int Hires, int Interviews);
public sealed record StageInfoRow(Guid Id, string Name, int Order, StageKind Kind);
public sealed record FunnelCounts(IReadOnlyList<StageInfoRow> Stages, IReadOnlyDictionary<Guid, int> ReachedByStage, int Applied, int Rejected, int Withdrawn, int Hired);
public sealed record StageTimesRaw(IReadOnlyList<StageInfoRow> Stages, IReadOnlyDictionary<Guid, IReadOnlyList<long>> DurationsByStage);
public sealed record InterviewCounts(IReadOnlyDictionary<InterviewStatus, int> ByStatus, int Total);

/// <summary>
/// Read-only analytics over the current tenant (M8 I1/O1). Every counter is COUNT(DISTINCT candidate) computed in the database, scoped by
/// OrganizationId (and JobId) explicitly on every table including joins, on a closed UTC window [start, end), inside one RepeatableRead
/// snapshot with a command timeout. Raw numbers returned here are PRE-suppression and must never be serialized: the API applies k-anonymity.
/// It never takes write locks, never uses IgnoreQueryFilters or raw SQL, and never projects names, ids of candidates/applications or text.
/// Suggested indexes (O1, no cache): Applications(OrganizationId, AppliedAt), ApplicationMovements(OrganizationId, JobId, At),
/// ApplicationMovements(OrganizationId, ToStatus, At), Interviews(OrganizationId, CreatedAt, Status).
/// </summary>
public sealed class AnalyticsQueries(ApplicationDbContext db)
{
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    public const int MaxTimelineRows = 100_000;

    public Task<bool> JobExistsAsync(Guid orgId, Guid jobId, CancellationToken ct) =>
        db.Jobs.AsNoTracking().AnyAsync(j => j.Id == jobId && j.OrganizationId == orgId, ct);

    /// <summary>True when <paramref name="userId"/> has an application to the job (conflict of interest: the recruiter routes answer 404).</summary>
    public Task<bool> CompetesForJobAsync(Guid orgId, Guid jobId, Guid userId, CancellationToken ct) =>
        db.Applications.AsNoTracking().AnyAsync(a => a.OrganizationId == orgId && a.JobId == jobId && a.CandidateUserId == userId, ct);

    public Task<OverviewCounts> OverviewAsync(Guid orgId, Guid actorId, AnalyticsWindow w, CancellationToken ct) => InSnapshotAsync(async () =>
    {
        var applications = await db.Applications.AsNoTracking()
            .Where(a => a.OrganizationId == orgId && a.CandidateUserId != actorId && a.AppliedAt >= w.Start && a.AppliedAt < w.End)
            .Select(a => a.CandidateUserId).Distinct().CountAsync(ct);
        var hires = await (from m in db.ApplicationMovements.AsNoTracking()
                           join a in db.Applications.AsNoTracking() on m.ApplicationId equals a.Id
                           where m.OrganizationId == orgId && a.OrganizationId == orgId && a.CandidateUserId != actorId
                                 && m.ToStatus == ApplicationStatus.Hired && m.At >= w.Start && m.At < w.End
                           select a.CandidateUserId).Distinct().CountAsync(ct);
        var interviews = await db.Interviews.AsNoTracking()
            .Where(i => i.OrganizationId == orgId && i.CandidateUserId != actorId && i.CreatedAt >= w.Start && i.CreatedAt < w.End)
            .Select(i => i.CandidateUserId).Distinct().CountAsync(ct);
        return new OverviewCounts(applications, hires, interviews);
    }, ct);

    public Task<InterviewCounts> InterviewsAsync(Guid orgId, Guid actorId, AnalyticsWindow w, CancellationToken ct) => InSnapshotAsync(async () =>
    {
        var window = db.Interviews.AsNoTracking()
            .Where(i => i.OrganizationId == orgId && i.CandidateUserId != actorId && i.CreatedAt >= w.Start && i.CreatedAt < w.End);
        var grouped = await window.GroupBy(i => i.Status)
            .Select(g => new { Status = g.Key, Count = g.Select(i => i.CandidateUserId).Distinct().Count() }).ToListAsync(ct);
        var total = await window.Select(i => i.CandidateUserId).Distinct().CountAsync(ct);
        var byStatus = Enum.GetValues<InterviewStatus>().ToDictionary(s => s, s => grouped.FirstOrDefault(g => g.Status == s)?.Count ?? 0);
        return new InterviewCounts(byStatus, total);
    }, ct);

    /// <summary>
    /// Funnel by event time: a candidate counts once per stage ENTERED at an instant inside the window (initial entry at AppliedAt, or a
    /// persisted movement into the stage where From != To), so reopened or returning candidates are one per stage. Outcomes are events too.
    /// </summary>
    public Task<FunnelCounts> FunnelAsync(Guid orgId, Guid jobId, AnalyticsWindow w, CancellationToken ct) => InSnapshotAsync(async () =>
    {
        var stages = await LoadStagesAsync(orgId, jobId, ct);
        var entryStageId = stages.First(s => s.Kind == StageKind.Application).Id;
        var apps = db.Applications.AsNoTracking().Where(a => a.OrganizationId == orgId && a.JobId == jobId);
        var moves = db.ApplicationMovements.AsNoTracking()
            .Where(m => m.OrganizationId == orgId && m.JobId == jobId && m.At >= w.Start && m.At < w.End);

        var applied = await apps.Where(a => a.AppliedAt >= w.Start && a.AppliedAt < w.End).Select(a => a.CandidateUserId).Distinct().CountAsync(ct);
        var entered = await (from m in moves
                             join a in apps on m.ApplicationId equals a.Id
                             where m.ToStageId != null && (m.FromStageId == null || m.FromStageId != m.ToStageId)
                             group a.CandidateUserId by m.ToStageId into g
                             select new { StageId = g.Key, Count = g.Distinct().Count() }).ToListAsync(ct);
        var reached = entered.Where(e => e.StageId is not null && e.StageId != entryStageId).ToDictionary(e => e.StageId!.Value, e => e.Count);
        // Entry stage = applied in the window + candidates returned to it by a movement in the window who did NOT apply in the window.
        var returned = await (from m in moves
                              join a in apps on m.ApplicationId equals a.Id
                              where m.ToStageId == entryStageId && (m.FromStageId == null || m.FromStageId != m.ToStageId)
                                    && (a.AppliedAt < w.Start || a.AppliedAt >= w.End)
                              select a.CandidateUserId).Distinct().CountAsync(ct);
        reached[entryStageId] = applied + returned;

        var rejected = await (from m in moves join a in apps on m.ApplicationId equals a.Id
                              where m.ToStatus == ApplicationStatus.Rejected select a.CandidateUserId).Distinct().CountAsync(ct);
        var hired = await (from m in moves join a in apps on m.ApplicationId equals a.Id
                           where m.ToStatus == ApplicationStatus.Hired select a.CandidateUserId).Distinct().CountAsync(ct);
        var withdrawn = await apps.Where(a => a.WithdrawnAt != null && a.WithdrawnAt >= w.Start && a.WithdrawnAt < w.End)
            .Select(a => a.CandidateUserId).Distinct().CountAsync(ct);
        return new FunnelCounts(stages, reached, applied, rejected, withdrawn, hired);
    }, ct);

    /// <summary>Loads the (bounded) timeline of the job and derives per-stage complete durations in memory; ids never leave this method.</summary>
    public Task<StageTimesRaw> StageTimesAsync(Guid orgId, Guid jobId, AnalyticsWindow w, CancellationToken ct) => InSnapshotAsync(async () =>
    {
        var stages = await LoadStagesAsync(orgId, jobId, ct);
        var entryStageId = stages.First(s => s.Kind == StageKind.Application).Id;
        var apps = await db.Applications.AsNoTracking()
            .Where(a => a.OrganizationId == orgId && a.JobId == jobId && a.AppliedAt < w.End)
            .Select(a => new { a.Id, a.AppliedAt }).Take(MaxTimelineRows + 1).ToListAsync(ct);
        var moves = await db.ApplicationMovements.AsNoTracking()
            .Where(m => m.OrganizationId == orgId && m.JobId == jobId && m.At < w.End && m.ToStageId != null)
            .Select(m => new StageMovementRow(m.ApplicationId, m.FromStageId, m.ToStageId, m.At)).Take(MaxTimelineRows + 1).ToListAsync(ct);
        if (apps.Count > MaxTimelineRows || moves.Count > MaxTimelineRows) throw new AnalyticsTooLargeException();
        var durations = StageDurationCalculator.Compute(entryStageId, apps.Select(a => (a.Id, a.AppliedAt)), moves, w.Start, w.End);
        return new StageTimesRaw(stages, durations);
    }, ct);

    private async Task<List<StageInfoRow>> LoadStagesAsync(Guid orgId, Guid jobId, CancellationToken ct) =>
        await db.JobStages.AsNoTracking().Where(s => s.OrganizationId == orgId && s.JobId == jobId).OrderBy(s => s.Order)
            .Select(s => new StageInfoRow(s.Id, s.Name, s.Order, s.Kind)).ToListAsync(ct);

    /// <summary>One consistent snapshot (RepeatableRead) with a command timeout; read-only, so nothing is locked for writers.</summary>
    private async Task<T> InSnapshotAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(CommandTimeout);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var result = await work();
        await tx.CommitAsync(ct);
        return result;
    }
}
