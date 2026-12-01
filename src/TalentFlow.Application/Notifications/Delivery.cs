namespace TalentFlow.Application.Notifications;

/// <summary>What the outbox worker hands to the external channel: ids and codes only (the sender looks up nothing and gets no free text).</summary>
public sealed record NotificationDelivery(Guid NotificationId, Guid RecipientUserId, string Type, string DedupeKey);

/// <summary>
/// External delivery of an outbox row (e-mail/push later). <see cref="NotificationDelivery.NotificationId"/> and the dedupe key make the call
/// idempotent for the provider. Implementations must not log anything but ids and the type. Real provider: M9/deploy.
/// </summary>
public interface INotificationSender
{
    Task SendAsync(NotificationDelivery delivery, CancellationToken ct);
}

public sealed record InvitationDeliveryMessage(Guid InvitationId, Guid OrganizationId, string Email, string RawToken);

/// <summary>
/// Delivers the invitation token to the invited e-mail, called AFTER the commit and OUTSIDE the persisted outbox: the raw token is never in
/// the database, audit, notifications, logs or the HTTP response. Testing: an in-memory fake. Development: the accept link in the console.
/// Staging/Production without a real provider: the application refuses to start with invitations enabled.
/// </summary>
public interface IInvitationDelivery
{
    Task DeliverAsync(InvitationDeliveryMessage message, CancellationToken ct);
}
