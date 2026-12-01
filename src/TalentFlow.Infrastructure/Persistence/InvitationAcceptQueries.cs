using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Invitations;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record InvitationRef(Guid Id, Guid OrganizationId);

/// <summary>
/// The 6th entry of the IgnoreQueryFilters allowlist (M7): accepting an invitation happens BEFORE the person is a member, so there is no tenant to
/// resolve it. The invitation is found EXCLUSIVELY by the exact SHA-256 of the token (never by id), and the service sets the tenant from the locked
/// invitation (never from the request) before it writes the membership.
/// </summary>
public sealed class InvitationAcceptQueries(ApplicationDbContext db)
{
    public Task<InvitationRef?> FindByTokenHashAsync(string tokenHash, CancellationToken ct) =>
        db.OrganizationInvitations.IgnoreQueryFilters().AsNoTracking().Where(i => i.TokenHash == tokenHash)
            .Select(i => new InvitationRef(i.Id, i.OrganizationId)).FirstOrDefaultAsync(ct);

    /// <summary>Tracked, row-locked (FOR UPDATE) invitation, again by id AND hash. The caller already holds the Organizations lock.</summary>
    public Task<OrganizationInvitation?> LockByTokenHashAsync(Guid invitationId, string tokenHash, CancellationToken ct) =>
        db.OrganizationInvitations.FromSqlInterpolated($"""
                SELECT *, xmin FROM "OrganizationInvitations" WHERE "Id" = {invitationId} AND "TokenHash" = {tokenHash} FOR UPDATE
                """).IgnoreQueryFilters().FirstOrDefaultAsync(ct);
}
