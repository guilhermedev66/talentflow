using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Application.Notifications;
using TalentFlow.Domain;
using TalentFlow.Domain.Invitations;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum InvitationOutcome { Done, NotFound, Conflict, Invalid }
public sealed record InvitationResult(InvitationOutcome Outcome, OrganizationInvitation? Invitation = null, string? Code = null);

/// <summary>
/// Invitations of one organization (admin only). Lock order: Organizations FOR UPDATE (create: the 100-pending cap, the duplicate rule and the admin
/// re-check are exact) or FOR SHARE (revoke) -> OrganizationInvitation. Overdue pending invitations are expired BEFORE counting, so they neither
/// block a new invitation for the same e-mail nor use the cap. The response never depends on whether an account with that e-mail exists. The raw
/// token goes to <see cref="IInvitationDelivery"/> after the commit and nowhere else.
/// </summary>
public sealed class InvitationService(ApplicationDbContext db, TimeProvider time, IInvitationDelivery delivery)
{
    public async Task<InvitationResult> CreateAsync(Guid orgId, Guid actor, string? email, string? role, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(orgId, forUpdate: true, ct) || !await IsAdminAsync(orgId, actor, ct)) return new(InvitationOutcome.NotFound);   // 404 first
        // Only a Recruiter can be invited; Admin comes after the acceptance, through the existing role change.
        if (!string.Equals(role?.Trim(), nameof(OrganizationRole.Recruiter), StringComparison.OrdinalIgnoreCase))
            throw new InvitationValidationException("role", "role must be Recruiter.");
        const OrganizationRole parsed = OrganizationRole.Recruiter;
        var (invitation, raw) = OrganizationInvitation.Create(orgId, actor, email, parsed, now);                      // 400 for the e-mail

        await db.OrganizationInvitations.Where(i => i.OrganizationId == orgId && i.Status == InvitationStatus.Pending && i.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InvitationStatus.Expired), ct);
        if (await db.OrganizationInvitations.CountAsync(i => i.Status == InvitationStatus.Pending, ct) >= InvitationLimits.MaxPendingPerOrganization)
            return new(InvitationOutcome.Conflict, null, "limit_reached");
        if (await db.OrganizationInvitations.AnyAsync(i => i.Status == InvitationStatus.Pending && i.NormalizedEmail == invitation.NormalizedEmail, ct))
            return new(InvitationOutcome.Conflict, null, "invitation_pending");
        // Already an active member of THIS organization: visible to the admin in the member list anyway, so no oracle about other organizations or accounts.
        if (await (from m in db.Memberships join u in db.Users on m.UserId equals u.Id
                   where m.OrganizationId == orgId && m.RemovedAt == null && u.NormalizedEmail == invitation.NormalizedEmail select m.Id).AnyAsync(ct))
            return new(InvitationOutcome.Conflict, null, "already_member");

        db.OrganizationInvitations.Add(invitation);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "invitation.created", "OrganizationInvitation", invitation.Id.ToString(), ip));   // ids only
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return new(InvitationOutcome.Conflict, null, "invitation_pending"); }

        try { await delivery.DeliverAsync(new InvitationDeliveryMessage(invitation.Id, orgId, invitation.Email, raw), ct); }
        catch (Exception) { /* delivery trouble must not change the (uniform) answer; the admin can revoke and invite again */ }
        return new(InvitationOutcome.Done, invitation);
    }

    public async Task<InvitationResult> RevokeAsync(Guid orgId, Guid invitationId, Guid actor, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockOrganizationAsync(orgId, forUpdate: false, ct) || !await IsAdminAsync(orgId, actor, ct)) return new(InvitationOutcome.NotFound);
        var invitation = await db.OrganizationInvitations.FromSqlInterpolated($"""
                SELECT *, xmin FROM "OrganizationInvitations" WHERE "Id" = {invitationId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).FirstOrDefaultAsync(ct);
        if (invitation is null) return new(InvitationOutcome.NotFound);
        var wasRevoked = invitation.Status == InvitationStatus.Revoked;
        if (!invitation.Revoke(actor, now)) return new(InvitationOutcome.Conflict, null, "invitation_accepted");
        if (!wasRevoked) db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "invitation.revoked", "OrganizationInvitation", invitation.Id.ToString(), ip));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(InvitationOutcome.Done, invitation);
    }

    private async Task<bool> LockOrganizationAsync(Guid orgId, bool forUpdate, CancellationToken ct) =>
        forUpdate
            ? await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {orgId} AND \"IsActive\" = TRUE FOR UPDATE").AsNoTracking().FirstOrDefaultAsync(ct) is not null
            : await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {orgId} AND \"IsActive\" = TRUE FOR SHARE").AsNoTracking().FirstOrDefaultAsync(ct) is not null;

    /// <summary>The admin role re-read AFTER the lock (a demotion committed meanwhile is seen).</summary>
    private Task<bool> IsAdminAsync(Guid orgId, Guid actor, CancellationToken ct) =>
        db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct);
}

/// <summary>The invited person accepts. Every failure is the SAME answer (no oracle about the token, the organization or the e-mail).</summary>
public sealed class InvitationAcceptService(ApplicationDbContext db, ICurrentTenant tenant, TimeProvider time, InvitationAcceptQueries queries, TalentFlow.Infrastructure.Email.EmailSettings emailSettings)
{
    public async Task<bool> AcceptAsync(Guid userId, string token, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var hash = OrganizationInvitation.HashToken(token);
        var reference = await queries.FindByTokenHashAsync(hash, ct);
        if (reference is null) return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Organizations -> invitation (global order). The organization id comes from the invitation found by the token, never from the request.
        if (await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {reference.OrganizationId} AND \"IsActive\" = TRUE FOR UPDATE")
                .AsNoTracking().FirstOrDefaultAsync(ct) is null) return false;
        var invitation = await queries.LockByTokenHashAsync(reference.Id, hash, ct);
        if (invitation is null || !invitation.IsUsable(now)) return false;
        // Pair with the deletion kill-switch: after Organization -> User FOR SHARE, either acceptance commits before deletion
        // enumerates memberships, or it observes the already inactive account and cannot create a new membership.
        var user = await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\"={userId} FOR SHARE")
            .AsNoTracking().FirstOrDefaultAsync(ct);
        // With confirmation required (always in Staging/Production) the account's address must be CONFIRMED, read under the same FOR SHARE lock: the
        // person who typed the invited address at registration is not necessarily its owner. Same uniform answer as every other failure.
        if (user is null || !user.IsActive || user.NormalizedEmail != invitation.NormalizedEmail || (emailSettings.RequireConfirmation && !user.EmailConfirmed)) return false;
        tenant.OrganizationId = invitation.OrganizationId;
        if (await db.Memberships.AnyAsync(m => m.UserId == userId && m.OrganizationId == invitation.OrganizationId && m.RemovedAt == null, ct)) return false;

        var membership = new Membership(userId, invitation.OrganizationId, invitation.Role, now);
        db.Memberships.Add(membership);
        invitation.Accept(userId, now);
        db.AuditEvents.Add(new AuditEvent(now, userId, invitation.OrganizationId, "invitation.accepted", "OrganizationInvitation", invitation.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException) { return false; }
        return true;
    }
}
