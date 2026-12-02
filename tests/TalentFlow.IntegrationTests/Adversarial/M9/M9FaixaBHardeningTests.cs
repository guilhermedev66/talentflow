using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Notifications;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.IntegrationTests.Adversarial.M8Round2;

namespace TalentFlow.IntegrationTests.Adversarial.M9;

/// <summary>
/// Independent adversarial tests for M9 Faixa B: MeetingUrl backslash rejection (M7 O6),
/// constant query shape / zero N+1 for interview listings (M7 O1), BodyLimit/RequestSizeLimit and
/// StrictQuery precedence (401/404 before 413/400), Notification reaper SKIP LOCKED + LIMIT (M7 O7),
/// candidate-scoped lazy assessment expiry (M6 O1), and M8 R1/R2/R3 closures.
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class M9FaixaBHardeningTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    protected override bool UseFakeClock => true;

    private sealed class SqlCommandCounter : DbCommandInterceptor
    {
        public int Count;

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Interlocked.Increment(ref Count);
            return base.ScalarExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class TransactionTracker : DbTransactionInterceptor
    {
        public int Started;
        public int Committed;

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Started);
            return base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Committed);
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    // ==================== 1. M7 O6: MeetingUrl backslash rejection ====================

    [Fact]
    public async Task MeetingUrl_with_backslash_is_rejected_with_400_on_create_and_reschedule_without_echoing_url()
    {
        var job = await CreateJobAsync(title: "Backslash URL Job");
        var cand = await CreateCandidateReadyAsync("Backslash Candidate");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job, "HR Interview");

        var validIv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(3), job.Admin.UserId, by: job.Admin);

        var badUrls = new[]
        {
            "https://evil.example.test\\@meet.example.com/room",
            "https://meet.example.com\\room",
            "https://meet.example.com/room?k=v\\1"
        };

        foreach (var badUrl in badUrls)
        {
            using (var createRes = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
            {
                startsAt = Now.AddDays(5).ToString("O"),
                durationMinutes = 45,
                mode = "Online",
                meetingUrl = badUrl,
                participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
            }, orgHeader: job.OrgId))
            {
                AssertProblemJson(createRes, HttpStatusCode.BadRequest);
                var body = await createRes.Content.ReadAsStringAsync();
                Assert.DoesNotContain(badUrl, body);
                Assert.DoesNotContain("evil.example.test", body);
            }

            using (var reschedRes = await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{validIv.Id}/reschedule", job.Admin, new
            {
                startsAt = Now.AddDays(6).ToString("O"),
                durationMinutes = 45,
                mode = "Online",
                meetingUrl = badUrl
            }, ifMatch: validIv.ETag, orgHeader: job.OrgId))
            {
                AssertProblemJson(reschedRes, HttpStatusCode.BadRequest);
                var body = await reschedRes.Content.ReadAsStringAsync();
                Assert.DoesNotContain(badUrl, body);
                Assert.DoesNotContain("evil.example.test", body);
            }
        }
    }

    // ==================== 2. M7 O1: Constant query shape (zero N+1) for interviews ====================

    [Fact]
    public async Task Recruiter_and_candidate_interview_listings_execute_constant_single_SQL_query_without_N_plus_1()
    {
        var job = await CreateJobAsync(title: "Query Shape Job");
        var panel = await CreateRecruiterAsync(job.Admin, job.OrgId, "Panel Member");
        var cand = await CreateCandidateReadyAsync("Query Shape Candidate");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job, "HR Interview");

        // Create 6 interviews (5 open + 1 cancelled) each with 2 participants (Lead + Panel)
        for (var i = 0; i < 6; i++)
        {
            var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(3 + i), job.Admin.UserId, [panel.UserId], by: job.Admin);
            if (i == 5)
            {
                using var cancel = await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/cancel",
                    job.Admin, ifMatch: iv.ETag, orgHeader: job.OrgId);
                Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            }
        }

        // Verify query count directly via DbCommandInterceptor: 1 SQL query for all 6 interviews + participants!
        var counter = new SqlCommandCounter();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Postgres.ConnectionString)
            .AddInterceptors(counter)
            .Options;
        var tenant = new CurrentTenant { OrganizationId = job.OrgId };
        await using var db = new ApplicationDbContext(options, tenant);

        counter.Count = 0;
        var recruiterList = await new InterviewListQueries(db).ListAsync(job.JobId, appId, CancellationToken.None);
        Assert.Equal(6, recruiterList.Count);
        Assert.All(recruiterList, item => Assert.Equal(2, item.Participants.Count));
        Assert.Equal(1, counter.Count);

        counter.Count = 0;
        var candPage = await new CandidateInterviewQueries(db).ListOwnAsync(cand.Session.UserId, 1, 20, CancellationToken.None);
        Assert.Equal(6, candPage.Items.Count);
        Assert.Equal(5, candPage.Items.Count(x => x.LeadDisplayName is not null && x.MeetingUrl is not null));
        Assert.Equal(1, candPage.Items.Count(x => x.Status == "Cancelled" && x.LeadDisplayName is null && x.MeetingUrl is null));
        Assert.Equal(1, counter.Count);

        // Verify HTTP endpoints return expected payloads too
        using (var recRes = await SendAsync(HttpMethod.Get, InterviewsPath(job, appId), job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recRes.StatusCode);
            using var doc = JsonDocument.Parse(await recRes.Content.ReadAsStringAsync());
            Assert.Equal(6, doc.RootElement.GetArrayLength());
            Assert.All(doc.RootElement.EnumerateArray(), el => Assert.Equal(2, el.GetProperty("participants").GetArrayLength()));
        }
        using (var candRes = await SendAsync(HttpMethod.Get, "/api/candidates/me/interviews?page=1&pageSize=20", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, candRes.StatusCode);
            using var doc = JsonDocument.Parse(await candRes.Content.ReadAsStringAsync());
            Assert.Equal(6, doc.RootElement.GetProperty("items").GetArrayLength());
        }
    }

    // ==================== 3. BodyLimit / RequestSizeLimit + StrictQuery precedence ====================

    [Fact]
    public async Task RequestSizeLimit_and_StrictQuery_enforce_401_and_404_before_413_and_400_without_echoing_input()
    {
        var job = await CreateJobAsync(title: "Limits Precedence Job");
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId, "Recruiter Precedence");
        var outsider = await CreateSessionAsync();
        var cand = await CreateCandidateReadyAsync("Limits Candidate");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job, "HR Interview");

        var interviewsPath = InterviewsPath(job, appId);
        var invitationsPath = $"/api/organizations/{job.OrgId}/invitations";
        const string canary = "SECRET_BODY_CANARY_9911";
        HttpContent OversizedJson() => new StringContent("{\"padding\":\"" + canary + new string('x', 40 * 1024) + "\"}", Encoding.UTF8, "application/json");
        HttpContent SmallJson() => new StringContent("{}", Encoding.UTF8, "application/json");

        async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, Session? user, HttpContent? content, Guid? orgHeader = null)
        {
            using var req = user is null
                ? new HttpRequestMessage(method, path)
                : orgHeader is null
                    ? AuthorizedRequest(method, path, user)
                    : OrgRequest(method, path, user, orgHeader.Value);
            req.Content = content;
            return await Client.SendAsync(req);
        }

        // 1. Anonymous MUST get 401 BEFORE 400 (unknown query) or 413 (oversized body)
        foreach (var path in new[] { interviewsPath + "?evilParam=1", invitationsPath + "?evilParam=1", "/api/invitations/accept?evilParam=1" })
        {
            using var res = await SendRawAsync(HttpMethod.Post, path, null, OversizedJson());
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            AssertNoStore(res);
        }

        // 2. Recruiter on Admin-only invitations & outsider on both MUST get uniform 404 BEFORE 400/413
        using (var recInv = await SendRawAsync(HttpMethod.Post, invitationsPath + "?evilParam=1", recruiter, OversizedJson(), job.OrgId))
            AssertProblemJson(recInv, HttpStatusCode.NotFound);
        using (var outIv = await SendRawAsync(HttpMethod.Post, interviewsPath + "?evilParam=1", outsider, OversizedJson(), job.OrgId))
            AssertProblemJson(outIv, HttpStatusCode.NotFound);
        using (var outInv = await SendRawAsync(HttpMethod.Get, invitationsPath + "?evilParam=1", outsider, null, job.OrgId))
            AssertProblemJson(outInv, HttpStatusCode.NotFound);

        // 3. Authorized caller gets 400 for unknown or duplicate query params (no echo of param name/value)
        foreach (var (method, path, org) in new[]
        {
            (HttpMethod.Get, interviewsPath + "?sort=secretCanary", (Guid?)job.OrgId),
            (HttpMethod.Post, interviewsPath + "?secretCanary=1", (Guid?)job.OrgId),
            (HttpMethod.Get, invitationsPath + "?page=1&page=2", (Guid?)job.OrgId),
            (HttpMethod.Get, invitationsPath + "?secretCanary=1", (Guid?)job.OrgId),
            (HttpMethod.Post, invitationsPath + "?secretCanary=1", (Guid?)job.OrgId),
            (HttpMethod.Post, $"{invitationsPath}/{Guid.NewGuid()}/revoke?secretCanary=1", (Guid?)job.OrgId),
            (HttpMethod.Post, "/api/invitations/accept?token=secretCanary", (Guid?)null)
        })
        {
            using var res = await SendRawAsync(method, path, job.Admin, method == HttpMethod.Post ? SmallJson() : null, org);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            Assert.DoesNotContain("secretCanary", await res.Content.ReadAsStringAsync());
        }

        // 4. Authorized caller gets 413 ProblemDetails for >32KB body (no echo of payload)
        foreach (var (path, org) in new[]
        {
            (interviewsPath, (Guid?)job.OrgId),
            ($"{interviewsPath}/{Guid.NewGuid()}/reschedule", (Guid?)job.OrgId),
            (invitationsPath, (Guid?)job.OrgId),
            ("/api/invitations/accept", (Guid?)null)
        })
        {
            using var res = await SendRawAsync(HttpMethod.Post, path, job.Admin, OversizedJson(), org);
            AssertProblemJson(res, HttpStatusCode.RequestEntityTooLarge);
            var body = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(canary, body);
            Assert.DoesNotContain("Kestrel", body);
        }
    }

    // ==================== 4. M7 O7: Notification poison-pill reaper SKIP LOCKED + LIMIT ====================

    [Fact]
    public async Task Notification_reaper_caps_batch_size_and_skips_locked_rows_without_blocking()
    {
        var user = await CreateSessionAsync();
        var count = NotificationLimits.BatchSize + 4;
        var ids = new List<Guid>(count);

        await InDbAsync(async db =>
        {
            for (var i = 0; i < count; i++)
            {
                var n = new Notification(user.UserId, null, NotificationType.ApplicationClosed,
                    new Dictionary<string, string>(), $"m9-reaper:{Guid.NewGuid():N}", Now.AddHours(-2));
                db.Notifications.Add(n);
                ids.Add(n.Id);
            }
            await db.SaveChangesAsync();
            await db.Notifications.Where(n => ids.Contains(n.Id)).ExecuteUpdateAsync(s => s
                .SetProperty(n => n.DeliveryStatus, DeliveryStatus.Processing)
                .SetProperty(n => n.Attempts, NotificationLimits.MaxAttempts)
                .SetProperty(n => n.LockedUntil, (DateTimeOffset?)Now.AddYears(-10)));
        });

        var lockedId = ids[0];
        await using var lockerConn = new NpgsqlConnection(Postgres.ConnectionString);
        await lockerConn.OpenAsync();
        await using var lockTx = await lockerConn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("SELECT 1 FROM \"Notifications\" WHERE \"Id\" = @id FOR UPDATE", lockerConn, lockTx))
        {
            cmd.Parameters.AddWithValue("id", lockedId);
            await cmd.ExecuteScalarAsync();
        }

        // First run: MUST NOT block on lockedId, reaps at most BatchSize, leaves lockedId in Processing!
        using (var scope = CreateScope())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await scope.ServiceProvider.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(timeout.Token);
        }

        Assert.Equal(NotificationLimits.BatchSize, await InDbAsync(db => db.Notifications.CountAsync(n => ids.Contains(n.Id) && n.DeliveryStatus == DeliveryStatus.Dead)));
        Assert.Equal(DeliveryStatus.Processing, await InDbAsync(db => db.Notifications.Where(n => n.Id == lockedId).Select(n => n.DeliveryStatus).SingleAsync()));

        // Release lock -> next cycle finishes remaining rows including lockedId
        await lockTx.RollbackAsync();
        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(CancellationToken.None);

        Assert.Equal(count, await InDbAsync(db => db.Notifications.CountAsync(n => ids.Contains(n.Id) && n.DeliveryStatus == DeliveryStatus.Dead)));
    }

    // ==================== 5. M6 O1: Lazy expiry scoped strictly to calling candidate ====================

    [Fact]
    public async Task Candidate_GET_assessments_lazy_expiry_only_expires_caller_and_never_touches_other_tenants()
    {
        var jobA = await CreateJobAsync(title: "Tenant A Assessment Job");
        var jobB = await CreateJobAsync(title: "Tenant B Assessment Job");
        var candA = await CreateCandidateReadyAsync("Candidate A Expiry");
        var candB = await CreateCandidateReadyAsync("Candidate B Expiry");

        var (appA, _) = await ApplyAndMoveToStageAsync(candA.Session, jobA, "Assessment");
        var (appB, _) = await ApplyAndMoveToStageAsync(candB.Session, jobB, "Assessment");

        async Task<Guid> CreatePublishedAndAssignAsync(JobFixture job, Guid appId)
        {
            using var qRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin, new
            {
                title = "Tech Quiz " + Guid.NewGuid().ToString("N")[..6],
                timeLimitMinutes = 30,
                questions = new[]
                {
                    new
                    {
                        kind = "SingleChoice",
                        prompt = "What is 2 + 2?",
                        required = true,
                        points = 10,
                        options = new[]
                        {
                            new { text = "4", isCorrect = true },
                            new { text = "5", isCorrect = false }
                        }
                    }
                }
            }, orgHeader: job.OrgId);
            Assert.True(qRes.StatusCode == HttpStatusCode.Created, $"Create questionnaire failed: {(int)qRes.StatusCode} {await qRes.Content.ReadAsStringAsync()}");
            var qJson = JsonDocument.Parse(await qRes.Content.ReadAsStringAsync()).RootElement;
            var qId = qJson.GetProperty("id").GetGuid();
            var vId = qJson.GetProperty("version").GetProperty("id").GetGuid();
            var vTag = qRes.Headers.ETag!.Tag;

            using var pubRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires/{qId}/versions/{vId}/publish",
                job.Admin, ifMatch: vTag, orgHeader: job.OrgId);
            Assert.Equal(HttpStatusCode.OK, pubRes.StatusCode);

            using var assignRes = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments",
                job.Admin, new { versionId = vId, dueInDays = 1 }, orgHeader: job.OrgId);
            Assert.True(assignRes.StatusCode == HttpStatusCode.Created, $"Assign failed: {(int)assignRes.StatusCode} {await assignRes.Content.ReadAsStringAsync()}");
            return JsonDocument.Parse(await assignRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        var assignA = await CreatePublishedAndAssignAsync(jobA, appA);
        var assignB = await CreatePublishedAndAssignAsync(jobB, appB);

        // Advance clock past DueAt (2 days) so BOTH A and B are overdue
        FakeClock!.Advance(TimeSpan.FromDays(2));
        var freshCandA = await LoginAsync(candA.Session.Email) with { UserId = candA.Session.UserId, Email = candA.Session.Email };

        // Candidate A lists own assessments -> ONLY A's assignment may transition to Expired!
        using var listA = await SendAsync(HttpMethod.Get, "/api/candidates/me/assessments", freshCandA);
        Assert.Equal(HttpStatusCode.OK, listA.StatusCode);

        var statusA = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == assignA).Select(x => x.Status).SingleAsync());
        var statusB = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == assignB).Select(x => x.Status).SingleAsync());
        Assert.Equal(AssignmentStatus.Expired, statusA);
        Assert.Equal(AssignmentStatus.Pending, statusB);
    }

    // ==================== 6. M8 R1, R2, R3 closures ====================

    [Fact]
    public async Task M8_R1_sole_active_admin_can_demote_and_remove_inactive_admin_membership_but_not_self()
    {
        var adminA = await CreateSessionAsync();
        var org = await CreateOrgAsync(adminA);
        var adminB = await CreateSecondAdminAsync(adminA, org.Id, "Inactive Peer Admin");

        var memA = await GetMembershipIdAsync(adminA, org.Id, adminA.Email);
        var memB = await GetMembershipIdAsync(adminA, org.Id, adminB.Email);

        // Deactivate adminB's user account while leaving adminB's membership active in DB
        await InDbAsync(db => db.Users.Where(u => u.Id == adminB.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)));

        // Self-demotion & self-removal of the sole active admin MUST still be blocked with 409
        using (var selfDemote = await SendAsync(HttpMethod.Patch, $"/api/organizations/{org.Id}/members/{memA}", adminA, new { role = "Recruiter" }, orgHeader: org.Id))
            AssertProblemJson(selfDemote, HttpStatusCode.Conflict);
        using (var selfRemove = await SendAsync(HttpMethod.Delete, $"/api/organizations/{org.Id}/members/{memA}", adminA, orgHeader: org.Id))
            AssertProblemJson(selfRemove, HttpStatusCode.Conflict);

        // Demoting & removing the INACTIVE admin's stale membership MUST succeed (adminA remains active!)
        using (var demoteB = await SendAsync(HttpMethod.Patch, $"/api/organizations/{org.Id}/members/{memB}", adminA, new { role = "Recruiter" }, orgHeader: org.Id))
            Assert.Equal(HttpStatusCode.OK, demoteB.StatusCode);
        using (var removeB = await SendAsync(HttpMethod.Delete, $"/api/organizations/{org.Id}/members/{memB}", adminA, orgHeader: org.Id))
            Assert.Equal(HttpStatusCode.NoContent, removeB.StatusCode);
    }

    [Fact]
    public async Task M8_R2_conflicted_admin_cannot_see_created_updated_or_deleted_events_of_deleted_own_note_but_sees_live_peer_note()
    {
        var founder = await CreateSessionAsync();
        var job = await CreateJobAsync(admin: founder, title: "Deleted Note Audit Job");
        var candAdmin = await CreateCandidateReadyAsync("Conflicted Admin Note");
        var otherCand = await CreateCandidateReadyAsync("Peer Candidate Note");

        var (ownAppId, _) = await ApplyAndMoveToStageAsync(candAdmin.Session, job, "HR Interview");
        var (otherAppId, _) = await ApplyAndMoveToStageAsync(otherCand.Session, job, "HR Interview");
        await AddMemberSessionAsync(founder, job.OrgId, candAdmin.Session, "OrganizationAdmin");

        // Founder creates, updates, and PHYSICALLY DELETES a private note on candAdmin's own application
        Guid ownNoteId;
        string noteTag;
        using (var c = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{ownAppId}/notes",
            founder, new { text = "draft note on admin", visibility = "Author" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, c.StatusCode);
            ownNoteId = JsonDocument.Parse(await c.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            noteTag = c.Headers.ETag!.Tag;
        }
        using (var u = await SendAsync(HttpMethod.Put, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{ownAppId}/notes/{ownNoteId}",
            founder, new { text = "edited note on admin", visibility = "Author" }, ifMatch: noteTag, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, u.StatusCode);
            noteTag = u.Headers.ETag!.Tag;
        }
        using (var d = await SendAsync(HttpMethod.Delete, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{ownAppId}/notes/{ownNoteId}",
            founder, ifMatch: noteTag, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.NoContent, d.StatusCode);
        }

        // Founder creates a LIVE note on the peer candidate's application
        Guid otherNoteId;
        using (var cOther = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{otherAppId}/notes",
            founder, new { text = "live note on peer", visibility = "Team" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, cOther.StatusCode);
            otherNoteId = JsonDocument.Parse(await cOther.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        using var auditRes = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/audit-events?pageSize=50",
            candAdmin.Session, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        var raw = await auditRes.Content.ReadAsStringAsync();

        // Deleted note on own app: note.created, note.updated AND note.deleted MUST ALL be hidden!
        Assert.DoesNotContain(ownNoteId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        // Live note on peer app MUST remain visible
        Assert.Contains(otherNoteId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task M8_R3_DisableParticipantSlotsAsync_executes_cancellation_and_slot_release_atomically_in_one_transaction()
    {
        var job = await CreateJobAsync(title: "Atomic Slot Cancel Job");
        var lead = await CreateRecruiterAsync(job.Admin, job.OrgId, "Lead Atomic");
        var panel = await CreateRecruiterAsync(job.Admin, job.OrgId, "Panel Atomic");
        var cand = await CreateCandidateReadyAsync("Atomic Candidate");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job, "HR Interview");

        var slotTime = Now.AddDays(4);
        var iv = await CreateInterviewSuccessAsync(job, appId, slotTime, lead.UserId, [panel.UserId], by: job.Admin);

        var tracker = new TransactionTracker();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Postgres.ConnectionString)
            .AddInterceptors(tracker)
            .Options;
        await using var db = new ApplicationDbContext(options, new CurrentTenant { OrganizationId = job.OrgId });

        await new DeletionMaintenanceQueries(db).DisableParticipantSlotsAsync(lead.UserId, Now, CancellationToken.None);

        Assert.Equal(1, tracker.Started);
        Assert.Equal(1, tracker.Committed);
        Assert.Equal(InterviewStatus.Cancelled, await InDbAsync(x => x.Interviews.IgnoreQueryFilters().Where(i => i.Id == iv.Id).Select(i => i.Status).SingleAsync()));
        Assert.Equal(0, await InDbAsync(x => x.InterviewSlots.IgnoreQueryFilters().CountAsync(s => s.InterviewId == iv.Id && s.IsActive)));

        // Rebooking at the exact same slot with job.Admin + panel MUST succeed
        var replacement = await CreateInterviewSuccessAsync(job, appId, slotTime, job.Admin.UserId, [panel.UserId], by: job.Admin);
        Assert.NotEqual(iv.Id, replacement.Id);
    }
}
