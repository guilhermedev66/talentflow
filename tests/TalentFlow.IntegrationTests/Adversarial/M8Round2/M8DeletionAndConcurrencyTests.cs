using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Notifications;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.IntegrationTests.Adversarial.M8Round2;

[Collection(AdversarialCollection.Name)]
public sealed class M8DeletionAndConcurrencyTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    protected override bool UseFakeClock => true;
    protected override bool WrapStorage => true;

    [Fact]
    public async Task Deletion_cancel_vs_claim_race_never_cancels_executing_and_never_allows_duplicate_active_request()
    {
        for (var i = 0; i < 4; i++)
        {
            var candidate = await CreateCandidateReadyAsync($"Race Cancel {i}");
            using (var create = await SendAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", candidate.Session,
                new { password = "correct horse battery staple" }))
            {
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            }

            // Make request due right now
            await InDbAsync(db => db.DataRequests
                .Where(r => r.UserId == candidate.Session.UserId && r.Type == DataRequestType.Deletion)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScheduledFor, Now.AddSeconds(-1))));

            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelTask = Task.Run(async () =>
            {
                await startGate.Task;
                return await SendAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", candidate.Session);
            });
            var claimTask = Task.Run(async () =>
            {
                await startGate.Task;
                using var scope = CreateScope();
                return await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);
            });
            startGate.SetResult();
            await Task.WhenAll(cancelTask, claimTask);

            using var cancelRes = await cancelTask;
            Assert.Contains(cancelRes.StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound, HttpStatusCode.Unauthorized });

            var req = await InDbAsync(db => db.DataRequests.AsNoTracking()
                .Where(r => r.UserId == candidate.Session.UserId && r.Type == DataRequestType.Deletion).SingleAsync());
            var active = await InDbAsync(db => db.Users.Where(u => u.Id == candidate.Session.UserId).Select(u => u.IsActive).SingleAsync());

            if (req.Status == DataRequestStatus.Cancelled)
            {
                Assert.True(active);
                Assert.True(await InDbAsync(db => db.CandidateProfiles.AnyAsync(p => p.UserId == candidate.Session.UserId)));
            }
            else
            {
                Assert.Contains(req.Status, new[] { DataRequestStatus.Executing, DataRequestStatus.Completed });
                Assert.False(active);
            }
        }
    }

    [Fact]
    [Trait("finding", "M8-ADV-004")]
    public async Task Deletion_concurrent_worker_must_not_double_claim_in_progress_request_after_checkpoint_update()
    {
        // DeletionExecutor.cs:66,84 passes lockedUntil: null to UpdateRequestAsync while STILL executing!
        // Meanwhile DeletionMaintenanceQueries.ClaimAsync:29 treats ("Status" = 'Executing' AND "LockedUntil" IS NULL AND "NextAttemptAt" IS NULL) as claimable!
        var candidate = await CreateCandidateReadyAsync("Double Claim Target");
        var requestId = await InDbAsync(async db =>
        {
            var r = DataRequest.NewDeletion(candidate.Session.UserId, Now.AddDays(-15));
            db.DataRequests.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });

        var worker1InDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWorker1Continue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;

        StorageInterceptor!.OnBeforeDelete = async (_, _) =>
        {
            if (Interlocked.Increment(ref entered) == 1)
            {
                worker1InDelete.TrySetResult();
                await allowWorker1Continue.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        };

        var worker1 = Task.Run(async () =>
        {
            using var scope = CreateScope();
            return await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);
        });

        await worker1InDelete.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While worker 1 is STILL actively executing resume_cleanup (after UpdateRequestAsync cleared LockedUntil=null at lines 66 & 84),
        // launch a second concurrent DeletionExecutor instance!
        int worker2Claimed;
        try
        {
            using var scope2 = CreateScope();
            worker2Claimed = await scope2.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);
        }
        finally
        {
            allowWorker1Continue.TrySetResult();
            StorageInterceptor.OnBeforeDelete = null;
        }

        await worker1;
        var final = await InDbAsync(db => db.DataRequests.AsNoTracking().Where(r => r.Id == requestId)
            .Select(r => new { r.Status, r.AttemptCount }).SingleAsync());

        Assert.Equal(0, worker2Claimed);
        Assert.Equal(1, final.AttemptCount);
        Assert.Equal(DataRequestStatus.Completed, final.Status);
    }

    [Fact]
    public async Task Deletion_storage_failure_disables_account_immediately_records_closed_error_code_retries_and_reaches_Failed()
    {
        var candidate = await CreateCandidateReadyAsync("Crash Retry Candidate");
        var requestId = await InDbAsync(async db =>
        {
            var r = DataRequest.NewDeletion(candidate.Session.UserId, Now.AddDays(-15));
            db.DataRequests.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });

        const string secretDiskCanary = "SECRET_DISK_PATH_/var/private/canary_12345.pdf";
        StorageInterceptor!.OnBeforeDelete = (_, _) =>
            throw new StorageException("storage_io_error", new IOException(secretDiskCanary));

        // Attempt 1 -> fails in resume_cleanup, stays Executing (NEVER Pending), KillSwitch already ran!
        using (var scope = CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        var after1 = await InDbAsync(db => db.DataRequests.AsNoTracking().SingleAsync(r => r.Id == requestId));
        Assert.Equal(DataRequestStatus.Executing, after1.Status);
        Assert.Equal(1, after1.AttemptCount);
        Assert.Equal("storage_io_error", after1.LastErrorCode);
        Assert.DoesNotContain(secretDiskCanary, after1.LastErrorCode ?? string.Empty);
        Assert.NotNull(after1.NextAttemptAt);

        // KillSwitch already took effect on Attempt 1: user inactive, tokens revoked, profile Private, cannot cancel or use API
        Assert.False(await InDbAsync(db => db.Users.Where(u => u.Id == candidate.Session.UserId).Select(u => u.IsActive).SingleAsync()));
        Assert.Equal(0, await InDbAsync(db => db.RefreshTokens.CountAsync(t => t.UserId == candidate.Session.UserId && t.RevokedAt == null)));
        Assert.Equal(ProfileVisibility.Private, await InDbAsync(db => db.CandidateProfiles.Where(p => p.UserId == candidate.Session.UserId).Select(p => p.Visibility).SingleAsync()));
        using (var unauthCancel = await SendAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", candidate.Session))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthCancel.StatusCode);
            AssertNoStore(unauthCancel);
        }

        // Partial unique index must block creating a second Deletion request while Executing
        await Assert.ThrowsAsync<DbUpdateException>(() => InDbAsync(async db =>
        {
            db.DataRequests.Add(DataRequest.NewDeletion(candidate.Session.UserId, Now));
            await db.SaveChangesAsync();
        }));

        // Exhaust remaining attempts (2..5) advancing clock past NextAttemptAt each time
        for (var attempt = 2; attempt <= DeletionExecutor.MaxAttempts; attempt++)
        {
            FakeClock!.Advance(TimeSpan.FromHours(2));
            using var scope = CreateScope();
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));
        }

        var failed = await InDbAsync(db => db.DataRequests.AsNoTracking().SingleAsync(r => r.Id == requestId));
        Assert.Equal(DataRequestStatus.Failed, failed.Status);
        Assert.Equal(DeletionExecutor.MaxAttempts, failed.AttemptCount);
        Assert.Equal("storage_io_error", failed.LastErrorCode);

        // Permanent failure audited with OrganizationId == null (never leaks to an org!)
        var failedAudit = await InDbAsync(db => db.AuditEvents.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Action == "candidate.deletion.execution_failed" && a.TargetId == requestId.ToString()));
        Assert.NotNull(failedAudit);
        Assert.Null(failedAudit!.OrganizationId);

        // 6th run must NOT hot-loop (claims 0 rows)
        FakeClock!.Advance(TimeSpan.FromHours(2));
        using (var scope = CreateScope())
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        // Now simulate safe operator re-queue after fixing storage -> completes idempotently!
        StorageInterceptor.OnBeforeDelete = null;
        await InDbAsync(db => db.DataRequests.Where(r => r.Id == requestId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DataRequestStatus.Executing)
                .SetProperty(r => r.AttemptCount, 0)
                .SetProperty(r => r.NextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(r => r.LockedUntil, (DateTimeOffset?)null)));

        using (var scope = CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        var done = await InDbAsync(db => db.DataRequests.AsNoTracking().SingleAsync(r => r.Id == requestId));
        Assert.Equal(DataRequestStatus.Completed, done.Status);
        Assert.NotNull(done.CompletedAt);
        Assert.False(await InDbAsync(db => db.CandidateProfiles.AnyAsync(p => p.UserId == candidate.Session.UserId)));
    }

    [Fact]
    public async Task Deletion_across_Restrict_FKs_sole_admin_and_shared_admin_orgs_completes_cleanly_and_cleans_all_subject_data()
    {
        // Shared org (Org1): targetUser is creator + admin, secondAdmin stays active -> Org1 MUST stay active
        var targetCand = await CreateCandidateReadyAsync("Full FK Subject");
        var org1 = await CreateOrgAsync(targetCand.Session);
        var secondAdmin = await CreateSecondAdminAsync(targetCand.Session, org1.Id, "Surviving Admin");
        var job1 = await CreateJobAsync(admin: targetCand.Session, orgId: org1.Id, title: "Org1 Active Job");

        // Another candidate on Org1 has an open interview where targetUser is Lead!
        var peerCand = await CreateCandidateReadyAsync("Peer Candidate Org1");
        var (peerApp1, _) = await ApplyAndMoveToStageAsync(peerCand.Session, job1, "HR Interview");
        var peerIv1 = await CreateInterviewSuccessAsync(job1, peerApp1, Now.AddDays(3), targetCand.Session.UserId, by: secondAdmin);

        // Sole-admin org (Org2): targetUser is sole admin -> Org2 MUST deactivate, jobs close, peer app gets RetainUntil
        var org2 = await CreateOrgAsync(targetCand.Session);
        var job2 = await CreateJobAsync(admin: targetCand.Session, orgId: org2.Id, title: "Org2 Sole Admin Job");
        var (peerApp2, _) = await ApplyAndMoveToStageAsync(peerCand.Session, job2, "HR Interview");
        var peerIv2 = await CreateInterviewSuccessAsync(job2, peerApp2, Now.AddDays(4), targetCand.Session.UserId, by: targetCand.Session);

        // Third org (Org3): targetUser applies as a candidate (with evaluation, note, interview, favorite, notification, preference, claim)
        var job3 = await CreateJobAsync(title: "Org3 External Job");
        var (targetApp3, _) = await ApplyAndMoveToStageAsync(targetCand.Session, job3, "HR Interview");
        await CreateInterviewSuccessAsync(job3, targetApp3, Now.AddDays(5), job3.Admin.UserId, by: job3.Admin);

        using (var fav = await SendAsync(HttpMethod.Put, $"/api/candidates/me/favorites/{job3.JobId}", targetCand.Session))
            Assert.Equal(HttpStatusCode.NoContent, fav.StatusCode);
        using (var pref = await SendAsync(HttpMethod.Put, "/api/notifications/preferences", targetCand.Session,
            new { preferences = new[] { new { type = "StageChanged", enabled = false } } }))
            Assert.Equal(HttpStatusCode.OK, pref.StatusCode);

        // Add soft-deleted extra resume + claim + pending invitation for targetUser's email
        var (extraResumeId, _) = await UploadResumeAsync(targetCand.Session, "extra-for-deletion");
        using (var delRes = await SendAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{extraResumeId}", targetCand.Session))
            Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
        using (var inv = await SendAsync(HttpMethod.Post, $"/api/organizations/{job3.OrgId}/invitations", job3.Admin,
            new { email = targetCand.Session.Email, role = "Recruiter" }, orgHeader: job3.OrgId))
            Assert.Equal(HttpStatusCode.Created, inv.StatusCode);
        await InDbAsync(async db =>
        {
            db.UserClaims.Add(new IdentityUserClaim<Guid> { UserId = targetCand.Session.UserId, ClaimType = "test", ClaimValue = "pii-canary" });
            await db.SaveChangesAsync();
        });

        var originalEmail = targetCand.Session.Email;
        var requestId = await InDbAsync(async db =>
        {
            var r = DataRequest.NewDeletion(targetCand.Session.UserId, Now.AddDays(-15));
            db.DataRequests.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });

        using (var scope = CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        // 1. Request completed
        Assert.Equal(DataRequestStatus.Completed, await InDbAsync(db => db.DataRequests.Where(r => r.Id == requestId).Select(r => r.Status).SingleAsync()));

        // 2. Org1 stays active (other admin exists); targetUser membership deactivated; Org1 Lead interview cancelled & slot disabled
        Assert.True(await InDbAsync(db => db.Organizations.Where(o => o.Id == org1.Id).Select(o => o.IsActive).SingleAsync()));
        Assert.False(await InDbAsync(db => db.Memberships.IgnoreQueryFilters().AnyAsync(m => m.OrganizationId == org1.Id && m.UserId == targetCand.Session.UserId && m.RemovedAt == null)));
        Assert.Equal(InterviewStatus.Cancelled, await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(i => i.Id == peerIv1.Id).Select(i => i.Status).SingleAsync()));
        Assert.False(await InDbAsync(db => db.InterviewSlots.IgnoreQueryFilters().AnyAsync(s => s.UserId == targetCand.Session.UserId && s.IsActive)));

        // 3. Org2 deactivated (sole admin); job2 closed with history; peerApp2 got RetainUntil; peerIv2 cancelled
        Assert.False(await InDbAsync(db => db.Organizations.Where(o => o.Id == org2.Id).Select(o => o.IsActive).SingleAsync()));
        Assert.Equal(JobStatus.Closed, await InDbAsync(db => db.Jobs.IgnoreQueryFilters().Where(j => j.Id == job2.JobId).Select(j => j.Status).SingleAsync()));
        Assert.True(await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().AnyAsync(h => h.JobId == job2.JobId && h.To == JobStatus.Closed && h.Reason == "organization_deactivated")));
        Assert.NotNull(await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == peerApp2).Select(a => a.RetainUntil).SingleAsync()));
        Assert.Equal(InterviewStatus.Cancelled, await InDbAsync(db => db.Interviews.IgnoreQueryFilters().Where(i => i.Id == peerIv2.Id).Select(i => i.Status).SingleAsync()));

        // 4. All subject data purged & AspNetUsers anonymized (preserving Restrict FKs!)
        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.CandidateUserId == targetCand.Session.UserId)));
        Assert.False(await InDbAsync(db => db.CandidateProfiles.AnyAsync(p => p.UserId == targetCand.Session.UserId)));
        Assert.False(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.CandidateProfileId == targetCand.ProfileId)));
        Assert.False(await InDbAsync(db => db.JobFavorites.AnyAsync(f => f.CandidateUserId == targetCand.Session.UserId)));
        Assert.False(await InDbAsync(db => db.NotificationPreferences.AnyAsync(p => p.UserId == targetCand.Session.UserId)));
        Assert.False(await InDbAsync(db => db.Notifications.AnyAsync(n => n.RecipientUserId == targetCand.Session.UserId)));
        Assert.False(await InDbAsync(db => db.UserClaims.AnyAsync(c => c.UserId == targetCand.Session.UserId)));
        Assert.False(await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters().AnyAsync(i => i.NormalizedEmail == originalEmail.ToUpperInvariant())));

        var anonUser = await InDbAsync(db => db.Users.SingleAsync(u => u.Id == targetCand.Session.UserId));
        Assert.False(anonUser.IsActive);
        Assert.Equal("Deleted User", anonUser.DisplayName);
        Assert.NotEqual(originalEmail, anonUser.Email);

        // 5. Original email is freed for independent re-registration
        var rereg = await RegisterWithNameAsync(originalEmail, "Fresh Account");
        Assert.NotEqual(targetCand.Session.UserId, rereg.Id);
    }

    [Fact]
    [Trait("finding", "M8-ADV-005")]
    public async Task Deletion_must_not_rewrite_Accepted_invitation_status_to_Revoked_while_anonymizing_email()
    {
        // M8_SPEC.md:36: "convites aceitos nao sao reescritos se isso quebrar integridade, mas qualquer dado pessoal remanescente e anonimizado."
        // DeletionMaintenanceQueries.cs:206-208 unconditionally sets Status=Revoked & RevokedAt=now on Accepted invitations!
        var job = await CreateJobAsync(title: "Accepted Invite Integrity");
        var invitee = await CreateCandidateReadyAsync("Invited Member");
        await AddMemberSessionAsync(job.Admin, job.OrgId, invitee.Session, "Recruiter");

        var acceptedBefore = await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters()
            .SingleAsync(i => i.OrganizationId == job.OrgId && i.AcceptedByUserId == invitee.Session.UserId));
        Assert.Equal(InvitationStatus.Accepted, acceptedBefore.Status);

        await InDbAsync(async db =>
        {
            db.DataRequests.Add(DataRequest.NewDeletion(invitee.Session.UserId, Now.AddDays(-15)));
            await db.SaveChangesAsync();
        });

        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);

        var after = await InDbAsync(db => db.OrganizationInvitations.IgnoreQueryFilters().SingleAsync(i => i.Id == acceptedBefore.Id));
        Assert.NotEqual(invitee.Session.Email, after.Email); // Email anonymized
        Assert.Equal(InvitationStatus.Accepted, after.Status); // Status MUST remain Accepted, NOT corrupted to Revoked!
        Assert.Null(after.RevokedAt);
    }

    [Fact]
    [Trait("finding", "M8-ADV-006")]
    public async Task Deletion_sole_admin_org_deactivation_must_delete_draft_answers_of_cancelled_InProgress_assessments()
    {
        // DOMAIN_RULES.md M6 rule 7: draft answers are deleted when an assignment is cancelled!
        // DeletionMaintenanceQueries.cs:131-133 cancels InProgress assignments WITHOUT deleting AssessmentAnswers / AssessmentAnswerOptions!
        var job = await CreateJobAsync(title: "Sole Admin Assessment Draft");
        var peer = await CreateCandidateReadyAsync("Peer With Draft");
        var (appId, _) = await ApplyAndMoveToStageAsync(peer.Session, job, "Assessment");

        // Create & publish a questionnaire, assign to peer, start and save draft answer
        using var qCreate = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin, new
        {
            title = "Draft Leak Quiz",
            timeLimitMinutes = 60,
            questions = new[] { new { kind = "ShortText", prompt = "Explain ACID", required = true } }
        }, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.Created, qCreate.StatusCode);
        using var qDoc = JsonDocument.Parse(await qCreate.Content.ReadAsStringAsync());
        var qId = qDoc.RootElement.GetProperty("id").GetGuid();
        var versionEl = qDoc.RootElement.GetProperty("version");
        var vId = versionEl.GetProperty("id").GetGuid();
        var questionId = versionEl.GetProperty("questions")[0].GetProperty("id").GetGuid();
        var vTag = qCreate.Headers.ETag!.Tag;

        using (var pub = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires/{qId}/versions/{vId}/publish",
            job.Admin, ifMatch: vTag, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.OK, pub.StatusCode);

        using var assign = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments",
            job.Admin, new { versionId = vId, dueInDays = 7 }, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.Created, assign.StatusCode);
        var assignId = JsonDocument.Parse(await assign.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        using var start = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/start",
            peer.Session, new { acceptNotice = true });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var aTag = start.Headers.ETag!.Tag;

        using var draft = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers",
            peer.Session, new { answers = new[] { new { questionId, text = "DRAFT_ANSWER_SHOULD_BE_DELETED" } } }, ifMatch: aTag);
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);

        // Now delete sole admin -> org deactivates -> InProgress assignment cancelled
        await InDbAsync(async db =>
        {
            db.DataRequests.Add(DataRequest.NewDeletion(job.Admin.UserId, Now.AddDays(-15)));
            await db.SaveChangesAsync();
        });
        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);

        Assert.Equal(AssignmentStatus.Cancelled, await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters()
            .Where(a => a.Id == assignId).Select(a => a.Status).SingleAsync()));
        Assert.Equal(0, await InDbAsync(db => db.AssessmentAnswers.IgnoreQueryFilters().CountAsync(a => a.AssignmentId == assignId)));
    }

    [Fact]
    [Trait("finding", "M8-ADV-007")]
    public async Task Deletion_execution_must_audit_execution_started_and_execution_completed_with_null_org()
    {
        // M8_SPEC.md:98: "Auditar ... candidate.deletion.execution_started|completed|failed"
        var candidate = await CreateCandidateReadyAsync("Audit Execution Subject");
        var requestId = await InDbAsync(async db =>
        {
            var r = DataRequest.NewDeletion(candidate.Session.UserId, Now.AddDays(-15));
            db.DataRequests.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });

        using (var scope = CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        var actions = await InDbAsync(db => db.AuditEvents.AsNoTracking()
            .Where(a => a.TargetId == requestId.ToString() && a.OrganizationId == null)
            .Select(a => a.Action).ToListAsync());

        Assert.Contains("candidate.deletion.execution_started", actions);
        Assert.Contains("candidate.deletion.execution_completed", actions);
    }

    [Fact]
    public async Task OrganizationsController_Create_blocked_on_AspNetUsers_FOR_UPDATE_rejects_deactivated_creator()
    {
        var user = await CreateSessionAsync();

        // Hold FOR UPDATE on AspNetUsers to deterministically prove OrganizationsController.Create re-checks IsActive under lock
        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"AspNetUsers\" WHERE \"Id\" = @id FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("id", user.UserId);
            await lockCmd.ExecuteScalarAsync();
        }

        var createTask = SendAsync(HttpMethod.Post, "/api/organizations", user,
            new { name = "Blocked Orphan Org", slug = "blocked-orphan-" + Guid.NewGuid().ToString("N")[..8] });

        // Wait until POST /api/organizations is waiting on the AspNetUsers lock (or completes early)
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && !createTask.IsCompleted)
        {
            await using var probe = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", conn, tx);
            if ((long)(await probe.ExecuteScalarAsync())! > 0) break;
            await Task.Delay(25);
        }

        // Deactivate user inside the lock-holding transaction and commit
        await using (var deactivate = new NpgsqlCommand("UPDATE \"AspNetUsers\" SET \"IsActive\" = FALSE WHERE \"Id\" = @id", conn, tx))
        {
            deactivate.Parameters.AddWithValue("id", user.UserId);
            await deactivate.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();

        using var response = await createTask;
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, await InDbAsync(db => db.Organizations.CountAsync(o => o.CreatedByUserId == user.UserId)));
    }
}
