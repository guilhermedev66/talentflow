using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace TalentFlow.IntegrationTests.Adversarial.M4;

[Collection(AdversarialCollection.Name)]
public sealed class ApplicationPagingRateLimitAndSurfaceTests(PostgresFixture postgres) : ApplicationAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Pagination_and_filters_enforce_allowlist_depth_1000_and_bounded_hasMore_for_candidate_and_recruiter()
    {
        var job = await CreatePublishedJobAsync();
        var cand1 = await CreateCandidateReadyAsync(fullName: "First Cand");
        var cand2 = await CreateCandidateReadyAsync(fullName: "Second Cand");
        var cand3 = await CreateCandidateReadyAsync(fullName: "Third Cand");

        var (app1Id, app1Tag) = await ApplySuccessAsync(cand1.Session, job.JobId);
        await ApplySuccessAsync(cand2.Session, job.JobId);
        await ApplySuccessAsync(cand3.Session, job.JobId);
        using (var w = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app1Id}/withdraw", cand1.Session, new { }, ifMatch: app1Tag))
            Assert.Equal(HttpStatusCode.OK, w.StatusCode);

        // Candidate list pagination & filter validation.
        foreach (var bad in new[]
        {
            "/api/candidates/me/applications?page=0",
            "/api/candidates/me/applications?pageSize=0",
            "/api/candidates/me/applications?pageSize=51",
            "/api/candidates/me/applications?page=21&pageSize=50",
            "/api/candidates/me/applications?status=Bogus",
            "/api/candidates/me/applications?status=1"
        })
        {
            using var res = await SendAsync(HttpMethod.Get, bad, cand1.Session);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
        }
        using (var edgeOk = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications?page=20&pageSize=50", cand1.Session))
        {
            Assert.Equal(HttpStatusCode.OK, edgeOk.StatusCode);
            AssertNoStore(edgeOk);
            using var doc = JsonDocument.Parse(await edgeOk.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("hasMore").GetBoolean());
        }

        // Recruiter list pagination & filter validation + hasMore check.
        var recBase = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications";
        foreach (var bad in new[]
        {
            $"{recBase}?page=0",
            $"{recBase}?pageSize=0",
            $"{recBase}?pageSize=51",
            $"{recBase}?page=21&pageSize=50",
            $"{recBase}?status=Invalid",
            $"{recBase}?status=1",
            $"{recBase}?from=2030-01-02T00:00:00Z&to=2030-01-01T00:00:00Z"
        })
        {
            using var res = await SendAsync(HttpMethod.Get, bad, job.Admin, orgHeader: job.OrgId);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
        }

        // pageSize=2 with 3 total apps -> hasMore=true on page 1, hasMore=false on page 2.
        using (var p1 = await SendAsync(HttpMethod.Get, $"{recBase}?page=1&pageSize=2", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, p1.StatusCode);
            AssertNoStore(p1);
            using var doc = JsonDocument.Parse(await p1.Content.ReadAsStringAsync());
            Assert.Equal(2, doc.RootElement.GetProperty("items").GetArrayLength());
            Assert.True(doc.RootElement.GetProperty("hasMore").GetBoolean());
        }
        using (var p2 = await SendAsync(HttpMethod.Get, $"{recBase}?page=2&pageSize=2", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, p2.StatusCode);
            using var doc = JsonDocument.Parse(await p2.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("items").GetArrayLength());
            Assert.False(doc.RootElement.GetProperty("hasMore").GetBoolean());
        }

        // Status filter returns only Withdrawn (1) or Active (2).
        using (var onlyWithdrawn = await SendAsync(HttpMethod.Get, $"{recBase}?status=Withdrawn", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, onlyWithdrawn.StatusCode);
            using var doc = JsonDocument.Parse(await onlyWithdrawn.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("items").GetArrayLength());
        }
    }

    [Fact]
    public async Task Apply_rate_limit_enforces_30_per_user_without_path_bypass()
    {
        var user = await CreateSessionAsync();
        var missingJob = Guid.NewGuid();
        string[] variants =
        [
            $"/api/jobs/{missingJob}/applications",
            $"/api/jobs/{missingJob}/applications/",
            $"/API/JOBS/{missingJob}/APPLICATIONS",
            $"/api/Jobs/{missingJob}/Applications/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 35; i++)
        {
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], user, new { });
            if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(30, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Post, $"/api/jobs/{missingJob}/applications;x=1", user, new { }))
            Assert.True(semi.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"Unexpected {(int)semi.StatusCode}");
        using (var enc = await SendAsync(HttpMethod.Post, $"/api/jobs/{missingJob}%2Fapplications", user, new { }))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"Unexpected {(int)enc.StatusCode}");
    }

    [Fact]
    public async Task Apply_rate_limit_enforces_chained_90_per_ip_ceiling()
    {
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        var missingJob = Guid.NewGuid();
        string[] variants = [$"/api/jobs/{missingJob}/applications", $"/api/jobs/{missingJob}/applications/", $"/API/JOBS/{missingJob}/APPLICATIONS"];

        // 4 users x 25 = 100 (each < 30/user) -> strictly 90 admitted, 10x429.
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 25; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, variants[idx++ % variants.Length], u, new { });
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected {(int)res.StatusCode}");
            }
        }
        Assert.Equal(90, admitted);
        Assert.Equal(10, limited);
    }

    [Fact]
    public async Task Withdraw_rate_limit_enforces_30_per_user_and_chained_90_per_ip()
    {
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        var missingApp = Guid.NewGuid();
        string[] variants =
        [
            $"/api/candidates/me/applications/{missingApp}/withdraw",
            $"/api/candidates/me/applications/{missingApp}/withdraw/",
            $"/API/CANDIDATES/ME/APPLICATIONS/{missingApp}/WITHDRAW"
        ];

        // 4 users x 25 = 100 (each < 30/user) -> strictly 90 admitted, 10x429.
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 25; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, variants[idx++ % variants.Length], u, new { });
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    Assert.True(res.Headers.Contains("Retry-After"));
                    limited++;
                }
                else Assert.Fail($"Unexpected {(int)res.StatusCode}");
            }
        }
        Assert.Equal(90, admitted);
        Assert.Equal(10, limited);

        using (var semi = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{missingApp}/withdraw;x=1", users[0], new { }))
            Assert.True(semi.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"Unexpected {(int)semi.StatusCode}");
        using (var enc = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{missingApp}%2Fwithdraw", users[0], new { }))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"Unexpected {(int)enc.StatusCode}");
    }

    [Fact]
    public async Task Candidate_read_rate_limit_enforces_120_per_user_without_path_bypass()
    {
        var user = await CreateSessionAsync();
        string[] variants =
        [
            "/api/candidates/me/applications",
            "/api/candidates/me/applications/",
            "/API/CANDIDATES/ME/APPLICATIONS",
            "/api/Candidates/Me/Applications/"
        ];
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 125; i++)
        {
            using var res = await SendAsync(HttpMethod.Get, variants[i % variants.Length], user);
            if (res.StatusCode == HttpStatusCode.OK) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected {(int)res.StatusCode}");
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55));
        Assert.Equal(120, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications;x=1", user))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Get, "/api/candidates/me%2Fapplications", user))
            Assert.Equal(HttpStatusCode.NotFound, enc.StatusCode);
    }

    [Fact]
    public async Task Candidate_read_rate_limit_enforces_chained_360_per_ip_ceiling()
    {
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        string[] variants = ["/api/candidates/me/applications", "/api/candidates/me/applications/", "/API/CANDIDATES/ME/APPLICATIONS"];

        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 100; i++)
            {
                using var res = await SendAsync(HttpMethod.Get, variants[idx++ % variants.Length], u);
                if (res.StatusCode == HttpStatusCode.OK) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected {(int)res.StatusCode}");
            }
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55));
        Assert.Equal(360, admitted);
        Assert.Equal(40, limited);
    }

    [Fact]
    public async Task Recruiter_read_rate_limit_enforces_120_per_user_and_chained_360_per_ip()
    {
        var job = await CreatePublishedJobAsync();
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        string[] variants =
        [
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/",
            $"/API/ORGANIZATIONS/{job.OrgId}/JOBS/{job.JobId}/APPLICATIONS"
        ];

        // 4 staff x 100 = 400 (each < 120/user) -> strictly 360 admitted, 40x429.
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 100; i++)
            {
                using var res = await SendAsync(HttpMethod.Get, variants[idx++ % variants.Length], u, orgHeader: job.OrgId);
                if (res.StatusCode == HttpStatusCode.OK) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    Assert.True(res.Headers.Contains("Retry-After"));
                    limited++;
                }
                else Assert.Fail($"Unexpected {(int)res.StatusCode}");
            }
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55));
        Assert.Equal(360, admitted);
        Assert.Equal(40, limited);

        using (var semi = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications;x=1", job.Admin, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}%2Fapplications", job.Admin, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, enc.StatusCode);
    }

    [Fact]
    public async Task Recruiter_resume_download_rate_limit_enforces_60_per_user_and_chained_180_per_ip()
    {
        var job = await CreatePublishedJobAsync();
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var missingApp = Guid.NewGuid();
        string[] variants =
        [
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{missingApp}/resume",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{missingApp}/resume/",
            $"/API/ORGANIZATIONS/{job.OrgId}/JOBS/{job.JobId}/APPLICATIONS/{missingApp}/RESUME"
        ];

        // 4 staff x 50 = 200 (each < 60/user) -> strictly 180 admitted (404), 20x429.
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 50; i++)
            {
                using var res = await SendAsync(HttpMethod.Get, variants[idx++ % variants.Length], u, orgHeader: job.OrgId);
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    Assert.True(res.Headers.Contains("Retry-After"));
                    limited++;
                }
                else Assert.Fail($"Unexpected {(int)res.StatusCode}");
            }
        }
        Assert.Equal(180, admitted);
        Assert.Equal(20, limited);

        using (var semi = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{missingApp}/resume;x=1", job.Admin, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{missingApp}%2Fresume", job.Admin, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, enc.StatusCode);
    }

    [Fact]
    public async Task Anonymous_surface_and_IgnoreQueryFilters_allowlist_remain_strictly_bounded_in_M4()
    {
        // 1. Runtime EndpointDataSource: POST /api/jobs/{jobId:guid}/applications is NOT anonymous, and anonymous surface is unchanged.
        using (var scope = CreateScope())
        {
            var ds = scope.ServiceProvider.GetRequiredService<EndpointDataSource>();
            var anonymous = ds.Endpoints.OfType<RouteEndpoint>()
                .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                .Select(e =>
                {
                    var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
                    var m = methods is null || methods.Count == 0
                        ? "ANY"
                        : string.Join(",", methods.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(x => x.ToUpperInvariant()));
                    var raw = (e.RoutePattern.RawText ?? "/").Trim();
                    return $"{m} {(raw.StartsWith('/') ? raw : "/" + raw)}";
                })
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            string[] expected =
            [
                "ANY /health/live",
                "ANY /health/ready",
                "GET /api/jobs",
                "GET /api/jobs/{id}",
                "POST /api/auth/confirm-email",
                "POST /api/auth/login",
                "POST /api/auth/refresh",
                "POST /api/auth/register",
                "POST /api/auth/resend-confirmation"
            ];
            Array.Sort(expected, StringComparer.Ordinal);
            Assert.Equal(expected, anonymous);
        }

        // Anonymous calls to M4 routes return 401 with no-store.
        var anyId = Guid.NewGuid();
        foreach (var (method, uri) in new[]
        {
            (HttpMethod.Post, $"/api/jobs/{anyId}/applications"),
            (HttpMethod.Get, "/api/candidates/me/applications"),
            (HttpMethod.Get, $"/api/candidates/me/applications/{anyId}"),
            (HttpMethod.Post, $"/api/candidates/me/applications/{anyId}/withdraw"),
            (HttpMethod.Get, $"/api/organizations/{anyId}/jobs/{anyId}/applications"),
            (HttpMethod.Get, $"/api/organizations/{anyId}/jobs/{anyId}/applications/{anyId}"),
            (HttpMethod.Get, $"/api/organizations/{anyId}/jobs/{anyId}/applications/{anyId}/resume")
        })
        {
            using var res = await SendAsync(method, uri, null, method == HttpMethod.Post ? new { } : null);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            AssertNoStore(res);
        }

        // 2. IgnoreQueryFilters in src/ is strictly confined to the expected audited classes.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TalentFlow.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var actualBypasses = Directory.GetFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir.FullName, f).Replace('\\', '/'))
            .Where(p => !p.Contains("/obj/") && !p.Contains("/bin/"))
            .Where(p => Regex.IsMatch(File.ReadAllText(Path.Combine(dir.FullName, p)), @"\bIgnoreQueryFilters\s*(?:<[^>]+>)?\s*\("))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        string[] expectedBypasses =
        [
            "src/TalentFlow.Infrastructure/Persistence/CandidateApplicationQueries.cs",
            // M6 (binding decision B1): the one new entry, for a candidate's own assessments (a candidate has no tenant).
            "src/TalentFlow.Infrastructure/Persistence/CandidateAssessmentQueries.cs",
            // M7 (binding decision 7): a candidate's own interviews, and the invitation acceptance by exact token hash (the invitee is not a member yet).
            "src/TalentFlow.Infrastructure/Persistence/CandidateInterviewQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/InvitationAcceptQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/MembershipQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/PublicJobQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/RetentionMaintenanceQueries.cs"
        ];
        Assert.Equal(expectedBypasses, actualBypasses);
    }
}
