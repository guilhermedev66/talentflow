using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Pipeline;

namespace TalentFlow.IntegrationTests.Adversarial.M8Round2;

[Collection(AdversarialCollection.Name)]
public sealed class M8AnalyticsPrivacyAndIdorTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    protected override bool UseFakeClock => true;

    [Fact]
    public async Task K_anonymity_0_1_4_5_6_distinct_candidates_hides_below_5_identically_and_releases_at_5_and_6()
    {
        var job = await CreateJobAsync(title: "Analytics K-Threshold");
        var entryStage = job.Stages["Application"].Id;
        var inWindow = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero); // FakeClock is 2026-12-01T14:00Z -> [Nov 1, Dec 1)

        // 0 candidates
        var raw0 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        var funnel0 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/funnel?period=30d", job.Admin, job.OrgId);
        var times0 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/stage-times?period=30d", job.Admin, job.OrgId);

        // 1 candidate
        await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entryStage, inWindow);
        var raw1 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        var funnel1 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/funnel?period=30d", job.Admin, job.OrgId);
        var times1 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/stage-times?period=30d", job.Admin, job.OrgId);

        // 4 candidates total
        for (var i = 0; i < 3; i++)
            await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entryStage, inWindow.AddHours(i + 1));
        var raw4 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        var funnel4 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/funnel?period=30d", job.Admin, job.OrgId);
        var times4 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/stage-times?period=30d", job.Admin, job.OrgId);

        // 0, 1 and 4 MUST be byte-identical (no 0 vs 1..4 oracle)
        Assert.Equal(raw0, raw1);
        Assert.Equal(raw0, raw4);
        Assert.Equal(funnel0, funnel1);
        Assert.Equal(funnel0, funnel4);
        Assert.Equal(times0, times1);
        Assert.Equal(times0, times4);

        using (var d0 = JsonDocument.Parse(raw0))
        {
            var apps = d0.RootElement.GetProperty("applications");
            Assert.True(apps.GetProperty("suppressed").GetBoolean());
            Assert.False(apps.TryGetProperty("count", out _));
        }

        // 5th distinct candidate -> released
        await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entryStage, inWindow.AddHours(5));
        var raw5 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        using (var d5 = JsonDocument.Parse(raw5))
        {
            var apps = d5.RootElement.GetProperty("applications");
            Assert.False(apps.GetProperty("suppressed").GetBoolean());
            Assert.Equal(5, apps.GetProperty("count").GetInt32());
        }

        // 6th distinct candidate -> 6
        await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entryStage, inWindow.AddHours(6));
        var raw6 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        using (var d6 = JsonDocument.Parse(raw6))
        {
            Assert.Equal(6, d6.RootElement.GetProperty("applications").GetProperty("count").GetInt32());
        }
    }

    [Fact]
    public async Task Single_candidate_with_6_interviews_and_repeated_stage_loops_stays_suppressed()
    {
        var job = await CreateJobAsync(title: "Single Candidate Many Events");
        var entry = job.Stages["Application"].Id;
        var screening = job.Stages["Resume Screening"].Id;
        var interviewStage = job.Stages["HR Interview"].Id;
        var t = new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);

        var appId = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, t);
        var candidateId = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.CandidateUserId).SingleAsync());

        // Bounce same candidate back and forth 6 times across Application <-> Resume Screening
        for (var i = 0; i < 6; i++)
        {
            await SeedMovementAsync(job.OrgId, job.JobId, appId, entry, screening, ApplicationStatus.Active, ApplicationStatus.Active, job.Admin.UserId, t.AddHours(2 * i + 1));
            await SeedMovementAsync(job.OrgId, job.JobId, appId, screening, entry, ApplicationStatus.Active, ApplicationStatus.Active, job.Admin.UserId, t.AddHours(2 * i + 2), ReasonCode.Correction);
        }

        // 6 interviews for the SAME single candidate
        for (var i = 0; i < 6; i++)
            await SeedInterviewRowAsync(job.OrgId, job.JobId, appId, interviewStage, candidateId, job.Admin.UserId, t.AddHours(i), t.AddDays(1).AddHours(i * 2), InterviewStatus.Proposed);

        var ovRaw = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        using (var ov = JsonDocument.Parse(ovRaw))
        {
            Assert.True(ov.RootElement.GetProperty("applications").GetProperty("suppressed").GetBoolean());
            Assert.True(ov.RootElement.GetProperty("interviews").GetProperty("suppressed").GetBoolean());
        }

        var ivRaw = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/interviews?period=30d", job.Admin, job.OrgId);
        using (var iv = JsonDocument.Parse(ivRaw))
        {
            Assert.True(iv.RootElement.GetProperty("total").GetProperty("suppressed").GetBoolean());
            foreach (var cell in iv.RootElement.GetProperty("byStatus").EnumerateArray())
                Assert.True(cell.GetProperty("candidates").GetProperty("suppressed").GetBoolean());
        }

        var stRaw = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/stage-times?period=30d", job.Admin, job.OrgId);
        using (var st = JsonDocument.Parse(stRaw))
        {
            foreach (var cell in st.RootElement.GetProperty("stages").EnumerateArray())
            {
                Assert.True(cell.GetProperty("suppressed").GetBoolean());
                Assert.False(cell.TryGetProperty("sampleSize", out _));
                Assert.False(cell.TryGetProperty("medianHours", out _));
            }
        }
    }

    [Fact]
    [Trait("finding", "M8-ADV-001")]
    public async Task Complementary_suppression_when_suppressed_cells_sum_to_zero_must_not_distinguish_0_from_1_to_4()
    {
        // M8_SPEC.md:72: "Celula suprimida nao diferencia zero de 1-4. Verificar complementacao: se uma unica celula e omitida e o total permitir calcula-la, suprimir tambem celulas complementares ou o total."
        // With 5 distinct candidates ALL in Proposed (Confirmed=0, Declined=0, Cancelled=0, Completed=0):
        // Total=5 and Proposed=5 lets an attacker compute 5 - 5 = 0, proving with 100% certainty all 4 suppressed statuses are 0!
        var job = await CreateJobAsync(title: "Complementary Zero Oracle");
        var entry = job.Stages["Application"].Id;
        var ivStage = job.Stages["HR Interview"].Id;
        var t = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < 5; i++)
        {
            var appId = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, t.AddMinutes(i));
            var candId = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.CandidateUserId).SingleAsync());
            await SeedInterviewRowAsync(job.OrgId, job.JobId, appId, ivStage, candId, job.Admin.UserId, t.AddHours(1), t.AddDays(2).AddHours(i * 2), InterviewStatus.Proposed);
        }

        var raw = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/interviews?period=30d", job.Admin, job.OrgId);
        using var doc = JsonDocument.Parse(raw);
        var totalSuppressed = doc.RootElement.GetProperty("total").GetProperty("suppressed").GetBoolean();
        var proposedSuppressed = doc.RootElement.GetProperty("byStatus").EnumerateArray()
            .Single(x => x.GetProperty("status").GetString() == "Proposed")
            .GetProperty("candidates").GetProperty("suppressed").GetBoolean();

        // If BOTH total (5) and Proposed (5) are revealed while the other 4 statuses are suppressed,
        // subtraction proves all 4 suppressed statuses are exactly 0 (distinguishing 0 from 1..4).
        Assert.True(totalSuppressed || proposedSuppressed,
            $"Subtraction oracle: total and Proposed are BOTH revealed as 5 while remaining 4 statuses are suppressed, proving all 4 are 0. Body: {raw}");
    }

    [Fact(Skip = "Risco aceito M8-ADV-002: ver docs/SECURITY.md")]
    [Trait("finding", "M8-ADV-002")]
    public async Task Nested_period_subtraction_90d_minus_30d_must_not_reconstruct_single_candidate_cohort()
    {
        // M8_SPEC.md:28 & 104: "mudancas de intervalo nao podem ser usadas para revelar uma celula protegida" / "multiplos periodos e filtros nao reconstroem conjunto pequeno".
        var job = await CreateJobAsync(title: "Period Subtraction Attack");
        var entry = job.Stages["Application"].Id;

        // 5 candidates in 30d window (Nov 20, 2026)
        for (var i = 0; i < 5; i++)
            await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, new DateTimeOffset(2026, 11, 20, 10 + i, 0, 0, TimeSpan.Zero));

        // 1 candidate in [31d..90d] band (Oct 15, 2026)
        await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, new DateTimeOffset(2026, 10, 15, 10, 0, 0, TimeSpan.Zero));

        var raw30 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        var raw90 = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=90d", job.Admin, job.OrgId);
        using var d30 = JsonDocument.Parse(raw30);
        using var d90 = JsonDocument.Parse(raw90);

        var s30 = d30.RootElement.GetProperty("applications").GetProperty("suppressed").GetBoolean();
        var s90 = d90.RootElement.GetProperty("applications").GetProperty("suppressed").GetBoolean();
        if (!s30 && !s90)
        {
            var c30 = d30.RootElement.GetProperty("applications").GetProperty("count").GetInt32();
            var c90 = d90.RootElement.GetProperty("applications").GetProperty("count").GetInt32();
            var diff = c90 - c30;
            Assert.False(diff is > 0 and < 5,
                $"90d ({c90}) - 30d ({c30}) = {diff} reconstructs a protected cohort (< 5) in the [31d..90d] band.");
        }
    }

    [Fact(Skip = "Risco aceito M8-ADV-003: ver docs/SECURITY.md")]
    [Trait("finding", "M8-ADV-003")]
    public async Task Overview_minus_single_job_funnel_must_not_reconstruct_suppressed_job()
    {
        var jobA = await CreateJobAsync(title: "Job A Public Size");
        var jobB = await CreateJobAsync(admin: jobA.Admin, orgId: jobA.OrgId, title: "Job B Small Cohort");
        var t = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < 5; i++)
            await SeedCandidateAndApplicationAsync(jobA.OrgId, jobA.JobId, jobA.Stages["Application"].Id, t.AddHours(i));
        await SeedCandidateAndApplicationAsync(jobB.OrgId, jobB.JobId, jobB.Stages["Application"].Id, t.AddHours(10));

        var ovRaw = await GetJsonAsync($"/api/organizations/{jobA.OrgId}/analytics/overview?period=30d", jobA.Admin, jobA.OrgId);
        var aRaw = await GetJsonAsync($"/api/organizations/{jobA.OrgId}/analytics/jobs/{jobA.JobId}/funnel?period=30d", jobA.Admin, jobA.OrgId);
        var bRaw = await GetJsonAsync($"/api/organizations/{jobA.OrgId}/analytics/jobs/{jobB.JobId}/funnel?period=30d", jobA.Admin, jobA.OrgId);

        using var ov = JsonDocument.Parse(ovRaw);
        using var a = JsonDocument.Parse(aRaw);
        using var b = JsonDocument.Parse(bRaw);

        Assert.True(b.RootElement.GetProperty("applied").GetProperty("suppressed").GetBoolean());
        var ovSuppressed = ov.RootElement.GetProperty("applications").GetProperty("suppressed").GetBoolean();
        var aSuppressed = a.RootElement.GetProperty("applied").GetProperty("suppressed").GetBoolean();
        if (!ovSuppressed && !aSuppressed)
        {
            var diff = ov.RootElement.GetProperty("applications").GetProperty("count").GetInt32()
                       - a.RootElement.GetProperty("applied").GetProperty("count").GetInt32();
            Assert.False(diff is > 0 and < 5,
                $"Cross-endpoint subtraction: overview ({ov.RootElement.GetProperty("applications").GetProperty("count").GetInt32()}) - jobA.funnel ({a.RootElement.GetProperty("applied").GetProperty("count").GetInt32()}) = {diff} reconstructs suppressed Job B.");
        }
    }

    [Fact]
    public async Task Closed_UTC_day_excludes_in_progress_day_until_midnight_rollover()
    {
        var job = await CreateJobAsync(title: "Closed UTC Window");
        var entry = job.Stages["Application"].Id;
        var priorDay = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
            await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, priorDay.AddMinutes(i));

        // Add 6th candidate on TODAY (2026-12-01, in-progress UTC day while FakeClock is 2026-12-01T14:00Z)
        await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        var beforeRollover = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        using (var d = JsonDocument.Parse(beforeRollover))
            Assert.Equal(5, d.RootElement.GetProperty("applications").GetProperty("count").GetInt32());

        // Advance past UTC midnight -> 2026-12-02T01:00Z (renew admin session because access token expired)
        FakeClock!.Set(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
        var adminFresh = await LoginAsync(job.Admin.Email) with { UserId = job.Admin.UserId, Email = job.Admin.Email };

        var afterRollover = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", adminFresh, job.OrgId);
        using (var d = JsonDocument.Parse(afterRollover))
            Assert.Equal(6, d.RootElement.GetProperty("applications").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Member_candidate_receives_404_on_own_job_analytics_and_is_excluded_from_org_overview_and_interviews()
    {
        var job = await CreateJobAsync(title: "Member Candidate Conflict");
        var memberCand = await CreateCandidateReadyAsync("Member Candidate");
        var entry = job.Stages["Application"].Id;
        var ivStage = job.Stages["HR Interview"].Id;
        var t = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

        // Candidate applies BEFORE becoming a member of the org (legacy candidacy)
        var ownAppId = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, t, existingUserId: memberCand.Session.UserId);
        await SeedInterviewRowAsync(job.OrgId, job.JobId, ownAppId, ivStage, memberCand.Session.UserId, job.Admin.UserId, t.AddHours(1), t.AddDays(2), InterviewStatus.Proposed);

        // Add 4 OTHER candidates (total = 5 including memberCand, 4 excluding memberCand)
        for (var i = 0; i < 4; i++)
        {
            var appId = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, t.AddHours(i + 1));
            var candId = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.CandidateUserId).SingleAsync());
            await SeedInterviewRowAsync(job.OrgId, job.JobId, appId, ivStage, candId, job.Admin.UserId, t.AddHours(2), t.AddDays(3).AddHours(i * 2), InterviewStatus.Proposed);
        }

        // Now invite memberCand as Recruiter
        await AddMemberSessionAsync(job.Admin, job.OrgId, memberCand.Session, "Recruiter");

        // Job-level analytics MUST return uniform 404 for competing member-candidate
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/funnel?period=30d", memberCand.Session, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/stage-times?period=30d", memberCand.Session, orgHeader: job.OrgId), HttpStatusCode.NotFound);

        // Org-level overview & interviews MUST exclude memberCand's own candidacy -> 4 < 5 -> suppressed!
        var memberOv = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", memberCand.Session, job.OrgId);
        using (var d = JsonDocument.Parse(memberOv))
        {
            Assert.True(d.RootElement.GetProperty("applications").GetProperty("suppressed").GetBoolean());
            Assert.True(d.RootElement.GetProperty("interviews").GetProperty("suppressed").GetBoolean());
        }

        var memberIv = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/interviews?period=30d", memberCand.Session, job.OrgId);
        using (var d = JsonDocument.Parse(memberIv))
            Assert.True(d.RootElement.GetProperty("total").GetProperty("suppressed").GetBoolean());

        // Control: Admin (not a candidate) sees 5
        var adminOv = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/overview?period=30d", job.Admin, job.OrgId);
        using (var d = JsonDocument.Parse(adminOv))
            Assert.Equal(5, d.RootElement.GetProperty("applications").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Analytics_IDOR_RBAC_cross_org_cross_job_inactive_org_PlatformAdmin_and_forbidden_params()
    {
        var jobA = await CreateJobAsync(title: "Org A Analytics");
        var jobB = await CreateJobAsync(title: "Org B Analytics");
        var recruiterA = await CreateRecruiterAsync(jobA.Admin, jobA.OrgId, "Recruiter A");
        var outsider = await CreateSessionAsync();

        var routes = new[]
        {
            $"/api/organizations/{jobA.OrgId}/analytics/overview?period=30d",
            $"/api/organizations/{jobA.OrgId}/analytics/jobs/{jobA.JobId}/funnel?period=30d",
            $"/api/organizations/{jobA.OrgId}/analytics/jobs/{jobA.JobId}/stage-times?period=30d",
            $"/api/organizations/{jobA.OrgId}/analytics/interviews?period=30d"
        };

        // 1. Unauthenticated -> 401 + no-store (JWT Bearer challenge returns empty body, not problem+json)
        foreach (var r in routes)
        {
            using var unauth = await SendAsync(HttpMethod.Get, r, null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            AssertNoStore(unauth);
        }

        // 2. Recruiter of Org A allowed -> 200 + no-store
        foreach (var r in routes)
        {
            using var res = await SendAsync(HttpMethod.Get, r, recruiterA, orgHeader: jobA.OrgId);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            AssertNoStore(res);
        }

        // 3. Outsider, Org B admin, mismatched X-Organization-Id -> uniform 404
        foreach (var r in routes)
        {
            AssertProblemJson(await SendAsync(HttpMethod.Get, r, outsider, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Get, r, jobB.Admin, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Get, r, jobB.Admin, orgHeader: jobB.OrgId), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Get, r, jobA.Admin, orgHeader: jobB.OrgId), HttpStatusCode.NotFound);
        }

        // 4. Cross-job: jobB under orgA -> 404
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/analytics/jobs/{jobB.JobId}/funnel?period=30d", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/analytics/jobs/{jobB.JobId}/stage-times?period=30d", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);

        // 5. Forbidden query parameters -> 400 + no-store
        var badQueries = new[]
        {
            "?period=7d", "?period=366d", "?period=30d&period=90d",
            "?period=30d&candidateId=" + Guid.NewGuid(),
            "?period=30d&applicationId=" + Guid.NewGuid(),
            "?period=30d&userId=" + Guid.NewGuid(),
            "?period=30d&email=test@example.test",
            "?period=30d&sort=score",
            "?period=30d&minScore=5"
        };
        foreach (var q in badQueries)
            AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/analytics/overview{q}", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.BadRequest);

        // 6. PlatformAdmin has NO bypass -> 404 on analytics, members, audit-events
        var (pfFactory, pfClient, pfAdmin) = await CreatePlatformAdminHostAsync();
        try
        {
            foreach (var r in routes.Concat([$"/api/organizations/{jobA.OrgId}/members", $"/api/organizations/{jobA.OrgId}/audit-events"]))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, r);
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", pfAdmin.AccessToken);
                req.Headers.Add("X-Organization-Id", jobA.OrgId.ToString());
                using var res = await pfClient.SendAsync(req);
                AssertProblemJson(res, HttpStatusCode.NotFound);
            }
        }
        finally
        {
            pfClient.Dispose();
            await pfFactory.DisposeAsync();
        }

        // 7. Removed recruiter -> 404
        var recMembershipId = await GetMembershipIdAsync(jobA.Admin, jobA.OrgId, recruiterA.Email);
        using (var rem = await SendAsync(HttpMethod.Delete, $"/api/organizations/{jobA.OrgId}/members/{recMembershipId}", jobA.Admin, orgHeader: jobA.OrgId))
            Assert.Equal(HttpStatusCode.NoContent, rem.StatusCode);
        foreach (var r in routes)
            AssertProblemJson(await SendAsync(HttpMethod.Get, r, recruiterA, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);

        // 8. Inactive org -> 404 even for Admin
        await InDbAsync(db => db.Organizations.Where(o => o.Id == jobA.OrgId).ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false)));
        foreach (var r in routes)
            AssertProblemJson(await SendAsync(HttpMethod.Get, r, jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Stage_times_computes_exact_median_hours_from_movements_omits_mean_and_handles_correction_and_open_apps()
    {
        var job = await CreateJobAsync(title: "Stage Times Accuracy");
        var entry = job.Stages["Application"].Id;
        var screening = job.Stages["Resume Screening"].Id;
        var assessment = job.Stages["Assessment"].Id;
        var baseTime = new DateTimeOffset(2026, 11, 10, 0, 0, 0, TimeSpan.Zero);

        // 5 candidates with Application durations: 2h, 4h, 10h, 20h, 40h -> median = 10h
        int[] hours = [2, 4, 10, 20, 40];
        foreach (var h in hours)
        {
            var appId = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, baseTime);
            // Move Application -> Screening at +h hours, then Screening -> Assessment at +h+6 hours (overwriting StageEnteredAt!)
            await SeedMovementAsync(job.OrgId, job.JobId, appId, entry, screening, ApplicationStatus.Active, ApplicationStatus.Active, job.Admin.UserId, baseTime.AddHours(h));
            await SeedMovementAsync(job.OrgId, job.JobId, appId, screening, assessment, ApplicationStatus.Active, ApplicationStatus.Active, job.Admin.UserId, baseTime.AddHours(h + 6));
        }

        // 6th candidate STILL in Application (incomplete -> must be excluded, sampleSize stays 5)
        await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, baseTime);

        var raw = await GetJsonAsync($"/api/organizations/{job.OrgId}/analytics/jobs/{job.JobId}/stage-times?period=30d", job.Admin, job.OrgId);
        Assert.DoesNotContain("mean", raw, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(raw);
        var entryCell = doc.RootElement.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "Application");
        Assert.False(entryCell.GetProperty("suppressed").GetBoolean());
        Assert.Equal(5, entryCell.GetProperty("sampleSize").GetInt32());
        Assert.Equal(10, entryCell.GetProperty("medianHours").GetInt32());

        var screenCell = doc.RootElement.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "ResumeScreening");
        Assert.False(screenCell.GetProperty("suppressed").GetBoolean());
        Assert.Equal(5, screenCell.GetProperty("sampleSize").GetInt32());
        Assert.Equal(6, screenCell.GetProperty("medianHours").GetInt32());
    }

    private async Task<string> GetJsonAsync(string path, Session caller, Guid orgId)
    {
        using var res = await SendAsync(HttpMethod.Get, path, caller, orgHeader: orgId);
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"GET {path} failed: {(int)res.StatusCode} {body}");
        AssertNoStore(res);
        return body;
    }
}
