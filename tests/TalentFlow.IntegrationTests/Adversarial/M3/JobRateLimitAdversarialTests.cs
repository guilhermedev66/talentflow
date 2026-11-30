using System.Net;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

[Collection(AdversarialCollection.Name)]
public sealed class JobRateLimitAdversarialTests(PostgresFixture postgres) : JobAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Public_search_rate_limit_enforces_60_per_minute_per_ip_without_path_bypass()
    {
        string[] variants = ["/api/jobs", "/api/jobs/", "/API/JOBS", "/api/Jobs/"];
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;

        for (var i = 0; i < 65; i++)
        {
            using var res = await Client.GetAsync(variants[i % variants.Length]);
            if (res.StatusCode == HttpStatusCode.OK) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                Assert.DoesNotContain("public", res.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode} on {variants[i % variants.Length]}");
        }

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Window exceeded.");
        Assert.Equal(60, admitted);
        Assert.Equal(5, limited);

        // Path tricks (semicolon and encoded slash) must NOT route to PublicJobsController (401 fallback or 404, never 200).
        using (var semi = await Client.GetAsync("/api/jobs;x=1"))
            Assert.True(semi.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, $"Unexpected {(int)semi.StatusCode}");
        using (var encoded = await Client.GetAsync("/api%2Fjobs"))
            Assert.True(encoded.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, $"Unexpected {(int)encoded.StatusCode}");
    }

    [Fact]
    public async Task Public_detail_rate_limit_enforces_120_per_minute_per_ip_without_path_bypass()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, _, _) = await CreatePublishedJobAsync(admin, org.Id);

        string[] variants =
        [
            $"/api/jobs/{jobId}",
            $"/api/jobs/{jobId}/",
            $"/API/JOBS/{jobId}",
            $"/api/Jobs/{jobId}/"
        ];
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;

        for (var i = 0; i < 125; i++)
        {
            using var res = await Client.GetAsync(variants[i % variants.Length]);
            if (res.StatusCode == HttpStatusCode.OK) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Window exceeded.");
        Assert.Equal(120, admitted);
        Assert.Equal(5, limited);

        // With [HttpGet("{id}")], /api/jobs/{id};x=1 now matches the rate-limited Detail endpoint (never bypasses the limiter):
        // after exhausting the 120/min IP quota it must return 429 (or 404 if quota were available), never 200.
        using (var semi = await Client.GetAsync($"/api/jobs/{jobId};x=1"))
            Assert.Equal(HttpStatusCode.TooManyRequests, semi.StatusCode);
        // Encoded slash does not match /api/jobs/{id} and falls through to the authenticated fallback policy (401/404), never 200.
        using (var encoded = await Client.GetAsync($"/api/jobs%2F{jobId}"))
            Assert.True(encoded.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, $"Unexpected {(int)encoded.StatusCode}");
    }

    [Fact]
    public async Task Job_write_rate_limit_enforces_120_per_user_without_path_bypass()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var missingJob = Guid.NewGuid();

        string[] variants =
        [
            $"/api/organizations/{org.Id}/jobs/{missingJob}/publish",
            $"/api/organizations/{org.Id}/jobs/{missingJob}/publish/",
            $"/API/ORGANIZATIONS/{org.Id}/JOBS/{missingJob}/PUBLISH",
            $"/api/Organizations/{org.Id}/Jobs/{missingJob}/Publish/"
        ];
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 125; i++)
        {
            using var req = OrgRequest(HttpMethod.Post, variants[i % variants.Length], admin, org.Id);
            using var res = await Client.SendAsync(req);
            if (res.StatusCode == (HttpStatusCode)428) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests, requireNoStore: true);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Window exceeded.");
        Assert.Equal(120, admitted);
        Assert.Equal(5, limited);

        // Semicolon and %2F tricks must never execute the mutation (404).
        using (var semiReq = OrgRequest(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{missingJob}/publish;x=1", admin, org.Id))
        using (var semiRes = await Client.SendAsync(semiReq))
            Assert.Equal(HttpStatusCode.NotFound, semiRes.StatusCode);

        using (var encReq = OrgRequest(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs%2F{missingJob}/publish", admin, org.Id))
        using (var encRes = await Client.SendAsync(encReq))
            Assert.Equal(HttpStatusCode.NotFound, encRes.StatusCode);
    }

    [Fact]
    public async Task Job_write_rate_limit_enforces_chained_360_per_ip_ceiling_across_path_variants()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var users = new[]
        {
            admin,
            await CreateRecruiterAsync(admin, org.Id),
            await CreateRecruiterAsync(admin, org.Id),
            await CreateRecruiterAsync(admin, org.Id)
        };
        var missingJob = Guid.NewGuid();
        string[] variants =
        [
            $"/api/organizations/{org.Id}/jobs/{missingJob}/publish",
            $"/api/organizations/{org.Id}/jobs/{missingJob}/publish/",
            $"/API/ORGANIZATIONS/{org.Id}/JOBS/{missingJob}/PUBLISH",
            $"/api/Organizations/{org.Id}/Jobs/{missingJob}/Publish/"
        ];

        // 4 users x 100 requests = 400 (each < 120/user) -> strictly 360 admitted, 40x429.
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < 100; i++)
            {
                using var req = OrgRequest(HttpMethod.Post, variants[idx++ % variants.Length], user, org.Id);
                using var res = await Client.SendAsync(req);
                if (res.StatusCode == (HttpStatusCode)428) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests, requireNoStore: true);
                    Assert.True(res.Headers.Contains("Retry-After"));
                    limited++;
                }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Aggregate window exceeded.");
        Assert.Equal(360, admitted);
        Assert.Equal(40, limited);
    }

    [Fact]
    public async Task Favorites_write_rate_limit_enforces_60_per_user_without_path_bypass()
    {
        var user = await CreateSessionAsync();
        var targetJob = Guid.NewGuid();
        string[] variants =
        [
            $"/api/candidates/me/favorites/{targetJob}",
            $"/api/candidates/me/favorites/{targetJob}/",
            $"/API/CANDIDATES/ME/FAVORITES/{targetJob}",
            $"/api/Candidates/Me/Favorites/{targetJob}/"
        ];

        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 65; i++)
        {
            using var req = AuthorizedRequest(HttpMethod.Delete, variants[i % variants.Length], user);
            using var res = await Client.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.NoContent) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests, requireNoStore: true);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Window exceeded.");
        Assert.Equal(60, admitted);
        Assert.Equal(5, limited);

        // Semicolon and %2F tricks must not execute the action (404).
        using (var semi = await FavoriteSendAsync(HttpMethod.Delete, user, $"/{targetJob};x=1"))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var encoded = await FavoriteSendAsync(HttpMethod.Delete, user, $"%2F{targetJob}"))
            Assert.Equal(HttpStatusCode.NotFound, encoded.StatusCode);
    }

    [Fact]
    public async Task Favorites_write_rate_limit_enforces_chained_180_per_ip_ceiling_across_path_variants()
    {
        var users = new[]
        {
            await CreateSessionAsync(),
            await CreateSessionAsync(),
            await CreateSessionAsync(),
            await CreateSessionAsync()
        };
        var targetJob = Guid.NewGuid();
        string[] variants =
        [
            $"/api/candidates/me/favorites/{targetJob}",
            $"/api/candidates/me/favorites/{targetJob}/",
            $"/API/CANDIDATES/ME/FAVORITES/{targetJob}",
            $"/api/Candidates/Me/Favorites/{targetJob}/"
        ];

        // 4 users x 50 requests = 200 (each < 60/user) -> strictly 180 admitted, 20x429.
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < 50; i++)
            {
                using var req = AuthorizedRequest(HttpMethod.Delete, variants[idx++ % variants.Length], user);
                using var res = await Client.SendAsync(req);
                if (res.StatusCode == HttpStatusCode.NoContent) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests, requireNoStore: true);
                    Assert.True(res.Headers.Contains("Retry-After"));
                    limited++;
                }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Aggregate window exceeded.");
        Assert.Equal(180, admitted);
        Assert.Equal(20, limited);
    }
}
