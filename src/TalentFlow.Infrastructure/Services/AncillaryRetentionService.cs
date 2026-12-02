using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public sealed class AncillaryRetentionService(ApplicationDbContext db, RetentionMaintenanceQueries maintenance, TimeProvider time, ILogger<AncillaryRetentionService> logger)
{
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var ipCutoff = now.AddDays(-90);
        var tokenIpCutoff = now.AddDays(-30);
        var terminalCutoff = now.AddDays(-90);
        var oldCutoff = now.AddYears(-2);
        var changed = 0;

        // Stuck, non-processing deliveries become terminal after a bounded operational grace period.
        changed += await db.Notifications.Where(n => n.CreatedAt <= now.AddDays(-7)
                && (n.DeliveryStatus == DeliveryStatus.Pending || n.DeliveryStatus == DeliveryStatus.Failed))
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.DeliveryStatus, DeliveryStatus.Dead)
                .SetProperty(n => n.TerminalAt, (DateTimeOffset?)now).SetProperty(n => n.LockedUntil, (DateTimeOffset?)null), ct);
        changed += await db.Notifications.Where(n => n.DeliveryStatus == DeliveryStatus.Processing && n.LockedUntil < now
                && n.CreatedAt <= now.AddDays(-7) && n.Attempts >= 5)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.DeliveryStatus, DeliveryStatus.Dead)
                .SetProperty(n => n.TerminalAt, (DateTimeOffset?)now).SetProperty(n => n.LockedUntil, (DateTimeOffset?)null), ct);

        changed += await maintenance.ExpireInvitationsAsync(now, ct);
        changed += await db.Notifications.Where(n => n.TerminalAt != null && n.TerminalAt <= terminalCutoff)
            .ExecuteDeleteAsync(ct);
        changed += await maintenance.DeleteExpiredInvitationsAsync(terminalCutoff, ct);

        changed += await db.AuditEvents.Where(a => a.Ip != null && a.At <= ipCutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Ip, (string?)null), ct);
        changed += await db.RefreshTokens.Where(t => t.CreatedByIp != null && t.CreatedAt <= tokenIpCutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreatedByIp, (string?)null), ct);

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Break both directions of the self-referencing chain before deleting any expired token in the family.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "RefreshTokens" SET "ReplacedById"=NULL
                WHERE "ReplacedById" IN (SELECT "Id" FROM "RefreshTokens" WHERE "ExpiresAt" <= {now.AddDays(-30)})
                   OR "Id" IN (SELECT "Id" FROM "RefreshTokens" WHERE "ExpiresAt" <= {now.AddDays(-30)})
                """, ct);
            changed += await db.RefreshTokens.Where(t => t.ExpiresAt <= now.AddDays(-30)).ExecuteDeleteAsync(ct);
            changed += await db.AuditEvents.Where(a => a.At <= oldCutoff).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
        }
        if (changed > 0) logger.LogInformation("Ancillary retention processed {RowCount} rows.", changed);
        return changed;
    }
}
