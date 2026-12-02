using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TalentFlow.Application.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Email;

/// <summary>
/// The e-mail adapter of the notification outbox. The address is resolved HERE, at send time, only for an ACTIVE recipient whose address is
/// CONFIRMED (never for an unverified address, an inactive account or one under deletion); anything else is skipped (nothing is sent, nothing is
/// logged). The text is generic: no payload, no names, no stage, interview, evaluation or résumé data; it only points at the inbox.
/// </summary>
public sealed class EmailNotificationSender(ApplicationDbContext db, IEmailTransport transport, EmailSettings settings) : INotificationSender
{
    public async Task SendAsync(NotificationDelivery delivery, CancellationToken ct)
    {
        var address = await db.Users.AsNoTracking().Where(u => u.Id == delivery.RecipientUserId && u.IsActive && u.EmailConfirmed)
            .Select(u => u.Email).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(address)) return;
        var inbox = new Uri(settings.PublicBaseUrl!, "/notifications");
        await transport.SendAsync(new EmailMessage(address, "You have a new TalentFlow notification",
            $"There is something new for you in TalentFlow. Sign in to read it: {inbox}\n"), ct);
    }
}

/// <summary>
/// Delivers the invitation link AFTER the commit (the raw token is never persisted). The link uses the canonical origin and carries the token in the
/// fragment; the page then POSTs it in a body. The text names no organization, inviter or role.
/// </summary>
public sealed class EmailInvitationDelivery(IEmailTransport transport, EmailSettings settings) : IInvitationDelivery
{
    public const string Path = "/accept-invitation";

    public Task DeliverAsync(InvitationDeliveryMessage message, CancellationToken ct)
    {
        var link = new Uri(settings.PublicBaseUrl!, $"{Path}#token={message.RawToken}");
        return transport.SendAsync(new EmailMessage(message.Email, "You have been invited to TalentFlow",
            "You were invited to join an organization on TalentFlow.\n\n" +
            $"Sign in (or create an account) with THIS e-mail address, confirm it, then open this link to accept (single use, 7 days):\n{link}\n\n" +
            "If you were not expecting this, ignore this message.\n"), ct);
    }
}

/// <summary>Background worker of the confirmation outbox plus retention. Disabled in Testing (tests call the service directly). Logs only that an iteration failed.</summary>
public sealed class EmailOutboxService(IServiceScopeFactory scopes, ILogger<EmailOutboxService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        var cycles = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<EmailConfirmationService>();
                    await service.DispatchOnceAsync(stoppingToken);
                    if (++cycles % 360 == 0) await service.PurgeAsync(stoppingToken);   // about hourly
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("E-mail outbox iteration failed."); }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
