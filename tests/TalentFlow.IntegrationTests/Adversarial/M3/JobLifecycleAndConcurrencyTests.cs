using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

[Collection(AdversarialCollection.Name)]
public sealed class JobLifecycleAndConcurrencyTests(PostgresFixture postgres) : JobAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Complete_state_machine_transition_matrix_valid_and_invalid_with_preserved_history()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        // Helper to put a fresh job (with 1 requirement) in any target state and return (jobId, etag, initialHistoryCount).
        async Task<(Guid JobId, string ETag, int HistoryCount)> CreateJobInStateAsync(JobStatus state)
        {
            var (id, tag) = await CreateJobAsync(admin, org.Id, ValidJobBody($"Matrix {state}"));
            (_, tag) = await AddRequirementAsync(admin, org.Id, id, tag);
            var count = 0;
            if (state == JobStatus.Draft) return (id, tag, count);

            if (state == JobStatus.Archived)
            {
                tag = await TransitionJobAsync(admin, org.Id, id, "archive", tag);
                return (id, tag, 1);
            }

            tag = await TransitionJobAsync(admin, org.Id, id, "publish", tag);
            count++;
            if (state == JobStatus.Published) return (id, tag, count);

            if (state == JobStatus.Paused)
            {
                tag = await TransitionJobAsync(admin, org.Id, id, "pause", tag);
                return (id, tag, count + 1);
            }

            tag = await TransitionJobAsync(admin, org.Id, id, "close", tag);
            return (id, tag, count + 1);
        }

        // Complete 5 states x 5 transition endpoints = 25 combinations.
        var matrix = new (JobStatus From, string Action, JobStatus? ExpectedTo)[]
        {
            // From Draft
            (JobStatus.Draft, "publish", JobStatus.Published),
            (JobStatus.Draft, "resume", null),
            (JobStatus.Draft, "pause", null),
            (JobStatus.Draft, "close", null),
            (JobStatus.Draft, "archive", JobStatus.Archived),
            // From Published
            (JobStatus.Published, "publish", null),
            (JobStatus.Published, "resume", null),
            (JobStatus.Published, "pause", JobStatus.Paused),
            (JobStatus.Published, "close", JobStatus.Closed),
            (JobStatus.Published, "archive", null),
            // From Paused
            (JobStatus.Paused, "publish", JobStatus.Published),
            (JobStatus.Paused, "resume", JobStatus.Published),
            (JobStatus.Paused, "pause", null),
            (JobStatus.Paused, "close", JobStatus.Closed),
            (JobStatus.Paused, "archive", null),
            // From Closed
            (JobStatus.Closed, "publish", null),
            (JobStatus.Closed, "resume", null),
            (JobStatus.Closed, "pause", null),
            (JobStatus.Closed, "close", null),
            (JobStatus.Closed, "archive", JobStatus.Archived),
            // From Archived (terminal)
            (JobStatus.Archived, "publish", null),
            (JobStatus.Archived, "resume", null),
            (JobStatus.Archived, "pause", null),
            (JobStatus.Archived, "close", null),
            (JobStatus.Archived, "archive", null)
        };

        foreach (var (from, action, expectedTo) in matrix)
        {
            var (jobId, etag, beforeHistory) = await CreateJobInStateAsync(from);
            using var res = await OrgJobSendAsync(
                HttpMethod.Post, org.Id, $"/{jobId}/{action}", admin,
                body: new { reason = $"matrix-{from}-{action}" }, ifMatch: etag);

            if (expectedTo is { } to)
            {
                Assert.True(res.StatusCode == HttpStatusCode.OK,
                    $"Expected 200 for {from} -> {action}, got {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
                AssertNoStore(res);
                Assert.NotEqual(etag, res.Headers.ETag?.Tag);

                var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
                Assert.Equal(to, dbJob.Status);

                var histories = await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters()
                    .Where(h => h.JobId == jobId).OrderBy(h => h.At).ToListAsync());
                Assert.Equal(beforeHistory + 1, histories.Count);
                Assert.Equal(from, histories[^1].From);
                Assert.Equal(to, histories[^1].To);
                Assert.Equal(admin.UserId, histories[^1].ByUserId);
            }
            else
            {
                AssertProblemJson(res, HttpStatusCode.Conflict, requireNoStore: true);
                var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
                Assert.Equal(from, dbJob.Status);
                var historyCount = await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().CountAsync(h => h.JobId == jobId));
                Assert.Equal(beforeHistory, historyCount);
            }
        }
    }

    [Fact]
    public async Task Publish_and_resume_enforce_requirements_and_future_closesAt_and_delete_job_does_not_exist()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        // 1. Publish without requirements -> 400.
        var (jobId, etag) = await CreateJobAsync(admin, org.Id, ValidJobBody(closesAt: DateTimeOffset.UtcNow.AddDays(-1)));
        using (var noReq = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/publish", admin, ifMatch: etag))
            AssertProblemJson(noReq, HttpStatusCode.BadRequest, requireNoStore: true);

        // 2. Add requirement, but closesAt is in the past -> 400.
        Guid reqId;
        (reqId, etag) = await AddRequirementAsync(admin, org.Id, jobId, etag);
        using (var pastClose = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/publish", admin, ifMatch: etag))
            AssertProblemJson(pastClose, HttpStatusCode.BadRequest, requireNoStore: true);

        // Fix closesAt to future -> publish succeeds.
        using (var fix = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin,
            body: ValidJobBody(closesAt: DateTimeOffset.UtcNow.AddDays(10)), ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, fix.StatusCode);
            etag = fix.Headers.ETag!.Tag;
        }
        etag = await TransitionJobAsync(admin, org.Id, jobId, "publish", etag);

        // 3. Pause -> delete last requirement -> resume/publish must fail 400.
        etag = await TransitionJobAsync(admin, org.Id, jobId, "pause", etag);
        using (var delReq = await OrgJobSendAsync(HttpMethod.Delete, org.Id, $"/{jobId}/requirements/{reqId}", admin, ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.NoContent, delReq.StatusCode);
            etag = delReq.Headers.ETag!.Tag;
        }
        using (var resumeNoReq = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/resume", admin, ifMatch: etag))
            AssertProblemJson(resumeNoReq, HttpStatusCode.BadRequest, requireNoStore: true);
        using (var pubNoReq = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/publish", admin, ifMatch: etag))
            AssertProblemJson(pubNoReq, HttpStatusCode.BadRequest, requireNoStore: true);

        // 4. DELETE /api/organizations/{orgId}/jobs/{id} does not exist (404 or 405) in any state.
        var (draftId, draftTag) = await CreateJobAsync(admin, org.Id);
        foreach (var candidateId in new[] { draftId, jobId })
        {
            using var delJob = await OrgJobSendAsync(HttpMethod.Delete, org.Id, $"/{candidateId}", admin, ifMatch: draftTag);
            Assert.True(delJob.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
                $"DELETE job returned unexpected {(int)delJob.StatusCode}");
            AssertNoStore(delJob);
            Assert.True(await InDbAsync(db => db.Jobs.IgnoreQueryFilters().AnyAsync(j => j.Id == candidateId)));
        }
    }

    [Fact]
    public async Task Editing_published_job_allows_only_description_and_closesAt_and_requirements_only_in_draft_or_paused()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        var initialClosesAt = DateTimeOffset.UtcNow.AddDays(10);
        var (jobId, etag, reqId) = await CreatePublishedJobAsync(admin, org.Id,
            ValidJobBody(title: "Staff Engineer", description: "Initial description.", location: "Rio",
                workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior",
                salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: initialClosesAt));

        // 1. In Published: editing ONLY description + extending closesAt -> 200.
        var extendedClosesAt = DateTimeOffset.UtcNow.AddDays(30);
        using (var okEdit = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin,
            body: ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio",
                workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior",
                salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, okEdit.StatusCode);
            AssertNoStore(okEdit);
            etag = okEdit.Headers.ETag!.Tag;
        }

        // 2. In Published: setting closesAt to the past -> 400.
        using (var pastEdit = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin,
            body: ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio",
                workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior",
                salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: DateTimeOffset.UtcNow.AddMinutes(-5)),
            ifMatch: etag))
        {
            AssertProblemJson(pastEdit, HttpStatusCode.BadRequest, requireNoStore: true);
        }

        // 3. In Published: changing ANY structural field -> 409.
        var structuralMutants = new object[]
        {
            ValidJobBody(title: "Changed Title", description: "Updated published description.", location: "Rio", workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior", salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Curitiba", workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior", salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio", workMode: "Remote", employmentType: "FullTime", seniority: "Senior", salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio", workMode: "Hybrid", employmentType: "Contract", seniority: "Senior", salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio", workMode: "Hybrid", employmentType: "FullTime", seniority: "Lead", salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio", workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior", salaryMin: 13000m, salaryMax: 18000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio", workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior", salaryMin: 12000m, salaryMax: 18000m, currency: "USD", showSalary: true, closesAt: extendedClosesAt),
            ValidJobBody(title: "Staff Engineer", description: "Updated published description.", location: "Rio", workMode: "Hybrid", employmentType: "FullTime", seniority: "Senior", salaryMin: 12000m, salaryMax: 18000m, currency: "BRL", showSalary: false, closesAt: extendedClosesAt)
        };
        foreach (var mutant in structuralMutants)
        {
            using var res = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin, body: mutant, ifMatch: etag);
            AssertProblemJson(res, HttpStatusCode.Conflict, requireNoStore: true);
        }

        // 4. In Published: requirement mutations (add/edit/delete) -> 409.
        using (var addR = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin, body: ValidRequirementBody(text: "Docker"), ifMatch: etag))
            AssertProblemJson(addR, HttpStatusCode.Conflict, requireNoStore: true);
        using (var updR = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}/requirements/{reqId}", admin, body: ValidRequirementBody(text: "Docker"), ifMatch: etag))
            AssertProblemJson(updR, HttpStatusCode.Conflict, requireNoStore: true);
        using (var delR = await OrgJobSendAsync(HttpMethod.Delete, org.Id, $"/{jobId}/requirements/{reqId}", admin, ifMatch: etag))
            AssertProblemJson(delR, HttpStatusCode.Conflict, requireNoStore: true);

        // 5. In Paused: structural edit + requirement mutations succeed.
        etag = await TransitionJobAsync(admin, org.Id, jobId, "pause", etag);
        using (var pausedEdit = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin,
            body: ValidJobBody(title: "Principal Engineer", description: "Updated while paused.", location: "Remote",
                workMode: "Remote", employmentType: "FullTime", seniority: "Lead",
                salaryMin: 15000m, salaryMax: 22000m, currency: "BRL", showSalary: true, closesAt: extendedClosesAt),
            ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, pausedEdit.StatusCode);
            etag = pausedEdit.Headers.ETag!.Tag;
        }
        (var req2Id, etag) = await AddRequirementAsync(admin, org.Id, jobId, etag, ValidRequirementBody(text: "PostgreSQL"));
        using (var updPaused = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}/requirements/{req2Id}", admin,
            body: ValidRequirementBody(text: "PostgreSQL 17"), ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, updPaused.StatusCode);
            etag = updPaused.Headers.ETag!.Tag;
        }
        using (var delPaused = await OrgJobSendAsync(HttpMethod.Delete, org.Id, $"/{jobId}/requirements/{req2Id}", admin, ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.NoContent, delPaused.StatusCode);
            etag = delPaused.Headers.ETag!.Tag;
        }

        // 6. In Closed and Archived: both job edit and requirement mutations -> 409.
        etag = await TransitionJobAsync(admin, org.Id, jobId, "close", etag);
        foreach (var state in new[] { "Closed", "Archived" })
        {
            using (var edit = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin,
                body: ValidJobBody(title: "Principal Engineer", description: $"Edit in {state}"), ifMatch: etag))
                AssertProblemJson(edit, HttpStatusCode.Conflict, requireNoStore: true);
            using (var addR = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
                body: ValidRequirementBody(text: $"Req in {state}"), ifMatch: etag))
                AssertProblemJson(addR, HttpStatusCode.Conflict, requireNoStore: true);
            using (var updR = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}/requirements/{reqId}", admin,
                body: ValidRequirementBody(text: $"Upd in {state}"), ifMatch: etag))
                AssertProblemJson(updR, HttpStatusCode.Conflict, requireNoStore: true);
            using (var delR = await OrgJobSendAsync(HttpMethod.Delete, org.Id, $"/{jobId}/requirements/{reqId}", admin, ifMatch: etag))
                AssertProblemJson(delR, HttpStatusCode.Conflict, requireNoStore: true);

            if (state == "Closed") etag = await TransitionJobAsync(admin, org.Id, jobId, "archive", etag);
        }
    }

    [Fact]
    public async Task All_mutations_require_valid_IfMatch_returning_428_when_missing_and_412_when_stale_or_malformed()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);
        var (reqId, _) = await AddRequirementAsync(admin, org.Id, jobId, etag);

        var mutations = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Put, $"/{jobId}", ValidJobBody()),
            (HttpMethod.Post, $"/{jobId}/publish", new { reason = "test" }),
            (HttpMethod.Post, $"/{jobId}/resume", new { reason = "test" }),
            (HttpMethod.Post, $"/{jobId}/pause", new { reason = "test" }),
            (HttpMethod.Post, $"/{jobId}/close", new { reason = "test" }),
            (HttpMethod.Post, $"/{jobId}/archive", new { reason = "test" }),
            (HttpMethod.Post, $"/{jobId}/requirements", ValidRequirementBody(text: "Linux")),
            (HttpMethod.Put, $"/{jobId}/requirements/{reqId}", ValidRequirementBody(text: "Linux")),
            (HttpMethod.Delete, $"/{jobId}/requirements/{reqId}", null)
        };

        foreach (var (method, path, body) in mutations)
        {
            using (var missing = await OrgJobSendAsync(method, org.Id, path, admin, body: body, ifMatch: null))
                AssertProblemJson(missing, (HttpStatusCode)428, requireNoStore: true);

            foreach (var bad in new[] { "*", "\"*\"", "\"not-a-number\"", "\"1\"", etag }) // etag is stale after AddRequirementAsync!
            {
                using var invalid = await OrgJobSendAsync(method, org.Id, path, admin, body: body, ifMatch: bad);
                AssertProblemJson(invalid, HttpStatusCode.PreconditionFailed, requireNoStore: true);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Concurrent_transitions_with_same_etag_allow_exactly_one_winner_and_consistent_history(int iteration)
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag, _) = await CreatePublishedJobAsync(admin, org.Id, ValidJobBody($"Concurrency Case {iteration}"));

        var gate = new TaskCompletionSource();
        var pauseTask = Task.Run(async () =>
        {
            await gate.Task;
            return await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/pause", admin, body: new { reason = "pause" }, ifMatch: etag);
        });
        var closeTask = Task.Run(async () =>
        {
            await gate.Task;
            return await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/close", admin, body: new { reason = "close" }, ifMatch: etag);
        });
        gate.SetResult();

        using var pauseRes = await pauseTask;
        using var closeRes = await closeTask;

        var statuses = new[] { pauseRes.StatusCode, closeRes.StatusCode };
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        var loser = statuses.Single(s => s != HttpStatusCode.OK);
        Assert.True(loser is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict,
            $"Iteration {iteration}: unexpected loser status {(int)loser}");

        var expectedWinnerState = pauseRes.StatusCode == HttpStatusCode.OK ? JobStatus.Paused : JobStatus.Closed;
        var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
        Assert.Equal(expectedWinnerState, dbJob.Status);

        var histories = await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters()
            .Where(h => h.JobId == jobId).OrderBy(h => h.At).ToListAsync());
        Assert.Equal(2, histories.Count); // Draft->Published + winning transition
        Assert.Equal(JobStatus.Published, histories[1].From);
        Assert.Equal(expectedWinnerState, histories[1].To);
    }

    [Fact]
    public async Task Publish_blocked_on_job_lock_returns_404_when_organization_is_deactivated_concurrently()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);
        (_, etag) = await AddRequirementAsync(admin, org.Id, jobId, etag);

        using var response = await RunTransitionBlockedOnJobLockAsync(admin, org.Id, jobId, "publish", etag, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand("UPDATE \"Organizations\" SET \"IsActive\" = FALSE WHERE \"Id\" = @o", conn, tx);
            cmd.Parameters.AddWithValue("o", org.Id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        });

        AssertProblemJson(response, HttpStatusCode.NotFound, requireNoStore: true);
        var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
        Assert.Equal(JobStatus.Draft, dbJob.Status);
        Assert.Equal(0, await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().CountAsync(h => h.JobId == jobId)));
    }

    [Fact]
    public async Task Publish_blocked_on_job_lock_returns_404_when_actor_membership_is_removed_concurrently()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var recruiter = await CreateRecruiterAsync(admin, org.Id);
        var (jobId, etag) = await CreateJobAsync(recruiter, org.Id);
        (_, etag) = await AddRequirementAsync(recruiter, org.Id, jobId, etag);

        using var response = await RunTransitionBlockedOnJobLockAsync(recruiter, org.Id, jobId, "publish", etag, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE \"Memberships\" SET \"RemovedAt\" = now() WHERE \"OrganizationId\" = @o AND \"UserId\" = @u", conn, tx);
            cmd.Parameters.AddWithValue("o", org.Id);
            cmd.Parameters.AddWithValue("u", recruiter.UserId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        });

        AssertProblemJson(response, HttpStatusCode.NotFound, requireNoStore: true);
        var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
        Assert.Equal(JobStatus.Draft, dbJob.Status);
        Assert.Equal(0, await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().CountAsync(h => h.JobId == jobId)));
    }

    [Fact]
    public async Task Archive_blocked_on_job_lock_returns_404_when_admin_is_demoted_to_recruiter_concurrently()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);

        using var response = await RunTransitionBlockedOnJobLockAsync(admin, org.Id, jobId, "archive", etag, async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE \"Memberships\" SET \"Role\" = 'Recruiter' WHERE \"OrganizationId\" = @o AND \"UserId\" = @u", conn, tx);
            cmd.Parameters.AddWithValue("o", org.Id);
            cmd.Parameters.AddWithValue("u", admin.UserId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        });

        AssertProblemJson(response, HttpStatusCode.NotFound, requireNoStore: true);
        var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
        Assert.Equal(JobStatus.Draft, dbJob.Status);
        Assert.Equal(0, await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().CountAsync(h => h.JobId == jobId)));
    }

    [Fact]
    public async Task Organization_200_active_jobs_cap_holds_under_concurrency_and_excludes_archived_jobs()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        // Seed 199 Draft jobs + 2 Archived jobs directly in Postgres to test the boundary deterministically.
        await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            for (var i = 0; i < 201; i++)
            {
                var status = i < 199 ? "Draft" : "Archived";
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO "Jobs"
                        ("Id","OrganizationId","CreatedByUserId","Title","Description","Location","WorkMode","EmploymentType","Seniority","ShowSalary","Status","CreatedAt","UpdatedAt")
                    VALUES
                        (@id,@org,@user,@title,'Seeded job description','Sao Paulo','Remote','FullTime','Mid',FALSE,@status,now(),now())
                    """, conn, tx);
                cmd.Parameters.AddWithValue("id", Guid.NewGuid());
                cmd.Parameters.AddWithValue("org", org.Id);
                cmd.Parameters.AddWithValue("user", admin.UserId);
                cmd.Parameters.AddWithValue("title", $"Seeded Job {i}");
                cmd.Parameters.AddWithValue("status", status);
                await cmd.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }

        // Fire 4 concurrent creates at 199 non-archived jobs -> strictly 1 succeeds (201), 3 get 409.
        var gate = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            return await OrgJobSendAsync(HttpMethod.Post, org.Id, "", admin, body: ValidJobBody($"Concurrent {i}"));
        })).ToArray();
        gate.SetResult();
        var responses = await Task.WhenAll(tasks);

        try
        {
            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
            foreach (var conflict in responses.Where(r => r.StatusCode == HttpStatusCode.Conflict))
                AssertProblemJson(conflict, HttpStatusCode.Conflict, requireNoStore: true);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }

        var activeCount = await InDbAsync(db => db.Jobs.IgnoreQueryFilters()
            .CountAsync(j => j.OrganizationId == org.Id && j.Status != JobStatus.Archived));
        var totalCount = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().CountAsync(j => j.OrganizationId == org.Id));
        Assert.Equal(200, activeCount);
        Assert.Equal(202, totalCount);
    }

    [Fact]
    public async Task Job_30_requirements_cap_holds_under_concurrency_and_sequential_overflow()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);

        // Seed 29 requirements directly.
        await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
        {
            await conn.OpenAsync();
            for (var i = 0; i < 29; i++)
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO "JobRequirements" ("Id","JobId","OrganizationId","Kind","Text","IsRequired","MinYears")
                    VALUES (@id,@job,@org,'Skill',@text,TRUE,1)
                    """, conn);
                cmd.Parameters.AddWithValue("id", Guid.NewGuid());
                cmd.Parameters.AddWithValue("job", jobId);
                cmd.Parameters.AddWithValue("org", org.Id);
                cmd.Parameters.AddWithValue("text", $"Skill {i}");
                await cmd.ExecuteNonQueryAsync();
            }
        }

        var gate = new TaskCompletionSource();
        var t1 = Task.Run(async () => { await gate.Task; return await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin, body: ValidRequirementBody(text: "Skill 30A"), ifMatch: etag); });
        var t2 = Task.Run(async () => { await gate.Task; return await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin, body: ValidRequirementBody(text: "Skill 30B"), ifMatch: etag); });
        gate.SetResult();

        using var r1 = await t1;
        using var r2 = await t2;
        var results = new[] { r1, r2 };
        var winner = Assert.Single(results, r => r.StatusCode == HttpStatusCode.Created);
        var loser = Assert.Single(results, r => r.StatusCode != HttpStatusCode.Created);
        Assert.True(loser.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict);

        // Sequential 31st requirement with the new ETag must fail with 409.
        using var overflow = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
            body: ValidRequirementBody(text: "Skill 31"), ifMatch: winner.Headers.ETag!.Tag);
        AssertProblemJson(overflow, HttpStatusCode.Conflict, requireNoStore: true);

        var count = await InDbAsync(db => db.JobRequirements.IgnoreQueryFilters().CountAsync(r => r.JobId == jobId));
        Assert.Equal(30, count);
    }

    private async Task<HttpResponseMessage> RunTransitionBlockedOnJobLockAsync(
        Session actor, Guid orgId, Guid jobId, string action, string etag,
        Func<NpgsqlConnection, NpgsqlTransaction, Task> mutate)
    {
        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"Jobs\" WHERE \"Id\" = @j FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("j", jobId);
            await lockCmd.ExecuteScalarAsync();
        }

        var requestTask = Task.Run(() => OrgJobSendAsync(
            HttpMethod.Post, orgId, $"/{jobId}/{action}", actor, body: new { reason = "toctou" }, ifMatch: etag));

        var blocked = false;
        for (var i = 0; i < 200 && !blocked; i++)
        {
            await using var probe = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()", conn, tx);
            blocked = Convert.ToInt32(await probe.ExecuteScalarAsync()) > 0;
            if (!blocked) await Task.Delay(50);
        }
        Assert.True(blocked, "Transition request never blocked on the job row lock; TOCTOU race was not exercised.");
        Assert.False(requestTask.IsCompleted, "Request completed while the job row lock was held.");

        await mutate(conn, tx);
        await tx.CommitAsync();
        return await requestTask.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
