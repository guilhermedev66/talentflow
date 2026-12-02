using System.Text.Json;

namespace TalentFlow.Domain.Notifications;

/// <summary>Closed list of notification types. Only <see cref="NotificationTypes.Optional"/> ones can be turned off by the user.</summary>
public enum NotificationType
{
    StageChanged = 1, ApplicationClosed = 2, ApplicationHired = 3, AssessmentAssigned = 4,
    InterviewProposed = 5, InterviewRescheduled = 6, InterviewCancelled = 7, InterviewConfirmed = 8, InterviewDeclined = 9
}

public enum DeliveryStatus { Pending = 1, Processing = 2, Sent = 3, Failed = 4, Dead = 5 }

public static class NotificationTypes
{
    /// <summary>The only types a user may switch off. Everything else is transactional and critical.</summary>
    public static readonly IReadOnlySet<NotificationType> Optional = new HashSet<NotificationType> { NotificationType.StageChanged };
    public static bool IsOptional(NotificationType type) => Optional.Contains(type);
}

public static class NotificationLimits
{
    public const int MaxAttempts = 5, BatchSize = 50, MaxDedupeKey = 160;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));
}

/// <summary>
/// A row of the transactional outbox AND the user's in-app inbox. It belongs to its recipient, not to a tenant: it is NOT an
/// <see cref="ITenantEntity"/> (the same user receives notifications from many organizations and the worker crosses them); every read and
/// write goes through RecipientUserId == sub. <see cref="OrganizationId"/> is informative only. The payload holds ids and codes ONLY, never
/// free text, links, locations, reasons, notes, names of hidden stages or tokens. Written in the same transaction as the domain event.
/// </summary>
public sealed class Notification
{
    private Notification() { }

    private static readonly HashSet<string> AllowedPayloadFields = ["applicationId", "jobId", "stageId", "interviewId", "assignmentId", "version", "code"];

    public Notification(Guid recipientUserId, Guid? organizationId, NotificationType type, IReadOnlyDictionary<string, string> payload, string dedupeKey, DateTimeOffset now)
    {
        if (recipientUserId == Guid.Empty || !Enum.IsDefined(type)) throw new ArgumentException("Invalid notification.");
        if (string.IsNullOrWhiteSpace(dedupeKey) || dedupeKey.Length > NotificationLimits.MaxDedupeKey) throw new ArgumentException("Invalid dedupe key.");
        foreach (var (key, value) in payload)
        {
            if (!AllowedPayloadFields.Contains(key)) throw new ArgumentException($"Payload field '{key}' is not allowed.");
            // ids, small integers and codes only: no spaces, no punctuation beyond '-' and '_'
            if (value.Length > 64 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) throw new ArgumentException("Payload values must be ids or codes.");
        }
        Id = Guid.NewGuid(); RecipientUserId = recipientUserId; OrganizationId = organizationId; Type = type; DedupeKey = dedupeKey;
        PayloadJson = JsonSerializer.Serialize(payload); DeliveryStatus = DeliveryStatus.Pending; NextAttemptAt = now; CreatedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid RecipientUserId { get; private set; }
    public Guid? OrganizationId { get; private set; }
    public NotificationType Type { get; private set; }
    public string PayloadJson { get; private set; } = "{}";
    public string DedupeKey { get; private set; } = string.Empty;
    public DeliveryStatus DeliveryStatus { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }
    public DateTimeOffset? TerminalAt { get; private set; }
    public DateTimeOffset? ReadAt { get; private set; }

    public void MarkRead(DateTimeOffset now) => ReadAt ??= now;
}

/// <summary>Per-user switch for an OPTIONAL type. Absent row = enabled.</summary>
public sealed class NotificationPreference
{
    private NotificationPreference() { }

    public NotificationPreference(Guid userId, NotificationType type, bool enabled, DateTimeOffset now)
    {
        if (!NotificationTypes.IsOptional(type) && !enabled) throw new ArgumentException("A critical notification cannot be turned off.");
        UserId = userId; Type = type; Enabled = enabled; UpdatedAt = now;
    }

    public Guid UserId { get; private set; }
    public NotificationType Type { get; private set; }
    public bool Enabled { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Set(bool enabled, DateTimeOffset now)
    {
        if (!NotificationTypes.IsOptional(Type) && !enabled) throw new ArgumentException("A critical notification cannot be turned off.");
        Enabled = enabled; UpdatedAt = now;
    }
}
