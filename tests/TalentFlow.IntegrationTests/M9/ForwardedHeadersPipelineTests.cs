using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentFlow.Api;

namespace TalentFlow.IntegrationTests.M9;

public sealed class ForwardedHeadersPipelineTests
{
    [Fact]
    public async Task Direct_mode_ignores_all_forwarded_headers_including_loopback_peer()
    {
        var client = await CreateClientAsync("Direct", IPAddress.Loopback);
        using (client.Host) using (client.Client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            AddForwardedHeaders(request);
            using var response = await client.Client.SendAsync(request);
            var actual = await response.Content.ReadFromJsonAsync<RequestFacts>();

            Assert.Equal("127.0.0.1", actual!.RemoteIp);
            Assert.Equal("http", actual.Scheme);
            Assert.Equal("api.example.test", actual.Host);
        }
    }

    [Fact]
    public async Task Reverse_proxy_uses_only_trusted_for_and_proto_and_never_forwarded_host()
    {
        var client = await CreateClientAsync("ReverseProxy", IPAddress.Parse("192.0.2.12"));
        using (client.Host) using (client.Client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            AddForwardedHeaders(request);
            var response = await client.Client.SendAsync(request);
            var actual = await response.Content.ReadFromJsonAsync<RequestFacts>();

            Assert.Equal("203.0.113.77", actual!.RemoteIp);
            Assert.Equal("https", actual.Scheme);
            Assert.Equal("api.example.test", actual.Host);
        }
    }

    [Fact]
    public async Task Untrusted_peer_cannot_spoof_ip_scheme_or_host_even_when_reverse_proxy_is_configured()
    {
        var client = await CreateClientAsync("ReverseProxy", IPAddress.Parse("192.0.2.44"));
        using (client.Host) using (client.Client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            AddForwardedHeaders(request);
            var response = await client.Client.SendAsync(request);
            var actual = await response.Content.ReadFromJsonAsync<RequestFacts>();

            Assert.Equal("192.0.2.44", actual!.RemoteIp);
            Assert.Equal("http", actual.Scheme);
            Assert.Equal("api.example.test", actual.Host);
        }
    }

    private static async Task<(IHost Host, HttpClient Client)> CreateClientAsync(string mode, IPAddress peer)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=db.example.test;Database=talentflow;Username=app;Password=not-real",
            ["Jwt:SigningKey"] = "A91!mZ7_qL4xP3vT8nK2cR5yW6dH0sB9fQ1eU3gX7jC8",
            ["Jwt:Issuer"] = "TalentFlow.Tests",
            ["Jwt:Audience"] = "TalentFlow.Tests",
            ["AllowedHosts"] = "api.example.test",
            ["Storage:Root"] = Path.Combine(Path.GetTempPath(), "talentflow-forwarded-test"),
            ["Proxy:Mode"] = mode,
            ["Proxy:ForwardLimit"] = "1"
        };
        if (mode == "ReverseProxy") values["Proxy:KnownProxies:0"] = "192.0.2.12";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var environment = new TestHostEnvironment();
        var settings = StartupConfiguration.Validate(config, environment);
        var host = await new HostBuilder().ConfigureWebHost(webHost => webHost.UseTestServer()
            .ConfigureServices(services => services.Configure<ForwardedHeadersOptions>(options =>
                StartupConfiguration.ConfigureForwardedHeaders(options, settings)))
            .Configure(app =>
            {
                app.Use(async (context, next) =>
                {
                    context.Connection.RemoteIpAddress = peer;
                    await next();
                });
                app.UseForwardedHeaders();
                app.Run(async context =>
                {
                    await context.Response.WriteAsJsonAsync(new RequestFacts(
                        context.Connection.RemoteIpAddress?.ToString() ?? "null", context.Request.Scheme, context.Request.Host.Value ?? string.Empty));
                });
            })).StartAsync();
        return (host, host.GetTestClient());
    }

    private static void AddForwardedHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.77");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example.test");
        request.Headers.Host = "api.example.test";
    }

    private sealed record RequestFacts(string RemoteIp, string Scheme, string Host);

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "TalentFlow.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
