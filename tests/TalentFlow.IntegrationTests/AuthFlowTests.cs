using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Testcontainers.PostgreSql;

namespace TalentFlow.IntegrationTests;

public sealed class AuthFlowTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        await _database.StartAsync();
        var signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", _database.GetConnectionString());
            builder.UseSetting("Jwt:SigningKey", signingKey);
            builder.UseSetting("Jwt:Issuer", "TalentFlow.IntegrationTests");
            builder.UseSetting("Jwt:Audience", "TalentFlow.IntegrationTests");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = _database.GetConnectionString(),
                ["Jwt:SigningKey"] = signingKey,
                ["Jwt:Issuer"] = "TalentFlow.IntegrationTests",
                ["Jwt:Audience"] = "TalentFlow.IntegrationTests"
            }));
        });
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task Register_login_and_refresh_complete_happy_path()
    {
        var client = _client!;
        var email = $"candidate-{Guid.NewGuid():N}@example.test";
        var registration = await client.PostAsJsonAsync("/api/auth/register", new
        {
            email,
            password = "correct horse battery staple",
            displayName = "Test Candidate"
        });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var firstRefreshToken = loginJson.RootElement.GetProperty("tokens").GetProperty("refreshToken").GetString();
        var accessToken = loginJson.RootElement.GetProperty("tokens").GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(firstRefreshToken));
        Assert.False(string.IsNullOrWhiteSpace(accessToken));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;

        var refresh = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = firstRefreshToken });
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        using var refreshJson = JsonDocument.Parse(await refresh.Content.ReadAsStringAsync());
        var nextRefreshToken = refreshJson.RootElement.GetProperty("tokens").GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(nextRefreshToken));
        Assert.NotEqual(firstRefreshToken, nextRefreshToken);
    }
}
