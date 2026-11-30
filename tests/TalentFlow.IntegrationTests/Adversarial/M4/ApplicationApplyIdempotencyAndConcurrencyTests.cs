using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.IntegrationTests.Adversarial.M4;

[Collection(AdversarialCollection.Name)]
public sealed class ApplicationApplyIdempotencyAndConcurrencyTests(PostgresFixture postgres) : ApplicationAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Apply_succeeds_for_open_published_job_and_returns_uniform_404_for_all_non_open_states()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var inactiveOrg = await CreateOrgAsync(admin);

        var openJob = await CreatePublishedJobAsync(admin, org.Id, "Open Published");

        // Draft
        using var draftRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs", admin, new
        {
            title = "Draft Job", description = "Desc.", location = "Remote", workMode = "Remote", employmentType = "FullTime", seniority = "Mid", showSalary = false
        }, orgHeader: org.Id);
        var draftId = JsonDocument.Parse(await draftRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        // Paused
        var pausedJob = await CreatePublishedJobAsync(admin, org.Id, "Paused Job");
        using (var p = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{pausedJob.JobId}/pause", admin, new { }, pausedJob.JobETag, org.Id))
            Assert.Equal(HttpStatusCode.OK, p.StatusCode);

        // Closed
        var closedJob = await CreatePublishedJobAsync(admin, org.Id, "Closed Job");
        using (var c = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{closedJob.JobId}/close", admin, new { }, closedJob.JobETag, org.Id))
            Assert.Equal(HttpStatusCode.OK, c.StatusCode);

        // Archived
        var archivedJob = await CreatePublishedJobAsync(admin, org.Id, "Archived Job");
        string closeTag;
        using (var c = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{archivedJob.JobId}/close", admin, new { }, archivedJob.JobETag, org.Id))
            closeTag = c.Headers.ETag!.Tag;
        using (var a = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{archivedJob.JobId}/archive", admin, new { }, closeTag, org.Id))
            Assert.Equal(HttpStatusCode.OK, a.StatusCode);

        // Expired Published
        var expiredJob = await CreatePublishedJobAsync(admin, org.Id, "Expired Job", closesAt: DateTimeOffset.UtcNow.AddDays(5));
        await InDbAsync(db => db.Jobs.IgnoreQueryFilters().Where(j => j.Id == expiredJob.JobId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.ClosesAt, DateTimeOffset.UtcNow.AddMinutes(-2))));

        // Published of inactive org
        var inactiveOrgJob = await CreatePublishedJobAsync(admin, inactiveOrg.Id, "Inactive Org Job");
        await InDbAsync(db => db.Organizations.Where(o => o.Id == inactiveOrg.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false)));

        var candidate = await CreateCandidateReadyAsync();

        // Apply to open published job -> 201 Created + ETag + no-store.
        var (appId, etag) = await ApplySuccessAsync(candidate.Session, openJob.JobId);
        Assert.NotEqual(Guid.Empty, appId);
        Assert.False(string.IsNullOrWhiteSpace(etag));

        // All non-open states and unknown GUID return identical uniform 404 Problem Details.
        using var unknown = await SendAsync(HttpMethod.Post, $"/api/jobs/{Guid.NewGuid()}/applications", candidate.Session, new { });
        AssertProblemJson(unknown, HttpStatusCode.NotFound);
        var baseline = await unknown.Content.ReadAsStringAsync();

        foreach (var hiddenId in new[] { draftId, pausedJob.JobId, closedJob.JobId, archivedJob.JobId, expiredJob.JobId, inactiveOrgJob.JobId })
        {
            using var res = await SendAsync(HttpMethod.Post, $"/api/jobs/{hiddenId}/applications", candidate.Session, new { });
            AssertProblemJson(res, HttpStatusCode.NotFound);
            Assert.Equal(baseline, await res.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Duplicate_apply_and_reapply_after_withdraw_return_409_and_concurrent_posts_create_exactly_one()
    {
        var job1 = await CreatePublishedJobAsync(title: "Concurrent No Key");
        var job2 = await CreatePublishedJobAsync(job1.Admin, job1.OrgId, "Concurrent Same Key");
        var candidate = await CreateCandidateReadyAsync();

        // 1. Concurrent 4 POSTs without Idempotency-Key -> strictly 1x201 and 3x409, 1 DB row, 1 Applied event.
        var gate1 = new TaskCompletionSource();
        var tasks1 = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await gate1.Task;
            return await SendAsync(HttpMethod.Post, $"/api/jobs/{job1.JobId}/applications", candidate.Session, new { coverLetter = "Race" });
        })).ToArray();
        gate1.SetResult();
        var res1 = await Task.WhenAll(tasks1);
        Guid app1Id;
        string app1Tag;
        try
        {
            var created = Assert.Single(res1, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Equal(3, res1.Count(r => r.StatusCode == HttpStatusCode.Conflict));
            foreach (var c in res1.Where(r => r.StatusCode == HttpStatusCode.Conflict))
            {
                AssertProblemJson(c, HttpStatusCode.Conflict);
                Assert.Contains("application_already_exists", await c.Content.ReadAsStringAsync());
            }
            app1Id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            app1Tag = created.Headers.ETag!.Tag;
        }
        finally { foreach (var r in res1) r.Dispose(); }

        Assert.Equal(1, await InDbAsync(db => db.Applications.IgnoreQueryFilters().CountAsync(a => a.JobId == job1.JobId && a.CandidateUserId == candidate.Session.UserId)));
        Assert.Equal(1, await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters().CountAsync(e => e.ApplicationId == app1Id)));

        // Withdraw then attempt reapply -> 409 application_withdrawn, still only 1 row.
        using (var w = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app1Id}/withdraw", candidate.Session, new { reason = "Changed mind" }, ifMatch: app1Tag))
            Assert.Equal(HttpStatusCode.OK, w.StatusCode);

        using (var reapply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job1.JobId}/applications", candidate.Session, new { coverLetter = "Second try" }))
        {
            AssertProblemJson(reapply, HttpStatusCode.Conflict);
            Assert.Contains("application_withdrawn", await reapply.Content.ReadAsStringAsync());
        }
        Assert.Equal(1, await InDbAsync(db => db.Applications.IgnoreQueryFilters().CountAsync(a => a.JobId == job1.JobId && a.CandidateUserId == candidate.Session.UserId)));

        // 2. Concurrent 4 POSTs with the SAME Idempotency-Key -> strictly 1x201 + 3x200 returning the EXACT same id, 1 DB row, 1 Applied event.
        var sharedKey = $"idem-{Guid.NewGuid():N}";
        var gate2 = new TaskCompletionSource();
        var tasks2 = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await gate2.Task;
            return await SendAsync(HttpMethod.Post, $"/api/jobs/{job2.JobId}/applications", candidate.Session,
                new { coverLetter = "Idempotent race" }, idempotencyKey: sharedKey);
        })).ToArray();
        gate2.SetResult();
        var res2 = await Task.WhenAll(tasks2);
        try
        {
            Assert.Equal(1, res2.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(3, res2.Count(r => r.StatusCode == HttpStatusCode.OK));
            var ids = new HashSet<Guid>();
            foreach (var r in res2)
            {
                AssertNoStore(r);
                ids.Add(JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());
            }
            var winnerId = Assert.Single(ids);
            Assert.Equal(1, await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters().CountAsync(e => e.ApplicationId == winnerId)));
        }
        finally { foreach (var r in res2) r.Dispose(); }
    }

    [Fact]
    public async Task Idempotency_key_scopes_to_user_and_job_rejects_mismatched_body_with_422_and_validates_format()
    {
        var jobA = await CreatePublishedJobAsync(title: "Idem Job A");
        var jobB = await CreatePublishedJobAsync(jobA.Admin, jobA.OrgId, "Idem Job B");
        var candA = await CreateCandidateReadyAsync();
        var candB = await CreateCandidateReadyAsync();

        var key = $"key-{Guid.NewGuid():N}";
        var (appA1Id, _) = await ApplySuccessAsync(candA.Session, jobA.JobId, coverLetter: "Original", shareContactInfo: true, shareProfileDetails: true, idempotencyKey: key);

        // Same user, same job, same key, same body -> 200 replay with exact same id.
        using (var replay = await SendAsync(HttpMethod.Post, $"/api/jobs/{jobA.JobId}/applications", candA.Session,
            new { coverLetter = "Original", shareContactInfo = true, shareProfileDetails = true }, idempotencyKey: key))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            AssertNoStore(replay);
            Assert.Equal(appA1Id, JsonDocument.Parse(await replay.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());
        }

        // Same key with ANY changed body field -> 422 idempotency_key_reused.
        foreach (var mutated in new object[]
        {
            new { coverLetter = "Changed", shareContactInfo = true, shareProfileDetails = true },
            new { coverLetter = "Original", shareContactInfo = false, shareProfileDetails = true },
            new { coverLetter = "Original", shareContactInfo = true, shareProfileDetails = false }
        })
        {
            using var mismatch = await SendAsync(HttpMethod.Post, $"/api/jobs/{jobA.JobId}/applications", candA.Session, mutated, idempotencyKey: key);
            AssertProblemJson(mismatch, (HttpStatusCode)422);
            Assert.Contains("idempotency_key_reused", await mismatch.Content.ReadAsStringAsync());
        }

        // Same key by ANOTHER candidate on same job -> 201 (isolated per user, never leaks A's application!).
        var (appBId, _) = await ApplySuccessAsync(candB.Session, jobA.JobId, coverLetter: "Different user", idempotencyKey: key);
        Assert.NotEqual(appA1Id, appBId);

        // Same key by SAME candidate on ANOTHER job -> 201 (scoped to (user, job, key)).
        var (appA2Id, _) = await ApplySuccessAsync(candA.Session, jobB.JobId, coverLetter: "Different job", idempotencyKey: key);
        Assert.NotEqual(appA1Id, appA2Id);

        // Oversized key (>64 chars) -> 400 without echo.
        var badKey = "SENTINEL_IDEM_" + new string('k', 60);
        using (var badRes = await SendAsync(HttpMethod.Post, $"/api/jobs/{jobB.JobId}/applications", candB.Session, new { }, idempotencyKey: badKey))
        {
            AssertProblemJson(badRes, HttpStatusCode.BadRequest);
            Assert.DoesNotContain("SENTINEL_IDEM_", await badRes.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("finding", "M4-ADV-002")]
    public async Task Idempotency_replay_after_job_closes_should_return_200_own_application_instead_of_404()
    {
        // M4_SPEC.md:49 makes M4_DESIGN_REVIEW.md I3 binding:
        // "Replays exatos retornam somente o recurso do mesmo CandidateUserId e o status/body persistido, sem criar evento,
        // contabilizar nova candidatura ou revalidar a disponibilidade atual da vaga de forma que perca a resposta após timeout."
        // "replay após fechamento da vaga recupera somente a aplicação própria."
        var job = await CreatePublishedJobAsync(title: "Close Before Replay");
        var cand = await CreateCandidateReadyAsync();
        var key = $"replay-{Guid.NewGuid():N}";
        var (appId, _) = await ApplySuccessAsync(cand.Session, job.JobId, coverLetter: "Before close", idempotencyKey: key);

        // Job closes right after the candidate's first request committed (e.g. client timed out and retries).
        using (var close = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/close", job.Admin, new { }, job.JobETag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, close.StatusCode);

        using var retry = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = "Before close" }, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(appId, JsonDocument.Parse(await retry.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData(1, "close")]
    [InlineData(2, "close")]
    [InlineData(3, "pause")]
    [InlineData(4, "pause")]
    public async Task Concurrent_apply_versus_job_transition_serializes_without_deadlock_or_inconsistent_state(int iteration, string action)
    {
        var job = await CreatePublishedJobAsync(title: $"Transition Concurrency {action} {iteration}");
        var cand = await CreateCandidateReadyAsync();

        var gate = new TaskCompletionSource();
        var applyTask = Task.Run(async () =>
        {
            await gate.Task;
            return await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { coverLetter = $"iter {iteration}" });
        });
        var transitionTask = Task.Run(async () =>
        {
            await gate.Task;
            return await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/{action}", job.Admin,
                new { reason = "race" }, ifMatch: job.JobETag, orgHeader: job.OrgId);
        });
        gate.SetResult();

        using var applyRes = await applyTask;
        using var transRes = await transitionTask;

        Assert.Equal(HttpStatusCode.OK, transRes.StatusCode);
        Assert.True(applyRes.StatusCode is HttpStatusCode.Created or HttpStatusCode.NotFound,
            $"Unexpected apply status {(int)applyRes.StatusCode} during concurrent {action}: {await applyRes.Content.ReadAsStringAsync()}");

        var appCount = await InDbAsync(db => db.Applications.IgnoreQueryFilters()
            .CountAsync(a => a.JobId == job.JobId && a.CandidateUserId == cand.Session.UserId));
        Assert.Equal(applyRes.StatusCode == HttpStatusCode.Created ? 1 : 0, appCount);

        var expectedStatus = action == "close" ? JobStatus.Closed : JobStatus.Paused;
        var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == job.JobId));
        Assert.Equal(expectedStatus, dbJob.Status);
    }

    [Fact]
    public async Task Apply_blocked_on_job_FOR_SHARE_returns_404_when_job_is_closed_and_archived_under_FOR_UPDATE()
    {
        var job = await CreatePublishedJobAsync(title: "Deterministic Lock Job");
        var cand = await CreateCandidateReadyAsync();

        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"Jobs\" WHERE \"Id\" = @j FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("j", job.JobId);
            await lockCmd.ExecuteScalarAsync();
        }

        var applyTask = Task.Run(() => SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { }));

        var blocked = false;
        for (var i = 0; i < 100 && !blocked && !applyTask.IsCompleted; i++)
        {
            await using var probe = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks WHERE NOT granted", conn, tx);
            blocked = Convert.ToInt32(await probe.ExecuteScalarAsync()) > 0;
            if (!blocked) await Task.Delay(50);
        }
        if (!blocked && applyTask.IsCompleted)
        {
            using var earlyRes = await applyTask;
            Assert.Fail($"Apply completed while Jobs FOR UPDATE lock was held! Status={(int)earlyRes.StatusCode} Body={await earlyRes.Content.ReadAsStringAsync()}");
        }
        if (!blocked)
        {
            var dump = new List<string>();
            await using var diag = new NpgsqlCommand(
                "SELECT pid, state, coalesce(wait_event_type,''), coalesce(wait_event,''), left(query, 120) FROM pg_stat_activity WHERE datname = current_database()", conn, tx);
            await using var r = await diag.ExecuteReaderAsync();
            while (await r.ReadAsync()) dump.Add($"{r.GetInt32(0)}|{r.GetString(1)}|{r.GetString(2)}|{r.GetString(3)}|{r.GetString(4)}");
            Assert.Fail("Apply never blocked on Jobs FOR SHARE. pg_stat_activity:\n" + string.Join("\n", dump));
        }
        Assert.False(applyTask.IsCompleted);

        await using (var closeCmd = new NpgsqlCommand("UPDATE \"Jobs\" SET \"Status\" = 'Archived', \"ClosedAt\" = now() WHERE \"Id\" = @j", conn, tx))
        {
            closeCmd.Parameters.AddWithValue("j", job.JobId);
            Assert.Equal(1, await closeCmd.ExecuteNonQueryAsync());
        }
        await tx.CommitAsync();

        using var applyRes = await applyTask.WaitAsync(TimeSpan.FromSeconds(30));
        AssertProblemJson(applyRes, HttpStatusCode.NotFound);
        Assert.Equal(0, await InDbAsync(db => db.Applications.IgnoreQueryFilters().CountAsync(a => a.JobId == job.JobId)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Concurrent_withdraw_versus_reapply_preserves_single_application_and_at_most_one_withdrawn_event(int iteration)
    {
        var job = await CreatePublishedJobAsync(title: $"Withdraw Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);

        var gate = new TaskCompletionSource();
        var withdrawTask = Task.Run(async () =>
        {
            await gate.Task;
            return await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", cand.Session, new { reason = "bye" }, ifMatch: etag);
        });
        var reapplyTask = Task.Run(async () =>
        {
            await gate.Task;
            return await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { coverLetter = "again" });
        });
        gate.SetResult();

        using var wRes = await withdrawTask;
        using var rRes = await reapplyTask;

        Assert.Equal(HttpStatusCode.OK, wRes.StatusCode);
        AssertProblemJson(rRes, HttpStatusCode.Conflict);
        var rBody = await rRes.Content.ReadAsStringAsync();
        Assert.True(rBody.Contains("application_already_exists") || rBody.Contains("application_withdrawn"), $"Unexpected conflict body: {rBody}");

        Assert.Equal(1, await InDbAsync(db => db.Applications.IgnoreQueryFilters().CountAsync(a => a.JobId == job.JobId && a.CandidateUserId == cand.Session.UserId)));
        Assert.Equal(1, await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters().CountAsync(e => e.ApplicationId == appId && e.Type == ApplicationEventType.Withdrawn)));
    }

    [Fact]
    public async Task Withdraw_enforces_owner_404_before_precondition_428_412_idempotency_and_blocks_recruiter()
    {
        var job = await CreatePublishedJobAsync();
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId);
        var owner = await CreateCandidateReadyAsync();
        var other = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(owner.Session, job.JobId);

        // Other candidate WITHOUT If-Match -> 404 (ownership checked BEFORE 428!).
        using (var otherNoTag = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", other.Session, new { }))
            AssertProblemJson(otherNoTag, HttpStatusCode.NotFound);

        // Recruiter tries to withdraw candidate's application -> 404.
        using (var recWithdraw = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", recruiter, new { }, ifMatch: etag))
            AssertProblemJson(recWithdraw, HttpStatusCode.NotFound);

        // Owner without If-Match -> 428; stale/wildcard/malformed If-Match -> 412.
        using (var noTag = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", owner.Session, new { }))
            AssertProblemJson(noTag, (HttpStatusCode)428);
        foreach (var badTag in new[] { "*", "\"1\"", "\"not-a-number\"" })
        {
            using var stale = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", owner.Session, new { }, ifMatch: badTag);
            AssertProblemJson(stale, HttpStatusCode.PreconditionFailed);
        }

        // Owner with valid If-Match -> 200, new ETag, 1 Withdrawn event.
        string newTag;
        using (var ok = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", owner.Session, new { reason = "Found another role" }, ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            AssertNoStore(ok);
            newTag = ok.Headers.ETag!.Tag;
            Assert.NotEqual(etag, newTag);
        }

        // Old ETag on already-withdrawn -> 412; current ETag -> 200 idempotent with NO second Withdrawn event!
        using (var staleAgain = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", owner.Session, new { }, ifMatch: etag))
            AssertProblemJson(staleAgain, HttpStatusCode.PreconditionFailed);
        using (var idem = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", owner.Session, new { }, ifMatch: newTag))
            Assert.Equal(HttpStatusCode.OK, idem.StatusCode);

        Assert.Equal(1, await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters().CountAsync(e => e.ApplicationId == appId && e.Type == ApplicationEventType.Withdrawn)));

        // No DELETE of an application exists (404/405).
        using var del = await SendAsync(HttpMethod.Delete, $"/api/candidates/me/applications/{appId}", owner.Session);
        Assert.True(del.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Self_application_is_blocked_for_both_recruiter_and_admin_while_recruiter_of_other_org_can_apply()
    {
        var orgAJob = await CreatePublishedJobAsync(title: "Org A Role");
        var orgBAdmin = await CreateSessionAsync();
        var orgB = await CreateOrgAsync(orgBAdmin);
        var orgBJob = await CreatePublishedJobAsync(orgBAdmin, orgB.Id, "Org B Role");

        // Give Org A's Admin and Org A's Recruiter complete candidate profiles + resumes.
        var recruiterA = await CreateRecruiterAsync(orgAJob.Admin, orgAJob.OrgId);
        foreach (var staff in new[] { orgAJob.Admin, recruiterA })
        {
            using var p = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", staff, ValidProfileBody("Staff Member"));
            Assert.Equal(HttpStatusCode.Created, p.StatusCode);
            await UploadResumeAsync(staff, MakeValidPdf(staff.Email));
        }

        // Both OrganizationAdmin and Recruiter of Org A are blocked from Org A's job with 409 self_application.
        using (var adminSelf = await SendAsync(HttpMethod.Post, $"/api/jobs/{orgAJob.JobId}/applications", orgAJob.Admin, new { }))
        {
            AssertProblemJson(adminSelf, HttpStatusCode.Conflict);
            Assert.Contains("self_application", await adminSelf.Content.ReadAsStringAsync());
        }
        using (var recSelf = await SendAsync(HttpMethod.Post, $"/api/jobs/{orgAJob.JobId}/applications", recruiterA, new { }))
        {
            AssertProblemJson(recSelf, HttpStatusCode.Conflict);
            Assert.Contains("self_application", await recSelf.Content.ReadAsStringAsync());
        }

        // Recruiter of Org A CAN apply to Org B's job -> 201!
        var (otherOrgAppId, _) = await ApplySuccessAsync(recruiterA, orgBJob.JobId);
        Assert.NotEqual(Guid.Empty, otherOrgAppId);
    }

    [Fact]
    public async Task Daily_30_applications_cap_rejects_31st_with_429_daily_limit()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var cand = await CreateCandidateReadyAsync();
        var job31 = await CreatePublishedJobAsync(admin, org.Id, "Job 31");

        // Seed 30 applications in the last hour directly in Postgres so we don't trip the 30/hour rate limit before testing the 30/day business rule.
        await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            for (var i = 0; i < 30; i++)
            {
                var jid = Guid.NewGuid();
                await using (var jCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "Jobs"
                        ("Id","OrganizationId","CreatedByUserId","Title","Description","Location","WorkMode","EmploymentType","Seniority","ShowSalary","Status","CreatedAt","UpdatedAt","PublishedAt")
                    VALUES
                        (@id,@org,@u,@t,'Desc','Remote','Remote','FullTime','Mid',FALSE,'Published',now(),now(),now())
                    """, conn, tx))
                {
                    jCmd.Parameters.AddWithValue("id", jid);
                    jCmd.Parameters.AddWithValue("org", org.Id);
                    jCmd.Parameters.AddWithValue("u", admin.UserId);
                    jCmd.Parameters.AddWithValue("t", $"DailySeed {i}");
                    await jCmd.ExecuteNonQueryAsync();
                }

                // M5: every application now starts at its job's Application stage (NOT NULL FK), so the seeded job needs one.
                var sid = Guid.NewGuid();
                await using (var sCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "JobStages" ("Id","JobId","OrganizationId","Name","Order","Kind","VisibleToCandidate")
                    VALUES (@sid,@jid,@org,'Application',1,'Application',TRUE)
                    """, conn, tx))
                {
                    sCmd.Parameters.AddWithValue("sid", sid);
                    sCmd.Parameters.AddWithValue("jid", jid);
                    sCmd.Parameters.AddWithValue("org", org.Id);
                    await sCmd.ExecuteNonQueryAsync();
                }

                await using (var aCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "Applications"
                        ("Id","JobId","OrganizationId","CandidateUserId","Status","AppliedAt","JobTitleSnapshot","OrganizationNameSnapshot","CoreSnapshot","ShareProfileDetails","ShareContactInfo","ConsentAt","ConsentVersion","ResumeFileId","ResumeSha256","ResumeContentType","ResumeSizeBytes","RetainUntil","CurrentStageId","StageEnteredAt")
                    VALUES
                        (@id,@jid,@org,@uid,'Active',now() - interval '5 minutes','DailySeed','Org','{"fullName":"Ada"}'::jsonb,FALSE,FALSE,now(),'m4-consent-v1',@rid,repeat('A',64),'application/pdf',100,now() + interval '12 months',@sid,now() - interval '5 minutes')
                    """, conn, tx))
                {
                    aCmd.Parameters.AddWithValue("id", Guid.NewGuid());
                    aCmd.Parameters.AddWithValue("jid", jid);
                    aCmd.Parameters.AddWithValue("org", org.Id);
                    aCmd.Parameters.AddWithValue("uid", cand.Session.UserId);
                    aCmd.Parameters.AddWithValue("rid", cand.ResumeId!.Value);
                    aCmd.Parameters.AddWithValue("sid", sid);
                    await aCmd.ExecuteNonQueryAsync();
                }
            }
            await tx.CommitAsync();
        }

        using var res = await SendAsync(HttpMethod.Post, $"/api/jobs/{job31.JobId}/applications", cand.Session, new { });
        AssertProblemJson(res, HttpStatusCode.TooManyRequests);
        Assert.Contains("daily_limit", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("finding", "M4-ADV-003")]
    public async Task Daily_30_applications_cap_should_not_be_exceeded_by_concurrent_applies_to_different_jobs()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var cand = await CreateCandidateReadyAsync();
        var job30 = await CreatePublishedJobAsync(admin, org.Id, "Daily Conc 30");
        var job31 = await CreatePublishedJobAsync(admin, org.Id, "Daily Conc 31");
        var job32 = await CreatePublishedJobAsync(admin, org.Id, "Daily Conc 32");

        // Seed 29 applications in the last hour directly in Postgres.
        await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            for (var i = 0; i < 29; i++)
            {
                var jid = Guid.NewGuid();
                await using (var jCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "Jobs"
                        ("Id","OrganizationId","CreatedByUserId","Title","Description","Location","WorkMode","EmploymentType","Seniority","ShowSalary","Status","CreatedAt","UpdatedAt","PublishedAt")
                    VALUES
                        (@id,@org,@u,@t,'Desc','Remote','Remote','FullTime','Mid',FALSE,'Published',now(),now(),now())
                    """, conn, tx))
                {
                    jCmd.Parameters.AddWithValue("id", jid);
                    jCmd.Parameters.AddWithValue("org", org.Id);
                    jCmd.Parameters.AddWithValue("u", admin.UserId);
                    jCmd.Parameters.AddWithValue("t", $"DailyConcSeed {i}");
                    await jCmd.ExecuteNonQueryAsync();
                }

                // M5: every application now starts at its job's Application stage (NOT NULL FK), so the seeded job needs one.
                var sid = Guid.NewGuid();
                await using (var sCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "JobStages" ("Id","JobId","OrganizationId","Name","Order","Kind","VisibleToCandidate")
                    VALUES (@sid,@jid,@org,'Application',1,'Application',TRUE)
                    """, conn, tx))
                {
                    sCmd.Parameters.AddWithValue("sid", sid);
                    sCmd.Parameters.AddWithValue("jid", jid);
                    sCmd.Parameters.AddWithValue("org", org.Id);
                    await sCmd.ExecuteNonQueryAsync();
                }

                await using (var aCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "Applications"
                        ("Id","JobId","OrganizationId","CandidateUserId","Status","AppliedAt","JobTitleSnapshot","OrganizationNameSnapshot","CoreSnapshot","ShareProfileDetails","ShareContactInfo","ConsentAt","ConsentVersion","ResumeFileId","ResumeSha256","ResumeContentType","ResumeSizeBytes","RetainUntil","CurrentStageId","StageEnteredAt")
                    VALUES
                        (@id,@jid,@org,@uid,'Active',now() - interval '5 minutes','DailySeed','Org','{"fullName":"Ada"}'::jsonb,FALSE,FALSE,now(),'m4-consent-v1',@rid,repeat('A',64),'application/pdf',100,now() + interval '12 months',@sid,now() - interval '5 minutes')
                    """, conn, tx))
                {
                    aCmd.Parameters.AddWithValue("id", Guid.NewGuid());
                    aCmd.Parameters.AddWithValue("jid", jid);
                    aCmd.Parameters.AddWithValue("org", org.Id);
                    aCmd.Parameters.AddWithValue("uid", cand.Session.UserId);
                    aCmd.Parameters.AddWithValue("rid", cand.ResumeId!.Value);
                    aCmd.Parameters.AddWithValue("sid", sid);
                    await aCmd.ExecuteNonQueryAsync();
                }
            }
            await tx.CommitAsync();
        }

        // Fire 3 concurrent applies to 3 DIFFERENT open jobs when already at 29/30 -> at most 1 may succeed!
        var gate = new TaskCompletionSource();
        var tasks = new[] { job30.JobId, job31.JobId, job32.JobId }.Select(jid => Task.Run(async () =>
        {
            await gate.Task;
            return await SendAsync(HttpMethod.Post, $"/api/jobs/{jid}/applications", cand.Session, new { });
        })).ToArray();
        gate.SetResult();
        var responses = await Task.WhenAll(tasks);
        try
        {
            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        }
        finally { foreach (var r in responses) r.Dispose(); }

        var total = await InDbAsync(db => db.Applications.IgnoreQueryFilters().CountAsync(a => a.CandidateUserId == cand.Session.UserId));
        Assert.Equal(30, total);
    }
}
