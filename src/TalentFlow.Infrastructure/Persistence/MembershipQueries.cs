using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;

namespace TalentFlow.Infrastructure.Persistence;

/// <summary>
/// Audited cross-tenant membership lookup. This is the sole intentional query-filter bypass,
/// limited to listing the caller's own memberships so GET /api/organizations can work without
/// an already selected tenant. Never use this for organization resource authorization.
/// </summary>
public sealed class MembershipQueries(ApplicationDbContext db)
{
    public Task<List<Membership>> ListForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Memberships.IgnoreQueryFilters()
            .Where(m => m.UserId == userId && m.RemovedAt == null)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken);
}
