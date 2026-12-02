using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TalentFlow.Application.Notifications;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Notifications;

/// <summary>Development sender: only the id and the type are logged.</summary>
public sealed class LoggingNotificationSender(ILogger<LoggingNotificationSender> logger) : INotificationSender
{
    public Task SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        logger.LogInformation("Notification {NotificationId} of type {Type} delivered.", delivery.NotificationId, delivery.Type);
        return Task.CompletedTask;
    }
}

/// <summary>Testing sender: records deliveries; can be told to fail.</summary>
public sealed class InMemoryNotificationSender : INotificationSender
{
    public System.Collections.Concurrent.ConcurrentQueue<NotificationDelivery> Sent { get; } = new();
    public volatile bool Fail;
    public Task SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        if (Fail) throw new InvalidOperationException("delivery failed");
        Sent.Enqueue(delivery);
        return Task.CompletedTask;
    }
}

/// <summary>Testing invitation delivery: captures (email, raw token) so tests can accept the invitation as the invited user.</summary>
public sealed class InMemoryInvitationDelivery : IInvitationDelivery
{
    public System.Collections.Concurrent.ConcurrentQueue<InvitationDeliveryMessage> Messages { get; } = new();
    public Task DeliverAsync(InvitationDeliveryMessage message, CancellationToken ct) { Messages.Enqueue(message); return Task.CompletedTask; }
}

/// <summary>Development ONLY: prints the acceptance link to the console so the flow can be tried by hand. Never registered anywhere else.</summary>
public sealed class ConsoleInvitationDelivery : IInvitationDelivery
{
    public Task DeliverAsync(InvitationDeliveryMessage message, CancellationToken ct)
    {
        Console.WriteLine($"[DEV ONLY] invitation {message.InvitationId}: POST /api/invitations/accept {{ \"token\": \"{message.RawToken}\" }}");
        return Task.CompletedTask;
    }
}

public sealed class DisabledInvitationDelivery : IInvitationDelivery
{
    public Task DeliverAsync(InvitationDeliveryMessage message, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Whether invitations are available. Outside Development/Testing they are off until a real delivery provider exists (M9): fail closed.</summary>
public sealed record InvitationFeature(bool Enabled);

public static class InvitationRegistration
{
    public static IServiceCollection AddInvitations(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config, IHostEnvironment env)
    {
        var relaxed = env.IsDevelopment() || env.IsEnvironment("Testing");
        var wanted = bool.TryParse(config["Invitations:Enabled"], out var configured) ? configured : relaxed;
        if (wanted && !relaxed)
            throw new InvalidOperationException("Invitations:Enabled needs a real invitation delivery provider, which does not exist yet; keep it false outside Development and Testing.");
        services.AddSingleton(new InvitationFeature(wanted));
        if (env.IsEnvironment("Testing"))
        {
            services.AddSingleton<InMemoryInvitationDelivery>();
            services.AddSingleton<IInvitationDelivery>(sp => sp.GetRequiredService<InMemoryInvitationDelivery>());
            services.AddSingleton<InMemoryNotificationSender>();
            services.AddSingleton<INotificationSender>(sp => sp.GetRequiredService<InMemoryNotificationSender>());
        }
        else
        {
            services.AddSingleton<IInvitationDelivery>(env.IsDevelopment() ? new ConsoleInvitationDelivery() : new DisabledInvitationDelivery());
            services.AddSingleton<INotificationSender, LoggingNotificationSender>();
            services.AddHostedService<NotificationDispatchService>();
        }
        return services;
    }
}

/// <summary>
/// The outbox worker in three short steps: (1) claim a batch with one UPDATE ... FOR UPDATE SKIP LOCKED that sets Processing and a lease (so no
/// transaction or connection is held during the external call and a crashed worker's rows come back when the lease ends); (2) send OUTSIDE any
/// transaction; (3) state-conditioned UPDATEs: success -> Sent (never reverts), failure -> Failed with exponential backoff, or Dead on the 5th
/// failed attempt. Nothing is logged but ids and types. Disabled in Testing (tests call <see cref="DispatchOnceAsync"/>).
/// </summary>
public sealed class NotificationDispatcher(ApplicationDbContext db, INotificationSender sender, TimeProvider time)
{
    public sealed class Claim
    {
        public Guid Id { get; set; }
        public Guid RecipientUserId { get; set; }
        public string Type { get; set; } = string.Empty;
        public string DedupeKey { get; set; } = string.Empty;
        public int Attempts { get; set; }
    }

    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var lease = now + NotificationLimits.Lease;
        var batch = NotificationLimits.BatchSize;
        var max = NotificationLimits.MaxAttempts;
        // A row whose lease expired while it was on its LAST attempt is a poison pill (the worker died or hung on it): dead, never sent again.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Notifications" SET "DeliveryStatus" = 'Dead', "LockedUntil" = NULL, "TerminalAt" = COALESCE("TerminalAt", {now})
                WHERE "Id" IN (
                    SELECT "Id" FROM "Notifications"
                    WHERE "DeliveryStatus" = 'Processing' AND "LockedUntil" < {now} AND "Attempts" >= {max}
                    ORDER BY "LockedUntil" LIMIT {batch} FOR UPDATE SKIP LOCKED)
                """, ct);   // bounded per cycle and never waits on a row another replica holds; the next cycle takes the rest
        var claimed = await db.Database.SqlQuery<Claim>($"""
                UPDATE "Notifications" SET "DeliveryStatus" = 'Processing', "LockedUntil" = {lease}, "Attempts" = "Attempts" + 1
                WHERE "Id" IN (
                    SELECT "Id" FROM "Notifications"
                    WHERE (("DeliveryStatus" IN ('Pending', 'Failed') AND "NextAttemptAt" <= {now}) OR ("DeliveryStatus" = 'Processing' AND "LockedUntil" < {now}))
                      AND "Attempts" < {max}
                    ORDER BY "NextAttemptAt" LIMIT {batch} FOR UPDATE SKIP LOCKED)
                RETURNING "Id", "RecipientUserId", "Type", "DedupeKey", "Attempts"
                """).ToListAsync(ct);
        foreach (var c in claimed)
        {
            var id = c.Id;
            try
            {
                await sender.SendAsync(new NotificationDelivery(c.Id, c.RecipientUserId, c.Type, c.DedupeKey), ct);
                var sentAt = time.GetUtcNow();
                await db.Notifications.Where(n => n.Id == id && n.DeliveryStatus == DeliveryStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(n => n.DeliveryStatus, DeliveryStatus.Sent).SetProperty(n => n.SentAt, sentAt)
                        .SetProperty(n => n.TerminalAt, (DateTimeOffset?)sentAt).SetProperty(n => n.LockedUntil, (DateTimeOffset?)null), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                var dead = c.Attempts >= NotificationLimits.MaxAttempts;
                var next = time.GetUtcNow() + NotificationLimits.Backoff(c.Attempts);
                var status = dead ? DeliveryStatus.Dead : DeliveryStatus.Failed;
                await db.Notifications.Where(n => n.Id == id && n.DeliveryStatus == DeliveryStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(n => n.DeliveryStatus, status).SetProperty(n => n.NextAttemptAt, next)
                        .SetProperty(n => n.TerminalAt, dead ? time.GetUtcNow() : null).SetProperty(n => n.LockedUntil, (DateTimeOffset?)null), ct);
            }
        }
        return claimed.Count;
    }
}

public sealed class NotificationDispatchService(IServiceScopeFactory scopes, ILogger<NotificationDispatchService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("Notification dispatch iteration failed."); }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
