namespace TalentFlow.Application.Notifications;

/// <summary>What the outbox worker hands to the external channel: ids and codes only (the sender looks up nothing and gets no free text).</summary>
public sealed record NotificationDelivery(Guid NotificationId, Guid RecipientUserId, string Type, string DedupeKey);

/// <summary>
/// External delivery of an outbox row (e-mail/push later). <see cref="NotificationDelivery.NotificationId"/> and the dedupe key make the call
/// idempotent for the provider. Implementations must not log anything but ids and the type. Real adapter (M9 Onda 2): the SMTP
/// <c>EmailNotificationSender</c>, which resolves the address of an ACTIVE, e-mail-confirmed recipient at send time and sends a generic text with no
/// payload data; staging/production refuse to start without a configured provider.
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

/// <summary>One outgoing plain-text e-mail. The address and the text are never logged by any transport.</summary>
public sealed record EmailMessage(string To, string Subject, string TextBody);

/// <summary>
/// The wire to the mail provider (SMTP in staging/production; an in-memory fake in Testing; a console sink in Development). A transport throws on
/// any failure and never logs recipients, subjects or bodies; callers decide how to retry.
/// </summary>
public interface IEmailTransport
{
    Task SendAsync(EmailMessage message, CancellationToken ct);
}
