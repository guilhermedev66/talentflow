using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TalentFlow.IntegrationTests.Adversarial.M5;

[Collection(AdversarialCollection.Name)]
public sealed class PipelineStateMachineAndStagesTests(PostgresFixture postgres) : PipelineAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Transition_matrix_enforces_all_valid_and_invalid_state_and_stage_rules()
    {
        var job = await CreateJobAsync(publish: true);
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId);
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var s = job.Stages;
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        // 1. Same-stage move is 200 idempotent: ETag unchanged, 0 movements written.
        using (var same = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter, new { targetStageId = s["Application"].Id }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
            AssertNoStore(same);
            Assert.Equal(etag, same.Headers.ETag!.Tag);
        }
        var moveCount0 = await InDbAsync(db => db.ApplicationMovements.IgnoreQueryFilters().CountAsync(m => m.ApplicationId == appId));
        Assert.Equal(0, moveCount0);

        // 2. Forward +1 without reason -> 200 OK, new ETag, 1 movement + 1 StageChanged event.
        using (var fwd1 = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter, new { targetStageId = s["Resume Screening"].Id }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, fwd1.StatusCode);
            AssertNoStore(fwd1);
            Assert.NotEqual(etag, fwd1.Headers.ETag!.Tag);
            etag = fwd1.Headers.ETag!.Tag;
        }
        Assert.Equal(1, await InDbAsync(db => db.ApplicationMovements.IgnoreQueryFilters().CountAsync(m => m.ApplicationId == appId)));
        Assert.Equal(1, await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters().CountAsync(e => e.ApplicationId == appId && e.Type == Domain.Applications.ApplicationEventType.StageChanged)));

        // 3. Forward +1 with rejection or reopen reasonCode -> 400.
        foreach (var wrongReason in new[] { "RequirementsNotMet", "PositionFilled", "Reconsidered", "ErrorCorrection", "Unknown" })
        {
            using var bad = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
                new { targetStageId = s["Assessment"].Id, reasonCode = wrongReason }, etag, job.OrgId);
            AssertProblemJson(bad, HttpStatusCode.BadRequest);
        }

        // 4. Skip forward (> +1) without reason -> 400; with FastTrack -> 200.
        using (var skipNoReason = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
            new { targetStageId = s["HR Interview"].Id }, etag, job.OrgId))
        {
            AssertProblemJson(skipNoReason, HttpStatusCode.BadRequest);
        }
        using (var skipOk = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
            new { targetStageId = s["HR Interview"].Id, reasonCode = "FastTrack", note = "Strong portfolio" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, skipOk.StatusCode);
            etag = skipOk.Headers.ETag!.Tag;
        }

        // 5. Back more than 1 stage (Order 4 -> Order 2) -> 409 invalid_transition.
        using (var back2 = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
            new { targetStageId = s["Resume Screening"].Id, reasonCode = "Correction" }, etag, job.OrgId))
        {
            await AssertProblemCodeAsync(back2, HttpStatusCode.Conflict, "invalid_transition");
        }

        // 6. Back 1 stage without reason -> 400; with Correction -> 200.
        using (var backNoReason = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
            new { targetStageId = s["Assessment"].Id }, etag, job.OrgId))
        {
            AssertProblemJson(backNoReason, HttpStatusCode.BadRequest);
        }
        using (var backOk = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
            new { targetStageId = s["Assessment"].Id, reasonCode = "Correction" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, backOk.StatusCode);
            etag = backOk.Headers.ETag!.Tag;
        }

        // 7. Generic move to Hired (both Recruiter and Admin) -> 409 invalid_transition.
        foreach (var actor in new[] { recruiter, job.Admin })
        {
            using var moveHired = await SendAsync(HttpMethod.Post, $"{basePath}/move", actor,
                new { targetStageId = s["Hired"].Id, reasonCode = "FastTrack" }, etag, job.OrgId);
            await AssertProblemCodeAsync(moveHired, HttpStatusCode.Conflict, "invalid_transition");
        }

        // 8. Hire when not at Offer -> Admin gets 409, Recruiter gets 404.
        using (var hireRecruiter = await SendAsync(HttpMethod.Post, $"{basePath}/hire", recruiter, null, etag, job.OrgId))
            AssertProblemJson(hireRecruiter, HttpStatusCode.NotFound);
        using (var hireNotOffer = await SendAsync(HttpMethod.Post, $"{basePath}/hire", job.Admin, null, etag, job.OrgId))
            await AssertProblemCodeAsync(hireNotOffer, HttpStatusCode.Conflict, "invalid_transition");

        // 9. Reopen while Active -> Admin gets 409, Recruiter gets 404.
        using (var reopenRec = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", recruiter, new { reasonCode = "Reconsidered" }, etag, job.OrgId))
            AssertProblemJson(reopenRec, HttpStatusCode.NotFound);
        using (var reopenActive = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, etag, job.OrgId))
            await AssertProblemCodeAsync(reopenActive, HttpStatusCode.Conflict, "invalid_transition");

        // 10. Reject with missing or non-rejection reason -> 400; with valid reason -> 200.
        foreach (var badReject in new string?[] { null, "", "FastTrack", "Correction", "Reconsidered", "Bogus" })
        {
            using var r = await SendAsync(HttpMethod.Post, $"{basePath}/reject", recruiter, new { reasonCode = badReject }, etag, job.OrgId);
            AssertProblemJson(r, HttpStatusCode.BadRequest);
        }
        using (var rejected = await SendAsync(HttpMethod.Post, $"{basePath}/reject", recruiter,
            new { reasonCode = "RequirementsNotMet", note = "Missing distributed systems" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            etag = rejected.Headers.ETag!.Tag;
        }

        // 11. From Rejected: move / reject / hire -> 409.
        using (var moveRej = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin, new { targetStageId = s["HR Interview"].Id }, etag, job.OrgId))
            await AssertProblemCodeAsync(moveRej, HttpStatusCode.Conflict, "invalid_transition");
        using (var rejAgain = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "PositionFilled" }, etag, job.OrgId))
            await AssertProblemCodeAsync(rejAgain, HttpStatusCode.Conflict, "invalid_transition");
        using (var hireRej = await SendAsync(HttpMethod.Post, $"{basePath}/hire", job.Admin, null, etag, job.OrgId))
            await AssertProblemCodeAsync(hireRej, HttpStatusCode.Conflict, "invalid_transition");

        // 12. Reopen max 2 times (Admin only; invalid reasons rejected).
        using (var reopenBad = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "FastTrack" }, etag, job.OrgId))
            AssertProblemJson(reopenBad, HttpStatusCode.BadRequest);

        // Reopen #1
        using (var reopen1 = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, reopen1.StatusCode);
            using var doc = JsonDocument.Parse(await reopen1.Content.ReadAsStringAsync());
            Assert.Equal("Active", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(s["Assessment"].Id, doc.RootElement.GetProperty("currentStageId").GetGuid());
            etag = reopen1.Headers.ETag!.Tag;
        }
        // Reject #2 + Reopen #2
        using (var rej2 = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "PositionFilled" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej2.StatusCode);
            etag = rej2.Headers.ETag!.Tag;
        }
        using (var reopen2 = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "ErrorCorrection" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, reopen2.StatusCode);
            etag = reopen2.Headers.ETag!.Tag;
        }
        // Reject #3 -> 3rd reopen MUST fail with 409!
        using (var rej3 = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "OtherJobRelated" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej3.StatusCode);
            etag = rej3.Headers.ETag!.Tag;
        }
        using (var reopen3 = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, etag, job.OrgId))
            await AssertProblemCodeAsync(reopen3, HttpStatusCode.Conflict, "invalid_transition");

        // 13. Fresh candidate -> Offer -> Hire (Admin only) -> Hired is terminal.
        var cand2 = await CreateCandidateReadyAsync();
        var (app2Id, etag2) = await ApplySuccessAsync(cand2.Session, job.JobId);
        var path2 = AppPath(job.OrgId, job.JobId, app2Id);
        using (var toOffer = await SendAsync(HttpMethod.Post, $"{path2}/move", recruiter,
            new { targetStageId = s["Offer"].Id, reasonCode = "FastTrack" }, etag2, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, toOffer.StatusCode);
            etag2 = toOffer.Headers.ETag!.Tag;
        }
        // Generic move from Offer -> Hired still blocked!
        using (var moveToHired = await SendAsync(HttpMethod.Post, $"{path2}/move", job.Admin, new { targetStageId = s["Hired"].Id }, etag2, job.OrgId))
            await AssertProblemCodeAsync(moveToHired, HttpStatusCode.Conflict, "invalid_transition");
        // Recruiter calling hire at Offer -> 404.
        using (var recHire = await SendAsync(HttpMethod.Post, $"{path2}/hire", recruiter, null, etag2, job.OrgId))
            AssertProblemJson(recHire, HttpStatusCode.NotFound);
        // Admin calling hire at Offer -> 200 Hired.
        using (var adminHire = await SendAsync(HttpMethod.Post, $"{path2}/hire", job.Admin, null, etag2, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, adminHire.StatusCode);
            using var doc = JsonDocument.Parse(await adminHire.Content.ReadAsStringAsync());
            Assert.Equal("Hired", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(s["Hired"].Id, doc.RootElement.GetProperty("currentStageId").GetGuid());
            etag2 = adminHire.Headers.ETag!.Tag;
        }
        // From Hired: move, reject, hire, reopen -> all 409.
        using (var mH = await SendAsync(HttpMethod.Post, $"{path2}/move", job.Admin, new { targetStageId = s["Offer"].Id, reasonCode = "Correction" }, etag2, job.OrgId))
            await AssertProblemCodeAsync(mH, HttpStatusCode.Conflict, "invalid_transition");
        using (var rH = await SendAsync(HttpMethod.Post, $"{path2}/reject", job.Admin, new { reasonCode = "CandidateDeclined" }, etag2, job.OrgId))
            await AssertProblemCodeAsync(rH, HttpStatusCode.Conflict, "invalid_transition");
        using (var hH = await SendAsync(HttpMethod.Post, $"{path2}/hire", job.Admin, null, etag2, job.OrgId))
            await AssertProblemCodeAsync(hH, HttpStatusCode.Conflict, "invalid_transition");
        using (var reH = await SendAsync(HttpMethod.Post, $"{path2}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, etag2, job.OrgId))
            await AssertProblemCodeAsync(reH, HttpStatusCode.Conflict, "invalid_transition");
    }

    [Fact]
    [Trait("finding", "M5-ADV-003")]
    public async Task Move_reason_code_should_match_direction_FastTrack_for_skip_and_Correction_for_back()
    {
        // API_CONTRACTS.md:241: "Skipping stages: reasonCode: FastTrack. Going back: exactly one stage and reasonCode: Correction."
        var job = await CreateJobAsync(publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var s = job.Stages;
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        var violations = new List<string>();
        // Skipping forward with Correction (wrong direction) MUST be rejected with 400.
        using (var skipWithCorrection = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
            new { targetStageId = s["Assessment"].Id, reasonCode = "Correction" }, etag, job.OrgId))
        {
            if (skipWithCorrection.StatusCode != HttpStatusCode.BadRequest)
                violations.Add($"Forward skip with reasonCode='Correction' returned {(int)skipWithCorrection.StatusCode} instead of 400");
            if (skipWithCorrection.Headers.ETag is not null) etag = skipWithCorrection.Headers.ETag.Tag;
        }

        // Now at Assessment (or move cleanly there), try going back 1 stage with FastTrack (wrong direction) -> MUST be 400.
        if (violations.Count == 0)
        {
            using var skipOk = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
                new { targetStageId = s["Assessment"].Id, reasonCode = "FastTrack" }, etag, job.OrgId);
            Assert.Equal(HttpStatusCode.OK, skipOk.StatusCode);
            etag = skipOk.Headers.ETag!.Tag;
        }

        using (var backWithFastTrack = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
            new { targetStageId = s["Resume Screening"].Id, reasonCode = "FastTrack" }, etag, job.OrgId))
        {
            if (backWithFastTrack.StatusCode != HttpStatusCode.BadRequest)
                violations.Add($"Backward move with reasonCode='FastTrack' returned {(int)backWithFastTrack.StatusCode} instead of 400");
        }

        Assert.True(violations.Count == 0, "Move direction/reasonCode mismatches:\n- " + string.Join("\n- ", violations));
    }

    [Fact]
    public async Task Pipeline_actions_work_in_Paused_and_Closed_jobs_but_return_409_job_archived_in_Archived_jobs()
    {
        var job = await CreateJobAsync(publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var s = job.Stages;
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        // Pause -> move allowed.
        var jobTag = await TransitionJobAsync(job, "pause");
        using (var m1 = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin, new { targetStageId = s["Resume Screening"].Id }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, m1.StatusCode);
            etag = m1.Headers.ETag!.Tag;
        }

        // Close -> updates RetainUntil on applications (advancing application ETag); refresh ETag, then reject & reopen allowed.
        jobTag = await TransitionJobAsync(job, "close", jobTag);
        etag = await GetRecruiterAppETagAsync(job.Admin, job.OrgId, job.JobId, appId);
        using (var rej = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "PositionFilled" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
            etag = rej.Headers.ETag!.Tag;
        }
        using (var reopen = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, etag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, reopen.StatusCode);
            etag = reopen.Headers.ETag!.Tag;
        }

        // Pre-create one evaluation & note while Closed so we can also test PUT/DELETE in Archived.
        string evalTag, noteTag;
        Guid evalId, noteId;
        using (var ev = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
            new { stageId = s["Resume Screening"].Id, recommendation = "Yes" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, ev.StatusCode);
            evalId = JsonDocument.Parse(await ev.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            evalTag = ev.Headers.ETag!.Tag;
        }
        using (var nt = await SendAsync(HttpMethod.Post, $"{basePath}/notes", job.Admin,
            new { text = "Pre-archive note", visibility = "Team" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, nt.StatusCode);
            noteId = JsonDocument.Parse(await nt.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            noteTag = nt.Headers.ETag!.Tag;
        }

        // Archive -> updates RetainUntil (refresh ETag); EVERY pipeline mutation, evaluation and note mutation returns 409 job_archived.
        await TransitionJobAsync(job, "archive", jobTag);
        etag = await GetRecruiterAppETagAsync(job.Admin, job.OrgId, job.JobId, appId);
        using (var mA = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin, new { targetStageId = s["Assessment"].Id }, etag, job.OrgId))
            await AssertProblemCodeAsync(mA, HttpStatusCode.Conflict, "job_archived");
        using (var rA = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "PositionFilled" }, etag, job.OrgId))
            await AssertProblemCodeAsync(rA, HttpStatusCode.Conflict, "job_archived");
        using (var hA = await SendAsync(HttpMethod.Post, $"{basePath}/hire", job.Admin, null, etag, job.OrgId))
            await AssertProblemCodeAsync(hA, HttpStatusCode.Conflict, "job_archived");
        using (var reA = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, etag, job.OrgId))
            await AssertProblemCodeAsync(reA, HttpStatusCode.Conflict, "job_archived");
        using (var evCreate = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
            new { stageId = s["Assessment"].Id, recommendation = "Yes" }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(evCreate, HttpStatusCode.Conflict, "job_archived");
        using (var evUpd = await SendAsync(HttpMethod.Put, $"{basePath}/evaluations/{evalId}", job.Admin,
            new { recommendation = "StrongYes" }, ifMatch: evalTag, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(evUpd, HttpStatusCode.Conflict, "job_archived");
        using (var ntCreate = await SendAsync(HttpMethod.Post, $"{basePath}/notes", job.Admin,
            new { text = "After archive", visibility = "Team" }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(ntCreate, HttpStatusCode.Conflict, "job_archived");
        using (var ntUpd = await SendAsync(HttpMethod.Put, $"{basePath}/notes/{noteId}", job.Admin,
            new { text = "Edited after archive", visibility = "Team" }, ifMatch: noteTag, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(ntUpd, HttpStatusCode.Conflict, "job_archived");
        using (var ntDel = await SendAsync(HttpMethod.Delete, $"{basePath}/notes/{noteId}", job.Admin, null, ifMatch: noteTag, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(ntDel, HttpStatusCode.Conflict, "job_archived");
    }

    [Fact]
    public async Task Withdraw_is_allowed_only_in_Active_and_blocked_with_409_not_withdrawable_in_Rejected_and_Hired()
    {
        var job = await CreateJobAsync(publish: true);
        var s = job.Stages;

        // 1. Active -> Withdrawn -> idempotent 200; recruiter actions on Withdrawn all return 409.
        var c1 = await CreateCandidateReadyAsync();
        var (app1Id, app1Tag) = await ApplySuccessAsync(c1.Session, job.JobId);
        using (var w1 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app1Id}/withdraw", c1.Session, new { reason = "Accepted another offer" }, app1Tag))
        {
            Assert.Equal(HttpStatusCode.OK, w1.StatusCode);
            app1Tag = w1.Headers.ETag!.Tag;
        }
        using (var w1Repeat = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app1Id}/withdraw", c1.Session, new { }, app1Tag))
        {
            Assert.Equal(HttpStatusCode.OK, w1Repeat.StatusCode);
            Assert.Equal(app1Tag, w1Repeat.Headers.ETag!.Tag);
        }
        var p1 = AppPath(job.OrgId, job.JobId, app1Id);
        var recTag1 = await GetRecruiterAppETagAsync(job.Admin, job.OrgId, job.JobId, app1Id);
        using (var mW = await SendAsync(HttpMethod.Post, $"{p1}/move", job.Admin, new { targetStageId = s["Resume Screening"].Id }, recTag1, job.OrgId))
            await AssertProblemCodeAsync(mW, HttpStatusCode.Conflict, "invalid_transition");
        using (var rW = await SendAsync(HttpMethod.Post, $"{p1}/reject", job.Admin, new { reasonCode = "CandidateDeclined" }, recTag1, job.OrgId))
            await AssertProblemCodeAsync(rW, HttpStatusCode.Conflict, "invalid_transition");
        using (var hW = await SendAsync(HttpMethod.Post, $"{p1}/hire", job.Admin, null, recTag1, job.OrgId))
            await AssertProblemCodeAsync(hW, HttpStatusCode.Conflict, "invalid_transition");
        using (var reW = await SendAsync(HttpMethod.Post, $"{p1}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, recTag1, job.OrgId))
            await AssertProblemCodeAsync(reW, HttpStatusCode.Conflict, "invalid_transition");
        using (var evW = await SendAsync(HttpMethod.Post, $"{p1}/evaluations", job.Admin, new { stageId = s["Application"].Id, recommendation = "No" }, orgHeader: job.OrgId))
            AssertProblemJson(evW, HttpStatusCode.Conflict);
        using (var ntW = await SendAsync(HttpMethod.Post, $"{p1}/notes", job.Admin, new { text = "Post withdraw", visibility = "Team" }, orgHeader: job.OrgId))
            AssertProblemJson(ntW, HttpStatusCode.Conflict);

        // 2. Rejected -> Withdraw MUST fail with 409 not_withdrawable; after Reopen (Active), Withdraw succeeds again!
        var c2 = await CreateCandidateReadyAsync();
        var (app2Id, app2Tag) = await ApplySuccessAsync(c2.Session, job.JobId);
        var p2 = AppPath(job.OrgId, job.JobId, app2Id);
        using (var rej = await SendAsync(HttpMethod.Post, $"{p2}/reject", job.Admin, new { reasonCode = "RequirementsNotMet" }, app2Tag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
            app2Tag = rej.Headers.ETag!.Tag;
        }
        var candTag2 = await GetCandidateAppETagAsync(c2.Session, app2Id);
        using (var wRej = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app2Id}/withdraw", c2.Session, new { }, candTag2))
            await AssertProblemCodeAsync(wRej, HttpStatusCode.Conflict, "not_withdrawable");
        Assert.Equal(Domain.Applications.ApplicationStatus.Rejected,
            await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == app2Id).Select(a => a.Status).SingleAsync()));

        using (var reopen = await SendAsync(HttpMethod.Post, $"{p2}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, app2Tag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, reopen.StatusCode);
        candTag2 = await GetCandidateAppETagAsync(c2.Session, app2Id);
        using (var wAfterReopen = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app2Id}/withdraw", c2.Session, new { }, candTag2))
            Assert.Equal(HttpStatusCode.OK, wAfterReopen.StatusCode);

        // 3. Hired -> Withdraw MUST fail with 409 not_withdrawable.
        var c3 = await CreateCandidateReadyAsync();
        var (app3Id, app3Tag) = await ApplySuccessAsync(c3.Session, job.JobId);
        var p3 = AppPath(job.OrgId, job.JobId, app3Id);
        using (var toOffer = await SendAsync(HttpMethod.Post, $"{p3}/move", job.Admin, new { targetStageId = s["Offer"].Id, reasonCode = "FastTrack" }, app3Tag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, toOffer.StatusCode);
            app3Tag = toOffer.Headers.ETag!.Tag;
        }
        using (var hired = await SendAsync(HttpMethod.Post, $"{p3}/hire", job.Admin, null, app3Tag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, hired.StatusCode);
        var candTag3 = await GetCandidateAppETagAsync(c3.Session, app3Id);
        using (var wHired = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app3Id}/withdraw", c3.Session, new { }, candTag3))
            await AssertProblemCodeAsync(wHired, HttpStatusCode.Conflict, "not_withdrawable");
        Assert.Equal(Domain.Applications.ApplicationStatus.Hired,
            await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == app3Id).Select(a => a.Status).SingleAsync()));
    }

    [Fact]
    public async Task Stage_insert_remove_shift_and_referenced_stage_protection_preserve_invariants()
    {
        var job = await CreateJobAsync(publish: false);
        var stagesPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";
        var jobTag = job.JobETag;

        // 1. Default template has 7 contiguous stages: Application(1) .. Offer(6) .. Hired(7).
        var (initial, _) = await GetStagesAsync(job.Admin, job.OrgId, job.JobId);
        Assert.Equal(7, initial.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], initial.Select(x => x.Order).ToArray());
        Assert.Equal("Application", initial[0].Kind);
        Assert.Equal("Offer", initial[5].Kind);
        Assert.Equal("Hired", initial[6].Kind);

        // 2. Reorder with 0 applications swaps Order 2 <-> Order 3 cleanly without 23505.
        var swappedIds = new List<Guid> { initial[0].Id, initial[2].Id, initial[1].Id, initial[3].Id, initial[4].Id, initial[5].Id, initial[6].Id };
        using (var reorderOk = await SendAsync(HttpMethod.Put, $"{stagesPath}/order", job.Admin, new { stageIds = swappedIds }, jobTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, reorderOk.StatusCode);
            jobTag = reorderOk.Headers.ETag!.Tag;
        }
        // Invalid reorder (Application not first, Hired not last, duplicate, subset) -> 400.
        var appNotFirst = new List<Guid> { initial[1].Id, initial[0].Id, initial[2].Id, initial[3].Id, initial[4].Id, initial[5].Id, initial[6].Id };
        using (var badOrder = await SendAsync(HttpMethod.Put, $"{stagesPath}/order", job.Admin, new { stageIds = appNotFirst }, jobTag, job.OrgId))
            AssertProblemJson(badOrder, HttpStatusCode.BadRequest);
        using (var subsetOrder = await SendAsync(HttpMethod.Put, $"{stagesPath}/order", job.Admin, new { stageIds = swappedIds.Take(6).ToList() }, jobTag, job.OrgId))
            AssertProblemJson(subsetOrder, HttpStatusCode.BadRequest);

        // 3. Insert custom stage at position 2 (shifts 2..7 -> 3..8) and remove it (shifts back 3..8 -> 2..7).
        using (var add1 = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "Recruiter Screen", kind = "Custom", visibleToCandidate = false, position = 2 }, jobTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, add1.StatusCode);
            jobTag = add1.Headers.ETag!.Tag;
        }
        var (afterAdd, _) = await GetStagesAsync(job.Admin, job.OrgId, job.JobId);
        Assert.Equal(8, afterAdd.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], afterAdd.Select(x => x.Order).ToArray());
        var customStage = afterAdd.Single(x => x.Name == "Recruiter Screen");
        Assert.Equal(2, customStage.Order);
        Assert.Equal("Hired", afterAdd[^1].Kind);

        // Cannot insert fixed kinds or out-of-range positions (1 or > count).
        foreach (var badKind in new[] { "Application", "Offer", "Hired" })
        {
            using var bk = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
                new { name = $"Bad {badKind}", kind = badKind, visibleToCandidate = true, position = 2 }, jobTag, job.OrgId);
            AssertProblemJson(bk, HttpStatusCode.BadRequest);
        }
        foreach (var badPos in new[] { 0, 1, 9 })
        {
            using var bp = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
                new { name = $"BadPos {badPos}", kind = "Custom", visibleToCandidate = true, position = badPos }, jobTag, job.OrgId);
            AssertProblemJson(bp, HttpStatusCode.BadRequest);
        }

        // Duplicate name (case-insensitive / whitespace) -> 400.
        using (var dup = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "  recruiter screen  ", kind = "Custom", visibleToCandidate = true, position = 3 }, jobTag, job.OrgId))
            AssertProblemJson(dup, HttpStatusCode.BadRequest);

        // Max 12 stages enforced: currently 8, add 4 more -> 12 OK, 13th -> 400.
        for (var i = 1; i <= 4; i++)
        {
            using var addMore = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
                new { name = $"Extra Stage {i}", kind = "Custom", visibleToCandidate = true, position = 3 }, jobTag, job.OrgId);
            Assert.Equal(HttpStatusCode.Created, addMore.StatusCode);
            jobTag = addMore.Headers.ETag!.Tag;
        }
        using (var thirteenth = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "Stage Thirteen", kind = "Custom", visibleToCandidate = true, position = 3 }, jobTag, job.OrgId))
            AssertProblemJson(thirteenth, HttpStatusCode.BadRequest);

        // Remove the 4 extra stages so we have 8 stages, then publish -> config must be 409 job_not_configurable.
        var (all12, _) = await GetStagesAsync(job.Admin, job.OrgId, job.JobId);
        foreach (var extra in all12.Where(x => x.Name.StartsWith("Extra Stage ", StringComparison.Ordinal)))
        {
            using var del = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{extra.Id}", job.Admin, null, jobTag, job.OrgId);
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
            jobTag = del.Headers.ETag!.Tag;
        }
        jobTag = await TransitionJobAsync(job, "publish", jobTag);
        using (var addPub = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "While Published", kind = "Custom", visibleToCandidate = true, position = 2 }, jobTag, job.OrgId))
            await AssertProblemCodeAsync(addPub, HttpStatusCode.Conflict, "job_not_configurable");

        // 4. Create application, move it Application -> Recruiter Screen (customStage) -> Assessment,
        //    and evaluate HR Interview without moving there.
        var (pubStages, _) = await GetStagesAsync(job.Admin, job.OrgId, job.JobId);
        var byName = pubStages.ToDictionary(x => x.Name);
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var appPath = AppPath(job.OrgId, job.JobId, appId);

        using (var m1 = await SendAsync(HttpMethod.Post, $"{appPath}/move", job.Admin,
            new { targetStageId = customStage.Id }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, m1.StatusCode);
            appTag = m1.Headers.ETag!.Tag;
        }
        using (var m2 = await SendAsync(HttpMethod.Post, $"{appPath}/move", job.Admin,
            new { targetStageId = byName["Assessment"].Id }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, m2.StatusCode);
        }
        using (var ev = await SendAsync(HttpMethod.Post, $"{appPath}/evaluations", job.Admin,
            new { stageId = byName["HR Interview"].Id, recommendation = "Yes" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, ev.StatusCode);

        // Pause job to allow stage configuration again.
        jobTag = await TransitionJobAsync(job, "pause", jobTag);

        // Reorder with >= 1 application -> 409 job_has_applications.
        using (var reorderWithApps = await SendAsync(HttpMethod.Put, $"{stagesPath}/order", job.Admin,
            new { stageIds = pubStages.Select(x => x.Id).ToList() }, jobTag, job.OrgId))
            await AssertProblemCodeAsync(reorderWithApps, HttpStatusCode.Conflict, "job_has_applications");

        // Remove fixed stages -> 409 stage_in_use.
        foreach (var fixedName in new[] { "Application", "Offer", "Hired" })
        {
            using var delFixed = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{byName[fixedName].Id}", job.Admin, null, jobTag, job.OrgId);
            await AssertProblemCodeAsync(delFixed, HttpStatusCode.Conflict, "stage_in_use");
        }

        // Remove non-fixed stage that is CURRENT stage (Assessment) -> 409 stage_in_use.
        using (var delCurrent = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{byName["Assessment"].Id}", job.Admin, null, jobTag, job.OrgId))
            await AssertProblemCodeAsync(delCurrent, HttpStatusCode.Conflict, "stage_in_use");

        // Remove non-fixed stage with 0 current applications but historical ApplicationMovement (Recruiter Screen) -> 409 stage_in_use (NOT 204 or 500!).
        using (var delHistoric = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{customStage.Id}", job.Admin, null, jobTag, job.OrgId))
            await AssertProblemCodeAsync(delHistoric, HttpStatusCode.Conflict, "stage_in_use");

        // Remove non-fixed stage referenced only by an Evaluation (HR Interview) -> 409 stage_in_use (NOT 500!).
        using (var delEvaluated = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{byName["HR Interview"].Id}", job.Admin, null, jobTag, job.OrgId))
            await AssertProblemCodeAsync(delEvaluated, HttpStatusCode.Conflict, "stage_in_use");

        // Remove an UNREFERENCED non-fixed stage (Technical Interview) -> 204 and later stages shift cleanly!
        using (var delUnused = await SendAsync(HttpMethod.Delete, $"{stagesPath}/{byName["Technical Interview"].Id}", job.Admin, null, jobTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.NoContent, delUnused.StatusCode);
            jobTag = delUnused.Headers.ETag!.Tag;
        }
        var (finalStages, _) = await GetStagesAsync(job.Admin, job.OrgId, job.JobId);
        Assert.Equal(7, finalStages.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], finalStages.Select(x => x.Order).ToArray());
        Assert.Equal("Hired", finalStages[^1].Kind);
        Assert.Equal(1, finalStages.Single(x => x.Id == byName["Assessment"].Id).ApplicationCount);
    }

    [Fact]
    public async Task ApplicationMovement_and_ApplicationEvent_are_immutable_in_DbContext()
    {
        var job = await CreateJobAsync(publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        using (var m = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, appId)}/move", job.Admin,
            new { targetStageId = job.Stages["Resume Screening"].Id }, etag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, m.StatusCode);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await InDbAsync(async db =>
            {
                var mv = await db.ApplicationMovements.IgnoreQueryFilters().FirstAsync(x => x.ApplicationId == appId);
                db.ApplicationMovements.Remove(mv);
                await db.SaveChangesAsync();
            });
        });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await InDbAsync(async db =>
            {
                var mv = await db.ApplicationMovements.IgnoreQueryFilters().FirstAsync(x => x.ApplicationId == appId);
                db.Entry(mv).State = EntityState.Modified;
                await db.SaveChangesAsync();
            });
        });
    }

    [Fact]
    [Trait("finding", "M5-ADV-005")]
    public async Task Postgres_schema_should_enforce_unique_filtered_indexes_for_Application_Offer_and_Hired_stages()
    {
        // ApplicationDbContext.cs:290-292 intended three unique filtered indexes (IX_JobStages_OneApplication,
        // IX_JobStages_OneOffer, IX_JobStages_OneHired), matching M5_SPEC.md:54 (B1).
        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """SELECT indexname FROM pg_indexes WHERE tablename = 'JobStages'""", conn);
        var indexNames = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) indexNames.Add(reader.GetString(0));

        Assert.Contains("IX_JobStages_OneHired", indexNames);
        Assert.Contains("IX_JobStages_OneApplication", indexNames);
        Assert.Contains("IX_JobStages_OneOffer", indexNames);
    }
}
