using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace TalentFlow.IntegrationTests.Adversarial;

/// <summary>M1 round 2: N1 (RBAC regression) and N2 (rate limiting).</summary>
[Collection(AdversarialCollection.Name)]
public sealed class RbacAndRateLimitRound2Tests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private readonly SqlCapture _sql = new();

    protected override void ConfigureHost(IWebHostBuilder builder) => builder.ConfigureLogging(logging =>
    {
        logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Information);
        logging.AddProvider(_sql);
    });

    [Fact]
    public async Task N1_recruiter_gets_404_on_members_listing_and_admin_gets_200()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var recruiter = await RegisterAsync();
        await AddMemberAsync(admin, org.Id, recruiter.Email, "Recruiter");
        var recruiterSession = await LoginAsync(recruiter.Email) with { UserId = recruiter.Id, Email = recruiter.Email };

        using var asRecruiter = OrgRequest(HttpMethod.Get, $"/api/organizations/{org.Id}/members", recruiterSession, org.Id);
        var denied = await Client.SendAsync(asRecruiter);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var body = await denied.Content.ReadAsStringAsync();
        Assert.DoesNotContain(recruiter.Email, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(admin.Email, body, StringComparison.OrdinalIgnoreCase);

        using var asAdmin = OrgRequest(HttpMethod.Get, $"/api/organizations/{org.Id}/members", admin, org.Id);
        var allowed = await Client.SendAsync(asAdmin);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var json = JsonDocument.Parse(await allowed.Content.ReadAsStringAsync());
        Assert.Equal(2, json.RootElement.GetArrayLength());

        // A Recruiter still reads the organization itself (OrganizationMember policy), only the roster is admin-only.
        using var orgRead = OrgRequest(HttpMethod.Get, $"/api/organizations/{org.Id}", recruiterSession, org.Id);
        Assert.Equal(HttpStatusCode.OK, (await Client.SendAsync(orgRead)).StatusCode);
    }

    [Fact]
    public async Task N2a_multiple_accounts_from_one_ip_cannot_exceed_the_aggregate_me_ceiling()
    {
        // Per-user ceiling is 60/min, per-IP aggregate ceiling is 120/min. Three accounts x 50 = 150 requests,
        // each account individually below its own ceiling, so only the aggregate IP limiter can reject.
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        var ok = 0;
        var limited = 0;
        var started = DateTimeOffset.UtcNow;
        foreach (var user in users)
        {
            for (var i = 0; i < 50; i++)
            {
                using var request = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", user);
                using var response = await Client.SendAsync(request);
                if (response.StatusCode == HttpStatusCode.OK) ok++;
                else if (response.StatusCode == HttpStatusCode.TooManyRequests) limited++;
                else Assert.Fail($"Unexpected status {(int)response.StatusCode}.");
            }
        }

        // The whole loop must sit inside one fixed one-minute window for the arithmetic below to be valid.
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Run too slow for a single rate-limit window.");
        Assert.Equal(120, ok);
        Assert.Equal(30, limited);
    }

    [Fact]
    public async Task N2b_request_rejected_with_429_on_members_does_not_run_tenant_middleware_queries()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        // invitations-manage allows 20/min per user (and 60/min per IP). M7: this is the successor of the former POST /members policy.
        _sql.Clear();
        using (var first = await PostMemberAsync(admin, org.Id))
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var allowedSql = _sql.Snapshot();
        // Control: the measurement works, an admitted request does run the tenant organization/membership queries.
        Assert.Contains(allowedSql, c => c.Contains("\"Organizations\"", StringComparison.Ordinal));
        Assert.Contains(allowedSql, c => c.Contains("\"Memberships\"", StringComparison.Ordinal));

        for (var i = 1; i < 20; i++)
        {
            using var response = await PostMemberAsync(admin, org.Id);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        _sql.Clear();
        using var limited = await PostMemberAsync(admin, org.Id);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var limitedSql = _sql.Snapshot();
        Assert.DoesNotContain(limitedSql, c => c.Contains("\"Organizations\"", StringComparison.Ordinal));
        Assert.DoesNotContain(limitedSql, c => c.Contains("\"Memberships\"", StringComparison.Ordinal));
        // Token validation (AspNetUsers + RefreshTokens) legitimately runs before the limiter; nothing else should.
        Assert.All(limitedSql, c => Assert.True(
            c.Contains("\"AspNetUsers\"", StringComparison.Ordinal) || c.Contains("\"RefreshTokens\"", StringComparison.Ordinal),
            $"Unexpected query on a 429 request: {c}"));
    }

    private async Task<HttpResponseMessage> PostMemberAsync(Session admin, Guid orgId)
    {
        using var request = OrgRequest(HttpMethod.Post, $"/api/organizations/{orgId}/invitations", admin, orgId);
        request.Content = JsonContent.Create(new { email = $"missing-{Guid.NewGuid():N}@example.test", role = "Recruiter" });
        return await Client.SendAsync(request);
    }

    private sealed class SqlCapture : ILoggerProvider
    {
        private readonly object _gate = new();
        private readonly List<string> _commands = [];

        public void Clear() { lock (_gate) _commands.Clear(); }
        public List<string> Snapshot() { lock (_gate) return [.. _commands]; }
        public ILogger CreateLogger(string categoryName) =>
            categoryName == "Microsoft.EntityFrameworkCore.Database.Command" ? new Recorder(this) : NullLogger.Instance;
        public void Dispose() { }

        private sealed class Recorder(SqlCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception);
                lock (owner._gate) owner._commands.Add(text);
            }
        }

        private sealed class NullLogger : ILogger
        {
            public static readonly NullLogger Instance = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => false;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        }
    }
}
