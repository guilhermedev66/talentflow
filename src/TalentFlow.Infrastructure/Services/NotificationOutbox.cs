using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

/// <summary>
/// The only way domain code writes the outbox: inside the caller's transaction (so a rollback leaves nothing), with a deterministic dedupe key
/// per event (a retried or repeated event never creates a second row and never fails the main transaction) and an allow-listed payload.
/// An optional type that the recipient switched off is not written at all. Critical types ignore preferences.
/// </summary>
public static class NotificationOutbox
{
    public static async Task EnqueueAsync(ApplicationDbContext db, Guid recipientUserId, Guid? organizationId, NotificationType type,
        IReadOnlyDictionary<string, string> payload, string dedupeKey, DateTimeOffset now, CancellationToken ct)
    {
        if (NotificationTypes.IsOptional(type)
            && await db.NotificationPreferences.AnyAsync(p => p.UserId == recipientUserId && p.Type == type && !p.Enabled, ct)) return;
        if (db.Notifications.Local.Any(n => n.RecipientUserId == recipientUserId && n.DedupeKey == dedupeKey)
            || await db.Notifications.AnyAsync(n => n.RecipientUserId == recipientUserId && n.DedupeKey == dedupeKey, ct)) return;
        db.Notifications.Add(new Notification(recipientUserId, organizationId, type, payload, dedupeKey, now));
    }

    public static IReadOnlyDictionary<string, string> Ids(params (string Key, Guid Value)[] ids) =>
        ids.ToDictionary(i => i.Key, i => i.Value.ToString("D"));
}
