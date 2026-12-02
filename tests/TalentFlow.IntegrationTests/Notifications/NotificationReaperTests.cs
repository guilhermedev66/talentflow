using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Notifications;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Notifications;

/// <summary>M9 faixa B / M7 O7: the poison-pill reaper is bounded (LIMIT) and never waits on rows another worker holds (FOR UPDATE SKIP LOCKED).</summary>
[Collection(AdversarialCollection.Name)]
public sealed class NotificationReaperTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private async Task<List<Guid>> PoisonAsync(Guid user, int count)
    {
        var ids = new List<Guid>();
        await InDbAsync(async db =>
        {
            for (var i = 0; i < count; i++)
            {
                var n = new Notification(user, null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), "reaper:" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                db.Notifications.Add(n);
                ids.Add(n.Id);
            }
            await db.SaveChangesAsync();
        });
        await InDbAsync(db => db.Notifications.Where(n => ids.Contains(n.Id)).ExecuteUpdateAsync(x => x
            .SetProperty(n => n.DeliveryStatus, DeliveryStatus.Processing).SetProperty(n => n.Attempts, NotificationLimits.MaxAttempts)
            .SetProperty(n => n.LockedUntil, DateTimeOffset.UtcNow.AddMinutes(-5))));
        return ids;
    }

    private Task<int> DeadAsync(List<Guid> ids) => InDbAsync(db => db.Notifications.CountAsync(n => ids.Contains(n.Id) && n.DeliveryStatus == DeliveryStatus.Dead));

    [Fact]
    public async Task One_dispatch_cycle_reaps_at_most_one_batch_of_poison_pills()
    {
        var user = await CreateSessionAsync();
        var ids = await PoisonAsync(user.UserId, NotificationLimits.BatchSize + 10);

        using var scope = CreateScope();
        var worker = scope.ServiceProvider.GetRequiredService<NotificationDispatcher>();
        await worker.DispatchOnceAsync(CancellationToken.None);
        Assert.Equal(NotificationLimits.BatchSize, await DeadAsync(ids));

        await worker.DispatchOnceAsync(CancellationToken.None);   // the next cycle finishes the rest
        Assert.Equal(ids.Count, await DeadAsync(ids));
    }

    [Fact]
    public async Task The_reaper_skips_rows_locked_by_another_worker_instead_of_waiting()
    {
        var user = await CreateSessionAsync();
        var ids = await PoisonAsync(user.UserId, 2);
        var held = ids[0];

        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"Notifications\" WHERE \"Id\" = @id FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("id", held);
            await lockCmd.ExecuteScalarAsync();
        }

        using var scope = CreateScope();
        var worker = scope.ServiceProvider.GetRequiredService<NotificationDispatcher>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.DispatchOnceAsync(timeout.Token);   // would block (and be cancelled) on the held row without SKIP LOCKED

        Assert.Equal(1, await DeadAsync(ids));
        Assert.Equal(DeliveryStatus.Processing, await InDbAsync(db => db.Notifications.Where(n => n.Id == held).Select(n => n.DeliveryStatus).SingleAsync()));

        await tx.RollbackAsync();
        await worker.DispatchOnceAsync(CancellationToken.None);
        Assert.Equal(2, await DeadAsync(ids));
    }
}
