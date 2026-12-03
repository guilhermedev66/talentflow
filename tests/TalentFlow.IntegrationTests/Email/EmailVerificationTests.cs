using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TalentFlow.Infrastructure.Email;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Email;

/// <summary>Captures every log line of the host so tests can prove that no address and no token is ever logged.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);
    public void Dispose() { }
    private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue(formatter(state, exception) + (exception?.ToString() ?? ""));
    }
}

/// <summary>Shared plumbing: a host with e-mail confirmation REQUIRED (the production behavior), the in-memory transport and a log capture.</summary>
public abstract class EmailTestBase(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    protected const string Origin = "https://app.talentflow.test";
    protected static readonly Regex TokenPattern = new(@"#token=([A-Za-z0-9_-]{43})", RegexOptions.Compiled);
    protected readonly CapturingLoggerProvider Logs = new();

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Email:RequireConfirmation", "true");
        builder.UseSetting("Email:RateLimit:ConfirmPerMinute", "200");
        builder.UseSetting("Email:RateLimit:ResendPerHour", "200");
        builder.ConfigureLogging(l => l.AddProvider(Logs));
    }

    protected InMemoryEmailTransport Mail => CreateScope().ServiceProvider.GetRequiredService<InMemoryEmailTransport>();

    protected async Task<int> DispatchAsync()
    {
        using var scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<EmailConfirmationService>().DispatchOnceAsync(CancellationToken.None);
    }

    protected string? LastToken(string email) => Mail.Sent.Where(m => m.To == email).Select(m => TokenPattern.Match(m.TextBody)).Where(m => m.Success)
        .Select(m => m.Groups[1].Value).LastOrDefault();

    protected Task<HttpResponseMessage> ConfirmAsync(string? token) => Client.PostAsJsonAsync("/api/auth/confirm-email", new { token });
    protected Task<HttpResponseMessage> ResendAsync(string? email) => Client.PostAsJsonAsync("/api/auth/resend-confirmation", new { email });
    protected Task<HttpResponseMessage> TryLoginAsync(string email, string password = "correct horse battery staple") => Client.PostAsJsonAsync("/api/auth/login", new { email, password });

    /// <summary>Registers, runs the worker and returns the token the address owner would have received.</summary>
    protected async Task<(Guid Id, string Email, string Token)> RegisteredAsync()
    {
        var (id, email) = await RegisterAsync();
        await DispatchAsync();
        return (id, email, LastToken(email)!);
    }

    protected async Task<Session> ConfirmedSessionAsync()
    {
        var (id, email, token) = await RegisteredAsync();
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(token)).StatusCode);
        return await LoginAsync(email) with { UserId = id, Email = email };
    }

    /// <summary>Whole rows as text, one literal parameterless statement per known table (a table name cannot be a SQL parameter).</summary>
    protected Task<string[]> RowsAsync(string table) => InDbAsync(db => (table switch
    {
        "EmailConfirmationTokens" => db.Database.SqlQuery<string>($"SELECT t::text AS \"Value\" FROM \"EmailConfirmationTokens\" t"),
        "EmailOutbox" => db.Database.SqlQuery<string>($"SELECT t::text AS \"Value\" FROM \"EmailOutbox\" t"),
        "AuditEvents" => db.Database.SqlQuery<string>($"SELECT t::text AS \"Value\" FROM \"AuditEvents\" t"),
        "Notifications" => db.Database.SqlQuery<string>($"SELECT t::text AS \"Value\" FROM \"Notifications\" t"),
        "RefreshTokens" => db.Database.SqlQuery<string>($"SELECT t::text AS \"Value\" FROM \"RefreshTokens\" t"),
        "AspNetUsers" => db.Database.SqlQuery<string>($"SELECT t::text AS \"Value\" FROM \"AspNetUsers\" t"),
        _ => throw new ArgumentOutOfRangeException(nameof(table))
    }).ToArrayAsync());
}

[Collection(AdversarialCollection.Name)]
public sealed class EmailVerificationTests(PostgresFixture postgres) : EmailTestBase(postgres)
{
    [Fact]
    public async Task An_unconfirmed_account_cannot_sign_in_and_the_answer_is_the_same_as_for_a_wrong_password()
    {
        var (id, email) = await RegisterAsync();
        var unconfirmed = await TryLoginAsync(email);
        var wrong = await TryLoginAsync(email, "definitely the wrong password");
        var unknown = await TryLoginAsync($"nobody-{Guid.NewGuid():N}@example.test");
        Assert.Equal(HttpStatusCode.Unauthorized, unconfirmed.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await unconfirmed.Content.ReadAsStringAsync());
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await unconfirmed.Content.ReadAsStringAsync());
        Assert.False(await InDbAsync(db => db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.EmailConfirmed).SingleAsync()));
        Assert.Equal(0, await InDbAsync(db => db.RefreshTokens.CountAsync(t => t.UserId == id)));   // no session was ever issued
    }

    [Fact]
    public async Task Confirming_with_the_emailed_link_enables_sign_in_and_registration_still_answers_201_and_409()
    {
        var (id, email, token) = await RegisteredAsync();
        Assert.StartsWith($"{Origin}/confirm-email#token=", Assert.Single(Mail.Sent, m => m.To == email).TextBody.Split('\n').First(l => l.StartsWith("http")));
        var confirmed = await ConfirmAsync(token);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal("no-store", confirmed.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await TryLoginAsync(email)).StatusCode);
        var duplicate = await Client.PostAsJsonAsync("/api/auth/register", new { email, password = "correct horse battery staple", displayName = "Again" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);   // M1 contract kept (documented trade-off)
        Assert.True(await InDbAsync(db => db.AuditEvents.AnyAsync(a => a.ActorUserId == id && a.Action == "auth.email.confirmed")));
    }

    [Fact]
    public async Task Every_failure_to_confirm_is_the_same_answer()
    {
        var (id, _, token) = await RegisteredAsync();
        var (id2, _, token2) = await RegisteredAsync();
        var (_, email3, _) = await RegisteredAsync();
        // expired
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailConfirmationTokens\" SET \"CreatedAt\" = now() - interval '2 days', \"ExpiresAt\" = now() - interval '1 day' WHERE \"UserId\" = {id2}"));
        // used, then replayed
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(token)).StatusCode);

        var answers = new List<(HttpStatusCode, string)>();
        foreach (var attempt in new string?[] { null, "", "short", new string('A', 43), new string('!', 43), new string('A', 200), token, token2 })
        {
            var response = await ConfirmAsync(attempt);
            answers.Add((response.StatusCode, await response.Content.ReadAsStringAsync()));
        }
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.BadRequest, a.Item1));
        Assert.Single(answers.Select(a => a.Item2).Distinct());   // byte-identical: no oracle about malformed, unknown, expired or used
        Assert.False(await InDbAsync(db => db.Users.AsNoTracking().Where(u => u.Id == id2).Select(u => u.EmailConfirmed).SingleAsync()));
        // a newer token revokes the older one
        Assert.Equal(HttpStatusCode.Accepted, (await ResendAsync(email3)).StatusCode);
    }

    [Fact]
    public async Task A_token_for_an_address_that_changed_or_an_inactive_account_does_not_confirm()
    {
        var (id, _, token) = await RegisteredAsync();
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"NormalizedEmail\" = 'OTHER-{Guid.NewGuid():N}@EXAMPLE.TEST' WHERE \"Id\" = {id}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(token)).StatusCode);

        var (id2, _, token2) = await RegisteredAsync();
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"IsActive\" = FALSE WHERE \"Id\" = {id2}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(token2)).StatusCode);
        Assert.False(await InDbAsync(db => db.Users.AsNoTracking().Where(u => u.Id == id || u.Id == id2).AnyAsync(u => u.EmailConfirmed)));
    }

    [Fact]
    public async Task Concurrent_confirmations_of_one_token_succeed_exactly_once()
    {
        var (id, _, token) = await RegisteredAsync();
        var statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => (await ConfirmAsync(token)).StatusCode));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(7, statuses.Count(s => s == HttpStatusCode.BadRequest));
        Assert.Equal(1, await InDbAsync(db => db.EmailConfirmationTokens.CountAsync(t => t.UserId == id && t.UsedAt != null)));
    }

    [Fact]
    public async Task The_token_travels_only_in_the_body_and_the_raw_value_is_never_stored_or_logged()
    {
        var (id, email, token) = await RegisteredAsync();
        Assert.True((await Client.GetAsync($"/api/auth/confirm-email?token={token}")).StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound);   // no GET route: the link never confirms by itself
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.PostAsJsonAsync($"/api/auth/confirm-email?token={token}", new { })).StatusCode);
        Assert.False(await InDbAsync(db => db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.EmailConfirmed).SingleAsync()));   // the query string confirmed nothing
        var confirm = await ConfirmAsync(token);
        var body = await confirm.Content.ReadAsStringAsync();
        Assert.DoesNotContain(token, body);
        var resend = await ResendAsync(email);
        Assert.DoesNotContain(token, await resend.Content.ReadAsStringAsync());

        foreach (var table in new[] { "EmailConfirmationTokens", "EmailOutbox", "AuditEvents", "Notifications", "RefreshTokens", "AspNetUsers" })
        {
            var rows = await RowsAsync(table);
            Assert.DoesNotContain(rows, r => r.Contains(token, StringComparison.Ordinal));
        }
        Assert.Contains(await RowsAsync("EmailConfirmationTokens"), r => r.Contains(EmailConfirmationToken.Hash(token)));   // only the hash is there
        Assert.DoesNotContain(Logs.Lines, l => l.Contains(token, StringComparison.Ordinal) || l.Contains(email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Resend_is_uniform_cooldown_limited_and_revokes_the_previous_token()
    {
        var (id, email, first) = await RegisteredAsync();
        var existing = await ResendAsync(email);
        var unknown = await ResendAsync($"nobody-{Guid.NewGuid():N}@example.test");
        var malformed = await ResendAsync("not an address");
        var missing = await Client.PostAsJsonAsync("/api/auth/resend-confirmation", new { });
        Assert.All(new[] { existing, unknown, malformed, missing }, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        Assert.Single((await Task.WhenAll(new[] { existing, unknown, malformed, missing }.Select(r => r.Content.ReadAsStringAsync()))).Distinct());

        // the register request already queued one row; the resend inside the 60 s cooldown adds none, and a second one neither
        await ResendAsync(email);
        Assert.Equal(1, await InDbAsync(db => db.EmailOutbox.CountAsync(o => o.UserId == id)));
        // after the cooldown a resend queues a row; the worker issues a NEW token and the old one stops working
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailOutbox\" SET \"CreatedAt\" = now() - interval '5 minutes' WHERE \"UserId\" = {id}"));
        await ResendAsync(email);
        Assert.Equal(2, await InDbAsync(db => db.EmailOutbox.CountAsync(o => o.UserId == id)));
        await DispatchAsync();
        var second = LastToken(email)!;
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(second)).StatusCode);
        // a confirmed account is never mailed again
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailOutbox\" SET \"CreatedAt\" = now() - interval '5 minutes' WHERE \"UserId\" = {id}"));
        var before = Mail.Sent.Count;
        await ResendAsync(email);
        await DispatchAsync();
        Assert.Equal(before, Mail.Sent.Count);
    }

    [Fact]
    public async Task Accepting_an_invitation_requires_a_confirmed_address_and_fails_with_the_uniform_answer()
    {
        var admin = await ConfirmedSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (invitedId, invitedEmail, token) = await RegisteredAsync();
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(token)).StatusCode);
        var invited = await LoginAsync(invitedEmail) with { UserId = invitedId, Email = invitedEmail };

        using var invite = OrgRequest(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin, org.Id);
        invite.Content = JsonContent.Create(new { email = invitedEmail, role = "Recruiter" });
        Assert.Equal(HttpStatusCode.Created, (await Client.SendAsync(invite)).StatusCode);
        var raw = InvitationDelivery.Messages.Last(m => m.OrganizationId == org.Id).RawToken;

        // The address stops being confirmed (for example, changed and not yet reconfirmed): the acceptance fails exactly like a bad token.
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"EmailConfirmed\" = FALSE WHERE \"Id\" = {invitedId}"));
        using var denied = AuthorizedRequest(HttpMethod.Post, "/api/invitations/accept", invited);
        denied.Content = JsonContent.Create(new { token = raw });
        var deniedResponse = await Client.SendAsync(denied);
        using var bad = AuthorizedRequest(HttpMethod.Post, "/api/invitations/accept", invited);
        bad.Content = JsonContent.Create(new { token = new string('A', 43) });
        var badResponse = await Client.SendAsync(bad);
        Assert.Equal(HttpStatusCode.NotFound, deniedResponse.StatusCode);
        Assert.Equal(await badResponse.Content.ReadAsStringAsync(), await deniedResponse.Content.ReadAsStringAsync());
        Assert.False(await InDbAsync(db => db.Memberships.IgnoreQueryFilters().AnyAsync(m => m.UserId == invitedId)));

        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"EmailConfirmed\" = TRUE WHERE \"Id\" = {invitedId}"));
        using var ok = AuthorizedRequest(HttpMethod.Post, "/api/invitations/accept", invited);
        ok.Content = JsonContent.Create(new { token = raw });
        Assert.Equal(HttpStatusCode.OK, (await Client.SendAsync(ok)).StatusCode);
    }

    [Fact]
    public async Task Links_use_the_canonical_origin_never_the_host_of_the_request()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register")
        {
            Content = JsonContent.Create(new { email = $"host-{Guid.NewGuid():N}@example.test", password = "correct horse battery staple", displayName = "Host" })
        };
        request.Headers.Host = "evil.example";
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");
        var response = await Client.SendAsync(request);
        Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.BadRequest);
        await DispatchAsync();
        foreach (var message in Mail.Sent.Where(m => m.TextBody.Contains("#token=")))
        {
            Assert.DoesNotContain("evil.example", message.TextBody);
            Assert.Contains($"{Origin}/confirm-email#token=", message.TextBody);
        }
    }

    [Fact]
    public async Task Unconfirmed_accounts_that_never_became_anything_are_purged_but_ones_with_data_are_kept()
    {
        var (idOld, _) = await RegisterAsync();
        var (idMember, memberEmail) = await RegisterAsync();
        var admin = await ConfirmedSessionAsync();
        var org = await CreateOrgAsync(admin);
        await InDbAsync(async db =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"AspNetUsers\" SET \"CreatedAt\" = now() - interval '8 days' WHERE \"Id\" IN ({idOld}, {idMember})");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"Memberships\" (\"Id\", \"UserId\", \"OrganizationId\", \"Role\", \"CreatedAt\") VALUES (gen_random_uuid(), {idMember}, {org.Id}, 'Recruiter', now())");
        });
        await DispatchAsync();
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"EmailConfirmationTokens\" SET \"CreatedAt\" = now() - interval '40 days', \"ExpiresAt\" = now() - interval '39 days', \"RevokedAt\" = now() - interval '39 days' WHERE \"UserId\" = {idOld}"));
        using var scope = CreateScope();
        var purged = await scope.ServiceProvider.GetRequiredService<EmailConfirmationService>().PurgeAsync(CancellationToken.None);
        Assert.True(purged >= 1);
        Assert.False(await InDbAsync(db => db.Users.AnyAsync(u => u.Id == idOld)));
        Assert.True(await InDbAsync(db => db.Users.AnyAsync(u => u.Id == idMember)));
        Assert.Equal(0, await InDbAsync(db => db.EmailConfirmationTokens.CountAsync(t => t.UserId == idOld)));
    }

    [Theory]
    [InlineData(nameof(EmailConfirmationToken.TokenHash))]
    [InlineData(nameof(EmailConfirmationToken.NormalizedEmail))]
    [InlineData(nameof(EmailConfirmationToken.UserId))]
    [InlineData(nameof(EmailConfirmationToken.CreatedAt))]
    [InlineData(nameof(EmailConfirmationToken.ExpiresAt))]
    public async Task Confirmation_token_identity_fields_cannot_be_modified_through_the_change_tracker_M9_CR_O5(string property)
    {
        var (id, _, _) = await RegisteredAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var token = await db.EmailConfirmationTokens.FirstAsync(t => t.UserId == id);
            var entry = db.Entry(token).Property(property);
            entry.CurrentValue = entry.CurrentValue switch
            {
                string => new string('a', 64),
                Guid => Guid.NewGuid(),
                DateTimeOffset at => at.AddDays(1),
                _ => throw new InvalidOperationException("unexpected type")
            };
            await db.SaveChangesAsync();
            return 0;
        }));
    }

    [Fact]
    public async Task Confirmation_token_state_fields_stay_writable_and_the_token_cannot_be_deleted_through_the_tracker_M9_CR_O5()
    {
        var (id, _, _) = await RegisteredAsync();
        await InDbAsync(async db =>
        {
            var token = await db.EmailConfirmationTokens.FirstAsync(t => t.UserId == id);
            token.UsedAt = DateTimeOffset.UtcNow;
            token.RevokedAt = DateTimeOffset.UtcNow;
            return await db.SaveChangesAsync();
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            db.EmailConfirmationTokens.Remove(await db.EmailConfirmationTokens.FirstAsync(t => t.UserId == id));
            return await db.SaveChangesAsync();
        }));
    }
}

[Collection(AdversarialCollection.Name)]
public sealed class EmailRateLimitTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    protected override void ConfigureHost(IWebHostBuilder builder) => builder.UseSetting("Email:RequireConfirmation", "true");

    [Fact]
    public async Task Resend_is_limited_to_three_per_hour_per_ip_and_confirm_to_ten_per_minute()
    {
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Accepted, (await Client.PostAsJsonAsync("/api/auth/resend-confirmation", new { email = "a@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Client.PostAsJsonAsync("/api/auth/resend-confirmation", new { email = "a@example.test" })).StatusCode);

        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await Client.PostAsJsonAsync("/api/auth/confirm-email", new { token = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Client.PostAsJsonAsync("/api/auth/confirm-email", new { token = "x" })).StatusCode);
    }
}
