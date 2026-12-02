using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Notifications;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdversarialCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "M1 adversarial PostgreSQL";
}

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public string ConnectionString => _database.GetConnectionString();
    public Task InitializeAsync() => _database.StartAsync();
    public Task DisposeAsync() => _database.DisposeAsync().AsTask();
}

public abstract class AdversarialTestBase : IAsyncLifetime
{
    private static readonly string SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    private WebApplicationFactory<Program>? _factory;
    protected HttpClient Client { get; private set; } = null!;
    protected readonly PostgresFixture Postgres;

    protected AdversarialTestBase(PostgresFixture postgres) => Postgres = postgres;

    /// <summary>Extension point for tests that need extra host configuration (logging, settings).</summary>
    protected virtual void ConfigureHost(IWebHostBuilder builder) { }

    public Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            ConfigureHost(builder);
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", SigningKey);
            builder.UseSetting("Jwt:Issuer", "TalentFlow.AdversarialTests");
            builder.UseSetting("Jwt:Audience", "TalentFlow.AdversarialTests");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = SigningKey,
                ["Jwt:Issuer"] = "TalentFlow.AdversarialTests",
                ["Jwt:Audience"] = "TalentFlow.AdversarialTests"
            }));
        });
        Client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
    }

    protected async Task<(Guid Id, string Email)> RegisterAsync(string? email = null, object? extra = null)
    {
        email ??= $"qa-{Guid.NewGuid():N}@example.test";
        var response = await Client.PostAsJsonAsync("/api/auth/register", new
        {
            email,
            password = "correct horse battery staple",
            displayName = "Adversarial QA",
            role = "PlatformAdmin",
            organizationId = Guid.NewGuid(),
            isAdmin = true,
            extra
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("id").GetGuid(), email);
    }

    protected async Task<Session> LoginAsync(string email, string password = "correct horse battery staple")
    {
        var response = await Client.PostAsJsonAsync("/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadSessionAsync(response);
    }

    protected async Task<Session> CreateSessionAsync(string? email = null)
    {
        var registration = await RegisterAsync(email);
        var session = await LoginAsync(registration.Email);
        return session with { UserId = registration.Id, Email = registration.Email };
    }

    protected async Task<Org> CreateOrgAsync(Session session, string? slug = null)
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/organizations", session);
        request.Content = JsonContent.Create(new { name = "QA organization", slug = slug ?? $"qa-{Guid.NewGuid():N}" });
        var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return new Org(json.RootElement.GetProperty("id").GetGuid(), json.RootElement.GetProperty("role").GetString()!);
    }

    /// <summary>The captured invitation tokens (the Testing delivery is an in-memory fake; the raw token never leaves it otherwise).</summary>
    protected InMemoryInvitationDelivery InvitationDelivery => _factory!.Services.GetRequiredService<InMemoryInvitationDelivery>();

    /// <summary>
    /// Makes <paramref name="email"/> a member through the real flow (M7): the admin invites a Recruiter, the invited user (already registered with the
    /// default password) accepts with the token captured by the fake delivery, and OrganizationAdmin is a PATCH of the membership afterwards.
    /// </summary>
    protected async Task<Guid> AddMemberAsync(Session admin, Guid orgId, string email, string role)
    {
        using (var request = OrgRequest(HttpMethod.Post, $"/api/organizations/{orgId}/invitations", admin, orgId))
        {
            request.Content = JsonContent.Create(new { email, role = "Recruiter" });
            var response = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
        var message = InvitationDelivery.Messages.Last(m => m.OrganizationId == orgId && string.Equals(m.Email, email, StringComparison.OrdinalIgnoreCase));
        var invitee = await LoginAsync(email);
        using (var accept = AuthorizedRequest(HttpMethod.Post, "/api/invitations/accept", invitee))
        {
            accept.Content = JsonContent.Create(new { token = message.RawToken });
            Assert.Equal(HttpStatusCode.OK, (await Client.SendAsync(accept)).StatusCode);
        }
        var membershipId = await GetMembershipIdAsync(admin, orgId, email);
        if (string.Equals(role, "OrganizationAdmin", StringComparison.OrdinalIgnoreCase))
        {
            using var promote = OrgRequest(HttpMethod.Patch, $"/api/organizations/{orgId}/members/{membershipId}", admin, orgId);
            promote.Content = JsonContent.Create(new { role = "OrganizationAdmin" });
            Assert.Equal(HttpStatusCode.OK, (await Client.SendAsync(promote)).StatusCode);
        }
        return membershipId;
    }

    protected async Task<Guid> GetMembershipIdAsync(Session admin, Guid orgId, string email)
    {
        using var request = OrgRequest(HttpMethod.Get, $"/api/organizations/{orgId}/members", admin, orgId);
        var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.EnumerateArray()
            .Single(x => string.Equals(x.GetProperty("email").GetString(), email, StringComparison.OrdinalIgnoreCase))
            .GetProperty("id").GetGuid();
    }

    protected async Task<HttpResponseMessage> OrgGetAsync(string method, Guid routeOrgId, Session caller, Guid? headerOrgId = null, Guid? membershipId = null, object? body = null)
    {
        var suffix = membershipId is null ? "" : $"/members/{membershipId}";
        using var request = OrgRequest(new HttpMethod(method), $"/api/organizations/{routeOrgId}{suffix}", caller, headerOrgId ?? routeOrgId);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await Client.SendAsync(request);
    }

    protected IServiceScope CreateScope() => _factory!.Services.CreateScope();

    protected async Task<T> InDbAsync<T>(Func<ApplicationDbContext, Task<T>> action)
    {
        using var scope = _factory!.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    protected async Task InDbAsync(Func<ApplicationDbContext, Task> action) => await InDbAsync(async db => { await action(db); return true; });

    protected HttpRequestMessage AuthorizedRequest(HttpMethod method, string uri, Session session)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return request;
    }

    protected HttpRequestMessage OrgRequest(HttpMethod method, string uri, Session session, Guid headerOrgId)
    {
        var request = AuthorizedRequest(method, uri, session);
        request.Headers.Add("X-Organization-Id", headerOrgId.ToString());
        return request;
    }

    protected static async Task<Session> ReadSessionAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tokens = json.RootElement.GetProperty("tokens");
        return new Session(tokens.GetProperty("accessToken").GetString()!, tokens.GetProperty("refreshToken").GetString()!, Guid.Empty, string.Empty);
    }

    protected static string HashRefresh(string raw) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
    protected static readonly string TestSigningKey = SigningKey;
    protected const string TestIssuer = "TalentFlow.AdversarialTests";
    protected const string TestAudience = "TalentFlow.AdversarialTests";

    protected sealed record Session(string AccessToken, string RefreshToken, Guid UserId, string Email);
    protected sealed record Org(Guid Id, string Role);
}
