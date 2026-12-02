using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Application.Notifications;
using TalentFlow.Infrastructure.Email;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Email;

[Collection(AdversarialCollection.Name)]
public sealed class EmailDeliveryTests(PostgresFixture postgres) : EmailTestBase(postgres)
{
    private sealed class ProbingTransport(string connectionString, InMemoryEmailTransport inner) : IEmailTransport
    {
        public readonly List<string> Observations = [];
        public Func<ApplicationDbContext>? Db;
        public async Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            // What a separate connection sees at the moment of the send: the token row is committed and the outbox row is Processing.
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            var raw = EmailConfirmationTokenPattern(message.TextBody);
            await using (var cmd = new NpgsqlCommand("SELECT count(*) FROM \"EmailConfirmationTokens\" WHERE \"TokenHash\" = @h", connection))
            {
                cmd.Parameters.AddWithValue("h", EmailConfirmationToken.Hash(raw));
                Observations.Add($"tokenCommitted={(long)(await cmd.ExecuteScalarAsync(ct))! == 1}");
            }
            Observations.Add($"inTransaction={Db!().Database.CurrentTransaction is not null}");
            await inner.SendAsync(message, ct);
        }
        private static string EmailConfirmationTokenPattern(string body) => TokenPattern.Match(body).Groups[1].Value;
    }

    private (EmailConfirmationService Service, ApplicationDbContext Db, IServiceScope Scope) Service(IEmailTransport transport)
    {
        var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<EmailSettings>();
        return (new EmailConfirmationService(db, settings, transport, TimeProvider.System), db, scope);
    }

    private Task<string> OutboxStatusAsync(Guid userId) => InDbAsync(db => db.Database.SqlQuery<string>($"SELECT \"Status\" AS \"Value\" FROM \"EmailOutbox\" WHERE \"UserId\" = {userId} ORDER BY \"CreatedAt\" DESC LIMIT 1").SingleAsync());

    [Fact]
    public async Task The_message_is_sent_after_the_commit_and_outside_any_transaction()
    {
        var (id, email) = await RegisterAsync();
        Assert.DoesNotContain(Mail.Sent, m => m.To == email);   // register only queued a row: nothing is sent inside the request
        var inner = Mail;
        var probe = new ProbingTransport(Postgres.ConnectionString, inner);
        var (service, db, scope) = Service(probe);
        using (scope)
        {
            probe.Db = () => db;
            await service.DispatchOnceAsync(CancellationToken.None);
        }
        Assert.Equal(["tokenCommitted=True", "inTransaction=False"], probe.Observations.Take(2));
        Assert.Equal("Sent", await OutboxStatusAsync(id));
    }

    [Fact]
    public async Task A_retry_never_sends_twice_and_a_worker_cycle_is_idempotent()
    {
        var (_, email) = await RegisterAsync();
        await DispatchAsync();
        await DispatchAsync();
        await DispatchAsync();
        Assert.Single(Mail.Sent, m => m.To == email);
    }

    [Fact]
    public async Task A_provider_failure_is_recoverable_and_leaks_no_address_or_token()
    {
        var (id, email) = await RegisterAsync();
        var mail = Mail;
        mail.Fail = true;
        Assert.Equal(1, (await DispatchAsync()) is var claimed && claimed >= 1 ? 1 : 0);
        Assert.Equal("Failed", await OutboxStatusAsync(id));
        Assert.DoesNotContain(mail.Sent, m => m.To == email);
        Assert.DoesNotContain(Logs.Lines, l => l.Contains(email, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, await InDbAsync(db => db.EmailOutbox.CountAsync(o => o.UserId == id && o.Attempts == 1)));

        // backoff: not claimable yet; once due and the provider is back, the SAME row is delivered with one active token
        await DispatchAsync();
        Assert.DoesNotContain(mail.Sent, m => m.To == email);
        mail.Fail = false;
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailOutbox\" SET \"NextAttemptAt\" = now() - interval '1 second' WHERE \"UserId\" = {id}"));
        await DispatchAsync();
        Assert.Single(mail.Sent, m => m.To == email);
        Assert.Equal("Sent", await OutboxStatusAsync(id));
        Assert.Equal(1, await InDbAsync(db => db.EmailConfirmationTokens.CountAsync(t => t.UserId == id && t.UsedAt == null && t.RevokedAt == null)));
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(LastToken(email))).StatusCode);
    }

    [Fact]
    public async Task After_five_failed_attempts_the_row_is_dead_and_never_retried()
    {
        var (id, email) = await RegisterAsync();
        var mail = Mail;
        mail.Fail = true;
        for (var i = 0; i < 6; i++)
        {
            await DispatchAsync();
            await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailOutbox\" SET \"NextAttemptAt\" = now() - interval '1 second' WHERE \"UserId\" = {id} AND \"Status\" = 'Failed'"));
        }
        Assert.Equal("Dead", await OutboxStatusAsync(id));
        mail.Fail = false;
        await DispatchAsync();
        Assert.DoesNotContain(mail.Sent, m => m.To == email);
        Assert.Equal(5, await InDbAsync(db => db.EmailOutbox.Where(o => o.UserId == id).Select(o => o.Attempts).SingleAsync()));
    }

    [Fact]
    public async Task A_poison_pill_lease_on_the_last_attempt_is_reaped_to_dead()
    {
        var (id, email) = await RegisterAsync();
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailOutbox\" SET \"Status\" = 'Processing', \"Attempts\" = 5, \"LockedUntil\" = now() - interval '1 minute' WHERE \"UserId\" = {id}"));
        await DispatchAsync();
        Assert.Equal("Dead", await OutboxStatusAsync(id));
        Assert.DoesNotContain(Mail.Sent, m => m.To == email);
    }

    [Fact]
    public async Task Inbox_notification_mail_goes_only_to_active_confirmed_recipients_with_a_generic_text()
    {
        var (id, email, token) = await RegisteredAsync();
        var mail = Mail;
        using var scope = CreateScope();
        var sender = new EmailNotificationSender(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), mail, scope.ServiceProvider.GetRequiredService<EmailSettings>());
        var delivery = new NotificationDelivery(Guid.NewGuid(), id, "InterviewProposed", "interview:SECRET_DEDUPE");

        await sender.SendAsync(delivery, CancellationToken.None);                       // unconfirmed address: nothing
        Assert.DoesNotContain(mail.Sent, m => m.To == email && !m.TextBody.Contains("#token="));
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(token)).StatusCode);

        await sender.SendAsync(delivery, CancellationToken.None);                       // confirmed and active: one generic message
        var sent = Assert.Single(mail.Sent, m => m.To == email && !m.TextBody.Contains("#token="));
        Assert.Contains($"{Origin}/notifications", sent.TextBody);
        Assert.DoesNotContain("InterviewProposed", sent.Subject + sent.TextBody);
        Assert.DoesNotContain("SECRET_DEDUPE", sent.Subject + sent.TextBody);

        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"IsActive\" = FALSE WHERE \"Id\" = {id}"));
        await sender.SendAsync(delivery, CancellationToken.None);                       // inactive (deletion in progress): nothing
        Assert.Single(mail.Sent, m => m.To == email && !m.TextBody.Contains("#token="));
    }
}
