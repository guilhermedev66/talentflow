using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;
using TalentFlow.Application.Notifications;

namespace TalentFlow.Infrastructure.Email;

/// <summary>
/// The real adapter, on System.Net.Mail (part of the BCL, no new dependency). STARTTLS on the submission port (587) is mandatory outside local
/// development; implicit TLS (465) is not supported by SmtpClient. Credentials come only from configuration. Failures surface as exceptions whose
/// text is NOT propagated to callers' logs (callers log ids only).
/// </summary>
public sealed class SmtpEmailTransport(EmailSettings settings) : IEmailTransport
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        var smtp = settings.Smtp ?? throw new InvalidOperationException("SMTP is not configured.");
        using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.UseStartTls, DeliveryMethod = SmtpDeliveryMethod.Network, Timeout = 15_000 };
        if (smtp.Username is not null) client.Credentials = new NetworkCredential(smtp.Username, smtp.Password);
        using var mail = new MailMessage(new MailAddress(settings.From!), new MailAddress(message.To))
        {
            Subject = message.Subject, Body = message.TextBody, IsBodyHtml = false,
            SubjectEncoding = System.Text.Encoding.UTF8, BodyEncoding = System.Text.Encoding.UTF8
        };
        await client.SendMailAsync(mail, ct);
    }
}

/// <summary>Testing: records what would be sent (and can be told to fail) so tests can read the confirmation link like the invited user would.</summary>
public sealed class InMemoryEmailTransport : IEmailTransport
{
    public ConcurrentQueue<EmailMessage> Sent { get; } = new();
    public volatile bool Fail;
    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        if (Fail) throw new InvalidOperationException("provider unavailable");
        Sent.Enqueue(message);
        return Task.CompletedTask;
    }
}

/// <summary>Development ONLY, explicit: prints the message to the console so the flow can be tried by hand. Never registered outside Development.</summary>
public sealed class ConsoleSinkEmailTransport : IEmailTransport
{
    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        Console.WriteLine($"[DEV ONLY e-mail sink] to={message.To} subject={message.Subject}\n{message.TextBody}");
        return Task.CompletedTask;
    }
}
