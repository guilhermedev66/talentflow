using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Invitations;

namespace TalentFlow.IntegrationTests.Adversarial.M7;

[Collection(AdversarialCollection.Name)]
public sealed class M7ConcurrencyToctouAndRateLimitTests(PostgresFixture postgres)
    : InterviewAdversarialTestBase(postgres)
{
    // ===================== 1. Concurrency races =====================

    [Fact]
    public async Task Concurrent_overlapping_interview_creations_yield_one_201_and_one_409_never_500()
    {
        var job = await CreateJobAsync();
        var cand1 = await CreateCandidateReadyAsync("Cand Race 1");
        var cand2 = await CreateCandidateReadyAsync("Cand Race 2");
        var (app1, _) = await ApplyAndMoveToStageAsync(cand1.Session, job);
        var (app2, _) = await ApplyAndMoveToStageAsync(cand2.Session, job);

        for (var i = 0; i < 4; i++)
        {
            var start = Now.AddDays(3 + i);
            var body = new
            {
                startsAt = start.ToString("O"),
                durationMinutes = 45,
                mode = "Online",
                meetingUrl = $"https://meet.example.com/race-{i}",
                participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
            };

            var t1 = SendAsync(HttpMethod.Post, InterviewsPath(job, app1), job.Admin, body, orgHeader: job.OrgId);
            var t2 = SendAsync(HttpMethod.Post, InterviewsPath(job, app2), job.Admin, body, orgHeader: job.OrgId);
            var responses = await Task.WhenAll(t1, t2);
            try
            {
                var codes = responses.Select(r => r.StatusCode).OrderBy(c => c).ToArray();
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, codes);
                Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], codes);
            }
            finally { foreach (var r in responses) r.Dispose(); }
        }
    }

    [Fact]
    public async Task Race_confirm_versus_cancel_and_confirm_versus_reschedule_never_500_or_deadlock()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand ConfCancel");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);

        // Confirm x Cancel (4 iterations)
        for (var i = 0; i < 4; i++)
        {
            var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2 + i), job.Admin.UserId);
            var tConfirm = SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: iv.ETag);
            var tCancel = SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/cancel", job.Admin, ifMatch: iv.ETag, orgHeader: job.OrgId);
            var res = await Task.WhenAll(tConfirm, tCancel);
            try
            {
                var codes = res.Select(r => r.StatusCode).ToArray();
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, codes);
                Assert.Contains(HttpStatusCode.OK, codes);
                Assert.True(codes.Count(c => c == HttpStatusCode.OK) == 1,
                    $"Expected exactly one winner in confirm x cancel, got: {string.Join(", ", codes)}");
                Assert.Contains(codes, c => c is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict);

                var dbStatus = await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(x => x.Id == iv.Id).Select(x => x.Status).SingleAsync());
                var activeSlots = await InDbAsync(db => db.InterviewSlots.IgnoreQueryFilters().CountAsync(s => s.InterviewId == iv.Id && s.IsActive));
                if (dbStatus == InterviewStatus.Cancelled) Assert.Equal(0, activeSlots);
                else Assert.Equal(InterviewStatus.Confirmed, dbStatus);
            }
            finally { foreach (var r in res) r.Dispose(); }
        }

        // Confirm x Reschedule (4 iterations)
        for (var i = 0; i < 4; i++)
        {
            var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(10 + i * 2), job.Admin.UserId);
            var tConfirm = SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: iv.ETag);
            var tResched = SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/reschedule", job.Admin, new
            {
                startsAt = Now.AddDays(11 + i * 2).ToString("O"),
                durationMinutes = 30,
                mode = "Online",
                meetingUrl = $"https://meet.example.com/resched-race-{i}"
            }, ifMatch: iv.ETag, orgHeader: job.OrgId);
            var res = await Task.WhenAll(tConfirm, tResched);
            try
            {
                var codes = res.Select(r => r.StatusCode).ToArray();
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, codes);
                Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
                Assert.Contains(codes, c => c is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict);
            }
            finally { foreach (var r in res) r.Dispose(); }
        }
    }

    [Fact]
    public async Task Race_confirm_versus_reject_withdraw_and_move_out_of_stage_never_500_or_leave_open_slots()
    {
        var job = await CreateJobAsync();

        // 1. Confirm x Reject (2 iterations)
        for (var i = 0; i < 2; i++)
        {
            var cand = await CreateCandidateReadyAsync($"Cand RejectRace {i}");
            var (appId, appTag) = await ApplyAndMoveToStageAsync(cand.Session, job);
            var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2 + i), job.Admin.UserId);

            var tConfirm = SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: iv.ETag);
            var tReject = SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/reject",
                job.Admin, new { reasonCode = "PositionFilled" }, ifMatch: appTag, orgHeader: job.OrgId);
            var res = await Task.WhenAll(tConfirm, tReject);
            try
            {
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, res.Select(r => r.StatusCode));
                Assert.Equal(HttpStatusCode.OK, res[1].StatusCode); // reject succeeds on its own ETag
                // After reject commits, interview MUST be Cancelled with 0 active slots
                var status = await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(x => x.Id == iv.Id).Select(x => x.Status).SingleAsync());
                var activeSlots = await InDbAsync(db => db.InterviewSlots.IgnoreQueryFilters().CountAsync(s => s.InterviewId == iv.Id && s.IsActive));
                Assert.Equal(InterviewStatus.Cancelled, status);
                Assert.Equal(0, activeSlots);
            }
            finally { foreach (var r in res) r.Dispose(); }
        }

        // 2. Confirm x Withdraw (2 iterations)
        for (var i = 0; i < 2; i++)
        {
            var cand = await CreateCandidateReadyAsync($"Cand WithdrawRace {i}");
            var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);
            var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(6 + i), job.Admin.UserId);
            using var appGet = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", cand.Session);
            var appTag = appGet.Headers.ETag!.Tag;

            var tConfirm = SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: iv.ETag);
            var tWithdraw = SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw",
                cand.Session, new { reason = "withdrawing" }, ifMatch: appTag);
            var res = await Task.WhenAll(tConfirm, tWithdraw);
            try
            {
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, res.Select(r => r.StatusCode));
                Assert.Equal(HttpStatusCode.OK, res[1].StatusCode);
                var status = await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(x => x.Id == iv.Id).Select(x => x.Status).SingleAsync());
                var activeSlots = await InDbAsync(db => db.InterviewSlots.IgnoreQueryFilters().CountAsync(s => s.InterviewId == iv.Id && s.IsActive));
                Assert.Equal(InterviewStatus.Cancelled, status);
                Assert.Equal(0, activeSlots);
            }
            finally { foreach (var r in res) r.Dispose(); }
        }

        // 3. Confirm x Move-out-of-stage (2 iterations)
        for (var i = 0; i < 2; i++)
        {
            var cand = await CreateCandidateReadyAsync($"Cand MoveRace {i}");
            var (appId, appTag) = await ApplyAndMoveToStageAsync(cand.Session, job);
            var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(10 + i), job.Admin.UserId);

            var tConfirm = SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: iv.ETag);
            var tMove = SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move",
                job.Admin, new { targetStageId = job.Stages["Offer"].Id, reasonCode = "FastTrack" }, ifMatch: appTag, orgHeader: job.OrgId);
            var res = await Task.WhenAll(tConfirm, tMove);
            try
            {
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, res.Select(r => r.StatusCode));
                Assert.Equal(HttpStatusCode.OK, res[1].StatusCode);
                Assert.True(res[0].StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
                    $"Unexpected confirm status in confirm x move-out: {(int)res[0].StatusCode}");
                // Moving out never cancels the interview
                var status = await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(x => x.Id == iv.Id).Select(x => x.Status).SingleAsync());
                Assert.NotEqual(InterviewStatus.Cancelled, status);
                // If move won first, subsequent confirm MUST be blocked with 409 stage_not_interview
                if (status == InterviewStatus.Proposed)
                    await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm",
                        cand.Session, ifMatch: iv.ETag), HttpStatusCode.Conflict, "stage_not_interview");
            }
            finally { foreach (var r in res) r.Dispose(); }
        }
    }

    [Fact]
    public async Task Race_invitation_accept_versus_accept_accept_versus_revoke_and_create_versus_100_cap()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        // 1. Accept x Accept (3 iterations): exact 1x200 + 1x404, exact 1 membership
        for (var i = 0; i < 3; i++)
        {
            var invitee = await CreateSessionAsync();
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations",
                admin, new { email = invitee.Email, role = "Recruiter" }, orgHeader: org.Id)).StatusCode);
            var token = InvitationDelivery.Messages.Last(m => m.OrganizationId == org.Id && m.Email == invitee.Email).RawToken;

            var t1 = SendAsync(HttpMethod.Post, "/api/invitations/accept", invitee, new { token });
            var t2 = SendAsync(HttpMethod.Post, "/api/invitations/accept", invitee, new { token });
            var res = await Task.WhenAll(t1, t2);
            try
            {
                var codes = res.Select(r => r.StatusCode).OrderBy(c => c).ToArray();
                Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotFound], codes);
                var count = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
                    .CountAsync(m => m.OrganizationId == org.Id && m.UserId == invitee.UserId && m.RemovedAt == null));
                Assert.Equal(1, count);
            }
            finally { foreach (var r in res) r.Dispose(); }
        }

        // 2. Accept x Revoke (3 iterations): zero 500/40P01, either Accepted+1 membership OR Revoked+0 membership
        for (var i = 0; i < 3; i++)
        {
            var invitee = await CreateSessionAsync();
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations",
                admin, new { email = invitee.Email, role = "Recruiter" }, orgHeader: org.Id)).StatusCode);
            var msg = InvitationDelivery.Messages.Last(m => m.OrganizationId == org.Id && m.Email == invitee.Email);

            var tAccept = SendAsync(HttpMethod.Post, "/api/invitations/accept", invitee, new { token = msg.RawToken });
            var tRevoke = SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations/{msg.InvitationId}/revoke", admin, orgHeader: org.Id);
            var res = await Task.WhenAll(tAccept, tRevoke);
            try
            {
                Assert.DoesNotContain(HttpStatusCode.InternalServerError, res.Select(r => r.StatusCode));
                var invStatus = await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters()
                    .Where(x => x.Id == msg.InvitationId).Select(x => x.Status).SingleAsync());
                var memberCount = await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
                    .CountAsync(m => m.OrganizationId == org.Id && m.UserId == invitee.UserId && m.RemovedAt == null));

                if (invStatus == InvitationStatus.Accepted) Assert.Equal(1, memberCount);
                else
                {
                    Assert.Equal(InvitationStatus.Revoked, invStatus);
                    Assert.Equal(0, memberCount);
                }
            }
            finally { foreach (var r in res) r.Dispose(); }
        }

        // 3. Create invitation x 100 pending cap: seed 99 pending directly, fire 3 concurrent POSTs -> exact 1x201 + 2x409 limit_reached
        var orgCap = await CreateOrgAsync(admin);
        await InDbAsync(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            var tenant = new List<OrganizationInvitation>();
            for (var i = 0; i < 99; i++)
                tenant.Add(OrganizationInvitation.Create(orgCap.Id, admin.UserId, $"seed-{i}-{Guid.NewGuid():N}@example.test", OrganizationRole.Recruiter, now).Invitation);
            // Set tenant via Sql or DbContext property? ValidateTenantWrites checks TenantOrganizationId, so insert via raw SQL or set ICurrentTenant
            foreach (var inv in tenant)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "OrganizationInvitations" ("Id","OrganizationId","Email","NormalizedEmail","Role","TokenHash","ExpiresAt","Status","InvitedByUserId","CreatedAt")
                    VALUES ({inv.Id},{inv.OrganizationId},{inv.Email},{inv.NormalizedEmail},'Recruiter',{inv.TokenHash},{inv.ExpiresAt},'Pending',{inv.InvitedByUserId},{inv.CreatedAt})
                    """);
            }
        });

        var capTasks = Enumerable.Range(0, 3).Select(i =>
            SendAsync(HttpMethod.Post, $"/api/organizations/{orgCap.Id}/invitations", admin,
                new { email = $"cap-race-{i}-{Guid.NewGuid():N}@example.test", role = "Recruiter" }, orgHeader: orgCap.Id)).ToArray();
        var capRes = await Task.WhenAll(capTasks);
        try
        {
            var codes = capRes.Select(r => r.StatusCode).OrderBy(c => c).ToArray();
            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict, HttpStatusCode.Conflict], codes);
            var finalPending = await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters()
                .CountAsync(i => i.OrganizationId == orgCap.Id && i.Status == InvitationStatus.Pending));
            Assert.Equal(100, finalPending);
        }
        finally { foreach (var r in capRes) r.Dispose(); }
    }

    // ===================== 2. Deterministic TOCTOU under Organizations FOR SHARE =====================

    [Fact]
    public async Task Deterministic_TOCTOU_removing_participant_under_Organizations_lock_rejects_CreateInterview_with_400()
    {
        var job = await CreateJobAsync();
        var rec = await CreateRecruiterAsync(job.Admin, job.OrgId, "TOCTOU Recruiter");
        var cand = await CreateCandidateReadyAsync("Cand TOCTOU");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);

        await using var holder = new NpgsqlConnection(Postgres.ConnectionString);
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();

        // Hold Organizations FOR UPDATE (exact lock taken by OrganizationsController.Remove)
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"Organizations\" WHERE \"Id\" = @id FOR UPDATE", holder, tx))
        {
            lockCmd.Parameters.AddWithValue("id", job.OrgId);
            await lockCmd.ExecuteScalarAsync();
        }

        // Launch POST /interviews naming 'rec' as participant; it must block waiting on Organizations FOR SHARE
        var createTask = SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = Now.AddDays(3).ToString("O"),
            durationMinutes = 45,
            mode = "Online",
            meetingUrl = "https://meet.example.com/toctou-part",
            participants = new[] { new { userId = rec.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId);

        // Wait until createTask is visibly waiting on a lock in pg_locks
        var waiting = false;
        await using (var probe = new NpgsqlConnection(Postgres.ConnectionString))
        {
            await probe.OpenAsync();
            for (var i = 0; i < 60 && !waiting; i++)
            {
                if (createTask.IsCompleted) break;
                await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", probe);
                waiting = Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
                if (!waiting) await Task.Delay(25);
            }
        }
        Assert.True(waiting, "POST /interviews did NOT block on Organizations FOR SHARE while Organizations FOR UPDATE was held!");

        // Remove rec's membership while holding the lock, then COMMIT
        await using (var removeCmd = new NpgsqlCommand(
            "UPDATE \"Memberships\" SET \"RemovedAt\" = NOW() WHERE \"OrganizationId\" = @org AND \"UserId\" = @uid AND \"RemovedAt\" IS NULL", holder, tx))
        {
            removeCmd.Parameters.AddWithValue("org", job.OrgId);
            removeCmd.Parameters.AddWithValue("uid", rec.UserId);
            Assert.Equal(1, await removeCmd.ExecuteNonQueryAsync());
        }
        await tx.CommitAsync();

        using var response = await createTask;
        AssertProblemJson(response, HttpStatusCode.BadRequest);
        var createdCount = await InDbAsync(db => db.Interviews.IgnoreQueryFilters().CountAsync(i => i.ApplicationId == appId));
        Assert.Equal(0, createdCount);
    }

    // ===================== 3. All 8 new M7 rate limits without path bypass =====================

    private async Task AssertRateLimitExhaustedWithPathProbesAsync(
        int permitLimit,
        Func<Task<HttpResponseMessage>> callNormal,
        (string Label, Func<Task<HttpResponseMessage>> Call, bool MustBe429)[] probes)
    {
        for (var i = 0; i < permitLimit; i++)
        {
            using var res = await callNormal();
            Assert.NotEqual(HttpStatusCode.TooManyRequests, res.StatusCode);
        }

        using var blocked = await callNormal();
        AssertProblemJson(blocked, HttpStatusCode.TooManyRequests);
        Assert.True(blocked.Headers.Contains("Retry-After"), "Expected Retry-After header on 429");

        foreach (var (label, probeCall, mustBe429) in probes)
        {
            using var p = await probeCall();
            if (mustBe429)
            {
                AssertNoStore(p);
                Assert.True(p.StatusCode == HttpStatusCode.TooManyRequests,
                    $"Path bypass detected on probe '{label}': got {(int)p.StatusCode} instead of 429");
            }
            else
            {
                Assert.True(p.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
                    $"Unexpected status on encoded probe '{label}': got {(int)p.StatusCode}");
            }
        }
    }

    [Fact]
    public async Task RateLimit_invitations_accept_10_per_min_without_path_bypass()
    {
        var user = await CreateSessionAsync();
        var body = new { token = new string('B', 43) };

        await AssertRateLimitExhaustedWithPathProbesAsync(10,
            () => SendAsync(HttpMethod.Post, "/api/invitations/accept", user, body),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Post, "/api/invitations/accept/", user, body), true),
                ("uppercase", () => SendAsync(HttpMethod.Post, "/API/INVITATIONS/ACCEPT", user, body), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Post, "/api/invitations%2Faccept", user, body), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_invitations_manage_20_per_min_without_path_bypass()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var path = $"/api/organizations/{org.Id}/invitations/{Guid.NewGuid()}/revoke";

        await AssertRateLimitExhaustedWithPathProbesAsync(20,
            () => SendAsync(HttpMethod.Post, path, admin, orgHeader: org.Id),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Post, path + "/", admin, orgHeader: org.Id), true),
                ("uppercase", () => SendAsync(HttpMethod.Post, $"/API/ORGANIZATIONS/{org.Id}/INVITATIONS/{Guid.NewGuid()}/REVOKE", admin, orgHeader: org.Id), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations%2F{Guid.NewGuid()}/revoke", admin, orgHeader: org.Id), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_candidate_interview_respond_30_per_min_without_path_bypass()
    {
        var cand = await CreateSessionAsync();
        var path = $"/api/candidates/me/interviews/{Guid.NewGuid()}/confirm";

        await AssertRateLimitExhaustedWithPathProbesAsync(30,
            () => SendAsync(HttpMethod.Post, path, cand),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Post, path + "/", cand), true),
                ("uppercase", () => SendAsync(HttpMethod.Post, $"/API/CANDIDATES/ME/INTERVIEWS/{Guid.NewGuid()}/CONFIRM", cand), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews%2F{Guid.NewGuid()}/confirm", cand), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_invitations_read_60_per_min_without_path_bypass()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var path = $"/api/organizations/{org.Id}/invitations";

        await AssertRateLimitExhaustedWithPathProbesAsync(60,
            () => SendAsync(HttpMethod.Get, path, admin, orgHeader: org.Id),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Get, path + "/", admin, orgHeader: org.Id), true),
                ("uppercase", () => SendAsync(HttpMethod.Get, $"/API/ORGANIZATIONS/{org.Id}/INVITATIONS", admin, orgHeader: org.Id), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Get, $"/api/organizations/{org.Id}%2Finvitations", admin, orgHeader: org.Id), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_interviews_write_60_per_min_without_path_bypass()
    {
        var job = await CreateJobAsync();
        var path = $"{InterviewsPath(job, Guid.NewGuid())}/{Guid.NewGuid()}/cancel";

        await AssertRateLimitExhaustedWithPathProbesAsync(60,
            () => SendAsync(HttpMethod.Post, path, job.Admin, orgHeader: job.OrgId),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Post, path + "/", job.Admin, orgHeader: job.OrgId), true),
                ("uppercase", () => SendAsync(HttpMethod.Post, path.ToUpperInvariant(), job.Admin, orgHeader: job.OrgId), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{Guid.NewGuid()}%2Finterviews", job.Admin, orgHeader: job.OrgId), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_notifications_write_60_per_min_without_path_bypass()
    {
        var user = await CreateSessionAsync();
        var path = $"/api/notifications/{Guid.NewGuid()}/read";

        await AssertRateLimitExhaustedWithPathProbesAsync(60,
            () => SendAsync(HttpMethod.Patch, path, user),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Patch, path + "/", user), true),
                ("uppercase", () => SendAsync(HttpMethod.Patch, $"/API/NOTIFICATIONS/{Guid.NewGuid()}/READ", user), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Patch, $"/api/notifications%2F{Guid.NewGuid()}/read", user), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_interviews_read_120_per_min_without_path_bypass()
    {
        var job = await CreateJobAsync();
        var path = $"/api/organizations/{job.OrgId}/interviewers";

        await AssertRateLimitExhaustedWithPathProbesAsync(120,
            () => SendAsync(HttpMethod.Get, path, job.Admin, orgHeader: job.OrgId),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Get, path + "/", job.Admin, orgHeader: job.OrgId), true),
                ("uppercase", () => SendAsync(HttpMethod.Get, $"/API/ORGANIZATIONS/{job.OrgId}/INTERVIEWERS", job.Admin, orgHeader: job.OrgId), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}%2Finterviewers", job.Admin, orgHeader: job.OrgId), false)
            ]);
    }

    [Fact]
    public async Task RateLimit_notifications_read_120_per_min_without_path_bypass()
    {
        var user = await CreateSessionAsync();

        await AssertRateLimitExhaustedWithPathProbesAsync(120,
            () => SendAsync(HttpMethod.Get, "/api/notifications", user),
            [
                ("trailing-slash", () => SendAsync(HttpMethod.Get, "/api/notifications/", user), true),
                ("uppercase", () => SendAsync(HttpMethod.Get, "/API/NOTIFICATIONS", user), true),
                ("encoded-slash", () => SendAsync(HttpMethod.Get, "/api/notifications%2Fpreferences", user), false)
            ]);
    }
}
