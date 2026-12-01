using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public sealed record InboxItem(Guid Id, string Type, JsonElement Payload, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);
public sealed record InboxPage(IReadOnlyList<InboxItem> Items, int Page, int PageSize, bool HasMore);
public sealed record PreferenceView(string Type, bool Optional, bool Enabled);

/// <summary>
/// The user's own notifications. Notifications are not tenant entities: every statement here is scoped by RecipientUserId == sub (a foreign id is the
/// same 404 as an unknown one). In-app reading is independent of the external delivery state.
/// </summary>
public sealed class NotificationInboxService(ApplicationDbContext db, TimeProvider time)
{
    public const int MaxPageSize = 50, MaxDepth = 1000;

    public async Task<InboxPage> ListAsync(Guid userId, bool unreadOnly, int page, int pageSize, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var query = db.Notifications.AsNoTracking().Where(n => n.RecipientUserId == userId);
        if (unreadOnly) query = query.Where(n => n.ReadAt == null);
        var rows = await query.OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id).Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        var items = rows.Take(pageSize).Select(n => new InboxItem(n.Id, n.Type.ToString(), JsonDocument.Parse(n.PayloadJson).RootElement.Clone(), n.CreatedAt, n.ReadAt)).ToList();
        return new InboxPage(items, page, pageSize, rows.Count > pageSize);
    }

    /// <summary>Idempotent. False when the notification is not the caller's (or does not exist).</summary>
    public async Task<bool> MarkReadAsync(Guid userId, Guid id, CancellationToken ct)
    {
        if (!await db.Notifications.AnyAsync(n => n.Id == id && n.RecipientUserId == userId, ct)) return false;
        var now = time.GetUtcNow();
        await db.Notifications.Where(n => n.Id == id && n.RecipientUserId == userId && n.ReadAt == null).ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);
        return true;
    }

    public async Task<IReadOnlyList<PreferenceView>> PreferencesAsync(Guid userId, CancellationToken ct)
    {
        var off = await db.NotificationPreferences.AsNoTracking().Where(p => p.UserId == userId && !p.Enabled).Select(p => p.Type).ToListAsync(ct);
        return Enum.GetValues<NotificationType>().Select(t => new PreferenceView(t.ToString(), NotificationTypes.IsOptional(t), !off.Contains(t))).ToList();
    }

    /// <summary>Only optional types can be switched off; a critical type set to false is a validation error.</summary>
    public async Task SetPreferencesAsync(Guid userId, IReadOnlyList<(NotificationType Type, bool Enabled)> changes, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (changes.Any(c => !NotificationTypes.IsOptional(c.Type) && !c.Enabled)) throw new ArgumentException("A critical notification cannot be turned off.");
        // One entry per type (the last one wins) and one writer per user at a time: two simultaneous PUTs never collide on the (UserId, Type) key.
        var distinct = changes.GroupBy(c => c.Type).Select(g => g.Last()).ToList();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(AdvisoryLocks.PreferencesScope, userId, ct);
        foreach (var (type, enabled) in distinct)
        {
            var existing = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == userId && p.Type == type, ct);
            if (existing is null) db.NotificationPreferences.Add(new NotificationPreference(userId, type, enabled, now));
            else existing.Set(enabled, now);
        }
        db.AuditEvents.Add(new AuditEvent(now, userId, null, "notification.preferences.updated", "User", userId.ToString(), ip));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
