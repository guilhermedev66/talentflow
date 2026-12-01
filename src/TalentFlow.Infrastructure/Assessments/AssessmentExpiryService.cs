using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Assessments;

/// <summary>
/// Expires overdue assignments in small batches. The work is <see cref="CandidateAssessmentQueries.ExpireDueAsync"/>: one UPDATE whose
/// WHERE clause carries the state (a concurrent submit always wins) with locked rows skipped, so it is idempotent and safe to repeat.
/// Reads also perform the same check lazily. Logs never contain content.
/// </summary>
public sealed class AssessmentExpiryService(IServiceScopeFactory scopes, TimeProvider time, ILogger<AssessmentExpiryService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await ExpireOnceAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("Assessment expiry iteration failed."); }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    public async Task<int> ExpireOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var queries = scope.ServiceProvider.GetRequiredService<CandidateAssessmentQueries>();
        var total = 0;
        for (var batch = 0; batch < 20; batch++)
        {
            var n = await queries.ExpireDueAsync(time.GetUtcNow(), 100, ct);
            total += n;
            if (n < 100) break;
        }
        return total;
    }
}
