using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TalentFlow.IntegrationTests.Adversarial.M5;

[Collection(AdversarialCollection.Name)]
public sealed class PipelineConcurrencyAndToctouTests(PostgresFixture postgres) : PipelineAdversarialTestBase(postgres)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Concurrent_moves_with_same_IfMatch_allow_exactly_one_winner_and_zero_500s(int iteration)
    {
        var job = await CreateJobAsync(publish: true, title: $"Move Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpStatusCode> MoveAsync(Guid targetStageId, string? reason)
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
                new { targetStageId, reasonCode = reason }, etag, job.OrgId);
            return res.StatusCode;
        }

        var t1 = MoveAsync(job.Stages["Resume Screening"].Id, null);
        var t2 = MoveAsync(job.Stages["Assessment"].Id, "FastTrack");
        gate.SetResult();
        var codes = await Task.WhenAll(t1, t2);

        Assert.DoesNotContain(HttpStatusCode.InternalServerError, codes);
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.PreconditionFailed));

        Assert.Equal(1, await InDbAsync(db => db.ApplicationMovements.IgnoreQueryFilters().CountAsync(m => m.ApplicationId == appId)));
        Assert.Equal(1, await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters()
            .CountAsync(e => e.ApplicationId == appId && e.Type == Domain.Applications.ApplicationEventType.StageChanged)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Concurrent_move_and_stage_configuration_serialize_cleanly_without_500_or_deadlock(int iteration)
    {
        var job = await CreateJobAsync(publish: true, title: $"Stage Config Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        // Pause job so BOTH moves (allowed in Paused) and stage config (allowed in Paused) can execute concurrently!
        var jobTag = await TransitionJobAsync(job, "pause");

        var targetStageId = job.Stages["Assessment"].Id; // unreferenced non-fixed stage: DELETE vs MOVE!
        var basePath = AppPath(job.OrgId, job.JobId, appId);
        var stagesPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moveTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
                new { targetStageId, reasonCode = "FastTrack" }, appTag, job.OrgId);
            return res.StatusCode;
        });
        var deleteTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{targetStageId}", job.Admin,
                null, jobTag, job.OrgId);
            return res.StatusCode;
        });
        gate.SetResult();
        var results = await Task.WhenAll(moveTask, deleteTask);
        var (moveCode, deleteCode) = (results[0], results[1]);

        Assert.NotEqual(HttpStatusCode.InternalServerError, moveCode);
        Assert.NotEqual(HttpStatusCode.InternalServerError, deleteCode);
        // Either move won (200) and delete saw stage_in_use (409), OR delete won (204) and move saw missing stage (404).
        var validOutcome = (moveCode == HttpStatusCode.OK && deleteCode == HttpStatusCode.Conflict)
                        || (moveCode == HttpStatusCode.NotFound && deleteCode == HttpStatusCode.NoContent);
        Assert.True(validOutcome, $"Unexpected race pair: move={(int)moveCode}, delete={(int)deleteCode}");

        // DB integrity: CurrentStageId must still point to an existing JobStage row.
        var stageExists = await InDbAsync(async db =>
        {
            var cur = await db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.CurrentStageId).SingleAsync();
            return await db.JobStages.IgnoreQueryFilters().AnyAsync(s => s.Id == cur && s.JobId == job.JobId);
        });
        Assert.True(stageExists);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Concurrent_move_and_withdraw_serialize_on_Application_lock_without_500_or_deadlock(int iteration)
    {
        var job = await CreateJobAsync(publish: true, title: $"Move Withdraw Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moveTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
                new { targetStageId = job.Stages["Resume Screening"].Id }, etag, job.OrgId);
            return res.StatusCode;
        });
        var withdrawTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw",
                cand.Session, new { reason = "Changed mind" }, etag);
            return res.StatusCode;
        });
        gate.SetResult();
        var results = await Task.WhenAll(moveTask, withdrawTask);
        var (moveCode, withdrawCode) = (results[0], results[1]);

        Assert.NotEqual(HttpStatusCode.InternalServerError, moveCode);
        Assert.NotEqual(HttpStatusCode.InternalServerError, withdrawCode);
        // Same initial If-Match: strictly one wins (200) and the other fails with 412 (stale) or 409 (conflict).
        var validOutcome = (moveCode == HttpStatusCode.OK && withdrawCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                        || (withdrawCode == HttpStatusCode.OK && moveCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict);
        Assert.True(validOutcome, $"Unexpected move/withdraw race pair: move={(int)moveCode}, withdraw={(int)withdrawCode}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Concurrent_move_and_archive_job_never_deadlock_or_500(int iteration)
    {
        var job = await CreateJobAsync(publish: true, title: $"Move Archive Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplySuccessAsync(cand.Session, job.JobId);
        var jobTag = await TransitionJobAsync(job, "close");
        // Closing the job updated RetainUntil (and xmin) on the application; fetch the fresh application ETag before racing.
        var appTag = await GetRecruiterAppETagAsync(job.Admin, job.OrgId, job.JobId, appId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moveTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
                new { targetStageId = job.Stages["Resume Screening"].Id }, appTag, job.OrgId);
            return res.StatusCode;
        });
        var archiveTask = Task.Run(async () =>
        {
            await gate.Task;
            using var res = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/archive",
                job.Admin, new { reason = "done" }, jobTag, job.OrgId);
            return res.StatusCode;
        });
        gate.SetResult();
        var results = await Task.WhenAll(moveTask, archiveTask);

        Assert.NotEqual(HttpStatusCode.InternalServerError, results[0]);
        Assert.NotEqual(HttpStatusCode.InternalServerError, results[1]);
        Assert.Equal(HttpStatusCode.OK, results[1]);
        // If move wins before archive -> 200; if archive wins first, it updates RetainUntil (xmin) & sets Archived -> 412 or 409.
        Assert.True(results[0] is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed,
            $"Move returned {(int)results[0]}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Concurrent_duplicate_evaluations_return_one_201_and_one_409_never_500(int iteration)
    {
        var job = await CreateJobAsync(publish: true, title: $"Eval Concurrency {iteration}");
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);
        var stageId = job.Stages["Application"].Id;

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HttpResponseMessage> PostEvalAsync(string rec) => Task.Run(async () =>
        {
            await gate.Task;
            return await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
                new { stageId, recommendation = rec, comment = "Concurrent evaluation" }, orgHeader: job.OrgId);
        });

        var t1 = PostEvalAsync("Yes");
        var t2 = PostEvalAsync("StrongYes");
        gate.SetResult();
        var responses = await Task.WhenAll(t1, t2);
        try
        {
            var codes = responses.Select(r => r.StatusCode).ToArray();
            Assert.DoesNotContain(HttpStatusCode.InternalServerError, codes);
            Assert.Equal(1, codes.Count(c => c == HttpStatusCode.Created));
            Assert.Equal(1, codes.Count(c => c == HttpStatusCode.Conflict));
            var conflict = responses.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            await AssertProblemCodeAsync(conflict, HttpStatusCode.Conflict, "evaluation_exists");

            var count = await InDbAsync(db => db.Evaluations.IgnoreQueryFilters()
                .CountAsync(e => e.ApplicationId == appId && e.StageId == stageId && e.EvaluatorUserId == job.Admin.UserId));
            Assert.Equal(1, count);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [Fact]
    public async Task Deterministic_TOCTOU_demoting_admin_under_Job_lock_blocks_Hire_with_404_and_no_mutation()
    {
        var job = await CreateJobAsync(publish: true);
        var admin2 = await CreateSecondAdminAsync(job.Admin, job.OrgId);
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        using (var toOffer = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
            new { targetStageId = job.Stages["Offer"].Id, reasonCode = "FastTrack" }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, toOffer.StatusCode);
            appTag = toOffer.Headers.ETag!.Tag;
        }

        // Hold FOR UPDATE on the Job row so Hire (which locks Job FOR SHARE first) waits inside the transaction.
        await using var lockConn = new NpgsqlConnection(Postgres.ConnectionString);
        await lockConn.OpenAsync();
        await using var tx = await lockConn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("""SELECT "Id" FROM "Jobs" WHERE "Id" = @id FOR UPDATE""", lockConn, tx))
        {
            lockCmd.Parameters.AddWithValue("id", job.JobId);
            await lockCmd.ExecuteScalarAsync();
        }

        var hireTask = SendAsync(HttpMethod.Post, $"{basePath}/hire", admin2, null, appTag, job.OrgId);

        // Wait deterministically until Hire is blocked on the Job lock.
        await using var obsConn = new NpgsqlConnection(Postgres.ConnectionString);
        await obsConn.OpenAsync();
        var blocked = false;
        for (var i = 0; i < 60; i++)
        {
            await using var check = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", obsConn);
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) > 0) { blocked = true; break; }
            if (hireTask.IsCompleted) Assert.Fail("Hire completed before Job FOR UPDATE lock was released.");
            await Task.Delay(50);
        }
        Assert.True(blocked, "Hire did not block on Job FOR SHARE.");

        // Demote admin2 to Recruiter inside the same locking transaction, then commit.
        await using (var demote = new NpgsqlCommand(
            """UPDATE "Memberships" SET "Role" = 'Recruiter' WHERE "OrganizationId" = @org AND "UserId" = @u AND "RemovedAt" IS NULL""",
            lockConn, tx))
        {
            demote.Parameters.AddWithValue("org", job.OrgId);
            demote.Parameters.AddWithValue("u", admin2.UserId);
            Assert.Equal(1, await demote.ExecuteNonQueryAsync());
        }
        await tx.CommitAsync();

        using var hireRes = await hireTask;
        AssertProblemJson(hireRes, HttpStatusCode.NotFound);

        // Application must still be Active at Offer (not Hired).
        var status = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.Status).SingleAsync());
        Assert.Equal(Domain.Applications.ApplicationStatus.Active, status);
    }
}
