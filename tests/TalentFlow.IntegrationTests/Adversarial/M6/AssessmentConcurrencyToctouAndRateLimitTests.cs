using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Domain.Assessments;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial.M6;

[Collection(AdversarialCollection.Name)]
public sealed class AssessmentConcurrencyToctouAndRateLimitTests(PostgresFixture postgres) : AssessmentAdversarialTestBase(postgres)
{
    // ===================== Concurrency Races (zero 500 / 40P01) =====================

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Race_submit_vs_cancel_has_single_winner_and_zero_500s(int iteration)
    {
        var job = await CreateJobAsync(title: $"Submit Cancel {iteration}");
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"SC Quiz {iteration}", publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var (assignId, _) = await AssignSuccessAsync(job, appId, v1.VersionId);
        var (startedTag, _) = await StartSuccessAsync(cand.Session, assignId);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit",
                cand.Session, new { answers = BuildCorrectAnswers(v1) }, idempotencyKey: $"sc-{iteration}");
            return res.StatusCode;
        });
        var cancelTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments/{assignId}/cancel",
                job.Admin, null, ifMatch: startedTag, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        gate.SetResult();
        var codes = await Task.WhenAll(submitTask, cancelTask);
        var (subCode, canCode) = (codes[0], codes[1]);

        Assert.NotEqual(HttpStatusCode.InternalServerError, subCode);
        Assert.NotEqual(HttpStatusCode.InternalServerError, canCode);
        var valid = (subCode == HttpStatusCode.OK && canCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
                 || (canCode == HttpStatusCode.OK && subCode == HttpStatusCode.Conflict);
        Assert.True(valid, $"Unexpected submit/cancel pair: submit={(int)subCode}, cancel={(int)canCode}");

        var status = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == assignId).Select(x => x.Status).SingleAsync());
        Assert.Equal(subCode == HttpStatusCode.OK ? AssignmentStatus.Submitted : AssignmentStatus.Cancelled, status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Race_submit_vs_background_expiry_never_overwrites_Submitted_with_Expired(int iteration)
    {
        var job = await CreateJobAsync(title: $"Submit Expire {iteration}");
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"SE Quiz {iteration}", publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var (assignId, _) = await AssignSuccessAsync(job, appId, v1.VersionId);
        await StartSuccessAsync(cand.Session, assignId);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit",
                cand.Session, new { answers = BuildCorrectAnswers(v1) }, idempotencyKey: $"se-{iteration}");
            return res.StatusCode;
        });
        var expireTask = Task.Run(async () =>
        {
            await gate.Task;
            using var scope = CreateScope();
            var queries = scope.ServiceProvider.GetRequiredService<CandidateAssessmentQueries>();
            // Pass a far-future timestamp so ExpireDueAsync actively tries to expire the InProgress row concurrently with submit!
            return await queries.ExpireDueAsync(DateTimeOffset.UtcNow.AddDays(30), 50, CancellationToken.None);
        });
        gate.SetResult();
        var subCode = await submitTask;
        var expiredCount = await expireTask;

        Assert.NotEqual(HttpStatusCode.InternalServerError, subCode);
        var finalStatus = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == assignId).Select(x => x.Status).SingleAsync());
        if (subCode == HttpStatusCode.OK)
        {
            // CRITICAL invariant: Expired MUST NEVER overwrite Submitted!
            Assert.Equal(AssignmentStatus.Submitted, finalStatus);
            // Re-running expiry after Submitted must expire 0 rows and leave Submitted intact.
            using var scope = CreateScope();
            var q = scope.ServiceProvider.GetRequiredService<CandidateAssessmentQueries>();
            await q.ExpireIfDueAsync(assignId, DateTimeOffset.UtcNow.AddDays(60), CancellationToken.None);
            Assert.Equal(AssignmentStatus.Submitted,
                await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == assignId).Select(x => x.Status).SingleAsync()));
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, subCode);
            Assert.Equal(AssignmentStatus.Expired, finalStatus);
            Assert.True(expiredCount >= 1);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Race_submit_vs_withdraw_and_submit_vs_reject_never_500_or_deadlock(int iteration)
    {
        var job = await CreateJobAsync(title: $"Submit Withdraw Reject {iteration}");
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"SWR Quiz {iteration}", publish: true);

        // Part A: submit x withdraw
        var c1 = await CreateCandidateReadyAsync($"SW {iteration}");
        var (app1, app1Tag) = await ApplyAndMoveToAssessmentAsync(c1.Session, job);
        var (a1, _) = await AssignSuccessAsync(job, app1, v1.VersionId);
        await StartSuccessAsync(c1.Session, a1);

        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub1 = Task.Run(async () =>
        {
            await gate1.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a1}/submit",
                c1.Session, new { answers = BuildCorrectAnswers(v1) });
            return res.StatusCode;
        });
        var wd1 = Task.Run(async () =>
        {
            await gate1.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app1}/withdraw",
                c1.Session, new { reason = "Leaving" }, ifMatch: app1Tag);
            return res.StatusCode;
        });
        gate1.SetResult();
        var r1 = await Task.WhenAll(sub1, wd1);
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, r1);
        Assert.Equal(HttpStatusCode.OK, r1[1]);
        var s1 = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a1).Select(x => x.Status).SingleAsync());
        Assert.Equal(r1[0] == HttpStatusCode.OK ? AssignmentStatus.Submitted : AssignmentStatus.Cancelled, s1);

        // Part B: submit x reject
        var c2 = await CreateCandidateReadyAsync($"SR {iteration}");
        var (app2, app2Tag) = await ApplyAndMoveToAssessmentAsync(c2.Session, job);
        var (a2, _) = await AssignSuccessAsync(job, app2, v1.VersionId);
        await StartSuccessAsync(c2.Session, a2);

        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub2 = Task.Run(async () =>
        {
            await gate2.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a2}/submit",
                c2.Session, new { answers = BuildCorrectAnswers(v1) });
            return res.StatusCode;
        });
        var rej2 = Task.Run(async () =>
        {
            await gate2.Task;
            using var res = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app2}/reject",
                job.Admin, new { reasonCode = "PositionFilled" }, ifMatch: app2Tag, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        gate2.SetResult();
        var r2 = await Task.WhenAll(sub2, rej2);
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, r2);
        Assert.Equal(HttpStatusCode.OK, r2[1]);
        var s2 = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a2).Select(x => x.Status).SingleAsync());
        Assert.Equal(r2[0] == HttpStatusCode.OK ? AssignmentStatus.Submitted : AssignmentStatus.Cancelled, s2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Race_assign_vs_assign_assign_vs_retire_publish_vs_assign_and_move_out_vs_start_never_500(int iteration)
    {
        var job = await CreateJobAsync(title: $"Multi Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync($"MR {iteration}");
        var (appId, appTag) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var assignUrl = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments";

        // 1. assign x assign (same version) -> strictly 1x201 and 1x409 already_assigned!
        var vDup = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"DupAssign {iteration}", publish: true);
        var g1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpStatusCode> DoAssign(Guid vid) => Task.Run(async () =>
        {
            await g1.Task;
            using var res = await SendAsync(HttpMethod.Post, assignUrl, job.Admin, new { versionId = vid, dueInDays = 5 }, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        var aa1 = DoAssign(vDup.VersionId);
        var aa2 = DoAssign(vDup.VersionId);
        g1.SetResult();
        var aaCodes = await Task.WhenAll(aa1, aa2);
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, aaCodes);
        Assert.Equal(1, aaCodes.Count(c => c == HttpStatusCode.Created));
        Assert.Equal(1, aaCodes.Count(c => c == HttpStatusCode.Conflict));

        // 2. assign x retire -> 0x500; either assign created before retire (201) or got 409 version_not_published!
        var vRet = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"RetRace {iteration}", publish: true);
        var g2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tAssignRet = Task.Run(async () =>
        {
            await g2.Task;
            using var res = await SendAsync(HttpMethod.Post, assignUrl, job.Admin, new { versionId = vRet.VersionId, dueInDays = 5 }, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        var tRetire = Task.Run(async () =>
        {
            await g2.Task;
            using var res = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/questionnaires/{vRet.QuestionnaireId}/versions/{vRet.VersionId}/retire",
                job.Admin, null, ifMatch: vRet.ETag, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        g2.SetResult();
        var arCodes = await Task.WhenAll(tAssignRet, tRetire);
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, arCodes);
        Assert.Equal(HttpStatusCode.OK, arCodes[1]);
        Assert.True(arCodes[0] is HttpStatusCode.Created or HttpStatusCode.Conflict);

        // 3. publish x assign -> 0x500; assign gets 409 (before publish) or 201 (after publish)!
        var vPub = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"PubRace {iteration}", publish: false);
        var g3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tPublish = Task.Run(async () =>
        {
            await g3.Task;
            using var res = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/questionnaires/{vPub.QuestionnaireId}/versions/{vPub.VersionId}/publish",
                job.Admin, null, ifMatch: vPub.ETag, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        var tAssignPub = Task.Run(async () =>
        {
            await g3.Task;
            using var res = await SendAsync(HttpMethod.Post, assignUrl, job.Admin, new { versionId = vPub.VersionId, dueInDays = 5 }, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        g3.SetResult();
        var paCodes = await Task.WhenAll(tPublish, tAssignPub);
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, paCodes);
        Assert.Equal(HttpStatusCode.OK, paCodes[0]);
        Assert.True(paCodes[1] is HttpStatusCode.Created or HttpStatusCode.Conflict);

        // 4. move out of Assessment stage x start -> 0x500; after moving out, start/PUT/submit return 409 stage_not_assessment (not cancelled!).
        var assignForStart = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters()
            .Where(a => a.ApplicationId == appId && a.VersionId == vDup.VersionId).Select(a => a.Id).SingleAsync());
        var g4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tMoveOut = Task.Run(async () =>
        {
            await g4.Task;
            using var res = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move",
                job.Admin, new { targetStageId = job.Stages["HR Interview"].Id }, ifMatch: appTag, orgHeader: job.OrgId);
            return res.StatusCode;
        });
        var tStart = Task.Run(async () =>
        {
            await g4.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignForStart}/start",
                cand.Session, new { acceptNotice = true });
            return res.StatusCode;
        });
        g4.SetResult();
        var msCodes = await Task.WhenAll(tMoveOut, tStart);
        Assert.DoesNotContain(HttpStatusCode.InternalServerError, msCodes);
        Assert.Equal(HttpStatusCode.OK, msCodes[0]);
        Assert.True(msCodes[1] is HttpStatusCode.OK or HttpStatusCode.Conflict);

        // Now that app is in HR Interview (outside Assessment), submit MUST return 409 stage_not_assessment (assignment stays open, NOT Cancelled!).
        using var subOutside = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignForStart}/submit",
            cand.Session, new { answers = BuildCorrectAnswers(vDup) });
        await AssertProblemCodeAsync(subOutside, HttpStatusCode.Conflict, "stage_not_assessment");
        var postMoveStatus = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(a => a.Id == assignForStart).Select(a => a.Status).SingleAsync());
        Assert.True(postMoveStatus is AssignmentStatus.Pending or AssignmentStatus.InProgress);
    }

    [Fact]
    [Trait("finding", "M6-ADV-002")]
    public async Task Deterministic_TOCTOU_demoting_admin_under_Version_lock_must_block_Publish_with_404()
    {
        // QuestionnaireService.TransitionAsync calls ActorIsMemberAsync BEFORE locking the version and NEVER checks OrganizationAdmin!
        var job = await CreateJobAsync();
        var admin2 = await CreateSecondAdminAsync(job.Admin, job.OrgId);
        var draft = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "TOCTOU Publish Quiz", publish: false);

        await using var lockConn = new NpgsqlConnection(Postgres.ConnectionString);
        await lockConn.OpenAsync();
        await using var tx = await lockConn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("""SELECT "Id" FROM "QuestionnaireVersions" WHERE "Id" = @id FOR UPDATE""", lockConn, tx))
        {
            lockCmd.Parameters.AddWithValue("id", draft.VersionId);
            await lockCmd.ExecuteScalarAsync();
        }

        var publishTask = SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/publish",
            admin2, null, ifMatch: draft.ETag, orgHeader: job.OrgId);

        await using var obsConn = new NpgsqlConnection(Postgres.ConnectionString);
        await obsConn.OpenAsync();
        var blocked = false;
        for (var i = 0; i < 60; i++)
        {
            await using var check = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", obsConn);
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) > 0) { blocked = true; break; }
            if (publishTask.IsCompleted) Assert.Fail("Publish completed before Version FOR UPDATE lock was released.");
            await Task.Delay(50);
        }
        Assert.True(blocked, "Publish did not block on QuestionnaireVersions FOR UPDATE.");

        // Demote admin2 to Recruiter while Publish waits for the Version lock, then commit!
        await using (var demote = new NpgsqlCommand(
            """UPDATE "Memberships" SET "Role" = 'Recruiter' WHERE "OrganizationId" = @org AND "UserId" = @u AND "RemovedAt" IS NULL""",
            lockConn, tx))
        {
            demote.Parameters.AddWithValue("org", job.OrgId);
            demote.Parameters.AddWithValue("u", admin2.UserId);
            Assert.Equal(1, await demote.ExecuteNonQueryAsync());
        }
        await tx.CommitAsync();

        using var pubRes = await publishTask;
        AssertProblemJson(pubRes, HttpStatusCode.NotFound);
        var status = await InDbAsync(db => db.QuestionnaireVersions.IgnoreQueryFilters().Where(v => v.Id == draft.VersionId).Select(v => v.Status).SingleAsync());
        Assert.Equal(QuestionnaireVersionStatus.Draft, status);
    }

    // ===================== M6 Rate Limits (all 4 policies + IP ceiling + path bypass) =====================

    [Fact]
    public async Task Rate_limit_assessment_manage_enforces_30_per_user_without_path_bypass()
    {
        var job = await CreateJobAsync();
        var missingQ = Guid.NewGuid();
        var basePath = $"/api/organizations/{job.OrgId}/questionnaires/{missingQ}/versions";
        string[] variants =
        [
            basePath,
            $"{basePath}/",
            basePath.ToUpperInvariant(),
            $"/api/Organizations/{job.OrgId}/Questionnaires/{missingQ}/Versions/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 35; i++)
        {
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], job.Admin, new { }, orgHeader: job.OrgId);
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

        using (var semi = await SendAsync(HttpMethod.Post, $"{basePath};x=1", job.Admin, new { }, orgHeader: job.OrgId))
            Assert.True(semi.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        using (var enc = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires/{missingQ}%2Fversions", job.Admin, new { }, orgHeader: job.OrgId))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Rate_limit_assessment_manage_enforces_chained_90_per_ip_ceiling()
    {
        var job = await CreateJobAsync();
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var basePath = $"/api/organizations/{job.OrgId}/questionnaires/{Guid.NewGuid()}/versions";

        // 4 users x 25 = 100 (each < 30/user) -> strictly 90 admitted, 10x429.
        var admitted = 0;
        var limited = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 25; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, basePath, u, new { }, orgHeader: job.OrgId);
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(90, admitted);
        Assert.Equal(10, limited);
    }

    [Fact]
    public async Task Rate_limit_assessment_assign_enforces_60_per_user_and_chained_180_per_ip()
    {
        var job = await CreateJobAsync();
        var rec = await CreateRecruiterAsync(job.Admin, job.OrgId);
        var basePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{Guid.NewGuid()}/assessments";
        string[] variants = [basePath, $"{basePath}/", basePath.ToUpperInvariant(), $"{basePath}/"];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 65; i++)
        {
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], rec,
                new { versionId = Guid.NewGuid(), dueInDays = 5 }, orgHeader: job.OrgId);
            if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(60, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Post, $"{basePath};x=1", rec, new { versionId = Guid.NewGuid(), dueInDays = 5 }, orgHeader: job.OrgId))
            Assert.True(semi.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        using (var enc = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{Guid.NewGuid()}%2Fassessments", rec,
            new { versionId = Guid.NewGuid(), dueInDays = 5 }, orgHeader: job.OrgId))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Rate_limit_assessment_assign_chained_180_per_ip_ceiling()
    {
        var job = await CreateJobAsync();
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var basePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{Guid.NewGuid()}/assessments";

        // 4 users x 50 = 200 (each < 60/user) -> strictly 180 admitted, 20x429.
        var admitted = 0;
        var limited = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 50; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, basePath, u, new { versionId = Guid.NewGuid(), dueInDays = 5 }, orgHeader: job.OrgId);
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(180, admitted);
        Assert.Equal(20, limited);
    }

    [Fact]
    public async Task Rate_limit_assessment_candidate_enforces_30_per_user_without_path_bypass()
    {
        var cand = await CreateSessionAsync();
        var missing = Guid.NewGuid();
        string[] variants =
        [
            $"/api/candidates/me/assessments/{missing}/start",
            $"/api/candidates/me/assessments/{missing}/start/",
            $"/API/CANDIDATES/ME/ASSESSMENTS/{missing}/SUBMIT",
            $"/api/Candidates/Me/Assessments/{missing}/Submit/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 35; i++)
        {
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], cand, new { acceptNotice = true });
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

        using (var semi = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{missing}/start;x=1", cand, new { acceptNotice = true }))
            Assert.True(semi.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        using (var enc = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{missing}%2Fstart", cand, new { acceptNotice = true }))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Rate_limit_assessment_candidate_enforces_chained_90_per_ip_ceiling()
    {
        var users = new[]
        {
            await CreateSessionAsync(),
            await CreateSessionAsync(),
            await CreateSessionAsync(),
            await CreateSessionAsync()
        };
        var path = $"/api/candidates/me/assessments/{Guid.NewGuid()}/start";

        // 4 users x 25 = 100 (each < 30/user) -> strictly 90 admitted, 10x429.
        var admitted = 0;
        var limited = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 25; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, path, u, new { acceptNotice = true });
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(90, admitted);
        Assert.Equal(10, limited);
    }

    [Fact]
    public async Task Rate_limit_assessment_read_enforces_120_per_user_and_chained_360_per_ip()
    {
        var cand = await CreateSessionAsync();
        string[] variants =
        [
            "/api/candidates/me/assessments",
            "/api/candidates/me/assessments/",
            "/API/CANDIDATES/ME/ASSESSMENTS",
            "/api/Candidates/Me/Assessments/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 125; i++)
        {
            using var res = await SendAsync(HttpMethod.Get, variants[i % variants.Length], cand);
            if (res.StatusCode == HttpStatusCode.OK) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(120, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Get, "/api/candidates/me/assessments;x=1", cand))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Get, "/api/candidates/me%2Fassessments", cand))
            Assert.Equal(HttpStatusCode.NotFound, enc.StatusCode);
    }

    [Fact]
    public async Task Rate_limit_assessment_read_enforces_chained_360_per_ip_ceiling()
    {
        var users = new[]
        {
            await CreateSessionAsync(),
            await CreateSessionAsync(),
            await CreateSessionAsync(),
            await CreateSessionAsync()
        };

        // 4 users x 100 = 400 (each < 120/user) -> strictly 360 admitted, 40x429.
        var admitted = 0;
        var limited = 0;
        foreach (var u in users)
        {
            for (var i = 0; i < 100; i++)
            {
                using var res = await SendAsync(HttpMethod.Get, "/api/candidates/me/assessments", u);
                if (res.StatusCode == HttpStatusCode.OK) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(360, admitted);
        Assert.Equal(40, limited);
    }
}
