using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Interviews;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record InterviewParticipantRow(Guid UserId, string DisplayName, ParticipantRole Role);
public sealed record InterviewWithParticipants(Interview Interview, IReadOnlyList<InterviewParticipantRow> Participants);

/// <summary>Recruiter-side listing of the interviews of one application: the interviews AND their participants in a single statement (no N+1, M7 O1).</summary>
public sealed class InterviewListQueries(ApplicationDbContext db)
{
    public const int MaxItems = 200;

    public async Task<IReadOnlyList<InterviewWithParticipants>> ListAsync(Guid jobId, Guid applicationId, CancellationToken ct)
    {
        var rows = await db.Interviews.AsNoTracking()
            .Where(i => i.ApplicationId == applicationId && i.JobId == jobId)
            .OrderBy(i => i.StartsAt).ThenBy(i => i.Id)
            .Take(MaxItems)
            .Select(i => new
            {
                Interview = i,
                Participants = (from p in db.InterviewParticipants
                                join u in db.Users on p.UserId equals u.Id
                                where p.InterviewId == i.Id
                                orderby p.Role, u.DisplayName
                                select new InterviewParticipantRow(u.Id, u.DisplayName, p.Role)).ToList()
            }).ToListAsync(ct);
        return rows.Select(r => new InterviewWithParticipants(r.Interview, r.Participants)).ToList();
    }
}
