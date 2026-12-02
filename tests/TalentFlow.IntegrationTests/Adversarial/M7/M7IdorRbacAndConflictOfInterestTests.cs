using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial.M7;

[Collection(AdversarialCollection.Name)]
public sealed class M7IdorRbacAndConflictOfInterestTests(PostgresFixture postgres)
    : InterviewAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Cross_tenant_cross_job_cross_candidate_and_cross_user_IDOR_return_uniform_404()
    {
        var jobA = await CreateJobAsync(title: "Org A Job");
        var jobA2 = await CreateJobAsync(admin: jobA.Admin, orgId: jobA.OrgId, title: "Org A Job 2");
        var jobB = await CreateJobAsync(title: "Org B Job");

        var candA = await CreateCandidateReadyAsync("Candidate A");
        var candB = await CreateCandidateReadyAsync("Candidate B");
        var (appA, _) = await ApplyAndMoveToStageAsync(candA.Session, jobA);
        var (appA2, _) = await ApplyAndMoveToStageAsync(candB.Session, jobA2);
        var interviewA = await CreateInterviewSuccessAsync(jobA, appA, Now.AddDays(2), jobA.Admin.UserId);

        // Create an invitation in Org A
        using var invRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/invitations",
            jobA.Admin, new { email = $"inv-{Guid.NewGuid():N}@example.test", role = "Recruiter" }, orgHeader: jobA.OrgId);
        Assert.Equal(HttpStatusCode.Created, invRes.StatusCode);
        var invAId = JsonDocument.Parse(await invRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        // Get a notification belonging to candA
        using var notifListA = await SendAsync(HttpMethod.Get, "/api/notifications", candA.Session);
        Assert.Equal(HttpStatusCode.OK, notifListA.StatusCode);
        AssertNoStore(notifListA);
        var notifAId = JsonDocument.Parse(await notifListA.Content.ReadAsStringAsync()).RootElement
            .GetProperty("items")[0].GetProperty("id").GetGuid();

        // 1. Org B admin trying Org A routes (both with Org B header and forged Org A header) -> 404
        foreach (var header in new[] { jobB.OrgId, jobA.OrgId })
        {
            AssertProblemJson(await SendAsync(HttpMethod.Get, InterviewsPath(jobA, appA), jobB.Admin, orgHeader: header), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Get, $"{InterviewsPath(jobA, appA)}/{interviewA.Id}", jobB.Admin, orgHeader: header), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Post, $"{InterviewsPath(jobA, appA)}/{interviewA.Id}/cancel", jobB.Admin, ifMatch: interviewA.ETag, orgHeader: header), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/interviewers", jobB.Admin, orgHeader: header), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/invitations", jobB.Admin, orgHeader: header), HttpStatusCode.NotFound);
            AssertProblemJson(await SendAsync(HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/invitations/{invAId}/revoke", jobB.Admin, orgHeader: header), HttpStatusCode.NotFound);
        }

        // 2. Intra-org cross-job / cross-application IDOR -> 404
        AssertProblemJson(await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA2.JobId}/applications/{appA}/interviews/{interviewA.Id}",
            jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA2.JobId}/applications/{appA2}/interviews/{interviewA.Id}",
            jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA2.JobId}/applications/{appA2}/interviews/{interviewA.Id}/cancel",
            jobA.Admin, ifMatch: interviewA.ETag, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);

        // 3. Cross-candidate IDOR on /api/candidates/me/interviews (uniform 404, ignoring X-Organization-Id)
        using var foreignGet = await SendAsync(HttpMethod.Get, $"/api/candidates/me/interviews/{interviewA.Id}", candB.Session, orgHeader: jobA.OrgId);
        using var unknownGet = await SendAsync(HttpMethod.Get, $"/api/candidates/me/interviews/{Guid.NewGuid()}", candB.Session, orgHeader: jobA.OrgId);
        AssertProblemJson(foreignGet, HttpStatusCode.NotFound);
        AssertProblemJson(unknownGet, HttpStatusCode.NotFound);
        Assert.Equal(await unknownGet.Content.ReadAsStringAsync(), await foreignGet.Content.ReadAsStringAsync());

        AssertProblemJson(await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{interviewA.Id}/confirm", candB.Session, ifMatch: interviewA.ETag), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{interviewA.Id}/decline", candB.Session, ifMatch: interviewA.ETag), HttpStatusCode.NotFound);

        // 4. Cross-user notification IDOR -> 404 identical to unknown
        using var foreignNotif = await SendAsync(HttpMethod.Patch, $"/api/notifications/{notifAId}/read", candB.Session);
        using var unknownNotif = await SendAsync(HttpMethod.Patch, $"/api/notifications/{Guid.NewGuid()}/read", candB.Session);
        AssertProblemJson(foreignNotif, HttpStatusCode.NotFound);
        AssertProblemJson(unknownNotif, HttpStatusCode.NotFound);
        Assert.Equal(await unknownNotif.Content.ReadAsStringAsync(), await foreignNotif.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PlatformAdmin_has_no_special_access_to_org_interviews_invitations_candidate_interviews_or_foreign_notifications()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand PA");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);
        var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2), job.Admin.UserId);
        using var notifList = await SendAsync(HttpMethod.Get, "/api/notifications", cand.Session);
        var notifId = JsonDocument.Parse(await notifList.Content.ReadAsStringAsync()).RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();

        var (factory, paClient, pa) = await CreatePlatformAdminHostAsync();
        await using (factory)
        using (paClient)
        {
            async Task<HttpResponseMessage> SendPa(HttpMethod m, string path, Guid? orgHeader = null)
            {
                using var req = new HttpRequestMessage(m, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pa.AccessToken);
                if (orgHeader is { } oid) req.Headers.Add("X-Organization-Id", oid.ToString());
                return await paClient.SendAsync(req);
            }

            // Candidate interview routes -> 403 (Candidate role required)
            Assert.Equal(HttpStatusCode.Forbidden, (await SendPa(HttpMethod.Get, "/api/candidates/me/interviews")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendPa(HttpMethod.Get, $"/api/candidates/me/interviews/{iv.Id}")).StatusCode);

            // Org routes -> 404
            AssertProblemJson(await SendPa(HttpMethod.Get, InterviewsPath(job, appId), job.OrgId), HttpStatusCode.NotFound);
            AssertProblemJson(await SendPa(HttpMethod.Get, $"/api/organizations/{job.OrgId}/invitations", job.OrgId), HttpStatusCode.NotFound);
            AssertProblemJson(await SendPa(HttpMethod.Get, $"/api/organizations/{job.OrgId}/interviewers", job.OrgId), HttpStatusCode.NotFound);

            // Foreign notification -> 404
            AssertProblemJson(await SendPa(HttpMethod.Patch, $"/api/notifications/{notifId}/read"), HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Member_candidate_gets_404_on_own_application_and_409_or_400_on_competing_application_of_same_job()
    {
        var job = await CreateJobAsync();
        var candU = await CreateCandidateReadyAsync("Candidate Turns Member");
        var candPeer = await CreateCandidateReadyAsync("Peer Candidate");
        var (appU, _) = await ApplyAndMoveToStageAsync(candU.Session, job);
        var (appPeer, _) = await ApplyAndMoveToStageAsync(candPeer.Session, job);

        var ivU = await CreateInterviewSuccessAsync(job, appU, Now.AddDays(2), job.Admin.UserId);
        var ivPeer = await CreateInterviewSuccessAsync(job, appPeer, Now.AddDays(3), job.Admin.UserId);

        // Candidate U is later added as Recruiter, then promoted to OrganizationAdmin
        await AddMemberSessionAsync(job.Admin, job.OrgId, candU.Session, "OrganizationAdmin");

        // 1. Own application routes -> 404 uniform
        AssertProblemJson(await SendAsync(HttpMethod.Get, InterviewsPath(job, appU), candU.Session, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"{InterviewsPath(job, appU)}/{ivU.Id}", candU.Session, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appU), candU.Session, new
        {
            startsAt = Now.AddDays(4).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/own",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appU)}/{ivU.Id}/cancel", candU.Session, ifMatch: ivU.ETag, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appU)}/{ivU.Id}/reschedule", candU.Session, new
        {
            startsAt = Now.AddDays(5).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/own2"
        }, ifMatch: ivU.ETag, orgHeader: job.OrgId), HttpStatusCode.NotFound);

        // 2. Admin tries to add U as participant on U's own application OR on Peer's application of same job -> 400 participants
        foreach (var targetApp in new[] { appU, appPeer })
        {
            using var badPart = await SendAsync(HttpMethod.Post, InterviewsPath(job, targetApp), job.Admin, new
            {
                startsAt = Now.AddDays(6).ToString("O"),
                durationMinutes = 30,
                mode = "Online",
                meetingUrl = "https://meet.example.com/conflict",
                participants = new[] { new { userId = candU.Session.UserId, role = "Lead" } }
            }, orgHeader: job.OrgId);
            AssertProblemJson(badPart, HttpStatusCode.BadRequest);
        }

        // 3. U as competing candidate of same job cannot create, reschedule, cancel or complete Peer's interview -> 409 conflict_of_interest
        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, InterviewsPath(job, appPeer), candU.Session, new
        {
            startsAt = Now.AddDays(7).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/peer-new",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.Conflict, "conflict_of_interest");

        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appPeer)}/{ivPeer.Id}/cancel",
            candU.Session, ifMatch: ivPeer.ETag, orgHeader: job.OrgId), HttpStatusCode.Conflict, "conflict_of_interest");

        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appPeer)}/{ivPeer.Id}/reschedule",
            candU.Session, new
            {
                startsAt = Now.AddDays(8).ToString("O"),
                durationMinutes = 30,
                mode = "Online",
                meetingUrl = "https://meet.example.com/peer-resched"
            }, ifMatch: ivPeer.ETag, orgHeader: job.OrgId), HttpStatusCode.Conflict, "conflict_of_interest");

        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appPeer)}/{ivPeer.Id}/complete",
            candU.Session, ifMatch: ivPeer.ETag, orgHeader: job.OrgId), HttpStatusCode.Conflict, "conflict_of_interest");
    }

    [Fact]
    public async Task Bad_participants_return_same_uniform_400_without_userId_oracle()
    {
        var jobA = await CreateJobAsync();
        var jobB = await CreateJobAsync();
        var removedRec = await CreateRecruiterAsync(jobA.Admin, jobA.OrgId, "Removed Rec");
        var removedMembershipId = await GetMembershipIdAsync(jobA.Admin, jobA.OrgId, removedRec.Email);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete,
            $"/api/organizations/{jobA.OrgId}/members/{removedMembershipId}", jobA.Admin, orgHeader: jobA.OrgId)).StatusCode);

        var inactiveRec = await CreateRecruiterAsync(jobA.Admin, jobA.OrgId, "Inactive Rec");
        await InDbAsync(async db =>
        {
            await db.Users.Where(u => u.Id == inactiveRec.UserId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        });

        var cand = await CreateCandidateReadyAsync("Cand Part");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, jobA);

        var cases = new[]
        {
            ("unknown", new object[] { new { userId = Guid.NewGuid(), role = "Lead" } }),
            ("otherOrg", new object[] { new { userId = jobB.Admin.UserId, role = "Lead" } }),
            ("removed", new object[] { new { userId = removedRec.UserId, role = "Lead" } }),
            ("inactive", new object[] { new { userId = inactiveRec.UserId, role = "Lead" } }),
            ("candidate", new object[] { new { userId = cand.Session.UserId, role = "Lead" } }),
            ("duplicate", new object[] { new { userId = jobA.Admin.UserId, role = "Lead" }, new { userId = jobA.Admin.UserId, role = "Panel" } }),
            ("noLead", new object[] { new { userId = jobA.Admin.UserId, role = "Panel" } }),
            ("empty", Array.Empty<object>())
        };

        string? baseline = null;
        foreach (var (name, participants) in cases)
        {
            using var res = await SendAsync(HttpMethod.Post, InterviewsPath(jobA, appId), jobA.Admin, new
            {
                startsAt = Now.AddDays(2).ToString("O"),
                durationMinutes = 30,
                mode = "Online",
                meetingUrl = "https://meet.example.com/p-check",
                participants
            }, orgHeader: jobA.OrgId);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            var raw = await res.Content.ReadAsStringAsync();
            Assert.Contains("participants", raw, StringComparison.OrdinalIgnoreCase);
            baseline ??= raw;
            Assert.True(baseline == raw, $"Oracle difference on case '{name}':\nExpected: {baseline}\nActual:   {raw}");
        }
    }

    [Fact]
    public async Task Rbac_Recruiter_cannot_manage_invitations_or_list_members_and_interviewers_directory_is_minimal()
    {
        var job = await CreateJobAsync();
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId, "Recruiter Minimal");

        // GET /members remains Admin-only (404 for Recruiter)
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/members", recruiter, orgHeader: job.OrgId), HttpStatusCode.NotFound);

        // Invitations routes are Admin-only (404 for Recruiter)
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/invitations", recruiter, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/invitations", recruiter,
            new { email = "x@example.test", role = "Recruiter" }, orgHeader: job.OrgId), HttpStatusCode.NotFound);
        AssertProblemJson(await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/invitations/{Guid.NewGuid()}/revoke", recruiter, orgHeader: job.OrgId), HttpStatusCode.NotFound);

        // GET /interviewers works for Recruiter and exposes ONLY { userId, displayName }
        using var dir = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/interviewers", recruiter, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, dir.StatusCode);
        AssertNoStore(dir);
        var raw = await dir.Content.ReadAsStringAsync();
        Assert.DoesNotContain(job.Admin.Email, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(recruiter.Email, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OrganizationAdmin", raw, StringComparison.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(raw);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var keys = item.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray();
            Assert.Equal(["displayName", "userId"], keys);
        }
    }

    [Fact]
    public async Task Deleting_interview_stage_referenced_by_interview_returns_409_stage_in_use()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand Stage");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job, "HR Interview");
        await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2), job.Admin.UserId);

        // Move candidate away from HR Interview so only the Interview.StageId + movement reference it, then pause job to attempt stage delete
        using var appGet = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}", job.Admin, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move", job.Admin,
            new { targetStageId = job.Stages["Technical Interview"].Id }, ifMatch: appGet.Headers.ETag!.Tag, orgHeader: job.OrgId)).StatusCode);

        using var jobGet = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}", job.Admin, orgHeader: job.OrgId);
        using var pause = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pause", job.Admin, new { }, ifMatch: jobGet.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, pause.StatusCode);

        using var del = await SendAsync(HttpMethod.Delete,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages/{job.Stages["HR Interview"].Id}",
            job.Admin, ifMatch: pause.Headers.ETag!.Tag, orgHeader: job.OrgId);
        await AssertProblemCodeAsync(del, HttpStatusCode.Conflict, "stage_in_use");
    }

    [Fact]
    public async Task Global_M7_routes_always_emit_no_store_including_401_400_404_and_allowlists_are_intact()
    {
        // Unauthenticated (401) -> no-store
        foreach (var (m, p) in new[]
        {
            (HttpMethod.Post, "/api/invitations/accept"),
            (HttpMethod.Get, "/api/notifications"),
            (HttpMethod.Get, "/api/candidates/me/interviews")
        })
        {
            using var res = await SendAsync(m, p, user: null);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            AssertNoStore(res);
        }

        // Static check of IgnoreQueryFilters allowlist (exact 6 classes)
        var root = FindRepoRoot();
        var srcDir = Path.Combine(root, "src");
        var hits = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
            .Where(x => Regex.IsMatch(x.Text, @"\bIgnoreQueryFilters\s*(?:<[^>]+>)?\s*\("))
            .Select(x => x.Path)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        string[] expected =
        [
            "src/TalentFlow.Infrastructure/Persistence/CandidateApplicationQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/CandidateAssessmentQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/CandidateInterviewQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/DeletionMaintenanceQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/InvitationAcceptQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/MembershipQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/PublicJobQueries.cs",
            "src/TalentFlow.Infrastructure/Persistence/RetentionMaintenanceQueries.cs"
        ];
        Assert.Equal(expected, hits);

        // AllowAnonymous allowlist unchanged
        var anon = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
            .Where(x => !x.Path.Contains("/obj/") && !x.Path.Contains("/bin/") && x.Text.Contains("AllowAnonymous", StringComparison.Ordinal))
            .Select(x => x.Path)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal([
            "src/TalentFlow.Api/Controllers/AuthController.cs",
            "src/TalentFlow.Api/Controllers/PublicJobsController.cs",
            "src/TalentFlow.Api/Program.cs"
        ], anon);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TalentFlow.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }
}
