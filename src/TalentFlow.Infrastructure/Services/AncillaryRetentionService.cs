using Microsoft.Extensions.Logging;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public sealed class AncillaryRetentionService(RetentionMaintenanceQueries maintenance, TimeProvider time, ILogger<AncillaryRetentionService> logger)
{
    public const int BatchSize = 200;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var ipCutoff = now.AddDays(-90);
        var tokenIpCutoff = now.AddDays(-30);
        var terminalCutoff = now.AddDays(-90);
        var oldCutoff = now.AddYears(-2);
        var changed = 0;

        // Each call claims at most one bounded batch per table; SKIP LOCKED lets replicas share the work.
        changed += await maintenance.MarkStuckNotificationsDeadAsync(now, BatchSize, ct);
        changed += await maintenance.MarkExpiredProcessingNotificationsDeadAsync(now, BatchSize, ct);
        changed += await maintenance.ExpireInvitationsAsync(now, BatchSize, ct);
        changed += await maintenance.DeleteTerminalNotificationsAsync(terminalCutoff, BatchSize, ct);
        changed += await maintenance.DeleteExpiredInvitationsAsync(terminalCutoff, BatchSize, ct);
        changed += await maintenance.ClearAuditEventIpsAsync(ipCutoff, now, BatchSize, ct);
        changed += await maintenance.ClearRefreshTokenIpsAsync(tokenIpCutoff, now, BatchSize, ct);
        changed += await maintenance.DeleteExpiredRefreshTokensAsync(now.AddDays(-30), BatchSize, ct);
        changed += await maintenance.DeleteOldAuditEventsAsync(oldCutoff, BatchSize, ct);
        if (changed > 0) logger.LogInformation("Ancillary retention processed {RowCount} rows.", changed);
        return changed;
    }
}
