using Microsoft.EntityFrameworkCore;
using TalentFlow.Application.Notifications;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Email;

/// <summary>
/// E-mail address confirmation. Request side: a durable outbox row written in the SAME transaction as the account (register) or by the uniform,
/// cooldown-limited resend. Worker side: claims rows with SKIP LOCKED and a lease, creates the one-time token in a short transaction, sends OUTSIDE
/// any transaction, then state-conditioned updates (Sent / Failed with backoff / Dead on the 5th attempt). Confirm side: POST body only; lock order
/// AspNetUsers FOR UPDATE -> EmailConfirmationTokens FOR UPDATE (never Organizations); every failure is the same answer. Nothing but ids is logged.
/// </summary>
public sealed class EmailConfirmationService(ApplicationDbContext db, EmailSettings settings, IEmailTransport transport, TimeProvider time)
{
    public const string Path = "/confirm-email";

    /// <summary>Adds the outbox row to the caller's unit of work (no SaveChanges): atomic with whatever created the account.</summary>
    public void Enqueue(Guid userId) => db.EmailOutbox.Add(new EmailOutboxItem(userId, EmailOutboxKind.ConfirmEmail, time.GetUtcNow()));

    /// <summary>Uniform: nothing observable depends on whether the address exists, is active or is already confirmed (the work is a row, never a send).</summary>
    public async Task ResendAsync(string? email, CancellationToken ct)
    {
        if (!settings.RequireConfirmation || string.IsNullOrWhiteSpace(email) || email.Length > TalentFlow.Domain.Invitations.InvitationLimits.MaxEmail) return;
        var normalized = email.Trim().ToUpperInvariant();
        var now = time.GetUtcNow();
        var userId = await db.Users.AsNoTracking().Where(u => u.NormalizedEmail == normalized).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = userId is null ? null : await LockUserAsync(userId.Value, ct);
        if (user is null || !user.IsActive || user.EmailConfirmed) return;
        var recent = now - EmailLimits.ResendCooldown;
        if (await db.EmailOutbox.AnyAsync(o => o.UserId == user.Id && o.CreatedAt > recent, ct)) return;   // per-account cooldown, checked under the user lock
        Enqueue(user.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> ConfirmAsync(string? raw, string? ip, CancellationToken ct)
    {
        if (!EmailConfirmationToken.IsWellFormed(raw)) return false;
        var hash = EmailConfirmationToken.Hash(raw!);
        var reference = await db.EmailConfirmationTokens.AsNoTracking().Where(t => t.TokenHash == hash).Select(t => new { t.Id, t.UserId }).FirstOrDefaultAsync(ct);
        if (reference is null) return false;

        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await LockUserAsync(reference.UserId, ct);
        if (user is null) return false;
        var token = await db.EmailConfirmationTokens.FromSqlInterpolated($"SELECT * FROM \"EmailConfirmationTokens\" WHERE \"Id\" = {reference.Id} FOR UPDATE").FirstOrDefaultAsync(ct);
        if (token is null
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(token.TokenHash), System.Text.Encoding.ASCII.GetBytes(hash))
            || !token.IsUsable(now) || !user.IsActive || user.NormalizedEmail != token.NormalizedEmail) return false;

        token.UsedAt = now;
        await db.EmailConfirmationTokens.Where(t => t.UserId == user.Id && t.Id != token.Id && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true), ct);
        db.AuditEvents.Add(new AuditEvent(now, user.Id, null, "auth.email.confirmed", null, null, ip));   // ids only
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public sealed class Claim
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public int Attempts { get; set; }
    }

    /// <summary>One worker cycle. Returns the number of rows claimed.</summary>
    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var lease = now + EmailLimits.Lease;
        var batch = EmailLimits.BatchSize;
        var max = EmailLimits.MaxAttempts;
        // A lease that expired on the LAST attempt is a poison pill (the worker died or hung on it): dead, never sent again. Bounded and non-blocking.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "EmailOutbox" SET "Status" = 'Dead', "LockedUntil" = NULL, "TerminalAt" = COALESCE("TerminalAt", {now})
                WHERE "Id" IN (
                    SELECT "Id" FROM "EmailOutbox"
                    WHERE "Status" = 'Processing' AND "LockedUntil" < {now} AND "Attempts" >= {max}
                    ORDER BY "LockedUntil" LIMIT {batch} FOR UPDATE SKIP LOCKED)
                """, ct);
        var claimed = await db.Database.SqlQuery<Claim>($"""
                UPDATE "EmailOutbox" SET "Status" = 'Processing', "LockedUntil" = {lease}, "Attempts" = "Attempts" + 1
                WHERE "Id" IN (
                    SELECT "Id" FROM "EmailOutbox"
                    WHERE (("Status" IN ('Pending', 'Failed') AND "NextAttemptAt" <= {now}) OR ("Status" = 'Processing' AND "LockedUntil" < {now}))
                      AND "Attempts" < {max}
                    ORDER BY "NextAttemptAt" LIMIT {batch} FOR UPDATE SKIP LOCKED)
                RETURNING "Id", "UserId", "Attempts"
                """).ToListAsync(ct);
        foreach (var c in claimed)
        {
            var id = c.Id;
            try
            {
                var message = await PrepareAsync(c.UserId, ct);       // short transaction: token created, nothing sent yet
                if (message is not null) await transport.SendAsync(message, ct);   // OUTSIDE any transaction
                var sentAt = time.GetUtcNow();
                await db.EmailOutbox.Where(o => o.Id == id && o.Status == EmailOutboxStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, EmailOutboxStatus.Sent).SetProperty(o => o.TerminalAt, (DateTimeOffset?)sentAt)
                        .SetProperty(o => o.LockedUntil, (DateTimeOffset?)null), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                var dead = c.Attempts >= EmailLimits.MaxAttempts;
                var failedAt = time.GetUtcNow();
                var next = failedAt + EmailLimits.Backoff(c.Attempts);
                var status = dead ? EmailOutboxStatus.Dead : EmailOutboxStatus.Failed;
                await db.EmailOutbox.Where(o => o.Id == id && o.Status == EmailOutboxStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status).SetProperty(o => o.NextAttemptAt, next)
                        .SetProperty(o => o.TerminalAt, dead ? failedAt : (DateTimeOffset?)null).SetProperty(o => o.LockedUntil, (DateTimeOffset?)null), ct);
            }
        }
        return claimed.Count;
    }

    /// <summary>Creates the token (revoking earlier pending ones) and builds the message, or null when there is nothing to send (gone, inactive or already confirmed).</summary>
    private async Task<EmailMessage?> PrepareAsync(Guid userId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await LockUserAsync(userId, ct);
        if (user is null || !user.IsActive || user.EmailConfirmed || string.IsNullOrEmpty(user.Email) || string.IsNullOrEmpty(user.NormalizedEmail)) return null;
        await db.EmailConfirmationTokens.Where(t => t.UserId == userId && t.UsedAt == null && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        var (token, raw) = EmailConfirmationToken.Create(userId, user.NormalizedEmail, now);
        db.EmailConfirmationTokens.Add(token);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var link = new Uri(settings.PublicBaseUrl!, $"{Path}#token={raw}");   // canonical origin from configuration; fragment: never reaches a server log or Referer
        return new EmailMessage(user.Email, "Confirm your TalentFlow account",
            "Someone created a TalentFlow account with this e-mail address.\n\n" +
            $"To confirm the address, open this link (valid for {(int)EmailLimits.TokenLifetime.TotalHours} hours, single use):\n{link}\n\n" +
            "If this was not you, ignore this message: the account stays unusable and is removed automatically.\n");
    }

    /// <summary>Retention: terminal outbox rows and spent/expired tokens after 30 days; unconfirmed, unused accounts after 7 days (anti pre-hijacking). Bounded batches.</summary>
    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var terminalCutoff = now.AddDays(-EmailLimits.RetainTerminalDays);
        var accountCutoff = now.AddDays(-EmailLimits.UnconfirmedAccountDays);
        var batch = EmailLimits.BatchSize * 4;
        var total = 0;
        total += await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "EmailConfirmationTokens" WHERE "Id" IN (
                    SELECT t."Id" FROM "EmailConfirmationTokens" t
                    WHERE COALESCE(t."UsedAt", t."RevokedAt", t."ExpiresAt") < {terminalCutoff} OR t."UserId" IN (SELECT "Id" FROM "AspNetUsers" WHERE "IsActive" = FALSE)
                    LIMIT {batch} FOR UPDATE OF t SKIP LOCKED)
                """, ct);
        total += await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "EmailOutbox" WHERE "Id" IN (
                    SELECT "Id" FROM "EmailOutbox" WHERE "TerminalAt" < {terminalCutoff} OR "UserId" IN (SELECT "Id" FROM "AspNetUsers" WHERE "IsActive" = FALSE) LIMIT {batch} FOR UPDATE SKIP LOCKED)
                """, ct);
        // An unconfirmed account that never became anything. Never an anonymized/inactive account (M8 keeps those rows), never a PlatformAdmin.
        // Candidates are picked first and deleted ONE BY ONE: a foreign-key violation (any Restrict FK to AspNetUsers) keeps that single row and can never
        // roll back, or starve, the rest of the batch.
        if (settings.RequireConfirmation)
        {
            var candidates = await db.Database.SqlQuery<Guid>($"""
                SELECT x."Id" AS "Value" FROM "AspNetUsers" x
                WHERE x."EmailConfirmed" = FALSE AND x."IsActive" = TRUE AND x."CreatedAt" < {accountCutoff}
                  AND NOT EXISTS (SELECT 1 FROM "AspNetUserRoles" ur JOIN "AspNetRoles" r ON r."Id" = ur."RoleId" WHERE ur."UserId" = x."Id" AND r."NormalizedName" = 'PLATFORMADMIN')
                  AND NOT EXISTS (SELECT 1 FROM "Memberships" m WHERE m."UserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "Applications" a WHERE a."CandidateUserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "CandidateProfiles" p WHERE p."UserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "DataRequests" d WHERE d."UserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "Notifications" n WHERE n."RecipientUserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "NotificationPreferences" np WHERE np."UserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "JobFavorites" jf WHERE jf."CandidateUserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "Organizations" o WHERE o."CreatedByUserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "Jobs" j WHERE j."CreatedByUserId" = x."Id")
                  AND NOT EXISTS (SELECT 1 FROM "OrganizationInvitations" i WHERE i."AcceptedByUserId" = x."Id" OR i."InvitedByUserId" = x."Id")
                ORDER BY x."CreatedAt", x."Id" LIMIT {batch}
                """).ToListAsync(ct);
            foreach (var id in candidates)
            {
                try
                {
                    total += await db.Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM "AspNetUsers" WHERE "Id" = {id} AND "EmailConfirmed" = FALSE AND "IsActive" = TRUE
                        """, ct);
                }
                catch (Npgsql.PostgresException e) when (e.SqlState == Npgsql.PostgresErrorCodes.ForeignKeyViolation) { /* it did become something: keep it */ }
            }
        }
        return total;
    }

    private async Task<UserRow?> LockUserAsync(Guid userId, CancellationToken ct) =>
        await db.Database.SqlQuery<UserRow>($"""
            SELECT "Id", "Email", "NormalizedEmail", "IsActive", "EmailConfirmed" FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE
            """).FirstOrDefaultAsync(ct);

    public sealed class UserRow
    {
        public Guid Id { get; set; }
        public string? Email { get; set; }
        public string? NormalizedEmail { get; set; }
        public bool IsActive { get; set; }
        public bool EmailConfirmed { get; set; }
    }
}
