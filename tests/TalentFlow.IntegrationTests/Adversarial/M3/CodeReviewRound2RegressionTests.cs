using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

[Collection(AdversarialCollection.Name)]
public sealed class CodeReviewRound2RegressionTests(PostgresFixture postgres) : JobAdversarialTestBase(postgres)
{
    [Fact]
    [Trait("finding", "M3-CR-I1")]
    public async Task I1_public_jobs_preserves_cors_vary_origin_alongside_vary_authorization_on_anonymous_200()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (pubId, _, _) = await CreatePublishedJobAsync(admin, org.Id);

        const string originA = "https://portal-a.example";
        const string originB = "https://portal-b.example";

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.UseSetting("Cors:AllowedOrigins:0", originA);
            builder.UseSetting("Cors:AllowedOrigins:1", originB);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience,
                ["Cors:AllowedOrigins:0"] = originA,
                ["Cors:AllowedOrigins:1"] = originB
            }));
        });
        using var client = factory.CreateClient();

        foreach (var path in new[] { "/api/jobs", $"/api/jobs/{pubId}" })
        {
            foreach (var origin in new[] { originA, originB })
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Add("Origin", origin);
                using var res = await client.SendAsync(req);

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                AssertPublicCache30(res);
                Assert.True(res.Headers.TryGetValues("Access-Control-Allow-Origin", out var acao));
                Assert.Equal(origin, Assert.Single(acao));

                var varyTokens = res.Headers.Vary
                    .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                Assert.Contains("Origin", varyTokens);
                Assert.Contains("Authorization", varyTokens);
            }
        }
    }

    [Fact]
    [Trait("finding", "M3-CR-I2")]
    public async Task I2_malformed_job_id_is_rate_limited_and_unknown_methods_return_401_not_404()
    {
        var started = DateTimeOffset.UtcNow;
        var notFound = 0;
        var limited = 0;

        for (var i = 0; i < 125; i++)
        {
            using var res = await Client.GetAsync("/api/jobs/not-a-guid");
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                AssertProblemJson(res, HttpStatusCode.NotFound, requireNoStore: true);
                notFound++;
            }
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests, requireNoStore: true);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Window exceeded.");
        Assert.Equal(120, notFound);
        Assert.Equal(5, limited);

        // Anonymous non-GET or unknown sub-routes under /api/jobs must fall under the authenticated fallback policy (401, not 404).
        using (var postAnything = await Client.PostAsJsonAsync("/api/jobs/anything", new { }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, postAnything.StatusCode);
            AssertNoStore(postAnything);
        }
        using (var postSub = await Client.PostAsJsonAsync("/api/jobs/not-a-guid/apply", new { }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, postSub.StatusCode);
            AssertNoStore(postSub);
        }
    }

    [Fact]
    [Trait("finding", "M3-CR-I3")]
    public async Task I3_frozen_time_provider_still_advances_etag_on_requirement_mutations_and_rejects_stale_if_match()
    {
        var frozen = new FrozenTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(frozen);
            });
        });
        using var client = factory.CreateClient();

        // Register, login, create org and create job all at the exact same frozen timestamp.
        var email = $"frozen-{Guid.NewGuid():N}@example.test";
        var reg = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "correct horse battery staple", displayName = "Frozen QA" });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = await ReadSessionAsync(login);

        Guid orgId;
        using (var orgReq = new HttpRequestMessage(HttpMethod.Post, "/api/organizations"))
        {
            orgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            orgReq.Content = JsonContent.Create(new { name = "Frozen Org", slug = $"frozen-{Guid.NewGuid():N}"[..24] });
            using var orgRes = await client.SendAsync(orgReq);
            Assert.Equal(HttpStatusCode.Created, orgRes.StatusCode);
            orgId = JsonDocument.Parse(await orgRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        Guid jobId;
        string etagV1;
        using (var createReq = new HttpRequestMessage(HttpMethod.Post, $"/api/organizations/{orgId}/jobs"))
        {
            createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            createReq.Headers.Add("X-Organization-Id", orgId.ToString());
            createReq.Content = JsonContent.Create(ValidJobBody("Frozen Clock Job"));
            using var createRes = await client.SendAsync(createReq);
            Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
            etagV1 = createRes.Headers.ETag!.Tag;
            jobId = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        // POST requirement with If-Match v1 at the exact same frozen tick -> must return a strictly different ETag v2!
        string etagV2;
        using (var reqMsg = new HttpRequestMessage(HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/requirements"))
        {
            reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            reqMsg.Headers.Add("X-Organization-Id", orgId.ToString());
            reqMsg.Headers.TryAddWithoutValidation("If-Match", etagV1);
            reqMsg.Content = JsonContent.Create(ValidRequirementBody(text: "PostgreSQL"));
            using var reqRes = await client.SendAsync(reqMsg);
            Assert.Equal(HttpStatusCode.Created, reqRes.StatusCode);
            etagV2 = reqRes.Headers.ETag!.Tag;
        }
        Assert.NotEqual(etagV1, etagV2);

        // Stale If-Match v1 on POST /publish must fail with 412 Precondition Failed!
        using (var stalePub = new HttpRequestMessage(HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/publish"))
        {
            stalePub.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            stalePub.Headers.Add("X-Organization-Id", orgId.ToString());
            stalePub.Headers.TryAddWithoutValidation("If-Match", etagV1);
            using var staleRes = await client.SendAsync(stalePub);
            AssertProblemJson(staleRes, HttpStatusCode.PreconditionFailed, requireNoStore: true);
        }

        // Current If-Match v2 succeeds and advances to v3.
        using (var okPub = new HttpRequestMessage(HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/publish"))
        {
            okPub.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            okPub.Headers.Add("X-Organization-Id", orgId.ToString());
            okPub.Headers.TryAddWithoutValidation("If-Match", etagV2);
            using var okRes = await client.SendAsync(okPub);
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
            Assert.NotEqual(etagV2, okRes.Headers.ETag!.Tag);
        }
    }

    [Fact]
    [Trait("finding", "M3-CR-O1")]
    public async Task O1_title_nfkd_and_invisible_format_variants_are_rejected_while_race_condition_and_race_engineer_pass()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id, ValidJobBody("Base Job"));

        // 1. Sensitive terms in Title (plain, NFKD fullwidth/math/ligature, invisible Format chars) -> 400 without echo.
        var badInputs = new (string Text, string NoEcho)[]
        {
            ("Vendedor masculino com foto", "masculino"),
            ("Engineer - race: white", "white"),
            ("ｉｄａｄｅ máxima 30", "30"),
            ("Engenheiro 𝐟𝐨𝐭𝐨 obrigatória", "obrigatória"),
            ("Sem de\uFB01ciência física", "física"), // ligature fi (U+FB01) folded by FormKD
            ("i\u200Bdade máxima 25", "25"),          // ZERO WIDTH SPACE (Format)
            ("f\u00ADoto recente", "recente"),        // SOFT HYPHEN (Format)
            ("g\u200Cênero feminino", "feminino"),    // ZWNJ (Format)
            ("r\u200Daça branca", "branca")           // ZWJ (Format)
        };

        foreach (var (text, noEcho) in badInputs)
        {
            using var titleRes = await OrgJobSendAsync(HttpMethod.Post, org.Id, "", admin, body: ValidJobBody(title: text));
            Assert.True(titleRes.StatusCode == HttpStatusCode.BadRequest, $"Title '{text}' expected 400, got {(int)titleRes.StatusCode}");
            Assert.DoesNotContain(noEcho, await titleRes.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

            using var reqRes = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
                body: ValidRequirementBody(kind: "Other", text: text), ifMatch: etag);
            Assert.True(reqRes.StatusCode == HttpStatusCode.BadRequest, $"Requirement '{text}' expected 400, got {(int)reqRes.StatusCode}");
            Assert.DoesNotContain(noEcho, await reqRes.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // 2. Positive controls: "Race Condition Debugging" (title + requirement) and "race engineer" -> 201!
        foreach (var allowed in new[] { "Race Condition Debugging", "race engineer" })
        {
            using var okJob = await OrgJobSendAsync(HttpMethod.Post, org.Id, "", admin, body: ValidJobBody(title: allowed));
            Assert.True(okJob.StatusCode == HttpStatusCode.Created,
                $"Positive control title '{allowed}' failed with {(int)okJob.StatusCode}: {await okJob.Content.ReadAsStringAsync()}");

            using var okReq = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
                body: ValidRequirementBody(kind: "Skill", text: allowed), ifMatch: etag);
            Assert.True(okReq.StatusCode == HttpStatusCode.Created,
                $"Positive control requirement '{allowed}' failed with {(int)okReq.StatusCode}: {await okReq.Content.ReadAsStringAsync()}");
            etag = okReq.Headers.ETag!.Tag;
        }
    }

    [Fact]
    [Trait("finding", "M3-CR-O3")]
    public async Task O3_favorites_non_unique_db_update_exception_does_not_return_204_while_23505_stays_idempotent()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (pubId, _, _) = await CreatePublishedJobAsync(admin, org.Id);
        var candidate = await CreateSessionAsync();

        var interceptor = new FaultInjectingFavoriteInterceptor();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                services.AddDbContext<ApplicationDbContext>(options =>
                    options.UseNpgsql(Postgres.ConnectionString,
                            npgsql => npgsql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName))
                        .AddInterceptors(interceptor));
            });
        });
        using var client = factory.CreateClient();

        // 1. Non-unique DbUpdateException (23503 FK violation) must NOT be swallowed as 204!
        interceptor.SqlStateToThrow = PostgresErrorCodes.ForeignKeyViolation;
        using (var fkReq = new HttpRequestMessage(HttpMethod.Put, $"/api/candidates/me/favorites/{pubId}"))
        {
            fkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", candidate.AccessToken);
            using var fkRes = await client.SendAsync(fkReq);
            Assert.NotEqual(HttpStatusCode.NoContent, fkRes.StatusCode);
            Assert.Equal(HttpStatusCode.InternalServerError, fkRes.StatusCode);
            AssertNoStore(fkRes);
            Assert.DoesNotContain("SIMULATED_FK_FAILURE", await fkRes.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // 2. Control: UniqueViolation (23505) IS still treated as idempotent 204.
        interceptor.SqlStateToThrow = PostgresErrorCodes.UniqueViolation;
        using (var dupReq = new HttpRequestMessage(HttpMethod.Put, $"/api/candidates/me/favorites/{pubId}"))
        {
            dupReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", candidate.AccessToken);
            using var dupRes = await client.SendAsync(dupReq);
            Assert.Equal(HttpStatusCode.NoContent, dupRes.StatusCode);
            AssertNoStore(dupRes);
        }
    }

    private sealed class FrozenTimeProvider(DateTimeOffset fixedUtcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtcNow;
    }

    private sealed class FaultInjectingFavoriteInterceptor : SaveChangesInterceptor
    {
        public string? SqlStateToThrow { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (SqlStateToThrow is { } state && eventData.Context is not null &&
                eventData.Context.ChangeTracker.Entries<JobFavorite>().Any(e => e.State == EntityState.Added))
            {
                throw new DbUpdateException("SIMULATED_FK_FAILURE",
                    new PostgresException("SIMULATED_FK_FAILURE", "ERROR", "ERROR", state));
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
