using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TalentFlow.Infrastructure.Services;

public abstract class MaintenanceBackgroundService(IServiceScopeFactory scopes, ILogger logger, TimeSpan interval) : BackgroundService
{
    protected abstract Type ServiceType { get; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService(ServiceType);
                    var method = ServiceType.GetMethod("RunOnceAsync")!;
                    await (Task)method.Invoke(service, [stoppingToken])!;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogError("Maintenance job {JobType} iteration failed.", ServiceType.Name); }
            }
        }
        catch (OperationCanceledException) { }
    }
}

public sealed class DeletionExecutorHostedService(IServiceScopeFactory scopes, ILogger<DeletionExecutorHostedService> logger)
    : MaintenanceBackgroundService(scopes, logger, TimeSpan.FromMinutes(1))
{ protected override Type ServiceType => typeof(DeletionExecutor); }

public sealed class RetentionPurgerHostedService(IServiceScopeFactory scopes, ILogger<RetentionPurgerHostedService> logger)
    : MaintenanceBackgroundService(scopes, logger, TimeSpan.FromMinutes(5))
{ protected override Type ServiceType => typeof(RetentionPurger); }

public sealed class AncillaryRetentionHostedService(IServiceScopeFactory scopes, ILogger<AncillaryRetentionHostedService> logger)
    : MaintenanceBackgroundService(scopes, logger, TimeSpan.FromHours(1))
{ protected override Type ServiceType => typeof(AncillaryRetentionService); }
