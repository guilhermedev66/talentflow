using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TalentFlow.IntegrationTests.Adversarial;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.M9;

[Collection(AdversarialCollection.Name)]
public sealed class M9ProductionHttpBoundaryTests(PostgresFixture postgres)
{
    private static readonly string SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task Unknown_route_and_method_return_problem_details_and_secure_headers(string environmentName)
    {
        await EnsureDatabaseAsync();
        var root = Path.Combine(Path.GetTempPath(), "talentflow-m9-http-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(environmentName);
                var settings = Settings(root);
                foreach (var pair in settings) builder.UseSetting(pair.Key, pair.Value!);
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
                builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            });
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });

            // M3 binding rule: an unmatched route is decided by the fallback authorization policy, so anonymous callers get 401 (never a 404 oracle).
            using var missing = await client.GetAsync("/route-does-not-exist");
            await AssertProblemAsync(missing, HttpStatusCode.Unauthorized);
            AssertSecureHeaders(missing);
            Assert.Contains("max-age=31536000", missing.Headers.GetValues("Strict-Transport-Security").Single());

            // An authenticated caller reaches the router and gets a plain 404 Problem Details without stack or trace id.
            var accessToken = await SignInAsync(client);
            using var authenticatedRequest = new HttpRequestMessage(HttpMethod.Get, "/route-does-not-exist");
            authenticatedRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var authenticatedMissing = await client.SendAsync(authenticatedRequest);
            await AssertProblemAsync(authenticatedMissing, HttpStatusCode.NotFound);
            AssertSecureHeaders(authenticatedMissing);

            // Same rule for a wrong method: anonymous callers are stopped by the fallback policy (401); authenticated callers see the 405.
            using var anonymousWrongMethod = await client.PostAsync("/api/jobs", new StringContent("{}"));
            await AssertProblemAsync(anonymousWrongMethod, HttpStatusCode.Unauthorized);
            using var wrongMethodRequest = new HttpRequestMessage(HttpMethod.Post, "/api/jobs") { Content = new StringContent("{}") };
            wrongMethodRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var wrongMethod = await client.SendAsync(wrongMethodRequest);
            await AssertProblemAsync(wrongMethod, HttpStatusCode.MethodNotAllowed);
            AssertSecureHeaders(wrongMethod);
            Assert.Contains("max-age=31536000", wrongMethod.Headers.GetValues("Strict-Transport-Security").Single());

            // OpenAPI is not mapped outside Development: unmatched, so 401 anonymous and 404 authenticated, never the document.
            using var swagger = await client.GetAsync("/openapi/v1.json");
            await AssertProblemAsync(swagger, HttpStatusCode.Unauthorized);
            using var swaggerRequest = new HttpRequestMessage(HttpMethod.Get, "/openapi/v1.json");
            swaggerRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var swaggerAuthenticated = await client.SendAsync(swaggerRequest);
            await AssertProblemAsync(swaggerAuthenticated, HttpStatusCode.NotFound);

            using var approvedOrigin = new HttpRequestMessage(HttpMethod.Get, "/health/live");
            approvedOrigin.Headers.TryAddWithoutValidation("Origin", "https://app.example.test");
            using var approvedCors = await client.SendAsync(approvedOrigin);
            Assert.Equal("https://app.example.test", approvedCors.Headers.GetValues("Access-Control-Allow-Origin").Single());

            using var unknownOrigin = new HttpRequestMessage(HttpMethod.Get, "/health/live");
            unknownOrigin.Headers.TryAddWithoutValidation("Origin", "https://evil.example.test");
            using var rejectedCors = await client.SendAsync(unknownOrigin);
            Assert.False(rejectedCors.Headers.Contains("Access-Control-Allow-Origin"));

            using var insecureClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("http://localhost")
            });
            using var httpResponse = await insecureClient.GetAsync("/health/live");
            Assert.False(httpResponse.Headers.Contains("Strict-Transport-Security"));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    /// <summary>Production requires a confirmed address, so the throwaway account is confirmed directly in the database (the mail flow is covered elsewhere).</summary>
    private async Task<string> SignInAsync(HttpClient client)
    {
        var email = $"m9-boundary-{Guid.NewGuid():N}@example.test";
        const string password = "correct horse battery staple";
        using var registered = await client.PostAsJsonAsync("/api/auth/register", new { email, password, displayName = "M9 boundary" });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        await using (var connection = new Npgsql.NpgsqlConnection(postgres.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("UPDATE \"AspNetUsers\" SET \"EmailConfirmed\" = TRUE WHERE \"NormalizedEmail\" = @e", connection);
            command.Parameters.AddWithValue("e", email.ToUpperInvariant());
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("tokens").GetProperty("accessToken").GetString()!;
    }

    private async Task EnsureDatabaseAsync()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(postgres.ConnectionString).Options;
        await using var db = new ApplicationDbContext(options, new CurrentTenant());
        await db.Database.MigrateAsync();
    }

    private Dictionary<string, string?> Settings(string storageRoot) => new()
    {
        ["ConnectionStrings:DefaultConnection"] = postgres.ConnectionString,
        ["Jwt:SigningKey"] = SigningKey,
        ["Jwt:Issuer"] = "TalentFlow.M9.IntegrationTests",
        ["Jwt:Audience"] = "TalentFlow.M9.IntegrationTests",
        ["AllowedHosts"] = "localhost",
        ["Storage:Root"] = storageRoot,
        ["Storage:Encryption:KeyId"] = "m9test",
        ["Storage:Encryption:Key"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
        ["Scanner:Mode"] = "ClamAv",
        ["Scanner:ClamAv:Host"] = "127.0.0.1",
        ["Scanner:ClamAv:Port"] = "3310",
        ["Proxy:Mode"] = "Direct",
        ["Cors:AllowedOrigins:0"] = "https://app.example.test",
        ["Invitations:Enabled"] = "false",
        // M9 Onda 2: Staging/Production refuse to start without a real e-mail provider (placeholder values, never contacted by this test).
        ["Email:Provider"] = "Smtp",
        ["Email:Smtp:Host"] = "smtp.example.test",
        ["Email:Smtp:Port"] = "587",
        ["Email:Smtp:Username"] = "svc-test",
        ["Email:Smtp:Password"] = "placeholder-not-a-secret",
        ["Email:From"] = "no-reply@example.test",
        ["Email:PublicBaseUrl"] = "https://app.example.test"
    };

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)status, json.RootElement.GetProperty("status").GetInt32());
        Assert.False(json.RootElement.TryGetProperty("exception", out _));
        Assert.False(json.RootElement.TryGetProperty("traceId", out _));
    }

    private static void AssertSecureHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
    }
}
