using System.Net.Http.Json;
using System.Text.Json;
using TalentFlow.Application.Notifications;
using TalentFlow.Infrastructure.Email;

namespace TalentFlow.IntegrationTests.Email;

/// <summary>Runs only when MAILPIT_URL is set (docker compose --profile mail up -d mailpit; MAILPIT_URL=http://127.0.0.1:8025, optional MAILPIT_SMTP_PORT).</summary>
public sealed class MailpitFactAttribute : FactAttribute
{
    public MailpitFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAILPIT_URL"))) Skip = "Set MAILPIT_URL to run the Mailpit test (docker compose --profile mail up -d mailpit).";
    }
}

public sealed class MailpitDeliveryTests
{
    [MailpitFact, Trait("Category", "Mailpit")]
    public async Task The_real_smtp_transport_delivers_to_mailpit()
    {
        var api = Environment.GetEnvironmentVariable("MAILPIT_URL")!.TrimEnd('/');
        var port = int.TryParse(Environment.GetEnvironmentVariable("MAILPIT_SMTP_PORT"), out var p) ? p : 1025;
        var settings = new EmailSettings(EmailProviderKind.Smtp, true, new Uri("http://localhost:5173"), "dev@localhost.test",
            new SmtpSettings("127.0.0.1", port, null, null, UseStartTls: false));
        var subject = $"talentflow-mailpit-{Guid.NewGuid():N}";
        var to = $"mailpit-{Guid.NewGuid():N}@example.test";

        await new SmtpEmailTransport(settings).SendAsync(new EmailMessage(to, subject, "Confirm: http://localhost:5173/confirm-email#token=abc\n"), CancellationToken.None);

        using var http = new HttpClient();
        using var json = JsonDocument.Parse(await http.GetStringAsync($"{api}/api/v1/search?query={Uri.EscapeDataString("subject:" + subject)}"));
        var message = Assert.Single(json.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(to, message.GetProperty("To")[0].GetProperty("Address").GetString());
        Assert.Equal("dev@localhost.test", message.GetProperty("From").GetProperty("Address").GetString());
    }
}
