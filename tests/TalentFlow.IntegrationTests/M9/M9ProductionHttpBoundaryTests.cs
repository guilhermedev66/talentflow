using System.Net;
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

            using var missing = await client.GetAsync("/route-does-not-exist");
            await AssertProblemAsync(missing, HttpStatusCode.NotFound);
            AssertSecureHeaders(missing);
            Assert.Contains("max-age=31536000", missing.Headers.GetValues("Strict-Transport-Security").Single());

            using var wrongMethod = await client.PostAsync("/api/jobs", new StringContent("{}"));
            await AssertProblemAsync(wrongMethod, HttpStatusCode.MethodNotAllowed);
            AssertSecureHeaders(wrongMethod);
            Assert.Contains("max-age=31536000", wrongMethod.Headers.GetValues("Strict-Transport-Security").Single());

            using var swagger = await client.GetAsync("/openapi/v1.json");
            await AssertProblemAsync(swagger, HttpStatusCode.NotFound);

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
        ["Invitations:Enabled"] = "false"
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
