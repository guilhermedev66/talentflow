using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using System.Threading.RateLimiting;
using TalentFlow.Api.Analytics;
using TalentFlow.IntegrationTests.Adversarial;
using TalentFlow.IntegrationTests.Adversarial.M7;

namespace TalentFlow.IntegrationTests.Analytics;

/// <summary>
/// M8 Onda 1B: analytics against REAL PostgreSQL. All data is produced through the public API (real candidacies, movements and interviews).
/// The fake clock starts at 2026-12-01 14:00Z; analytics are read after the clock passes the next UTC midnight (closed windows exclude today).
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class AnalyticsEndpointsTests(PostgresFixture postgres) : InterviewAdversarialTestBase(postgres)
{
    protected override bool UseFakeClock => true;

    private const string PlatformAdminEmail = "platform-admin-analytics@example.test", PlatformAdminPassword = "platform admin secret passphrase";
    private static readonly DateTimeOffset NextDay = new(2026, 12, 2, 1, 0, 0, TimeSpan.Zero);

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        base.ConfigureHost(builder);
        builder.UseSetting("Seed:PlatformAdmin:Email", PlatformAdminEmail);
        builder.UseSetting("Seed:PlatformAdmin:Password", PlatformAdminPassword);
        builder.ConfigureServices(services =>
        {
            // Many users sign in in these scenarios and the login/register limits are per IP: give every /api/auth request its own
            // remote address (test host only; analytics requests keep the single default address so their limits are real).
            services.AddTransient<IStartupFilter, DistinctAuthIpStartupFilter>();
            services.Configure<RateLimiterOptions>(options =>
            {
                // Until Program.cs registers the analytics policies (see handoff), register them here; if it already did, skip.
                try
                {
                    var (read, job) = AnalyticsRateLimiting.Register(options);
                    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(options.GlobalLimiter!, read, job);
                }
                catch (ArgumentException) { /* already registered by Program.cs */ }
            });
        });
    }

    private sealed class DistinctAuthIpStartupFilter : IStartupFilter
    {
        private static long _counter;
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path.StartsWithSegments("/api/auth"))
                {
                    var n = Interlocked.Increment(ref _counter);
                    context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse($"10.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}");
                }
                await nextMiddleware();
            });
            next(app);
        };
    }

    // ---------------- helpers ----------------

    private async Task<Session> FreshAsync(Session s) => await LoginAsync(s.Email) with { UserId = s.UserId, Email = s.Email };

    private async Task<(Guid AppId, string ETag)> ApplyAsync(Session candidate, JobFixture job)
    {
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", candidate,
            new { coverLetter = "Hello.", shareContactInfo = false, shareProfileDetails = false });
        Assert.True(apply.StatusCode == HttpStatusCode.Created, $"Apply failed: {(int)apply.StatusCode} {await apply.Content.ReadAsStringAsync()}");
        return (JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid(), apply.Headers.ETag!.Tag);
    }

    private async Task<string> MoveAsync(JobFixture job, Session actor, Guid appId, string etag, string stage, string reason = "FastTrack")
    {
        using var move = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move", actor,
            new { targetStageId = job.Stages[stage].Id, reasonCode = reason }, ifMatch: etag, orgHeader: job.OrgId);
        Assert.True(move.StatusCode == HttpStatusCode.OK, $"Move failed: {(int)move.StatusCode} {await move.Content.ReadAsStringAsync()}");
        return move.Headers.ETag!.Tag;
    }

    private async Task<List<CandidateFixture>> CandidatesAsync(int count)
    {
        var list = new List<CandidateFixture>();
        for (var i = 0; i < count; i++) list.Add(await CreateCandidateReadyAsync($"Analytics Candidate {i}"));
        return list;
    }

    private Task<HttpResponseMessage> GetAsync(Session who, Guid orgId, string suffix, Guid? header = null) =>
        SendAsync(HttpMethod.Get, $"/api/organizations/{orgId}/analytics/{suffix}", who, orgHeader: header ?? orgId);

    private static async Task<(JsonElement Root, string Raw)> BodyAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        return (JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    private static JsonElement Stage(JsonElement root, string name) =>
        root.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    private static void AssertHidden(JsonElement metric)
    {
        Assert.True(metric.GetProperty("suppressed").GetBoolean());
        Assert.False(metric.TryGetProperty("count", out _));
        Assert.Single(metric.EnumerateObject());   // exactly { "suppressed": true }
    }

    private static void AssertVisible(JsonElement metric, int expected)
    {
        Assert.False(metric.GetProperty("suppressed").GetBoolean());
        Assert.Equal(expected, metric.GetProperty("count").GetInt32());
    }

    private static void AssertNoPii(string raw, IEnumerable<string> forbidden)
    {
        foreach (var value in forbidden) Assert.DoesNotContain(value, raw, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- tests ----------------

    [Fact]
    public async Task Closed_utc_window_overview_and_funnel_release_six_candidates_and_hide_zero_cells()
    {
        var job = await CreateJobAsync();
        var candidates = await CandidatesAsync(6);
        foreach (var c in candidates)
        {
            var (appId, etag) = await ApplyAsync(c.Session, job);
            await MoveAsync(job, job.Admin, appId, etag, "HR Interview");
        }

        // Same UTC day: the day in progress is excluded, so everything is still hidden (and 0 looks like 1..4).
        var admin = await FreshAsync(job.Admin);
        var (today, _) = await BodyAsync(await GetAsync(admin, job.OrgId, "overview?period=30d"));
        AssertHidden(today.GetProperty("applications"));

        FakeClock!.Set(NextDay);
        admin = await FreshAsync(job.Admin);

        using var overviewRes = await GetAsync(admin, job.OrgId, "overview?period=30d");
        Assert.Equal(HttpStatusCode.OK, overviewRes.StatusCode);
        AssertNoStore(overviewRes);
        var (overview, overviewRaw) = await BodyAsync(overviewRes);
        AssertVisible(overview.GetProperty("applications"), 6);
        AssertHidden(overview.GetProperty("hires"));
        AssertHidden(overview.GetProperty("interviews"));
        Assert.Equal("30d", overview.GetProperty("window").GetProperty("period").GetString());
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), overview.GetProperty("window").GetProperty("to").GetDateTimeOffset());
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero), overview.GetProperty("window").GetProperty("from").GetDateTimeOffset());

        using var funnelRes = await GetAsync(admin, job.OrgId, $"jobs/{job.JobId}/funnel?period=90d");
        Assert.Equal(HttpStatusCode.OK, funnelRes.StatusCode);
        AssertNoStore(funnelRes);
        var (funnel, funnelRaw) = await BodyAsync(funnelRes);
        // M8-ADV-001: the zero cells (outcomes, untouched stages) sum to 0, so the complementary rule must hide the visible cells and the
        // total too; otherwise "applied - visible = 0" would prove those cells are 0 rather than 1..4.
        AssertHidden(funnel.GetProperty("applied"));
        AssertHidden(Stage(funnel, "Application").GetProperty("reached"));
        AssertVisible(Stage(funnel, "HR Interview").GetProperty("reached"), 6);   // hidden cells now add up to 6 (>= k): enough
        AssertHidden(Stage(funnel, "Resume Screening").GetProperty("reached"));
        AssertHidden(Stage(funnel, "Hired").GetProperty("reached"));
        AssertHidden(funnel.GetProperty("outcomes").GetProperty("rejected"));
        Assert.Equal(7, funnel.GetProperty("stages").GetArrayLength());   // the fixed pipeline is always fully listed

        // No identity, contact, application id or free text anywhere in the payloads.
        var forbidden = candidates.SelectMany(c => new[] { c.Session.Email, c.Session.UserId.ToString(), "Analytics Candidate" })
            .Concat(["candidateUserId", "applicationId", "email", "fullName"]).ToList();
        AssertNoPii(overviewRaw, forbidden);
        AssertNoPii(funnelRaw, forbidden);
    }

    [Fact]
    public async Task Five_distinct_candidates_are_released_and_four_are_hidden()
    {
        var jobA = await CreateJobAsync();
        var jobB = await CreateJobAsync(admin: jobA.Admin, orgId: jobA.OrgId, title: "Second job");
        var candidates = await CandidatesAsync(5);
        foreach (var c in candidates) await ApplyAsync(c.Session, jobA);
        foreach (var c in candidates.Take(4)) await ApplyAsync(c.Session, jobB);

        FakeClock!.Set(NextDay);
        var admin = await FreshAsync(jobA.Admin);

        var (funnelA, _) = await BodyAsync(await GetAsync(admin, jobA.OrgId, $"jobs/{jobA.JobId}/funnel"));
        // Job A has exactly five candidates, all zero elsewhere: the zero-sum complementary rule (M8-ADV-001) hides the derivable cells.
        AssertHidden(funnelA.GetProperty("applied"));
        AssertHidden(Stage(funnelA, "Application").GetProperty("reached"));

        var (funnelB, _) = await BodyAsync(await GetAsync(admin, jobA.OrgId, $"jobs/{jobB.JobId}/funnel"));
        AssertHidden(funnelB.GetProperty("applied"));
        AssertHidden(Stage(funnelB, "Application").GetProperty("reached"));

        // The overview counts DISTINCT candidates across both jobs (5), not 9 candidacies.
        var (overview, _) = await BodyAsync(await GetAsync(admin, jobA.OrgId, "overview"));
        AssertVisible(overview.GetProperty("applications"), 5);
    }

    [Fact]
    public async Task One_candidate_with_six_interviews_is_suppressed_by_distinct_candidates_not_by_events()
    {
        var job = await CreateJobAsync();
        var solo = await CreateCandidateReadyAsync("Solo Candidate");
        var (appId, _) = await ApplyAndMoveToStageAsync(solo.Session, job);
        for (var i = 0; i < 6; i++)
            await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2 + i), job.Admin.UserId, meetingUrl: $"https://meet.example.com/room/solo-{i}");

        FakeClock!.Set(NextDay);
        var admin = await FreshAsync(job.Admin);
        var (interviews, raw) = await BodyAsync(await GetAsync(admin, job.OrgId, "interviews"));
        AssertHidden(interviews.GetProperty("total"));
        Assert.All(interviews.GetProperty("byStatus").EnumerateArray(), cell => AssertHidden(cell.GetProperty("candidates")));
        var (overview, _) = await BodyAsync(await GetAsync(admin, job.OrgId, "overview"));
        AssertHidden(overview.GetProperty("interviews"));
        AssertNoPii(raw, [solo.Session.Email, "meet.example.com", "Solo Candidate"]);
    }

    [Fact]
    public async Task Interviews_by_status_release_six_candidates_and_apply_complementary_suppression()
    {
        var job = await CreateJobAsync();
        var candidates = await CandidatesAsync(6);
        var created = new List<(Guid AppId, InterviewFixture Interview)>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var (appId, _) = await ApplyAndMoveToStageAsync(candidates[i].Session, job);
            created.Add((appId, await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2 + i), job.Admin.UserId, meetingUrl: $"https://meet.example.com/room/s-{i}")));
        }

        FakeClock!.Set(NextDay);
        var admin = await FreshAsync(job.Admin);
        var (all, _) = await BodyAsync(await GetAsync(admin, job.OrgId, "interviews"));
        AssertVisible(all.GetProperty("total"), 6);
        AssertHidden(Cell(all, "Proposed"));       // M8-ADV-001: the other statuses are all 0, so the 6 is hidden too (total - 6 would prove them 0)
        AssertHidden(Cell(all, "Cancelled"));      // zero looks like 1..4
        AssertHidden(Cell(all, "Completed"));

        // One cancellation: Cancelled = 1 (hidden). With a visible total the single non-zero hidden cell would be derivable
        // as total - visible, so the smallest visible cell (Proposed) is hidden as well.
        var first = created[0];
        var cancel = await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, first.AppId)}/{first.Interview.Id}/cancel", admin, ifMatch: first.Interview.ETag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        var (afterCancel, _) = await BodyAsync(await GetAsync(admin, job.OrgId, "interviews"));
        AssertHidden(Cell(afterCancel, "Cancelled"));
        AssertHidden(Cell(afterCancel, "Proposed"));
        AssertVisible(afterCancel.GetProperty("total"), 6);

        static JsonElement Cell(JsonElement root, string status) =>
            root.GetProperty("byStatus").EnumerateArray().Single(c => c.GetProperty("status").GetString() == status).GetProperty("candidates");
    }

    [Fact]
    public async Task Stage_times_use_the_median_of_complete_intervals_and_hide_small_or_incomplete_stages()
    {
        var job = await CreateJobAsync();
        var candidates = await CandidatesAsync(6);
        var applications = new List<(Guid AppId, string ETag)>();
        foreach (var c in candidates) applications.Add(await ApplyAsync(c.Session, job));

        FakeClock!.Advance(TimeSpan.FromHours(3));
        var admin = await FreshAsync(job.Admin);
        // Five of six leave the Application stage after exactly 3 hours; the sixth stays (incomplete: no imputation).
        for (var i = 0; i < 5; i++) await MoveAsync(job, admin, applications[i].AppId, applications[i].ETag, "Resume Screening", "FastTrack");

        FakeClock!.Set(NextDay);
        admin = await FreshAsync(job.Admin);
        using var res = await GetAsync(admin, job.OrgId, $"jobs/{job.JobId}/stage-times");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AssertNoStore(res);
        var (times, raw) = await BodyAsync(res);
        var entry = Stage(times, "Application");
        Assert.False(entry.GetProperty("suppressed").GetBoolean());
        Assert.Equal(5, entry.GetProperty("sampleSize").GetInt32());
        Assert.Equal(3, entry.GetProperty("medianHours").GetInt32());
        var screening = Stage(times, "Resume Screening");   // five are still inside it: no complete interval
        Assert.True(screening.GetProperty("suppressed").GetBoolean());
        Assert.False(screening.TryGetProperty("sampleSize", out _));
        Assert.False(screening.TryGetProperty("medianHours", out _));
        Assert.DoesNotContain("mean", raw, StringComparison.OrdinalIgnoreCase);
        AssertNoPii(raw, candidates.Select(c => c.Session.Email));
    }

    [Fact]
    public async Task Stage_times_with_four_complete_samples_are_suppressed_without_sample_size()
    {
        var job = await CreateJobAsync();
        var candidates = await CandidatesAsync(4);
        var applications = new List<(Guid AppId, string ETag)>();
        foreach (var c in candidates) applications.Add(await ApplyAsync(c.Session, job));
        FakeClock!.Advance(TimeSpan.FromHours(2));
        var admin = await FreshAsync(job.Admin);
        foreach (var a in applications) await MoveAsync(job, admin, a.AppId, a.ETag, "Resume Screening");

        FakeClock!.Set(NextDay);
        admin = await FreshAsync(job.Admin);
        var (times, _) = await BodyAsync(await GetAsync(admin, job.OrgId, $"jobs/{job.JobId}/stage-times"));
        var entry = Stage(times, "Application");
        Assert.True(entry.GetProperty("suppressed").GetBoolean());
        Assert.False(entry.TryGetProperty("sampleSize", out _));
    }

    [Fact]
    public async Task A_member_who_is_also_a_candidate_gets_404_on_job_routes_and_is_excluded_from_overview()
    {
        var job = await CreateJobAsync();
        var others = await CandidatesAsync(5);
        foreach (var c in others) await ApplyAsync(c.Session, job);
        var memberCandidate = await CreateCandidateReadyAsync("Member Candidate");
        await ApplyAsync(memberCandidate.Session, job);
        await AddMemberSessionAsync(job.Admin, job.OrgId, memberCandidate.Session);

        FakeClock!.Set(NextDay);
        var admin = await FreshAsync(job.Admin);
        var member = await FreshAsync(memberCandidate.Session);

        AssertVisible((await BodyAsync(await GetAsync(admin, job.OrgId, "overview"))).Root.GetProperty("applications"), 6);
        // The member's own candidacy is excluded before the k check (5 others remain => released, but never counting themselves).
        AssertVisible((await BodyAsync(await GetAsync(member, job.OrgId, "overview"))).Root.GetProperty("applications"), 5);

        foreach (var route in new[] { "funnel", "stage-times" })
        {
            using var denied = await GetAsync(member, job.OrgId, $"jobs/{job.JobId}/{route}");
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using var allowed = await GetAsync(admin, job.OrgId, $"jobs/{job.JobId}/{route}");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
        // Same body as a job that does not exist: no oracle for "you compete here".
        using var missing = await GetAsync(member, job.OrgId, $"jobs/{Guid.NewGuid()}/funnel");
        using var denied2 = await GetAsync(member, job.OrgId, $"jobs/{job.JobId}/funnel");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, denied2.StatusCode);
    }

    [Fact]
    public async Task Rbac_and_tenant_isolation_return_uniform_404_and_401()
    {
        var job = await CreateJobAsync();
        var otherJob = await CreateJobAsync(title: "Other org job");
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId);
        var candidate = await CreateCandidateReadyAsync("Plain Candidate");
        FakeClock!.Set(NextDay);
        var admin = await FreshAsync(job.Admin);
        recruiter = await FreshAsync(recruiter);
        var outsider = await FreshAsync(candidate.Session);
        var otherAdmin = await FreshAsync(otherJob.Admin);

        var paths = new[] { "overview", "interviews", $"jobs/{job.JobId}/funnel", $"jobs/{job.JobId}/stage-times" };
        foreach (var path in paths)
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(admin, job.OrgId, path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(recruiter, job.OrgId, path)).StatusCode);
            // Candidate with no membership, with and without the tenant header, and another org's admin with either header.
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(outsider, job.OrgId, path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(outsider, job.OrgId, path, header: Guid.NewGuid())).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(otherAdmin, job.OrgId, path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(otherAdmin, job.OrgId, path, header: otherJob.OrgId)).StatusCode);
            using var anonymous = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/analytics/{path}", null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        // A job of another organization under my own org route, and a random job id: the same 404.
        foreach (var route in new[] { "funnel", "stage-times" })
        {
            using var crossJob = await GetAsync(admin, job.OrgId, $"jobs/{otherJob.JobId}/{route}");
            using var randomJob = await GetAsync(admin, job.OrgId, $"jobs/{Guid.NewGuid()}/{route}");
            Assert.Equal(HttpStatusCode.NotFound, crossJob.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, randomJob.StatusCode);
            Assert.Equal(await crossJob.Content.ReadAsStringAsync().ContinueWith(t => Normalize(t.Result)),
                await randomJob.Content.ReadAsStringAsync().ContinueWith(t => Normalize(t.Result)));
        }

        // A PlatformAdmin with no membership gets no bypass.
        var platform = await LoginAsync(PlatformAdminEmail, PlatformAdminPassword);
        using (var response = await GetAsync(platform, job.OrgId, "overview"))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var response = await GetAsync(platform, job.OrgId, $"jobs/{job.JobId}/funnel"))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        static string Normalize(string body) => System.Text.RegularExpressions.Regex.Replace(body, "\"traceId\":\"[^\"]*\"", "");
    }

    [Theory]
    [InlineData("candidateId=" + "11111111-1111-1111-1111-111111111111")]
    [InlineData("applicationId=11111111-1111-1111-1111-111111111111")]
    [InlineData("userId=11111111-1111-1111-1111-111111111111")]
    [InlineData("email=a@b.test")]
    [InlineData("sort=name")]
    [InlineData("minScore=3")]
    [InlineData("stageId=11111111-1111-1111-1111-111111111111")]
    [InlineData("period=30d&foo=bar")]
    [InlineData("period=30d&period=90d")]
    [InlineData("period=7d")]
    [InlineData("period=30D")]
    [InlineData("period=")]
    public async Task Forbidden_unknown_or_invalid_parameters_are_rejected_with_400_on_every_route(string query)
    {
        var job = await CreateJobAsync();
        foreach (var path in new[] { "overview", "interviews", $"jobs/{job.JobId}/funnel", $"jobs/{job.JobId}/stage-times" })
        {
            using var res = await GetAsync(job.Admin, job.OrgId, $"{path}?{query}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            AssertNoStore(res);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Default_period_is_30_days_and_every_period_is_accepted()
    {
        var job = await CreateJobAsync();
        var (defaultBody, _) = await BodyAsync(await GetAsync(job.Admin, job.OrgId, "overview"));
        Assert.Equal("30d", defaultBody.GetProperty("window").GetProperty("period").GetString());
        foreach (var period in new[] { "30d", "90d", "365d" })
        {
            var (body, _) = await BodyAsync(await GetAsync(job.Admin, job.OrgId, $"overview?period={period}"));
            Assert.Equal(period, body.GetProperty("window").GetProperty("period").GetString());
        }
    }

    [Fact]
    public async Task Rate_limits_apply_by_endpoint_metadata_with_retry_after_and_no_store()
    {
        var job = await CreateJobAsync();
        // analytics-read: 60/min per user. The 61st request of the window is refused, whatever the equivalent path form.
        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? last = null;
        for (var i = 0; i < 61; i++)
        {
            last?.Dispose();
            var path = i % 2 == 0 ? "overview" : "interviews";
            last = await GetAsync(job.Admin, job.OrgId, path);
            statuses.Add(last.StatusCode);
        }
        Assert.Equal(60, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.True(last!.Headers.Contains("Retry-After"));
        AssertNoStore(last);
        last.Dispose();

        // analytics-job is a SEPARATE budget (30/min): the exhausted read budget does not affect it, and it limits at the 31st.
        var jobStatuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            using var res = await GetAsync(job.Admin, job.OrgId, i % 2 == 0 ? $"jobs/{job.JobId}/funnel" : $"jobs/{job.JobId}/stage-times");
            jobStatuses.Add(res.StatusCode);
        }
        Assert.Equal(30, jobStatuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, jobStatuses[^1]);
    }
}
