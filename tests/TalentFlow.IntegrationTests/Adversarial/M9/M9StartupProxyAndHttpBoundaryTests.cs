using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentFlow.Api;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Scanning;
using TalentFlow.Infrastructure.Storage;
using TalentFlow.IntegrationTests.Adversarial.M8Round2;

namespace TalentFlow.IntegrationTests.Adversarial.M9;

/// <summary>
/// Independent adversarial tests for M9 Wave 1: ForwardedHeaders/KnownProxies spoofing and symmetry,
/// Staging/Production startup fail-closed matrix, CORS, security headers across status codes,
/// Swagger disabled in Production/Staging, fallback auth policy (M3 rule), and ProblemDetails hardening.
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class M9StartupProxyAndHttpBoundaryTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    private static readonly string StrongProdSigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    private sealed class StubHostEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "TalentFlow.Adversarial.M9";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record ProbeFacts(string RemoteIp, string Scheme, string Host, bool IsHttps);

    private Dictionary<string, string?> ValidProdSettings(string storageRoot, string proxyMode = "Direct") => new()
    {
        ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
        ["Jwt:SigningKey"] = StrongProdSigningKey,
        ["Jwt:Issuer"] = "https://auth.talentflow.test",
        ["Jwt:Audience"] = "https://api.talentflow.test",
        ["AllowedHosts"] = "localhost;api.talentflow.test",
        ["Storage:Root"] = storageRoot,
        ["Storage:Encryption:KeyId"] = "m9adv-k1",
        ["Storage:Encryption:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        ["Scanner:Mode"] = "ClamAv",
        ["Scanner:ClamAv:Host"] = "127.0.0.1",
        ["Scanner:ClamAv:Port"] = "3310",
        ["Proxy:Mode"] = proxyMode,
        ["Cors:AllowedOrigins:0"] = "https://app.talentflow.test",
        // M9 Onda 2: Staging/Production refuse to start without a real e-mail provider (placeholder values, never contacted here).
        ["Email:Provider"] = "Smtp", ["Email:Smtp:Host"] = "smtp.example.test", ["Email:Smtp:Port"] = "587",
        ["Email:Smtp:Username"] = "svc-test", ["Email:Smtp:Password"] = "placeholder-not-a-secret",
        ["Email:From"] = "no-reply@example.test", ["Email:PublicBaseUrl"] = "https://app.example.test",
        ["Invitations:Enabled"] = "false"
    };

    private async Task EnsureSchemaMigratedAsync()
    {
        var opts = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(Postgres.ConnectionString).Options;
        await using var db = new ApplicationDbContext(opts, new CurrentTenant());
        await db.Database.MigrateAsync();
    }

    // ==================== 1. ForwardedHeaders / KnownProxies / Spoofing ====================

    [Fact]
    public void ForwardedHeaders_clears_framework_loopback_defaults_and_never_enables_XForwardedHost()
    {
        var valuesDirect = ValidProdSettings(Path.Combine(Path.GetTempPath(), "tf-m9-fh-d"), "Direct");
        var directSettings = StartupConfiguration.Validate(new ConfigurationBuilder().AddInMemoryCollection(valuesDirect).Build(), new StubHostEnvironment("Production"));
        var directOpts = new ForwardedHeadersOptions();
        // Framework seeds loopback by default before ConfigureForwardedHeaders runs
        Assert.NotEmpty(directOpts.KnownProxies);

        StartupConfiguration.ConfigureForwardedHeaders(directOpts, directSettings);
        Assert.Empty(directOpts.KnownProxies);
        Assert.Empty(directOpts.KnownIPNetworks);
        Assert.Equal(ForwardedHeaders.None, directOpts.ForwardedHeaders);

        var valuesProxy = ValidProdSettings(Path.Combine(Path.GetTempPath(), "tf-m9-fh-p"), "ReverseProxy");
        valuesProxy["Proxy:KnownProxies:0"] = "192.0.2.10";
        valuesProxy["Proxy:KnownNetworks:0"] = "198.51.100.0/24";
        valuesProxy["Proxy:ForwardLimit"] = "1";
        var proxySettings = StartupConfiguration.Validate(new ConfigurationBuilder().AddInMemoryCollection(valuesProxy).Build(), new StubHostEnvironment("Production"));
        var proxyOpts = new ForwardedHeadersOptions();
        StartupConfiguration.ConfigureForwardedHeaders(proxyOpts, proxySettings);

        Assert.DoesNotContain(IPAddress.Loopback, proxyOpts.KnownProxies);
        Assert.DoesNotContain(IPAddress.IPv6Loopback, proxyOpts.KnownProxies);
        Assert.Equal([IPAddress.Parse("192.0.2.10")], proxyOpts.KnownProxies);
        Assert.Single(proxyOpts.KnownIPNetworks);
        Assert.False(proxyOpts.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedHost));
        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, proxyOpts.ForwardedHeaders);
    }

    [Fact]
    public async Task Untrusted_peer_including_loopback_cannot_spoof_IP_scheme_or_host_while_trusted_proxy_and_CIDR_work()
    {
        var values = ValidProdSettings(Path.Combine(Path.GetTempPath(), "tf-m9-fh-cidr"), "ReverseProxy");
        values["Proxy:KnownProxies:0"] = "192.0.2.10";
        values["Proxy:KnownNetworks:0"] = "198.51.100.0/24";
        values["Proxy:ForwardLimit"] = "1";
        var settings = StartupConfiguration.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new StubHostEnvironment("Production"));

        async Task<ProbeFacts> SendThroughPipelineAsync(IPAddress peer, string? xff, string? xfp, string? xfh)
        {
            using var host = await new HostBuilder().ConfigureWebHost(wh => wh.UseTestServer()
                .ConfigureServices(s => s.Configure<ForwardedHeadersOptions>(o => StartupConfiguration.ConfigureForwardedHeaders(o, settings)))
                .Configure(app =>
                {
                    app.Use(async (ctx, next) => { ctx.Connection.RemoteIpAddress = peer; await next(); });
                    app.UseForwardedHeaders();
                    app.Run(ctx => ctx.Response.WriteAsJsonAsync(new ProbeFacts(
                        ctx.Connection.RemoteIpAddress?.ToString() ?? "null",
                        ctx.Request.Scheme,
                        ctx.Request.Host.Value ?? string.Empty,
                        ctx.Request.IsHttps)));
                })).StartAsync();
            using var client = host.GetTestClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, "/");
            req.Headers.Host = "api.talentflow.test";
            if (xff is not null) req.Headers.TryAddWithoutValidation("X-Forwarded-For", xff);
            if (xfp is not null) req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", xfp);
            if (xfh is not null) req.Headers.TryAddWithoutValidation("X-Forwarded-Host", xfh);
            using var res = await client.SendAsync(req);
            return (await res.Content.ReadFromJsonAsync<ProbeFacts>())!;
        }

        // Loopback IPv4 & IPv6 are NOT in KnownProxies -> must NOT be trusted!
        var loop4 = await SendThroughPipelineAsync(IPAddress.Loopback, "203.0.113.9", "https", "evil.test");
        Assert.Equal("127.0.0.1", loop4.RemoteIp);
        Assert.Equal("http", loop4.Scheme);
        Assert.False(loop4.IsHttps);
        Assert.Equal("api.talentflow.test", loop4.Host);

        var loop6 = await SendThroughPipelineAsync(IPAddress.IPv6Loopback, "203.0.113.9", "https", "evil.test");
        Assert.Equal("::1", loop6.RemoteIp);
        Assert.Equal("http", loop6.Scheme);
        Assert.Equal("api.talentflow.test", loop6.Host);

        // Untrusted external peer cannot spoof
        var rogue = await SendThroughPipelineAsync(IPAddress.Parse("192.0.2.99"), "203.0.113.9", "https", "evil.test");
        Assert.Equal("192.0.2.99", rogue.RemoteIp);
        Assert.Equal("http", rogue.Scheme);
        Assert.Equal("api.talentflow.test", rogue.Host);

        // Trusted KnownProxy applies XFF + XFP, still ignores X-Forwarded-Host
        var trustedProxy = await SendThroughPipelineAsync(IPAddress.Parse("192.0.2.10"), "203.0.113.55", "https", "evil.test");
        Assert.Equal("203.0.113.55", trustedProxy.RemoteIp);
        Assert.Equal("https", trustedProxy.Scheme);
        Assert.True(trustedProxy.IsHttps);
        Assert.Equal("api.talentflow.test", trustedProxy.Host);

        // Trusted KnownNetwork CIDR member also applies XFF + XFP, still ignores X-Forwarded-Host
        var trustedCidr = await SendThroughPipelineAsync(IPAddress.Parse("198.51.100.42"), "203.0.113.77", "https", "evil.test");
        Assert.Equal("203.0.113.77", trustedCidr.RemoteIp);
        Assert.Equal("https", trustedCidr.Scheme);
        Assert.Equal("api.talentflow.test", trustedCidr.Host);
    }

    [Fact]
    [Trait("finding", "M9-ADV-001")]
    public async Task ReverseProxy_client_spoofed_XFF_with_single_proxy_XFP_must_not_abort_and_collapse_all_users_to_proxy_IP()
    {
        // StartupConfiguration.cs:111 sets options.RequireHeaderSymmetry = true.
        // Behind any real reverse proxy (Nginx/ALB/Cloudflare), an attacker sending "X-Forwarded-For: 1.2.3.4"
        // causes the proxy to append the real client IP -> "X-Forwarded-For: 1.2.3.4, 203.0.113.55" (2 entries),
        // while overwriting "X-Forwarded-Proto: https" (1 entry).
        // With RequireHeaderSymmetry = true, ForwardedHeadersMiddleware drops BOTH headers (2 != 1):
        // RemoteIpAddress stays the proxy IP (cross-user rate-limit DoS!) and Request.IsHttps stays false (HSTS dropped!).
        var values = ValidProdSettings(Path.Combine(Path.GetTempPath(), "tf-m9-sym"), "ReverseProxy");
        values["Proxy:KnownProxies:0"] = "192.0.2.10";
        values["Proxy:ForwardLimit"] = "1";
        var settings = StartupConfiguration.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new StubHostEnvironment("Production"));

        using var host = await new HostBuilder().ConfigureWebHost(wh => wh.UseTestServer()
            .ConfigureServices(s => s.Configure<ForwardedHeadersOptions>(o => StartupConfiguration.ConfigureForwardedHeaders(o, settings)))
            .Configure(app =>
            {
                app.Use(async (ctx, next) => { ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10"); await next(); });
                app.UseForwardedHeaders();
                app.Run(ctx => ctx.Response.WriteAsJsonAsync(new ProbeFacts(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "null",
                    ctx.Request.Scheme,
                    ctx.Request.Host.Value ?? string.Empty,
                    ctx.Request.IsHttps)));
            })).StartAsync();

        using var client = host.GetTestClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/");
        req.Headers.Host = "api.talentflow.test";
        // Attacker sent forged 1.2.3.4; trusted proxy appended real client 203.0.113.55 and set X-Forwarded-Proto: https
        req.Headers.TryAddWithoutValidation("X-Forwarded-For", "1.2.3.4, 203.0.113.55");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        using var res = await client.SendAsync(req);
        var facts = (await res.Content.ReadFromJsonAsync<ProbeFacts>())!;

        // ForwardLimit=1 MUST extract the rightmost real client IP (203.0.113.55, ignoring spoofed 1.2.3.4) and preserve https
        Assert.Equal("203.0.113.55", facts.RemoteIp);
        Assert.Equal("https", facts.Scheme);
        Assert.True(facts.IsHttps);
    }

    // ==================== 2. Startup Fail-Closed Matrix (Staging & Production) ====================

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public void Startup_fails_closed_for_every_missing_weak_or_invalid_setting_in_Staging_and_Production(string envName)
    {
        var validRoot = Path.Combine(Path.GetTempPath(), "tf-m9-startup-" + Guid.NewGuid().ToString("N"));
        var env = new StubHostEnvironment(envName);

        void AssertStartupFails(Action<Dictionary<string, string?>> mutate)
        {
            var cfg = ValidProdSettings(validRoot);
            mutate(cfg);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(cfg).Build();
            Assert.Throws<InvalidOperationException>(() =>
            {
                StartupConfiguration.Validate(configuration, env);
                StorageEncryptionOptions.Load(configuration, env);
                TalentFlow.Infrastructure.Email.EmailSettings.Validate(configuration, env);
                var services = new ServiceCollection();
                services.AddMalwareScanning(configuration, env);
            });
        }

        // Required settings missing
        foreach (var key in new[]
        {
            "ConnectionStrings:DefaultConnection", "Jwt:SigningKey", "Jwt:Issuer", "Jwt:Audience",
            "AllowedHosts", "Storage:Root", "Proxy:Mode", "Storage:Encryption:KeyId", "Storage:Encryption:Key", "Scanner:Mode",
            "Email:Provider", "Email:Smtp:Host", "Email:From", "Email:PublicBaseUrl"
        })
        {
            AssertStartupFails(d => d.Remove(key));
        }

        // AllowedHosts wildcards / malformed
        foreach (var badHost in new[] { "*", "*.talentflow.test", "api.talentflow.test;*", "api.talentflow.test;", ";api.talentflow.test", "   " })
            AssertStartupFails(d => d["AllowedHosts"] = badHost);

        // Jwt:SigningKey short / low entropy / placeholders
        foreach (var badJwt in new[]
        {
            "too-short-key",
            new string('A', 40),
            "123456789123456789123456789123456789",
            "change-me-with-extra-entropy-987654321",
            "development-key-with-extra-entropy-987",
            "adversarial-integration-test-signing-key-7731"
        })
            AssertStartupFails(d => d["Jwt:SigningKey"] = badJwt);

        // Storage:Root inside wwwroot
        AssertStartupFails(d => d["Storage:Root"] = Path.Combine(Path.GetTempPath(), "app", "wwwroot", "resumes"));

        // AES-GCM keys invalid
        AssertStartupFails(d => d["Storage:Encryption:Key"] = Convert.ToBase64String(new byte[16]));
        AssertStartupFails(d => d["Storage:Encryption:Key"] = Convert.ToBase64String(new byte[32])); // all zeros
        AssertStartupFails(d => d["Storage:Encryption:Key"] = "not-base64!!!");
        AssertStartupFails(d => d["Storage:Encryption:KeyId"] = "bad/key");
        AssertStartupFails(d => d["Storage:Encryption:PreviousKeys:m9adv-k1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))); // duplicate current KeyId

        // Scanner invalid / Skipped forbidden
        AssertStartupFails(d => d["Scanner:Mode"] = "Skipped");
        AssertStartupFails(d => d.Remove("Scanner:ClamAv:Host"));
        AssertStartupFails(d => d["Scanner:ClamAv:Port"] = "0");
        AssertStartupFails(d => d["Scanner:ClamAv:Port"] = "70000");

        // Proxy misconfigurations
        AssertStartupFails(d => d["Proxy:Mode"] = "InvalidMode");
        AssertStartupFails(d => d["Proxy:Mode"] = "ReverseProxy"); // no KnownProxies/KnownNetworks
        AssertStartupFails(d => { d["Proxy:Mode"] = "ReverseProxy"; d["Proxy:KnownProxies:0"] = "0.0.0.0"; });
        AssertStartupFails(d => { d["Proxy:Mode"] = "ReverseProxy"; d["Proxy:KnownProxies:0"] = "::"; });
        AssertStartupFails(d => { d["Proxy:Mode"] = "ReverseProxy"; d["Proxy:KnownProxies:0"] = "192.0.2.1"; d["Proxy:KnownProxies:1"] = "192.0.2.1"; });
        AssertStartupFails(d => { d["Proxy:Mode"] = "ReverseProxy"; d["Proxy:KnownNetworks:0"] = "0.0.0.0/0"; });
        AssertStartupFails(d => { d["Proxy:Mode"] = "ReverseProxy"; d["Proxy:KnownNetworks:0"] = "::/0"; });
        AssertStartupFails(d => { d["Proxy:Mode"] = "Direct"; d["Proxy:KnownProxies:0"] = "192.0.2.1"; });
        AssertStartupFails(d => d["Proxy:ForwardLimit"] = "0");
        AssertStartupFails(d => d["Proxy:ForwardLimit"] = "6");
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://*.talentflow.test")]
    [InlineData("null")]
    [InlineData("https://app.talentflow.test/path")]
    [InlineData("https://app.talentflow.test?x=1")]
    [InlineData("https://user:pass@app.talentflow.test")]
    [InlineData("javascript://app.talentflow.test")]
    public void Startup_rejects_invalid_CORS_origins_in_Production(string badOrigin)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-m9-cors-bad-" + Guid.NewGuid().ToString("N"));
        var cfg = ValidProdSettings(root);
        cfg["Cors:AllowedOrigins:0"] = badOrigin;

        var ex = Assert.ThrowsAny<Exception>(() =>
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Production");
                foreach (var kv in cfg) b.UseSetting(kv.Key, kv.Value);
                b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(cfg));
                b.ConfigureTestServices(s => s.RemoveAll<IHostedService>());
            });
            _ = factory.CreateClient();
        });
        Assert.IsType<InvalidOperationException>(ex);
    }

    // ==================== 3. HTTP Boundary: CORS, Headers, Swagger, 429, ProblemDetails, Fallback Auth ====================

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task Production_and_Staging_enforce_CORS_headers_Swagger_off_429_and_ProblemDetails_without_traceId_or_exception(string envName)
    {
        await EnsureSchemaMigratedAsync();
        var root = Path.Combine(Path.GetTempPath(), "tf-m9-boundary-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cfg = ValidProdSettings(root);
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment(envName);
                foreach (var kv in cfg) b.UseSetting(kv.Key, kv.Value);
                b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(cfg));
                b.ConfigureTestServices(s => s.RemoveAll<IHostedService>());
            });

            using var httpsClient = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            using var httpClient = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost") });

            static void AssertCoreHeaders(HttpResponseMessage res, bool expectHsts)
            {
                Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
                Assert.Equal("default-src 'none'; frame-ancestors 'none'", res.Headers.GetValues("Content-Security-Policy").Single());
                if (expectHsts)
                    Assert.Contains("max-age=31536000", res.Headers.GetValues("Strict-Transport-Security").Single());
                else
                    Assert.False(res.Headers.Contains("Strict-Transport-Security"));
            }

            static async Task AssertCleanProblemAsync(HttpResponseMessage res, HttpStatusCode expected)
            {
                Assert.Equal(expected, res.StatusCode);
                Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
                var body = await res.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                Assert.Equal((int)expected, doc.RootElement.GetProperty("status").GetInt32());
                Assert.False(doc.RootElement.TryGetProperty("exception", out _));
                Assert.False(doc.RootElement.TryGetProperty("traceId", out _));
                Assert.DoesNotContain("System.", body);
                Assert.DoesNotContain("Npgsql", body);
            }

            // 1. 200 OK over HTTPS vs HTTP (HSTS only on HTTPS!)
            using (var okHttps = await httpsClient.GetAsync("/api/jobs"))
            {
                Assert.Equal(HttpStatusCode.OK, okHttps.StatusCode);
                AssertCoreHeaders(okHttps, expectHsts: true);
            }
            using (var okHttp = await httpClient.GetAsync("/api/jobs"))
            {
                Assert.Equal(HttpStatusCode.OK, okHttp.StatusCode);
                AssertCoreHeaders(okHttp, expectHsts: false);
            }

            // 2. Swagger/OpenAPI MUST be disabled (not 200)
            using (var swagger = await httpsClient.GetAsync("/openapi/v1.json"))
            {
                Assert.NotEqual(HttpStatusCode.OK, swagger.StatusCode);
                AssertCoreHeaders(swagger, expectHsts: true);
            }

            // 3. CORS: approved origin (GET + OPTIONS preflight, NO credentials!), unknown origin, and Origin: null
            using (var preflightOk = new HttpRequestMessage(HttpMethod.Options, "/api/jobs"))
            {
                preflightOk.Headers.TryAddWithoutValidation("Origin", "https://app.talentflow.test");
                preflightOk.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
                using var res = await httpsClient.SendAsync(preflightOk);
                Assert.Equal("https://app.talentflow.test", res.Headers.GetValues("Access-Control-Allow-Origin").Single());
                Assert.False(res.Headers.Contains("Access-Control-Allow-Credentials"));
            }
            foreach (var badOrigin in new[] { "https://evil.talentflow.test", "null" })
            {
                using var reqGet = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
                reqGet.Headers.TryAddWithoutValidation("Origin", badOrigin);
                using var resGet = await httpsClient.SendAsync(reqGet);
                Assert.False(resGet.Headers.Contains("Access-Control-Allow-Origin"));

                using var reqOpt = new HttpRequestMessage(HttpMethod.Options, "/api/jobs");
                reqOpt.Headers.TryAddWithoutValidation("Origin", badOrigin);
                reqOpt.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
                using var resOpt = await httpsClient.SendAsync(reqOpt);
                Assert.False(resOpt.Headers.Contains("Access-Control-Allow-Origin"));
            }

            // 4. 400 Bad Request ProblemDetails + headers + no-store
            using (var badReq = await httpsClient.GetAsync("/api/jobs?page=0"))
            {
                await AssertCleanProblemAsync(badReq, HttpStatusCode.BadRequest);
                AssertCoreHeaders(badReq, expectHsts: true);
                AssertNoStore(badReq);
            }

            // 5. 401 Unauthorized on protected route + headers + no-store
            using (var unauth = await httpsClient.GetAsync("/api/auth/me"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
                AssertCoreHeaders(unauth, expectHsts: true);
                AssertNoStore(unauth);
            }

            // 6. 429 Too Many Requests on auth-login (10/min/IP) -> 11th returns 429 ProblemDetails + Retry-After + headers + no-store
            HttpResponseMessage? hit429 = null;
            for (var i = 0; i < 12; i++)
            {
                var r = await httpsClient.PostAsJsonAsync("/api/auth/login", new { email = "nobody@example.test", password = "wrong password 12345" });
                if (r.StatusCode == HttpStatusCode.TooManyRequests) { hit429 = r; break; }
                r.Dispose();
            }
            Assert.NotNull(hit429);
            using (hit429)
            {
                await AssertCleanProblemAsync(hit429!, HttpStatusCode.TooManyRequests);
                AssertCoreHeaders(hit429!, expectHsts: true);
                AssertNoStore(hit429!);
                Assert.True(hit429!.Headers.Contains("Retry-After"));
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("finding", "M9-ADV-002")]
    public async Task Anonymous_unmatched_routes_and_unsupported_methods_must_return_401_fallback_auth_not_404_or_405_before_authorization()
    {
        // Program.cs:290-308 runs BEFORE app.UseAuthorization() (line 309) and short-circuits:
        // - POST /api/jobs -> 405 Method Not Allowed (instead of 401 fallback auth, violating M3 rule in docs/SECURITY.md:62)
        // - Unmatched routes outside /api/jobs (e.g. /api/candidates/me/nonexistent, /api/organizations/not-a-guid/jobs) -> 404 Not Found
        //   (instead of 401 fallback auth, creating an unthrottled anonymous route/constraint enumeration oracle vs 401 on valid routes!).
        foreach (var path in new[]
        {
            "/api/candidates/me/nonexistent-route",
            "/api/organizations/not-a-guid/jobs",
            "/route-does-not-exist"
        })
        {
            using var res = await Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        using (var postJobs = await Client.PostAsJsonAsync("/api/jobs", new { title = "probe" }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, postJobs.StatusCode);
            AssertNoStore(postJobs);
        }
    }

    [Fact]
    public async Task Authenticated_caller_gets_404_and_405_ProblemDetails_with_security_headers()
    {
        var user = await CreateSessionAsync();

        using var missing = await SendAsync(HttpMethod.Get, "/api/candidates/me/nonexistent-route", user);
        AssertProblemJson(missing, HttpStatusCode.NotFound);
        Assert.Equal("nosniff", missing.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", missing.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", missing.Headers.GetValues("Content-Security-Policy").Single());

        using var wrongMethod = await SendAsync(HttpMethod.Post, "/api/jobs", user, new { title = "wrong" });
        AssertProblemJson(wrongMethod, HttpStatusCode.MethodNotAllowed);
        Assert.Equal("nosniff", wrongMethod.Headers.GetValues("X-Content-Type-Options").Single());
    }
}
