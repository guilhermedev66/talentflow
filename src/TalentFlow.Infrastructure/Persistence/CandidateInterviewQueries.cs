using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Interviews;

namespace TalentFlow.Infrastructure.Persistence;

// ---- candidate-facing projections (M7): explicit fields only. Where/how (location, link) and the lead's display name exist ONLY while the interview is
// Proposed or Confirmed; never a user id, e-mail, the panel, notes, evaluations or anything about other candidates. ----
public sealed record CandidateInterview(Guid Id, Guid ApplicationId, string JobTitle, string OrganizationName, DateTimeOffset StartsAt, int DurationMinutes,
    string Mode, string Status, string? Location, string? MeetingUrl, string? LeadDisplayName, uint RowVersion);
public sealed record CandidateInterviewPage(IReadOnlyList<CandidateInterview> Items, int Page, int PageSize, bool HasMore);
public sealed record InterviewRef(Guid Id, Guid ApplicationId, Guid JobId);
public sealed record ExportedInterview(Guid Id, string JobTitle, string OrganizationName, DateTimeOffset StartsAt, int DurationMinutes, string Mode, string Status);

/// <summary>
/// The 5th entry of the IgnoreQueryFilters allowlist (M7): a candidate has no tenant, so every read, lock and export of the candidate's own interviews
/// lives here, always through Interview -> Application.CandidateUserId == sub, with projections (never entities). The OrganizationId of every write is
/// taken from the locked application by the service, never from the client. (Notifications are NOT here: they belong to their recipient, are not
/// tenant entities and need no bypass.)
/// </summary>
public sealed class CandidateInterviewQueries(ApplicationDbContext db)
{
    public const int MaxPageSize = 50, MaxDepth = 1000;

    private sealed class Row
    {
        public Guid Id { get; init; }
        public Guid ApplicationId { get; init; }
        public string JobTitle { get; init; } = string.Empty;
        public string OrganizationName { get; init; } = string.Empty;
        public DateTimeOffset StartsAt { get; init; }
        public int DurationMinutes { get; init; }
        public InterviewMode Mode { get; init; }
        public InterviewStatus Status { get; init; }
        public string? Location { get; init; }
        public string? MeetingUrl { get; init; }
        public uint RowVersion { get; init; }
        public string? LeadName { get; init; }
    }

    private IQueryable<Row> Rows(Guid userId) =>
        from i in db.Interviews.IgnoreQueryFilters().AsNoTracking()
        join app in db.Applications.IgnoreQueryFilters().AsNoTracking() on i.ApplicationId equals app.Id
        where app.CandidateUserId == userId
        select new Row
        {
            Id = i.Id, ApplicationId = i.ApplicationId, JobTitle = app.JobTitleSnapshot, OrganizationName = app.OrganizationNameSnapshot, StartsAt = i.StartsAt,
            DurationMinutes = i.DurationMinutes, Mode = i.Mode, Status = i.Status, Location = i.Location, MeetingUrl = i.MeetingUrl, RowVersion = i.RowVersion,
            // Correlated subquery: the lead's name comes in the SAME statement (no query per interview). It is only exposed for open interviews (ToView).
            LeadName = (from p in db.InterviewParticipants.IgnoreQueryFilters()
                        join u in db.Users on p.UserId equals u.Id
                        where p.InterviewId == i.Id && p.Role == ParticipantRole.Lead
                        select u.DisplayName).FirstOrDefault()
        };

    public Task<InterviewRef?> FindOwnRefAsync(Guid userId, Guid interviewId, CancellationToken ct) =>
        (from i in db.Interviews.IgnoreQueryFilters().AsNoTracking()
         join app in db.Applications.IgnoreQueryFilters().AsNoTracking() on i.ApplicationId equals app.Id
         where i.Id == interviewId && app.CandidateUserId == userId
         select new InterviewRef(i.Id, i.ApplicationId, i.JobId)).FirstOrDefaultAsync(ct);

    /// <summary>Tracked and row-locked (FOR UPDATE) interview of the given application. The caller already holds the Job and Application locks.</summary>
    public Task<Interview?> LockInterviewAsync(Guid interviewId, Guid applicationId, CancellationToken ct) =>
        db.Interviews.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Interviews" WHERE "Id" = {interviewId} AND "ApplicationId" = {applicationId} FOR UPDATE
                """).IgnoreQueryFilters().FirstOrDefaultAsync(ct);

    private static CandidateInterview ToView(Row r)
    {
        var open = r.Status is InterviewStatus.Proposed or InterviewStatus.Confirmed;
        return new CandidateInterview(r.Id, r.ApplicationId, r.JobTitle, r.OrganizationName, r.StartsAt, r.DurationMinutes, r.Mode.ToString(), r.Status.ToString(),
            open ? r.Location : null, open ? r.MeetingUrl : null, open ? r.LeadName : null, r.RowVersion);
    }

    public async Task<CandidateInterview?> GetOwnAsync(Guid userId, Guid interviewId, CancellationToken ct)
    {
        var row = await Rows(userId).Where(r => r.Id == interviewId).FirstOrDefaultAsync(ct);
        return row is null ? null : ToView(row);
    }

    public async Task<CandidateInterviewPage> ListOwnAsync(Guid userId, int page, int pageSize, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var rows = await Rows(userId).OrderByDescending(r => r.StartsAt).ThenBy(r => r.Id).Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        var items = rows.Take(pageSize).Select(ToView).ToList();
        return new CandidateInterviewPage(items, page, pageSize, rows.Count > pageSize);
    }

    /// <summary>For the data-subject export: no participants, no link or location.</summary>
    public async Task<List<ExportedInterview>> ExportOwnAsync(Guid userId, CancellationToken ct) =>
        (await Rows(userId).OrderBy(r => r.StartsAt).ToListAsync(ct))
        .Select(r => new ExportedInterview(r.Id, r.JobTitle, r.OrganizationName, r.StartsAt, r.DurationMinutes, r.Mode.ToString(), r.Status.ToString())).ToList();
}
