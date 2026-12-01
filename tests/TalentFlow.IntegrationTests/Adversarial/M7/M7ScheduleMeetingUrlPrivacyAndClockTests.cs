using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial.M7;

[Collection(AdversarialCollection.Name)]
public sealed class M7ScheduleMeetingUrlPrivacyAndClockTests(PostgresFixture postgres)
    : InterviewAdversarialTestBase(postgres)
{
    protected override bool UseFakeClock => true;

    [Fact]
    public async Task Schedule_conflicts_cover_overlap_adjacency_same_candidate_no_cross_org_oracle_and_slot_release_on_all_endings()
    {
        var jobA1 = await CreateJobAsync(title: "Org A Role 1");
        var jobA2 = await CreateJobAsync(admin: jobA1.Admin, orgId: jobA1.OrgId, title: "Org A Role 2");
        var jobB = await CreateJobAsync(title: "Org B Role");
        var rec = await CreateRecruiterAsync(jobA1.Admin, jobA1.OrgId, "Shared Interviewer");
        await AddMemberSessionAsync(jobB.Admin, jobB.OrgId, rec, "Recruiter");

        var cand1 = await CreateCandidateReadyAsync("Cand One");
        var cand2 = await CreateCandidateReadyAsync("Cand Two");

        var (appA1C1, _) = await ApplyAndMoveToStageAsync(cand1.Session, jobA1);
        var (appA2C1, _) = await ApplyAndMoveToStageAsync(cand1.Session, jobA2);
        var (appA1C2, _) = await ApplyAndMoveToStageAsync(cand2.Session, jobA1);
        var (appBC1, _) = await ApplyAndMoveToStageAsync(cand1.Session, jobB);

        var slot1Start = Now.AddDays(2); // [t, t+60m)
        var iv1 = await CreateInterviewSuccessAsync(jobA1, appA1C1, slot1Start, rec.UserId, durationMinutes: 60);

        // 1. Partial overlap on same interviewer (different candidate, same org) -> 409 interview_conflict (no leaky detail)
        using var overlapRec = await SendAsync(HttpMethod.Post, InterviewsPath(jobA1, appA1C2), jobA1.Admin, new
        {
            startsAt = slot1Start.AddMinutes(30).ToString("O"),
            durationMinutes = 60,
            mode = "Online",
            meetingUrl = "https://meet.example.com/overlap-rec",
            participants = new[] { new { userId = rec.UserId, role = "Lead" } }
        }, orgHeader: jobA1.OrgId);
        await AssertProblemCodeAsync(overlapRec, HttpStatusCode.Conflict, "interview_conflict");
        var overlapBody = await overlapRec.Content.ReadAsStringAsync();
        Assert.DoesNotContain(rec.UserId.ToString(), overlapBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(iv1.Id.ToString(), overlapBody, StringComparison.OrdinalIgnoreCase);

        // 2. Same candidate in another job of SAME org with different interviewer -> 409 interview_conflict
        using var overlapCand = await SendAsync(HttpMethod.Post, InterviewsPath(jobA2, appA2C1), jobA1.Admin, new
        {
            startsAt = slot1Start.AddMinutes(15).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/overlap-cand",
            participants = new[] { new { userId = jobA1.Admin.UserId, role = "Lead" } }
        }, orgHeader: jobA1.OrgId);
        await AssertProblemCodeAsync(overlapCand, HttpStatusCode.Conflict, "interview_conflict");

        // 3. Adjacent interval [t+60m, t+105m) for BOTH same candidate and same interviewer -> ALLOWED (201)
        var ivAdj = await CreateInterviewSuccessAsync(jobA1, appA1C1, slot1Start.AddMinutes(60), rec.UserId, durationMinutes: 45);

        // 4. Cross-org zero oracle: Org B schedules at exact same time as Org A for BOTH same candidate and same multi-org interviewer -> 201!
        _ = await CreateInterviewSuccessAsync(jobB, appBC1, slot1Start, rec.UserId, durationMinutes: 60);

        // 5. Slot release on Cancel
        using var cancel = await SendAsync(HttpMethod.Post, $"{InterviewsPath(jobA1, appA1C1)}/{iv1.Id}/cancel",
            jobA1.Admin, ifMatch: iv1.ETag, orgHeader: jobA1.OrgId);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        var iv1Reused = await CreateInterviewSuccessAsync(jobA1, appA1C2, slot1Start, rec.UserId, durationMinutes: 60);

        // 6. Slot release on Candidate Decline
        using var decline = await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv1Reused.Id}/decline",
            cand2.Session, ifMatch: iv1Reused.ETag);
        Assert.Equal(HttpStatusCode.OK, decline.StatusCode);
        var ivForComplete = await CreateInterviewSuccessAsync(jobA1, appA1C2, slot1Start, rec.UserId, durationMinutes: 60);

        // Confirm ivForComplete and ivAdj, advance clock past start to test Complete slot release
        using var conf1 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{ivForComplete.Id}/confirm",
            cand2.Session, ifMatch: ivForComplete.ETag);
        Assert.Equal(HttpStatusCode.OK, conf1.StatusCode);
        var conf1Tag = conf1.Headers.ETag!.Tag;

        // 7. Slot release on Reject, Withdraw, Hire
        // Test Withdraw on cand1's appA2C1
        var slotW = Now.AddDays(5);
        _ = await CreateInterviewSuccessAsync(jobA2, appA2C1, slotW, jobA1.Admin.UserId, durationMinutes: 30);
        using var appA2Get = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appA2C1}", cand1.Session);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appA2C1}/withdraw",
            cand1.Session, new { reason = "other offer" }, ifMatch: appA2Get.Headers.ETag!.Tag)).StatusCode);
        // Admin's slotW is now free for cand2!
        _ = await CreateInterviewSuccessAsync(jobA1, appA1C2, slotW, jobA1.Admin.UserId, durationMinutes: 30);

        // Test Reject on cand1's appA1C1 (cancels ivAdj and releases rec's slot at slot1Start+60m)
        using var appA1C1Get = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA1.OrgId}/jobs/{jobA1.JobId}/applications/{appA1C1}", jobA1.Admin, orgHeader: jobA1.OrgId);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA1.OrgId}/jobs/{jobA1.JobId}/applications/{appA1C1}/reject", jobA1.Admin,
            new { reasonCode = "PositionFilled", note = "SECRET_REJECT_NOTE" }, ifMatch: appA1C1Get.Headers.ETag!.Tag, orgHeader: jobA1.OrgId)).StatusCode);
        // Verify slot1Start+60m is now free for rec
        _ = await CreateInterviewSuccessAsync(jobA1, appA1C2, slot1Start.AddMinutes(60), rec.UserId, durationMinutes: 45);

        // Test Hire on cand2's appA1C2 after Complete of ivForComplete
        // Advance clock past slot1Start and refresh admin token (access token TTL is 15m)
        FakeClock!.Set(slot1Start.AddMinutes(10));
        var adminFresh = await LoginAsync(jobA1.Admin.Email) with { UserId = jobA1.Admin.UserId, Email = jobA1.Admin.Email };
        using var comp = await SendAsync(HttpMethod.Post, $"{InterviewsPath(jobA1, appA1C2)}/{ivForComplete.Id}/complete",
            adminFresh, ifMatch: conf1Tag, orgHeader: jobA1.OrgId);
        Assert.Equal(HttpStatusCode.OK, comp.StatusCode);
        // Verify Complete deactivated the slot
        var activeSlotsForCompleted = await InDbAsync(db =>
            db.InterviewSlots.IgnoreQueryFilters().CountAsync(s => s.InterviewId == ivForComplete.Id && s.IsActive));
        Assert.Equal(0, activeSlotsForCompleted);

        // Now move cand2 to Offer and Hire -> cancels remaining open interviews and releases all slots
        using var appC2Get = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA1.OrgId}/jobs/{jobA1.JobId}/applications/{appA1C2}", adminFresh, orgHeader: jobA1.OrgId);
        using var toOffer = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA1.OrgId}/jobs/{jobA1.JobId}/applications/{appA1C2}/move", adminFresh,
            new { targetStageId = jobA1.Stages["Offer"].Id, reasonCode = "FastTrack" }, ifMatch: appC2Get.Headers.ETag!.Tag, orgHeader: jobA1.OrgId);
        Assert.Equal(HttpStatusCode.OK, toOffer.StatusCode);
        using var hire = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA1.OrgId}/jobs/{jobA1.JobId}/applications/{appA1C2}/hire", adminFresh,
            new { }, ifMatch: toOffer.Headers.ETag!.Tag, orgHeader: jobA1.OrgId);
        Assert.Equal(HttpStatusCode.OK, hire.StatusCode);

        var openSlotsAfterHire = await InDbAsync(db =>
            db.InterviewSlots.IgnoreQueryFilters().CountAsync(s => s.OrganizationId == jobA1.OrgId && s.IsActive));
        Assert.Equal(0, openSlotsAfterHire);
    }

    [Fact]
    public async Task MeetingUrl_and_Location_adversarial_inputs_are_rejected_with_400_without_echo()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand URL");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);

        var badUrls = new[]
        {
            "javascript:alert(1)",
            "data:text/html,<script>alert(1)</script>",
            "http://meet.example.com/room",
            "https://user:pass@meet.example.com/room",
            "https://127.0.0.1/room",
            "https://127.1/room",
            "https://2130706433/room",
            "https://0x7f000001/room",
            "https://0177.0.0.1/room",
            "https://[::1]/room",
            "https://[::ffff:127.0.0.1]/room",
            "https://169.254.169.254/latest/meta-data",
            "https://localhost/room",
            "https://sub.localhost/room",
            "https://meet.local/room",
            "https://meet.internal/room",
            "https://intranet/room",
            "https://meet.example.com:8443/room",
            "https://xn--80ak6aa92e.com/room",
            "https://meet.example.com/room\u202Eevil",
            "https://meet.example.com/room\r\nX-Injected: 1",
            "https://meet.example.com/" + new string('a', 500)
        };

        foreach (var bad in badUrls)
        {
            using var res = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
            {
                startsAt = Now.AddDays(2).ToString("O"),
                durationMinutes = 30,
                mode = "Online",
                meetingUrl = bad,
                participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
            }, orgHeader: job.OrgId);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            var raw = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(bad, raw, StringComparison.Ordinal);
        }

        // Mode coherence: OnSite with meetingUrl -> 400; Online with location -> 400; Location with bidi/control -> 400
        AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = Now.AddDays(2).ToString("O"),
            durationMinutes = 30,
            mode = "OnSite",
            location = "Room 1",
            meetingUrl = "https://meet.example.com/room",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.BadRequest);

        AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = Now.AddDays(2).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            location = "Room 1",
            meetingUrl = "https://meet.example.com/room",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.BadRequest);

        foreach (var badLoc in new[] { "Room\u202E402", "Room\0Zero", "Room\nMultiline" })
        {
            using var res = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
            {
                startsAt = Now.AddDays(2).ToString("O"),
                durationMinutes = 30,
                mode = "OnSite",
                location = badLoc,
                participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
            }, orgHeader: job.OrgId);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            Assert.DoesNotContain(badLoc, await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("finding", "M7-ADV-001")]
    public async Task MeetingUrl_with_empty_userinfo_at_sign_must_be_rejected_with_400()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand EmptyUserInfo");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);

        using var res = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = Now.AddDays(2).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://@meet.example.com/room",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId);
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Timestamp_without_offset_is_rejected_and_offset_or_DST_input_normalizes_to_exact_UTC()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand TZ");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);

        // Missing offset -> 400
        AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = "2026-12-03T10:00:00",
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/no-offset",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.BadRequest);

        // Too soon (< 1h) or too far (> 90d) -> 400
        AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = Now.AddMinutes(59).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/too-soon",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.BadRequest);

        AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = Now.AddDays(91).ToString("O"),
            durationMinutes = 30,
            mode = "Online",
            meetingUrl = "https://meet.example.com/too-far",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId), HttpStatusCode.BadRequest);

        // Explicit -03:00 offset -> stored and returned as exact UTC (+00:00)
        using var ok = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
        {
            startsAt = "2026-12-03T11:30:00-03:00",
            durationMinutes = 45,
            mode = "Online",
            meetingUrl = "https://meet.example.com/utc-check",
            participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
        }, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        var storedStart = doc.RootElement.GetProperty("startsAt").GetDateTimeOffset();
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 14, 30, 0, TimeSpan.Zero), storedStart);
        Assert.Equal(TimeSpan.Zero, storedStart.Offset);

        // Signed / comma enums -> 400
        foreach (var badMode in new[] { "+1", "1", "Online, OnSite" })
        {
            AssertProblemJson(await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), job.Admin, new
            {
                startsAt = Now.AddDays(4).ToString("O"),
                durationMinutes = 30,
                mode = badMode,
                meetingUrl = "https://meet.example.com/bad-enum",
                participants = new[] { new { userId = job.Admin.UserId, role = "Lead" } }
            }, orgHeader: job.OrgId), HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    [Trait("finding", "M7-ADV-002")]
    public async Task Reschedule_on_cancelled_interview_with_malformed_body_must_return_409_before_400()
    {
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync("Cand Order");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);
        var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2), job.Admin.UserId);

        using var cancelled = await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/cancel",
            job.Admin, ifMatch: iv.ETag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        var cancelledTag = cancelled.Headers.ETag!.Tag;

        // Order contract (docs/API_CONTRACTS.md:370): 404 -> 428/412 -> 409 -> 400
        using var res = await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/reschedule",
            job.Admin, new { startsAt = "2026-12-05T10:00:00", durationMinutes = 30, mode = "NotAMode" },
            ifMatch: cancelledTag, orgHeader: job.OrgId);
        await AssertProblemCodeAsync(res, HttpStatusCode.Conflict, "invalid_transition");
    }

    [Fact]
    [Trait("finding", "M7-ADV-003")]
    public async Task Reschedule_must_reject_when_an_existing_participant_became_inactive()
    {
        var job = await CreateJobAsync();
        var rec = await CreateRecruiterAsync(job.Admin, job.OrgId, "Will Deactivate");
        var cand = await CreateCandidateReadyAsync("Cand InactivePart");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);
        var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2), rec.UserId);

        // Deactivate the interviewer account directly
        await InDbAsync(db => db.Users.Where(u => u.Id == rec.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)));

        using var resched = await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/reschedule",
            job.Admin, new
            {
                startsAt = Now.AddDays(3).ToString("O"),
                durationMinutes = 30,
                mode = "Online",
                meetingUrl = "https://meet.example.com/resched-inactive"
            }, ifMatch: iv.ETag, orgHeader: job.OrgId);
        AssertProblemJson(resched, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Candidate_privacy_no_auto_effects_idempotency_past_clock_and_LGPD_export()
    {
        var job = await CreateJobAsync();
        var lead = await CreateRecruiterAsync(job.Admin, job.OrgId, "Lead Visible Name");
        var panel = await CreateRecruiterAsync(job.Admin, job.OrgId, "SECRET_PANEL_NAME");
        var cand = await CreateCandidateReadyAsync("Cand Privacy");
        var (appId, _) = await ApplyAndMoveToStageAsync(cand.Session, job);

        // Add internal evaluation and note to verify candidate never sees them
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/notes", job.Admin,
            new { text = "SECRET_NOTE_M7", visibility = "Team" }, orgHeader: job.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/evaluations", job.Admin,
            new { stageId = job.Stages["HR Interview"].Id, recommendation = "StrongYes", comment = "SECRET_EVAL_M7" }, orgHeader: job.OrgId)).StatusCode);

        const string secretLink = "https://meet.example.com/room/SECRET_MEET_LINK";
        var iv = await CreateInterviewSuccessAsync(job, appId, Now.AddDays(2), lead.UserId, [panel.UserId], meetingUrl: secretLink);

        // While Proposed: candidate sees leadDisplayName and meetingUrl, NEVER panel/email/userId/notes/evals
        using var getProposed = await SendAsync(HttpMethod.Get, $"/api/candidates/me/interviews/{iv.Id}", cand.Session);
        Assert.Equal(HttpStatusCode.OK, getProposed.StatusCode);
        AssertNoStore(getProposed);
        var rawProposed = await getProposed.Content.ReadAsStringAsync();
        Assert.Contains("Lead Visible Name", rawProposed);
        Assert.Contains(secretLink, rawProposed);
        Assert.DoesNotContain("SECRET_PANEL_NAME", rawProposed);
        Assert.DoesNotContain("SECRET_NOTE_M7", rawProposed);
        Assert.DoesNotContain("SECRET_EVAL_M7", rawProposed);
        Assert.DoesNotContain(lead.Email, rawProposed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(panel.Email, rawProposed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(lead.UserId.ToString(), rawProposed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(panel.UserId.ToString(), rawProposed, StringComparison.OrdinalIgnoreCase);

        // Candidate confirms (idempotent repeat sends no 2nd notification)
        var tag = getProposed.Headers.ETag!.Tag;
        using var conf1 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: tag);
        Assert.Equal(HttpStatusCode.OK, conf1.StatusCode);
        var confTag = conf1.Headers.ETag!.Tag;
        var confKeyPrefix = $"interview.confirmed:{iv.Id:N}:";
        var countAfterConf1 = await InDbAsync(db => db.Notifications.CountAsync(n => n.Type == TalentFlow.Domain.Notifications.NotificationType.InterviewConfirmed && n.DedupeKey.StartsWith(confKeyPrefix)));
        Assert.Equal(2, countAfterConf1); // lead + panel

        using var conf2 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/confirm", cand.Session, ifMatch: confTag);
        Assert.Equal(HttpStatusCode.OK, conf2.StatusCode);
        var countAfterConf2 = await InDbAsync(db => db.Notifications.CountAsync(n => n.Type == TalentFlow.Domain.Notifications.NotificationType.InterviewConfirmed && n.DedupeKey.StartsWith(confKeyPrefix)));
        Assert.Equal(2, countAfterConf2);

        // Complete before StartsAt -> 409 interview_not_started
        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"{InterviewsPath(job, appId)}/{iv.Id}/complete",
            job.Admin, ifMatch: confTag, orgHeader: job.OrgId), HttpStatusCode.Conflict, "interview_not_started");

        // Candidate declines -> does NOT reject or move application; hides leadDisplayName and meetingUrl
        using var declined = await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv.Id}/decline", cand.Session, ifMatch: confTag);
        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);
        var rawDeclined = await declined.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Lead Visible Name", rawDeclined);
        Assert.DoesNotContain(secretLink, rawDeclined);

        using var appAfterDecline = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", cand.Session);
        var appJson = JsonDocument.Parse(await appAfterDecline.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Active", appJson.GetProperty("status").GetString());
        Assert.Equal("HR Interview", appJson.GetProperty("currentStage").GetString());

        // Create second interview and advance clock past StartsAt -> Confirm returns 409 interview_past
        var iv2 = await CreateInterviewSuccessAsync(job, appId, Now.AddHours(2), lead.UserId, meetingUrl: "https://meet.example.com/past");
        FakeClock!.Advance(TimeSpan.FromHours(3));
        var candFresh = await LoginAsync(cand.Session.Email) with { UserId = cand.Session.UserId, Email = cand.Session.Email };
        await AssertProblemCodeAsync(await SendAsync(HttpMethod.Post, $"/api/candidates/me/interviews/{iv2.Id}/confirm",
            candFresh, ifMatch: iv2.ETag), HttpStatusCode.Conflict, "interview_past");

        // LGPD data-export includes interviews with safe metadata only (no links, no locations, no participants)
        using var export = await SendAsync(HttpMethod.Post, "/api/candidates/me/data-export", candFresh,
            new { password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var exportRaw = await export.Content.ReadAsStringAsync();
        Assert.Contains(iv.Id.ToString(), exportRaw);
        Assert.DoesNotContain(secretLink, exportRaw);
        Assert.DoesNotContain("Lead Visible Name", exportRaw);
        Assert.DoesNotContain("SECRET_PANEL_NAME", exportRaw);
        Assert.DoesNotContain("SECRET_NOTE_M7", exportRaw);
    }
}
