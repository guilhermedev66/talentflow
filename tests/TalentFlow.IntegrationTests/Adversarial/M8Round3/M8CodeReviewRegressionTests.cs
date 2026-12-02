using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;
using TalentFlow.IntegrationTests.Adversarial.M8Round2;

namespace TalentFlow.IntegrationTests.Adversarial.M8Round3;

/// <summary>
/// Failing regression tests for confirmed BLOCKER/IMPORTANT findings from docs/security/M8_CODE_REVIEW.md.
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class M8CodeReviewRegressionTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    protected override bool UseFakeClock => true;

    [Fact]
    [Trait("finding", "M8-CR-B1")]
    public async Task B1_InvitationAccept_must_reject_inactive_or_killswitched_user_and_never_create_membership()
    {
        // InvitationService.cs:98-100 locks AspNetUsers FOR SHARE to pair with DeletionExecutor Phase 0 KillSwitch,
        // but omits "!user.IsActive" in the check. Between Phase 0 (IsActive=false, NormalizedEmail still intact)
        // and Phase 4 (AnonymizeAccount), AcceptAsync still succeeds and creates a brand-new active Membership!
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var invitee = await CreateSessionAsync();

        using (var inv = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/invitations", admin,
            new { email = invitee.Email, role = "Recruiter" }, orgHeader: org.Id))
        {
            Assert.Equal(HttpStatusCode.Created, inv.StatusCode);
        }

        var rawToken = InvitationDelivery.Messages
            .Last(m => m.OrganizationId == org.Id && string.Equals(m.Email, invitee.Email, StringComparison.OrdinalIgnoreCase))
            .RawToken;

        // Simulate Phase 0 KillSwitch committed (IsActive=false, NormalizedEmail unchanged until Phase 4)
        using (var scope = CreateScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<DeletionMaintenanceQueries>();
            await queries.KillSwitchAsync(invitee.UserId, Guid.NewGuid().ToString("N"), Now, default);
        }

        Assert.False(await InDbAsync(db => db.Users.Where(u => u.Id == invitee.UserId).Select(u => u.IsActive).SingleAsync()));

        // An in-flight AcceptAsync (already past JWT validation before KillSwitch committed, or any call for an inactive user)
        // acquires AspNetUsers FOR SHARE, observes IsActive == false, and MUST return false without creating a Membership.
        bool accepted;
        using (var scope = CreateScope())
        {
            var acceptService = scope.ServiceProvider.GetRequiredService<InvitationAcceptService>();
            accepted = await acceptService.AcceptAsync(invitee.UserId, rawToken, null, default);
        }

        Assert.False(accepted);
        Assert.False(await InDbAsync(db => db.Memberships.IgnoreQueryFilters()
            .AnyAsync(m => m.OrganizationId == org.Id && m.UserId == invitee.UserId && m.RemovedAt == null)));
    }

    [Fact]
    [Trait("finding", "M8-CR-I1")]
    public async Task I1a_OrganizationsController_must_reject_demoting_or_removing_last_active_admin_when_other_admin_user_is_inactive()
    {
        // OrganizationsController.cs:98-100 (ChangeRole) and :116-118 (Remove) count active Memberships with Role=OrganizationAdmin
        // WITHOUT joining AspNetUsers to require u.IsActive == true. If the second admin's account is inactive (e.g. suspended
        // or in Phase 0 of DeletionExecutor), the sole active admin can demote or remove themselves -> orphaned active org!
        var admin1 = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin1);
        var admin2 = await CreateSecondAdminAsync(admin1, org.Id, "Inactive Peer Admin");

        // Deactivate admin2's user account while leaving admin2's Membership row untouched (RemovedAt == null)
        await InDbAsync(db => db.Users.Where(u => u.Id == admin2.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)));

        var admin1MembershipId = await GetMembershipIdAsync(admin1, org.Id, admin1.Email);

        // Attempting to demote the last ACTIVE admin must return 409 Conflict
        using (var patchRes = await SendAsync(HttpMethod.Patch, $"/api/organizations/{org.Id}/members/{admin1MembershipId}",
            admin1, new { role = "Recruiter" }, orgHeader: org.Id))
        {
            AssertProblemJson(patchRes, HttpStatusCode.Conflict);
        }

        // Attempting to remove the last ACTIVE admin must also return 409 Conflict
        using (var delRes = await SendAsync(HttpMethod.Delete, $"/api/organizations/{org.Id}/members/{admin1MembershipId}",
            admin1, orgHeader: org.Id))
        {
            AssertProblemJson(delRes, HttpStatusCode.Conflict);
        }
    }

    [Fact]
    [Trait("finding", "M8-CR-I1")]
    public async Task I1b_DeletionExecutor_must_deactivate_org_when_only_other_admin_user_is_inactive()
    {
        // DeletionMaintenanceQueries.cs:65-67 (HasOtherActiveAdminAsync) checks Memberships.RemovedAt == null
        // WITHOUT joining AspNetUsers to require u.IsActive == true. When admin1 is deleted while admin2 is inactive,
        // the org remains IsActive == true with Published jobs and Applications.RetainUntil == null (infinite retention).
        var job = await CreateJobAsync(title: "Orphan Active Org Job");
        var admin2 = await CreateSecondAdminAsync(job.Admin, job.OrgId, "Inactive Second Admin");
        var appId = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, job.Stages["Application"].Id, Now.AddDays(-2));

        await InDbAsync(db => db.Users.Where(u => u.Id == admin2.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)));

        await InDbAsync(async db =>
        {
            db.DataRequests.Add(DataRequest.NewDeletion(job.Admin.UserId, Now.AddDays(-15)));
            await db.SaveChangesAsync();
        });

        using (var scope = CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        Assert.False(await InDbAsync(db => db.Organizations.Where(o => o.Id == job.OrgId).Select(o => o.IsActive).SingleAsync()));
        Assert.Equal(JobStatus.Closed, await InDbAsync(db => db.Jobs.IgnoreQueryFilters().Where(j => j.Id == job.JobId).Select(j => j.Status).SingleAsync()));
        Assert.NotNull(await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync()));
    }

    [Fact]
    [Trait("finding", "M8-CR-I2")]
    public async Task I2_AuditEvents_must_hide_evaluations_notes_interviews_and_assessments_about_admin_own_application()
    {
        // AuditEventsController.cs:66-71 only excludes AuditEvents with TargetType == "Application" for own applications.
        // However, AuditAllowlist.cs includes evaluation.created/updated (TargetType="Evaluation"), note.created/updated/deleted
        // (TargetType="ApplicationNote"), assessment.assigned/cancelled/answers.read (TargetType="AssessmentAssignment"),
        // and interview.created/rescheduled (TargetType="Interview") — all of which leak to an admin-candidate!
        var founder = await CreateSessionAsync();
        var job = await CreateJobAsync(admin: founder, title: "Conflict Audit Job");
        var candAdmin = await CreateCandidateReadyAsync("Candidate Promoted Admin");

        // Candidate applies BEFORE becoming a member of the organization
        var (appId, _) = await ApplyAndMoveToStageAsync(candAdmin.Session, job, "HR Interview");

        // Later invited and promoted to OrganizationAdmin
        await AddMemberSessionAsync(founder, job.OrgId, candAdmin.Session, "OrganizationAdmin");

        // Founder performs recruiter actions on candAdmin's application
        Guid evalId;
        using (var evalRes = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/evaluations",
            founder,
            new
            {
                stageId = job.Stages["HR Interview"].Id,
                recommendation = "No",
                criteriaScores = new[] { new { criterion = "Technical", score = 2 } },
                comment = "Confidential evaluation"
            },
            orgHeader: job.OrgId))
        {
            Assert.True(evalRes.StatusCode == HttpStatusCode.Created,
                $"Evaluation create failed: {(int)evalRes.StatusCode} {await evalRes.Content.ReadAsStringAsync()}");
            evalId = JsonDocument.Parse(await evalRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        Guid noteId;
        using (var noteRes = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/notes",
            founder,
            new { text = "Private author-only note", visibility = "Author" },
            orgHeader: job.OrgId))
        {
            Assert.True(noteRes.StatusCode == HttpStatusCode.Created,
                $"Note create failed: {(int)noteRes.StatusCode} {await noteRes.Content.ReadAsStringAsync()}");
            noteId = JsonDocument.Parse(await noteRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        var interview = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(3), founder.UserId, by: founder);

        using (var dlRes = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume",
            founder, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, dlRes.StatusCode);
        }

        // Now candAdmin queries GET /audit-events for the organization
        using var auditRes = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/audit-events?pageSize=50",
            candAdmin.Session, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        AssertNoStore(auditRes);
        var raw = await auditRes.Content.ReadAsStringAsync();

        // NONE of the events targeting candAdmin's own application or its child entities may appear!
        Assert.DoesNotContain(appId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(evalId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(noteId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(interview.Id.ToString(), raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("finding", "M8-CR-I3")]
    public async Task I3_DeletionExecutor_cancelling_Lead_interview_must_release_candidate_and_panel_slots_for_rebooking()
    {
        // DeletionMaintenanceQueries.cs:83-93 cancels open interviews where the deleted user was Lead,
        // but only sets InterviewSlots.IsActive = false WHERE s.UserId == userId — leaving the candidate's
        // and panel interviewer's slots IsActive = true forever on a terminal Cancelled interview!
        var job = await CreateJobAsync(title: "Lead Slot Release Job");
        var lead = await CreateRecruiterAsync(job.Admin, job.OrgId, "Lead To Delete");
        var panel = await CreateRecruiterAsync(job.Admin, job.OrgId, "Panel Remaining");
        var cand = await CreateCandidateReadyAsync("Slot Candidate");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job, "HR Interview");

        var slotTime = Now.AddDays(3);
        var iv = await CreateInterviewSuccessAsync(job, appId, slotTime, lead.UserId, [panel.UserId], by: job.Admin);

        // Delete ONLY the Lead interviewer; Org remains active because job.Admin is still active
        await InDbAsync(async db =>
        {
            db.DataRequests.Add(DataRequest.NewDeletion(lead.UserId, Now.AddDays(-15)));
            await db.SaveChangesAsync();
        });

        using (var scope = CreateScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default));

        Assert.True(await InDbAsync(db => db.Organizations.Where(o => o.Id == job.OrgId).Select(o => o.IsActive).SingleAsync()));
        Assert.Equal(InterviewStatus.Cancelled, await InDbAsync(db => db.Interviews.IgnoreQueryFilters()
            .Where(i => i.Id == iv.Id).Select(i => i.Status).SingleAsync()));

        // Every slot belonging to the cancelled interview (candidate, lead AND panel) MUST be deactivated
        Assert.False(await InDbAsync(db => db.InterviewSlots.IgnoreQueryFilters()
            .AnyAsync(s => s.InterviewId == iv.Id && s.IsActive)));

        // Rebooking a replacement interview at the EXACT same slotTime with job.Admin + panel MUST succeed (201 Created, not 409)
        var replacement = await CreateInterviewSuccessAsync(job, appId, slotTime, job.Admin.UserId, [panel.UserId], by: job.Admin);
        Assert.NotEqual(iv.Id, replacement.Id);
    }

    [Fact]
    [Trait("finding", "M8-CR-I4")]
    public async Task I4_DeletionExecutor_must_mark_expired_lease_at_max_attempts_as_Failed_and_audit()
    {
        // DeletionMaintenanceQueries.cs:22-36 filters AttemptCount < maxAttempts without a poison-pill sweep
        // (unlike NotificationDispatcher.cs:109-112). If the worker crashes abruptly during the 5th attempt,
        // once LockedUntil expires the request stays stuck in Executing forever with no Failed transition or audit.
        var cand = await CreateCandidateReadyAsync("Poison Pill Deletion Candidate");
        var requestId = await InDbAsync(async db =>
        {
            var r = DataRequest.NewDeletion(cand.Session.UserId, Now.AddDays(-15));
            db.DataRequests.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });

        // Simulate a hard crash during Attempt 5 whose lease has already expired
        await InDbAsync(db => db.DataRequests.Where(r => r.Id == requestId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, DataRequestStatus.Executing)
                .SetProperty(r => r.AttemptCount, DeletionExecutor.MaxAttempts)
                .SetProperty(r => r.ExecutionStartedAt, (DateTimeOffset?)Now.AddHours(-1))
                .SetProperty(r => r.LockedUntil, (DateTimeOffset?)Now.AddMinutes(-10))
                .SetProperty(r => r.NextAttemptAt, (DateTimeOffset?)null)));

        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);

        var updated = await InDbAsync(db => db.DataRequests.AsNoTracking().SingleAsync(r => r.Id == requestId));
        Assert.Equal(DataRequestStatus.Failed, updated.Status);
        Assert.Null(updated.LockedUntil);
        Assert.False(string.IsNullOrWhiteSpace(updated.LastErrorCode));
        Assert.True(await InDbAsync(db => db.AuditEvents.AsNoTracking()
            .AnyAsync(a => a.Action == "candidate.deletion.execution_failed" && a.TargetId == requestId.ToString())));
    }
}
