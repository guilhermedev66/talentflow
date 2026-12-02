using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial.M5;

[Collection(AdversarialCollection.Name)]
public sealed class PipelineIdorPrivacyAndLeakageTests(PostgresFixture postgres) : PipelineAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Cross_tenant_and_hierarchical_IDOR_return_uniform_404_across_all_M5_routes()
    {
        var jobA = await CreateJobAsync(publish: true, title: "Job A Org A");
        var jobA2 = await CreateJobAsync(admin: jobA.Admin, orgId: jobA.OrgId, publish: true, title: "Job A2 Org A");
        var jobB = await CreateJobAsync(publish: true, title: "Job B Org B");
        var outsider = await CreateSessionAsync();
        var recA = await CreateRecruiterAsync(jobA.Admin, jobA.OrgId);

        var cand1 = await CreateCandidateReadyAsync();
        var cand2 = await CreateCandidateReadyAsync();
        var (appA1, appA1Tag) = await ApplySuccessAsync(cand1.Session, jobA.JobId);
        var (appA2, _) = await ApplySuccessAsync(cand2.Session, jobA.JobId);
        var (appB, _) = await ApplySuccessAsync(cand1.Session, jobB.JobId);

        // Create an evaluation and a note on appA1 by jobA.Admin.
        Guid evalA1Id, noteA1Id;
        string evalA1Tag, noteA1Tag;
        using (var ev = await SendAsync(HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations", jobA.Admin,
            new { stageId = jobA.Stages["Application"].Id, recommendation = "Yes" }, orgHeader: jobA.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, ev.StatusCode);
            evalA1Id = JsonDocument.Parse(await ev.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            evalA1Tag = ev.Headers.ETag!.Tag;
        }
        using (var nt = await SendAsync(HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes", jobA.Admin,
            new { text = "Admin note", visibility = "Team" }, orgHeader: jobA.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, nt.StatusCode);
            noteA1Id = JsonDocument.Parse(await nt.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            noteA1Tag = nt.Headers.ETag!.Tag;
        }

        // 1. Cross-org (Admin B with Org B header or Org A header, and outsider) on ALL M5 routes of Org A -> uniform 404.
        var m5Routes = new (HttpMethod Method, string Path, object? Body, string? IfMatch)[]
        {
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages", null, null),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages", new { name = "Evil", kind = "Custom", visibleToCandidate = true, position = 2 }, jobA.JobETag),
            (HttpMethod.Put, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages/{jobA.Stages["Assessment"].Id}", new { name = "Hacked" }, jobA.JobETag),
            (HttpMethod.Delete, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages/{jobA.Stages["Assessment"].Id}", null, jobA.JobETag),
            (HttpMethod.Put, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages/order", new { stageIds = jobA.Stages.Values.OrderBy(s => s.Order).Select(s => s.Id).ToList() }, jobA.JobETag),
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/pipeline", null, null),
            (HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/move", new { targetStageId = jobA.Stages["Resume Screening"].Id }, appA1Tag),
            (HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/reject", new { reasonCode = "PositionFilled" }, appA1Tag),
            (HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/hire", null, appA1Tag),
            (HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/reopen", new { reasonCode = "Reconsidered" }, appA1Tag),
            (HttpMethod.Get, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations", null, null),
            (HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations", new { stageId = jobA.Stages["Assessment"].Id, recommendation = "Yes" }, null),
            (HttpMethod.Put, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations/{evalA1Id}", new { recommendation = "StrongNo" }, evalA1Tag),
            (HttpMethod.Get, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes", null, null),
            (HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes", new { text = "Cross tenant", visibility = "Team" }, null),
            (HttpMethod.Put, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes/{noteA1Id}", new { text = "Cross tenant edit", visibility = "Team" }, noteA1Tag),
            (HttpMethod.Delete, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes/{noteA1Id}", null, noteA1Tag)
        };

        foreach (var (method, path, body, ifMatch) in m5Routes)
        {
            using var resB1 = await SendAsync(method, path, jobB.Admin, body, ifMatch, orgHeader: jobB.OrgId);
            AssertProblemJson(resB1, HttpStatusCode.NotFound);
            using var resB2 = await SendAsync(method, path, jobB.Admin, body, ifMatch, orgHeader: jobA.OrgId);
            AssertProblemJson(resB2, HttpStatusCode.NotFound);
            using var resOut = await SendAsync(method, path, outsider, body, ifMatch, orgHeader: jobA.OrgId);
            AssertProblemJson(resOut, HttpStatusCode.NotFound);
            using var resCand = await SendAsync(method, path, cand1.Session, body, ifMatch, orgHeader: jobA.OrgId);
            AssertProblemJson(resCand, HttpStatusCode.NotFound);
        }

        // PlatformAdmin cannot access any M5 organization route either -> uniform 404.
        var (pfFactory, pfClient, pfAdmin) = await CreatePlatformAdminHostAsync();
        await using (pfFactory)
        using (pfClient)
        {
            foreach (var path in new[]
            {
                $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages",
                $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/pipeline",
                $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations",
                $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes"
            })
            {
                using var req = OrgRequest(HttpMethod.Get, path, pfAdmin, jobA.OrgId);
                using var res = await pfClient.SendAsync(req);
                AssertProblemJson(res, HttpStatusCode.NotFound);
            }
        }

        // 2. Same-org cross-job IDOR: appA1 accessed via jobA2, or stage of jobA2/jobB used in jobA -> 404!
        var wrongJobApp = AppPath(jobA.OrgId, jobA2.JobId, appA1);
        using (var r1 = await SendAsync(HttpMethod.Post, $"{wrongJobApp}/move", jobA.Admin, new { targetStageId = jobA2.Stages["Resume Screening"].Id }, appA1Tag, jobA.OrgId))
            AssertProblemJson(r1, HttpStatusCode.NotFound);
        using (var r2 = await SendAsync(HttpMethod.Get, $"{wrongJobApp}/evaluations", jobA.Admin, null, null, jobA.OrgId))
            AssertProblemJson(r2, HttpStatusCode.NotFound);
        using (var r3 = await SendAsync(HttpMethod.Post, $"{wrongJobApp}/evaluations", jobA.Admin, new { stageId = jobA2.Stages["Application"].Id, recommendation = "Yes" }, null, jobA.OrgId))
            AssertProblemJson(r3, HttpStatusCode.NotFound);
        using (var r4 = await SendAsync(HttpMethod.Get, $"{wrongJobApp}/notes", jobA.Admin, null, null, jobA.OrgId))
            AssertProblemJson(r4, HttpStatusCode.NotFound);
        using (var r5 = await SendAsync(HttpMethod.Post, $"{wrongJobApp}/notes", jobA.Admin, new { text = "x", visibility = "Team" }, null, jobA.OrgId))
            AssertProblemJson(r5, HttpStatusCode.NotFound);

        // Move appA1 using stageId from jobA2 (same org) or jobB (other org) -> 404!
        foreach (var foreignStageId in new[] { jobA2.Stages["Resume Screening"].Id, jobB.Stages["Resume Screening"].Id })
        {
            using var mv = await SendAsync(HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/move", jobA.Admin,
                new { targetStageId = foreignStageId }, appA1Tag, jobA.OrgId);
            AssertProblemJson(mv, HttpStatusCode.NotFound);

            using var ev = await SendAsync(HttpMethod.Post, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations", jobA.Admin,
                new { stageId = foreignStageId, recommendation = "Yes" }, orgHeader: jobA.OrgId);
            AssertProblemJson(ev, HttpStatusCode.NotFound);
        }

        // Stage CRUD on jobA (paused) using stageId from jobA2 / jobB -> 404!
        var pausedTagA = await TransitionJobAsync(jobA, "pause");
        foreach (var foreignStageId in new[] { jobA2.Stages["Assessment"].Id, jobB.Stages["Assessment"].Id })
        {
            using var upd = await SendAsync(HttpMethod.Put, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages/{foreignStageId}", jobA.Admin,
                new { name = "CrossJobRename" }, pausedTagA, jobA.OrgId);
            AssertProblemJson(upd, HttpStatusCode.NotFound);

            using var del = await SendAsync(HttpMethod.Delete, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/stages/{foreignStageId}", jobA.Admin,
                null, pausedTagA, jobA.OrgId);
            AssertProblemJson(del, HttpStatusCode.NotFound);
        }

        // Reordering a draft job with a foreign job's stageId vs an unknown GUID must not act as an existence oracle (both rejected uniformly).
        var draftJobA = await CreateJobAsync(admin: jobA.Admin, orgId: jobA.OrgId, publish: false, title: "Draft Order Probe");
        var draftIds = draftJobA.Stages.Values.OrderBy(s => s.Order).Select(s => s.Id).ToList();
        var withForeign = new List<Guid>(draftIds) { [2] = jobB.Stages["Assessment"].Id };
        var withRandom = new List<Guid>(draftIds) { [2] = Guid.NewGuid() };
        using (var ordForeign = await SendAsync(HttpMethod.Put, $"/api/organizations/{jobA.OrgId}/jobs/{draftJobA.JobId}/stages/order", jobA.Admin, new { stageIds = withForeign }, draftJobA.JobETag, jobA.OrgId))
        using (var ordRandom = await SendAsync(HttpMethod.Put, $"/api/organizations/{jobA.OrgId}/jobs/{draftJobA.JobId}/stages/order", jobA.Admin, new { stageIds = withRandom }, draftJobA.JobETag, jobA.OrgId))
        {
            Assert.Equal(ordRandom.StatusCode, ordForeign.StatusCode);
            Assert.True(ordForeign.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
        }

        // Cross-application IDOR: evalA1Id and noteA1Id accessed via appA2 -> 404!
        using (var crossEval = await SendAsync(HttpMethod.Put, $"{AppPath(jobA.OrgId, jobA.JobId, appA2)}/evaluations/{evalA1Id}", jobA.Admin,
            new { recommendation = "StrongNo" }, evalA1Tag, jobA.OrgId))
            AssertProblemJson(crossEval, HttpStatusCode.NotFound);
        using (var crossNotePut = await SendAsync(HttpMethod.Put, $"{AppPath(jobA.OrgId, jobA.JobId, appA2)}/notes/{noteA1Id}", jobA.Admin,
            new { text = "Cross app", visibility = "Team" }, noteA1Tag, jobA.OrgId))
            AssertProblemJson(crossNotePut, HttpStatusCode.NotFound);
        using (var crossNoteDel = await SendAsync(HttpMethod.Delete, $"{AppPath(jobA.OrgId, jobA.JobId, appA2)}/notes/{noteA1Id}", jobA.Admin,
            null, noteA1Tag, jobA.OrgId))
            AssertProblemJson(crossNoteDel, HttpStatusCode.NotFound);

        // Recruiter A trying to edit/delete Admin A's evaluation or note -> 404!
        using (var recEval = await SendAsync(HttpMethod.Put, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/evaluations/{evalA1Id}", recA,
            new { recommendation = "StrongNo" }, evalA1Tag, jobA.OrgId))
            AssertProblemJson(recEval, HttpStatusCode.NotFound);
        using (var recNote = await SendAsync(HttpMethod.Put, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes/{noteA1Id}", recA,
            new { text = "Recruiter overwrite", visibility = "Team" }, noteA1Tag, jobA.OrgId))
            AssertProblemJson(recNote, HttpStatusCode.NotFound);
        using (var recNoteDel = await SendAsync(HttpMethod.Delete, $"{AppPath(jobA.OrgId, jobA.JobId, appA1)}/notes/{noteA1Id}", recA,
            null, noteA1Tag, jobA.OrgId))
            AssertProblemJson(recNoteDel, HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("finding", "M5-ADV-001")]
    public async Task Candidate_later_added_as_org_member_must_not_read_internal_feedback_or_mutate_own_application()
    {
        // Binding I2 (M5_SPEC.md:53,57 + M5_DESIGN_REVIEW.md:148-153):
        // Candidate U applies to job J. Org Admin evaluates/annotates U's application, then adds U as Recruiter
        // and later OrganizationAdmin. U must NEVER read internal notes/evaluations/movements of their own application,
        // nor move/reject/reopen/hire their own application.
        var job = await CreateJobAsync(publish: true);
        var cand = await CreateCandidateReadyAsync(fullName: "Conflict Candidate");
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        // Org Admin records internal evaluation, Team note, and a stage move with internal note.
        using (var ev = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
            new { stageId = job.Stages["Application"].Id, recommendation = "StrongNo", comment = "INTERNAL_EVAL_SECRET" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, ev.StatusCode);
        using (var nt = await SendAsync(HttpMethod.Post, $"{basePath}/notes", job.Admin,
            new { text = "INTERNAL_TEAM_NOTE_SECRET", visibility = "Team" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, nt.StatusCode);
        using (var mv = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
            new { targetStageId = job.Stages["Resume Screening"].Id, note = "INTERNAL_MOVE_SECRET" }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, mv.StatusCode);
            appTag = mv.Headers.ETag!.Tag;
        }

        // Now add the candidate U as Recruiter, then promote to OrganizationAdmin!
        var membershipId = await AddMemberAsync(job.Admin, job.OrgId, cand.Session.Email, "Recruiter");
        var uRecruiter = await LoginAsync(cand.Session.Email) with { UserId = cand.Session.UserId, Email = cand.Session.Email };

        // Control: POST /evaluations and POST /notes already block with 409 conflict_of_interest.
        using (var selfEval = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", uRecruiter,
            new { stageId = job.Stages["Application"].Id, recommendation = "StrongYes" }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(selfEval, HttpStatusCode.Conflict, "conflict_of_interest");
        using (var selfNote = await SendAsync(HttpMethod.Post, $"{basePath}/notes", uRecruiter,
            new { text = "Self endorsement", visibility = "Team" }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(selfNote, HttpStatusCode.Conflict, "conflict_of_interest");

        // Adversarial checks: collect every bypass so the failure evidence lists all affected routes.
        var violations = new List<string>();
        using (var selfDetail = await SendAsync(HttpMethod.Get, basePath, uRecruiter, orgHeader: job.OrgId))
        {
            var body = await selfDetail.Content.ReadAsStringAsync();
            if (selfDetail.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict) || body.Contains("INTERNAL_MOVE_SECRET", StringComparison.Ordinal))
                violations.Add($"GET /applications/{{ownId}} returned {(int)selfDetail.StatusCode} (leakedMovementNote={body.Contains("INTERNAL_MOVE_SECRET", StringComparison.Ordinal)})");
        }
        using (var selfNotes = await SendAsync(HttpMethod.Get, $"{basePath}/notes", uRecruiter, orgHeader: job.OrgId))
        {
            var body = await selfNotes.Content.ReadAsStringAsync();
            if (selfNotes.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict) || body.Contains("INTERNAL_TEAM_NOTE_SECRET", StringComparison.Ordinal))
                violations.Add($"GET /applications/{{ownId}}/notes returned {(int)selfNotes.StatusCode} (leakedTeamNote={body.Contains("INTERNAL_TEAM_NOTE_SECRET", StringComparison.Ordinal)})");
        }
        using (var selfMove = await SendAsync(HttpMethod.Post, $"{basePath}/move", uRecruiter,
            new { targetStageId = job.Stages["Offer"].Id, reasonCode = "FastTrack" }, appTag, job.OrgId))
        {
            if (selfMove.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict))
            {
                violations.Add($"POST /applications/{{ownId}}/move to Offer returned {(int)selfMove.StatusCode}");
                if (selfMove.Headers.ETag is not null) appTag = selfMove.Headers.ETag.Tag;
            }
        }

        // Promote U to OrganizationAdmin: U must NOT read evaluations about themselves nor hire themselves!
        using (var promote = await OrgGetAsync("PATCH", job.OrgId, job.Admin, membershipId: membershipId, body: new { role = "OrganizationAdmin" }))
            Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        var uAdmin = await LoginAsync(cand.Session.Email) with { UserId = cand.Session.UserId, Email = cand.Session.Email };

        using (var selfEvals = await SendAsync(HttpMethod.Get, $"{basePath}/evaluations", uAdmin, orgHeader: job.OrgId))
        {
            var body = await selfEvals.Content.ReadAsStringAsync();
            if (selfEvals.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict) || body.Contains("INTERNAL_EVAL_SECRET", StringComparison.Ordinal))
                violations.Add($"GET /applications/{{ownId}}/evaluations (as promoted Admin) returned {(int)selfEvals.StatusCode} (leakedEval={body.Contains("INTERNAL_EVAL_SECRET", StringComparison.Ordinal)})");
        }
        using (var selfHire = await SendAsync(HttpMethod.Post, $"{basePath}/hire", uAdmin, null, appTag, job.OrgId))
        {
            if (selfHire.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict))
                violations.Add($"POST /applications/{{ownId}}/hire (as promoted Admin) returned {(int)selfHire.StatusCode} (self-hired!)");
        }

        Assert.True(violations.Count == 0, "Self-application bypasses confirmed:\n- " + string.Join("\n- ", violations));
    }

    [Fact]
    public async Task Candidate_views_never_leak_notes_evaluations_hidden_stages_reasons_or_recruiter_identity()
    {
        var job = await CreateJobAsync(publish: false);
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId, displayName: "Secret Recruiter Name");
        var stagesPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";

        // Add two hidden stages: one before Assessment, one after Assessment.
        var jobTag = job.JobETag;
        using (var add1 = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "Hidden Internal Triage", kind = "Custom", visibleToCandidate = false, position = 3 }, jobTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, add1.StatusCode);
            jobTag = add1.Headers.ETag!.Tag;
        }
        using (var add2 = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "Secret Background Check", kind = "Custom", visibleToCandidate = false, position = 5 }, jobTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, add2.StatusCode);
            jobTag = add2.Headers.ETag!.Tag;
        }
        await TransitionJobAsync(job, "publish", jobTag);
        var (stages, _) = await GetStagesAsync(job.Admin, job.OrgId, job.JobId);
        var s = stages.ToDictionary(x => x.Name);

        var cand = await CreateCandidateReadyAsync();
        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        // Move: Application (vis) -> Resume Screening (hidden) -> Hidden Internal Triage (hidden) -> Assessment (vis) -> Secret Background Check (hidden).
        foreach (var next in new[] { "Resume Screening", "Hidden Internal Triage", "Assessment", "Secret Background Check" })
        {
            using var mv = await SendAsync(HttpMethod.Post, $"{basePath}/move", recruiter,
                new { targetStageId = s[next].Id, note = $"CANARY_MOVE_NOTE_{next}" }, etag, job.OrgId);
            Assert.Equal(HttpStatusCode.OK, mv.StatusCode);
            etag = mv.Headers.ETag!.Tag;
        }

        // Add evaluation & notes (Team + Author).
        using (var ev = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", recruiter, new
        {
            stageId = s["Assessment"].Id,
            recommendation = "StrongNo",
            criteriaScores = new[] { new { criterion = "CANARY_CRITERION_991", score = 1 } },
            comment = "CANARY_EVAL_COMMENT_992"
        }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, ev.StatusCode);

        using (var nTeam = await SendAsync(HttpMethod.Post, $"{basePath}/notes", recruiter,
            new { text = "CANARY_TEAM_NOTE_993", visibility = "Team" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, nTeam.StatusCode);
        using (var nAuthor = await SendAsync(HttpMethod.Post, $"{basePath}/notes", recruiter,
            new { text = "CANARY_AUTHOR_NOTE_994", visibility = "Author" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, nAuthor.StatusCode);

        // Check candidate detail BEFORE rejection: currentStage MUST be "Assessment" (most recent visible stage!).
        using (var activeView = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, activeView.StatusCode);
            AssertNoStore(activeView);
            using var doc = JsonDocument.Parse(await activeView.Content.ReadAsStringAsync());
            Assert.Equal("Active", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Assessment", doc.RootElement.GetProperty("currentStage").GetString());
        }

        // Reject with ReasonCode + Note.
        using (var rej = await SendAsync(HttpMethod.Post, $"{basePath}/reject", recruiter,
            new { reasonCode = "RequirementsNotMet", note = "CANARY_REJECT_NOTE_995" }, etag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);

        // Inspect BOTH candidate list and candidate detail.
        string[] forbiddenTokens =
        [
            "Rejected",
            "RequirementsNotMet",
            "CANARY_MOVE_NOTE",
            "CANARY_CRITERION_991",
            "CANARY_EVAL_COMMENT_992",
            "CANARY_TEAM_NOTE_993",
            "CANARY_AUTHOR_NOTE_994",
            "CANARY_REJECT_NOTE_995",
            "Resume Screening",
            "Hidden Internal Triage",
            "Secret Background Check",
            "Secret Recruiter Name",
            recruiter.Email,
            recruiter.UserId.ToString(),
            job.Admin.UserId.ToString(),
            "reasonCode",
            "byUserId",
            "evaluations",
            "notes",
            "movements"
        ];

        using (var listRes = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            AssertNoStore(listRes);
            var raw = await listRes.Content.ReadAsStringAsync();
            foreach (var token in forbiddenTokens)
                Assert.DoesNotContain(token, raw, StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(raw);
            var item = doc.RootElement.GetProperty("items")[0];
            Assert.Equal("Closed", item.GetProperty("status").GetString());
            Assert.Equal("Assessment", item.GetProperty("currentStage").GetString());
        }

        using (var detailRes = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
            AssertNoStore(detailRes);
            var raw = await detailRes.Content.ReadAsStringAsync();
            foreach (var token in forbiddenTokens)
                Assert.DoesNotContain(token, raw, StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("Closed", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Assessment", doc.RootElement.GetProperty("currentStage").GetString());
            var timeline = doc.RootElement.GetProperty("timeline").EnumerateArray().ToList();
            Assert.Equal(["Applied", "StageChanged", "Closed"], timeline.Select(t => t.GetProperty("type").GetString()!).ToArray());
            Assert.Equal("Assessment", timeline[1].GetProperty("stageName").GetString());
        }

        // Candidate list filter: Closed works, internal "Rejected" is rejected with 400!
        using (var filterClosed = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications?status=Closed", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, filterClosed.StatusCode);
            using var doc = JsonDocument.Parse(await filterClosed.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("items").GetArrayLength());
        }
        using (var filterRejected = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications?status=Rejected", cand.Session))
            AssertProblemJson(filterRejected, HttpStatusCode.BadRequest);

        // AuditEvents MUST NOT contain any canary text!
        var auditDump = await InDbAsync(async db =>
            string.Join("\n", await db.AuditEvents.Select(a => $"{a.Action}|{a.TargetType}|{a.TargetId}").ToListAsync()));
        foreach (var canary in new[] { "CANARY_MOVE_NOTE", "CANARY_CRITERION_991", "CANARY_EVAL_COMMENT_992", "CANARY_TEAM_NOTE_993", "CANARY_AUTHOR_NOTE_994", "CANARY_REJECT_NOTE_995" })
            Assert.DoesNotContain(canary, auditDump, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RevealTo_hides_or_shows_details_and_contact_by_application_status_and_profile_visibility_while_kanban_stays_Core_only()
    {
        var job = await CreateJobAsync(publish: true);
        var cand = await CreateCandidateReadyAsync(visibility: "VisibleToApplied", phone: "+55 11 91234-5678");
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId, shareContactInfo: true, shareProfileDetails: true);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        async Task AssertRevealAsync(bool expectVisible)
        {
            using var detail = await SendAsync(HttpMethod.Get, basePath, job.Admin, orgHeader: job.OrgId);
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            AssertNoStore(detail);
            var raw = await detail.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            var detailsEl = doc.RootElement.GetProperty("details");
            var contactEl = doc.RootElement.GetProperty("contact");
            if (expectVisible)
            {
                Assert.Equal(JsonValueKind.Object, detailsEl.ValueKind);
                Assert.Equal(JsonValueKind.Object, contactEl.ValueKind);
                Assert.Contains("91234-5678", raw);
                Assert.Contains(cand.Session.Email, raw);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, detailsEl.ValueKind);
                Assert.Equal(JsonValueKind.Null, contactEl.ValueKind);
                Assert.DoesNotContain("91234-5678", raw);
                Assert.DoesNotContain(cand.Session.Email, raw);
                Assert.DoesNotContain("USP", raw);
            }
            // CandidateUserId is NEVER exposed in recruiter detail.
            Assert.DoesNotContain(cand.Session.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        }

        // Kanban MUST NEVER expose details, contact, email, phone or candidateUserId even when Active + VisibleToApplied.
        using (var kanban = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, kanban.StatusCode);
            AssertNoStore(kanban);
            var raw = await kanban.Content.ReadAsStringAsync();
            Assert.Contains("Ada Candidate", raw);
            Assert.DoesNotContain("91234-5678", raw);
            Assert.DoesNotContain(cand.Session.Email, raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(cand.Session.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("USP", raw);
            Assert.DoesNotContain("Builds secure distributed systems", raw);
        }

        // 1. Active + VisibleToApplied -> shown.
        await AssertRevealAsync(expectVisible: true);

        // 2. Active + Private -> hidden.
        var profTag = await SetProfileVisibilityAsync(cand, "Private", cand.ProfileETag);
        await AssertRevealAsync(expectVisible: false);

        // 3. Back to VisibleToApplied, then Rejected -> hidden!
        profTag = await SetProfileVisibilityAsync(cand, "VisibleToApplied", profTag);
        using (var rej = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "PositionFilled" }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
            appTag = rej.Headers.ETag!.Tag;
        }
        await AssertRevealAsync(expectVisible: false);

        // 4. Reopen (Active) + VisibleToApplied -> shown again; switch to Private -> hidden!
        using (var reopen = await SendAsync(HttpMethod.Post, $"{basePath}/reopen", job.Admin, new { reasonCode = "Reconsidered" }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, reopen.StatusCode);
            appTag = reopen.Headers.ETag!.Tag;
        }
        await AssertRevealAsync(expectVisible: true);
        profTag = await SetProfileVisibilityAsync(cand, "Private", profTag);
        await AssertRevealAsync(expectVisible: false);

        // 5. VisibleToApplied -> Offer -> Hired -> shown; then switch to Private while Hired -> hidden!
        profTag = await SetProfileVisibilityAsync(cand, "VisibleToApplied", profTag);
        using (var toOffer = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
            new { targetStageId = job.Stages["Offer"].Id, reasonCode = "FastTrack" }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, toOffer.StatusCode);
            appTag = toOffer.Headers.ETag!.Tag;
        }
        using (var hire = await SendAsync(HttpMethod.Post, $"{basePath}/hire", job.Admin, null, appTag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, hire.StatusCode);
        await AssertRevealAsync(expectVisible: true);
        await SetProfileVisibilityAsync(cand, "Private", profTag);
        await AssertRevealAsync(expectVisible: false);

        // 6. Separate candidate Withdrawn + VisibleToApplied -> hidden!
        var candW = await CreateCandidateReadyAsync(visibility: "VisibleToApplied", phone: "+55 11 97777-8888");
        var (appWId, appWTag) = await ApplySuccessAsync(candW.Session, job.JobId, shareContactInfo: true, shareProfileDetails: true);
        using (var w = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appWId}/withdraw", candW.Session, new { }, appWTag))
            Assert.Equal(HttpStatusCode.OK, w.StatusCode);
        using (var detailW = await SendAsync(HttpMethod.Get, AppPath(job.OrgId, job.JobId, appWId), job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, detailW.StatusCode);
            var rawW = await detailW.Content.ReadAsStringAsync();
            Assert.DoesNotContain("97777-8888", rawW);
            Assert.DoesNotContain(candW.Session.Email, rawW);
        }
    }

    [Fact]
    public async Task Evaluations_enforce_anti_anchoring_per_stage_author_only_edit_and_readonly_non_Active()
    {
        var job = await CreateJobAsync(publish: true);
        var recA = await CreateRecruiterAsync(job.Admin, job.OrgId, displayName: "Recruiter Alpha");
        var recB = await CreateRecruiterAsync(job.Admin, job.OrgId, displayName: "Recruiter Beta");
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);
        var s1 = job.Stages["Application"].Id;
        var s2 = job.Stages["Assessment"].Id;

        // Recruiter A submits evaluations for BOTH Stage 1 and Stage 2.
        Guid evalA1Id;
        string evalA1Tag;
        using (var e1 = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", recA,
            new { stageId = s1, recommendation = "StrongYes", comment = "ANCHOR_S1_ALPHA" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, e1.StatusCode);
            evalA1Id = JsonDocument.Parse(await e1.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            evalA1Tag = e1.Headers.ETag!.Tag;
        }
        using (var e2 = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", recA,
            new { stageId = s2, recommendation = "StrongNo", comment = "ANCHOR_S2_ALPHA" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, e2.StatusCode);

        // Before submitting anything, Recruiter B sees EMPTY items AND EMPTY summary (zero counts leaked!).
        using (var bBefore = await SendAsync(HttpMethod.Get, $"{basePath}/evaluations", recB, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, bBefore.StatusCode);
            var raw = await bBefore.Content.ReadAsStringAsync();
            Assert.DoesNotContain("ANCHOR_S1_ALPHA", raw);
            Assert.DoesNotContain("ANCHOR_S2_ALPHA", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
            Assert.Equal(0, doc.RootElement.GetProperty("summary").GetArrayLength());
        }

        // Recruiter B submits for Stage 1 ONLY -> now B sees Stage 1 (A + B + counts), STILL blind to Stage 2!
        using (var bCreate1 = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", recB,
            new { stageId = s1, recommendation = "No", comment = "BETA_S1" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, bCreate1.StatusCode);

        using (var bAfter1 = await SendAsync(HttpMethod.Get, $"{basePath}/evaluations", recB, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, bAfter1.StatusCode);
            var raw = await bAfter1.Content.ReadAsStringAsync();
            Assert.Contains("ANCHOR_S1_ALPHA", raw);
            Assert.Contains("BETA_S1", raw);
            Assert.DoesNotContain("ANCHOR_S2_ALPHA", raw);
            Assert.DoesNotContain(s2.ToString(), raw, StringComparison.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(2, doc.RootElement.GetProperty("items").GetArrayLength());
            var sum = doc.RootElement.GetProperty("summary");
            Assert.Equal(1, sum.GetArrayLength());
            Assert.Equal(1, sum[0].GetProperty("counts").GetProperty("strongYes").GetInt32());
            Assert.Equal(1, sum[0].GetProperty("counts").GetProperty("no").GetInt32());
        }

        // OrganizationAdmin sees ALL stages without evaluating.
        using (var adminList = await SendAsync(HttpMethod.Get, $"{basePath}/evaluations", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, adminList.StatusCode);
            var raw = await adminList.Content.ReadAsStringAsync();
            Assert.Contains("ANCHOR_S1_ALPHA", raw);
            Assert.Contains("ANCHOR_S2_ALPHA", raw);
            Assert.Contains("BETA_S1", raw);
            Assert.Contains("Recruiter Alpha", raw);
            Assert.DoesNotContain(recA.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        }

        // No DELETE route for evaluations (405/404).
        using (var delEval = await SendAsync(HttpMethod.Delete, $"{basePath}/evaluations/{evalA1Id}", recA, null, evalA1Tag, job.OrgId))
            Assert.True(delEval.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound);

        // Edit requires If-Match (428 missing, 412 stale, 200 valid).
        using (var noTag = await SendAsync(HttpMethod.Put, $"{basePath}/evaluations/{evalA1Id}", recA, new { recommendation = "Yes" }, null, job.OrgId))
            AssertProblemJson(noTag, (HttpStatusCode)428);
        using (var staleTag = await SendAsync(HttpMethod.Put, $"{basePath}/evaluations/{evalA1Id}", recA, new { recommendation = "Yes" }, "\"1\"", job.OrgId))
            AssertProblemJson(staleTag, HttpStatusCode.PreconditionFailed);
        using (var okUpd = await SendAsync(HttpMethod.Put, $"{basePath}/evaluations/{evalA1Id}", recA, new { recommendation = "Yes" }, evalA1Tag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, okUpd.StatusCode);
            evalA1Tag = okUpd.Headers.ETag!.Tag;
        }

        // Reject application -> evaluations become read-only (409 on POST and PUT).
        using (var rej = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "PositionFilled" }, appTag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
        using (var postRej = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", recB, new { stageId = s2, recommendation = "Yes" }, orgHeader: job.OrgId))
            AssertProblemJson(postRej, HttpStatusCode.Conflict);
        using (var putRej = await SendAsync(HttpMethod.Put, $"{basePath}/evaluations/{evalA1Id}", recA, new { recommendation = "No" }, evalA1Tag, job.OrgId))
            AssertProblemJson(putRej, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Author_notes_are_invisible_even_to_OrganizationAdmin_and_visibility_only_transitions_Author_to_Team()
    {
        var job = await CreateJobAsync(publish: true);
        var recA = await CreateRecruiterAsync(job.Admin, job.OrgId, displayName: "Author Recruiter");
        var recB = await CreateRecruiterAsync(job.Admin, job.OrgId, displayName: "Peer Recruiter");
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        Guid authorNoteId, teamNoteId;
        string authorNoteTag, teamNoteTag;
        using (var nA = await SendAsync(HttpMethod.Post, $"{basePath}/notes", recA,
            new { text = "SUPER_PRIVATE_AUTHOR_NOTE", visibility = "Author" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, nA.StatusCode);
            authorNoteId = JsonDocument.Parse(await nA.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            authorNoteTag = nA.Headers.ETag!.Tag;
        }
        using (var nT = await SendAsync(HttpMethod.Post, $"{basePath}/notes", recA,
            new { text = "SHARED_TEAM_NOTE", visibility = "Team" }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, nT.StatusCode);
            teamNoteId = JsonDocument.Parse(await nT.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            teamNoteTag = nT.Headers.ETag!.Tag;
        }

        // Neither Recruiter B NOR OrganizationAdmin sees the Author note in list or can PUT/DELETE it (404)!
        foreach (var viewer in new[] { recB, job.Admin })
        {
            using var list = await SendAsync(HttpMethod.Get, $"{basePath}/notes", viewer, orgHeader: job.OrgId);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var raw = await list.Content.ReadAsStringAsync();
            Assert.Contains("SHARED_TEAM_NOTE", raw);
            Assert.DoesNotContain("SUPER_PRIVATE_AUTHOR_NOTE", raw);
            Assert.DoesNotContain(authorNoteId.ToString(), raw, StringComparison.OrdinalIgnoreCase);

            using var putOther = await SendAsync(HttpMethod.Put, $"{basePath}/notes/{authorNoteId}", viewer,
                new { text = "Tamper", visibility = "Team" }, authorNoteTag, job.OrgId);
            AssertProblemJson(putOther, HttpStatusCode.NotFound);
            using var putOtherNoTag = await SendAsync(HttpMethod.Put, $"{basePath}/notes/{authorNoteId}", viewer,
                new { text = "Tamper", visibility = "Team" }, null, job.OrgId);
            AssertProblemJson(putOtherNoTag, HttpStatusCode.NotFound);
            using var delOther = await SendAsync(HttpMethod.Delete, $"{basePath}/notes/{authorNoteId}", viewer, null, authorNoteTag, job.OrgId);
            AssertProblemJson(delOther, HttpStatusCode.NotFound);
        }

        // Author requires If-Match (428/412).
        using (var noTag = await SendAsync(HttpMethod.Put, $"{basePath}/notes/{authorNoteId}", recA,
            new { text = "Edited", visibility = "Author" }, null, job.OrgId))
            AssertProblemJson(noTag, (HttpStatusCode)428);
        using (var stale = await SendAsync(HttpMethod.Delete, $"{basePath}/notes/{authorNoteId}", recA, null, "\"1\"", job.OrgId))
            AssertProblemJson(stale, HttpStatusCode.PreconditionFailed);

        // Author -> Team is allowed; Team -> Author is forbidden (409)!
        using (var toTeam = await SendAsync(HttpMethod.Put, $"{basePath}/notes/{authorNoteId}", recA,
            new { text = "Now shared with team", visibility = "Team" }, authorNoteTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, toTeam.StatusCode);
            authorNoteTag = toTeam.Headers.ETag!.Tag;
        }
        using (var adminNowSees = await SendAsync(HttpMethod.Get, $"{basePath}/notes", job.Admin, orgHeader: job.OrgId))
            Assert.Contains("Now shared with team", await adminNowSees.Content.ReadAsStringAsync());

        using (var backToAuthor = await SendAsync(HttpMethod.Put, $"{basePath}/notes/{teamNoteId}", recA,
            new { text = "Try privatize", visibility = "Author" }, teamNoteTag, job.OrgId))
            AssertProblemJson(backToAuthor, HttpStatusCode.Conflict);

        // Notes remain allowed after Reject and after Hired!
        using (var rej = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin, new { reasonCode = "OtherJobRelated" }, appTag, job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
            appTag = rej.Headers.ETag!.Tag;
        }
        using (var noteAfterRej = await SendAsync(HttpMethod.Post, $"{basePath}/notes", recA,
            new { text = "Post-rejection debrief", visibility = "Team" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, noteAfterRej.StatusCode);

        // Author can delete own note with If-Match -> 204.
        using (var delOwn = await SendAsync(HttpMethod.Delete, $"{basePath}/notes/{authorNoteId}", recA, null, authorNoteTag, job.OrgId))
            Assert.Equal(HttpStatusCode.NoContent, delOwn.StatusCode);
    }

    [Fact]
    public void IgnoreQueryFilters_allowlist_in_src_remains_unchanged_after_M5()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TalentFlow.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var srcRoot = Path.Combine(dir.FullName, "src");
        var matches = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"\bIgnoreQueryFilters\s*\("))
            .Select(path => Path.GetFileName(path)!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        // M6 (B1) added CandidateAssessmentQueries; M7 (binding decision 7) added CandidateInterviewQueries and InvitationAcceptQueries. M5 itself added none.
        Assert.Equal(["CandidateApplicationQueries.cs", "CandidateAssessmentQueries.cs", "CandidateInterviewQueries.cs", "DeletionMaintenanceQueries.cs", "InvitationAcceptQueries.cs", "MembershipQueries.cs", "PublicJobQueries.cs", "RetentionMaintenanceQueries.cs"], matches);
    }
}
