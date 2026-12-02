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
        // Header-injection / display-name guard, BEFORE any connection: the recipient must be a bare canonical address and the subject a single clean line.
        if (!EmailSettings.IsBareMailbox(message.To)) throw new ArgumentException("The recipient must be a single bare e-mail address.", nameof(message));
        if (message.Subject is null || message.Subject.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new ArgumentException("The subject must be a single line without control characters.", nameof(message));
        using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.UseStartTls, DeliveryMethod = SmtpDeliveryMethod.Network, Timeout = 15_000 };
        if (smtp.Username is not null) client.Credentials = new NetworkCredential(smtp.Username, smtp.Password);
        using var mail = new MailMessage(new MailAddress(settings.From!), new MailAddress(message.To))
        {
            Subject = message.Subject, Body = message.TextBody, IsBodyHtml = false,
            SubjectEncoding = System.Text.Encoding.UTF8, BodyEncoding = System.Text.Encoding.UTF8
        };
        // SmtpClient.Timeout is ignored by SendMailAsync: enforce the deadline with a linked token.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { await client.SendMailAsync(mail, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("SMTP delivery timed out."); }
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
