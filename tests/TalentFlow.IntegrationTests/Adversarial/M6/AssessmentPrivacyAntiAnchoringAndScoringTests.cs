using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial.M6;

[Collection(AdversarialCollection.Name)]
public sealed class AssessmentPrivacyAntiAnchoringAndScoringTests(PostgresFixture postgres) : AssessmentAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Candidate_never_sees_answer_key_points_or_score_and_questions_appear_only_while_InProgress()
    {
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "No Key Leak Quiz",
            questions: DefaultQuestions("QUIZ_PROMPT_MARKER"), publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var (assignId, _) = await AssignSuccessAsync(job, appId, v1.VersionId);

        string[] forbiddenCandidateTokens =
        [
            "isCorrect",
            "objectiveScore",
            "objectiveMax",
            "points",
            "score",
            "assignedByUserId",
            "organizationId",
            "versionId",
            "questionnaireId",
            job.OrgId.ToString(),
            v1.VersionId.ToString(),
            v1.QuestionnaireId.ToString(),
            job.Admin.UserId.ToString()
        ];

        void AssertNoLeak(string raw, string context)
        {
            foreach (var token in forbiddenCandidateTokens)
                Assert.DoesNotContain(token, raw, StringComparison.OrdinalIgnoreCase);
        }

        // 1. Before start (Pending): list & detail MUST NOT contain questions, key, points or score!
        using (var listPending = await SendAsync(HttpMethod.Get, "/api/candidates/me/assessments", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, listPending.StatusCode);
            AssertNoStore(listPending);
            var raw = await listPending.Content.ReadAsStringAsync();
            AssertNoLeak(raw, "list Pending");
            Assert.DoesNotContain("QUIZ_PROMPT_MARKER", raw);
        }
        using (var detailPending = await SendAsync(HttpMethod.Get, $"/api/candidates/me/assessments/{assignId}", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, detailPending.StatusCode);
            AssertNoStore(detailPending);
            var raw = await detailPending.Content.ReadAsStringAsync();
            AssertNoLeak(raw, "detail Pending");
            Assert.DoesNotContain("QUIZ_PROMPT_MARKER", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("questions").ValueKind);
        }

        // 2. Start -> InProgress: questions appear WITHOUT isCorrect or points!
        var (inProgTag, startBody) = await StartSuccessAsync(cand.Session, assignId);
        AssertNoLeak(startBody, "start");
        Assert.Contains("QUIZ_PROMPT_MARKER", startBody);

        // 3. Save draft -> recruiter MUST NOT see draft answers!
        var draftAnswers = BuildCorrectAnswers(v1, shortText: "DRAFT_CANARY_881", longText: "DRAFT_LONG_882");
        using (var draftPut = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers",
            cand.Session, new { answers = draftAnswers }, ifMatch: inProgTag))
        {
            Assert.Equal(HttpStatusCode.OK, draftPut.StatusCode);
            AssertNoLeak(await draftPut.Content.ReadAsStringAsync(), "PUT answers");
        }

        // Recruiter & Admin checking detail while InProgress -> reveal=NotSubmitted, ZERO draft canary!
        using (var recDraftCheck = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments/{assignId}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recDraftCheck.StatusCode);
            var raw = await recDraftCheck.Content.ReadAsStringAsync();
            Assert.DoesNotContain("DRAFT_CANARY_881", raw);
            Assert.DoesNotContain("DRAFT_LONG_882", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("NotSubmitted", doc.RootElement.GetProperty("reveal").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("answers").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("result").ValueKind);
        }

        // 4. Submit -> response ONLY { status: "Submitted", submittedAt }, NO score/points/key!
        var submitAnswers = BuildCorrectAnswers(v1, shortText: "SUBMIT_CANARY_901", longText: "SUBMIT_LONG_902");
        using (var sub = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit",
            cand.Session, new { answers = submitAnswers }, idempotencyKey: "k-submit-1"))
        {
            Assert.Equal(HttpStatusCode.OK, sub.StatusCode);
            AssertNoStore(sub);
            var raw = await sub.Content.ReadAsStringAsync();
            AssertNoLeak(raw, "submit");
            using var doc = JsonDocument.Parse(raw);
            var props = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            Assert.Equal(["status", "submittedAt"], props);
            Assert.Equal("Submitted", doc.RootElement.GetProperty("status").GetString());
        }

        // 5. After Submitted: GET detail shows candidate's own answers, questions: null, NO key/score!
        using (var detailSub = await SendAsync(HttpMethod.Get, $"/api/candidates/me/assessments/{assignId}", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, detailSub.StatusCode);
            var raw = await detailSub.Content.ReadAsStringAsync();
            AssertNoLeak(raw, "detail Submitted");
            Assert.Contains("SUBMIT_CANARY_901", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("questions").ValueKind);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("answers").ValueKind);
        }

        // 6. Data export (M2+M6): includes candidate's own submitted answers, NO key or score!
        using (var exportRes = await SendAsync(HttpMethod.Post, "/api/candidates/me/data-export", cand.Session,
            new { password = "correct horse battery staple" }))
        {
            Assert.Equal(HttpStatusCode.OK, exportRes.StatusCode);
            var raw = await exportRes.Content.ReadAsStringAsync();
            AssertNoLeak(raw, "data-export");
            Assert.Contains("SUBMIT_CANARY_901", raw);
            Assert.Contains("SUBMIT_LONG_902", raw);
        }
    }

    [Fact]
    public async Task Anti_anchoring_gates_recruiter_until_own_evaluation_and_score_never_appears_in_other_surfaces_or_automates_pipeline()
    {
        var job = await CreateJobAsync();
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId);
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Scoring & Anti-Anchoring", publish: true);

        // Two candidates: candHigh gets 30/30, candLow gets 0/30 (MultiChoice partial = 0!).
        var candHigh = await CreateCandidateReadyAsync("High Scorer");
        var candLow = await CreateCandidateReadyAsync("Low Scorer");
        var (appHigh, _) = await ApplyAndMoveToAssessmentAsync(candHigh.Session, job);
        var (appLow, _) = await ApplyAndMoveToAssessmentAsync(candLow.Session, job);
        var (assignHigh, _) = await AssignSuccessAsync(job, appHigh, v1.VersionId);
        var (assignLow, _) = await AssignSuccessAsync(job, appLow, v1.VersionId);

        await StartSuccessAsync(candHigh.Session, assignHigh);
        using (var s1 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignHigh}/submit",
            candHigh.Session, new { answers = BuildCorrectAnswers(v1, shortText: "HIGH_ANS_CANARY", longText: "HIGH_LONG_CANARY") }))
            Assert.Equal(HttpStatusCode.OK, s1.StatusCode);

        // Partial MultiChoice (only 1 of 2 correct) + wrong SingleChoice -> MUST score 0/30 (all-or-nothing!).
        await StartSuccessAsync(candLow.Session, assignLow);
        var partialWrong = new object[]
        {
            new { questionId = v1.Questions[0].Id, selectedOptionIds = new[] { v1.Questions[0].Options.First(o => !o.IsCorrect).Id } },
            new { questionId = v1.Questions[1].Id, selectedOptionIds = new[] { v1.Questions[1].Options.First(o => o.IsCorrect).Id } }, // partial = 0!
            new { questionId = v1.Questions[3].Id, text = "LOW_LONG_CANARY" }
        };
        using (var s2 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignLow}/submit",
            candLow.Session, new { answers = partialWrong }))
            Assert.Equal(HttpStatusCode.OK, s2.StatusCode);

        var highDetailPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}/assessments/{assignHigh}";

        // 1. Recruiter BEFORE own evaluation on Assessment stage -> PendingOwnEvaluation (answers=null, result=null)!
        using (var recBefore = await SendAsync(HttpMethod.Get, highDetailPath, recruiter, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recBefore.StatusCode);
            var raw = await recBefore.Content.ReadAsStringAsync();
            Assert.DoesNotContain("HIGH_ANS_CANARY", raw);
            Assert.DoesNotContain("objectiveScore", raw, StringComparison.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("PendingOwnEvaluation", doc.RootElement.GetProperty("reveal").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("answers").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("result").ValueKind);
        }

        // Submitting an evaluation for a DIFFERENT stage (Application) MUST NOT unlock Assessment answers!
        using (var wrongStageEval = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}/evaluations",
            recruiter, new { stageId = job.Stages["Application"].Id, recommendation = "Yes" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, wrongStageEval.StatusCode);
        using (var stillPending = await SendAsync(HttpMethod.Get, highDetailPath, recruiter, orgHeader: job.OrgId))
        {
            using var doc = JsonDocument.Parse(await stillPending.Content.ReadAsStringAsync());
            Assert.Equal("PendingOwnEvaluation", doc.RootElement.GetProperty("reveal").GetString());
        }

        // Submitting Recruiter's OWN evaluation for Assessment stage unlocks Visible!
        using (var assessEval = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}/evaluations",
            recruiter, new { stageId = job.Stages["Assessment"].Id, recommendation = "Yes" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.Created, assessEval.StatusCode);
        using (var recAfter = await SendAsync(HttpMethod.Get, highDetailPath, recruiter, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recAfter.StatusCode);
            var raw = await recAfter.Content.ReadAsStringAsync();
            Assert.Contains("HIGH_ANS_CANARY", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("Visible", doc.RootElement.GetProperty("reveal").GetString());
            Assert.Equal(30, doc.RootElement.GetProperty("result").GetProperty("objectiveScore").GetInt32());
            Assert.Equal(30, doc.RootElement.GetProperty("result").GetProperty("objectiveMax").GetInt32());
        }

        // OrganizationAdmin sees low scorer (0/30) immediately without evaluating, and audit logs assessment.answers.read without content!
        using (var adminLow = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appLow}/assessments/{assignLow}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, adminLow.StatusCode);
            using var doc = JsonDocument.Parse(await adminLow.Content.ReadAsStringAsync());
            Assert.Equal("Visible", doc.RootElement.GetProperty("reveal").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("result").GetProperty("objectiveScore").GetInt32());
            Assert.Equal(30, doc.RootElement.GetProperty("result").GetProperty("objectiveMax").GetInt32());
        }

        // Verify AuditEvents recorded assessment.answers.read and NEVER contain answer/prompt canaries!
        var auditRows = await InDbAsync(db => db.AuditEvents.Select(a => $"{a.Action}|{a.TargetType}|{a.TargetId}").ToListAsync());
        Assert.Contains(auditRows, r => r.StartsWith($"assessment.answers.read|AssessmentAssignment|{assignHigh}", StringComparison.Ordinal));
        var auditDump = string.Join("\n", auditRows);
        Assert.DoesNotContain("HIGH_ANS_CANARY", auditDump);
        Assert.DoesNotContain("LOW_LONG_CANARY", auditDump);

        // 2. Score and answers MUST NEVER appear in List, Get, Kanban, Evaluation, Note, or Assessments List!
        foreach (var path in new[]
        {
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}/evaluations",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}/notes",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appHigh}/assessments"
        })
        {
            using var res = await SendAsync(HttpMethod.Get, path, job.Admin, orgHeader: job.OrgId);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var raw = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain("objectiveScore", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("objectiveMax", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("HIGH_ANS_CANARY", raw);
        }

        // 3. Score NEVER moves, rejects, or reorders applications: both stay Active in Assessment, Kanban ordered by StageEnteredAt desc (candLow entered after candHigh).
        using (var kanban = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline", job.Admin, orgHeader: job.OrgId))
        {
            using var doc = JsonDocument.Parse(await kanban.Content.ReadAsStringAsync());
            var assessCol = doc.RootElement.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "Assessment");
            var cards = assessCol.GetProperty("cards").EnumerateArray().ToList();
            Assert.Equal(2, cards.Count);
            Assert.All(cards, c => Assert.Equal("Active", c.GetProperty("status").GetString()));
            // candLow entered Assessment AFTER candHigh -> appears first in default StageEnteredAt DESC despite 0 vs 30 score!
            Assert.Equal(appLow, cards[0].GetProperty("applicationId").GetGuid());
            Assert.Equal(appHigh, cards[1].GetProperty("applicationId").GetGuid());
        }
    }

    [Fact]
    [Trait("finding", "M6-ADV-004")]
    public async Task Sort_and_minScore_query_params_on_assessment_related_listing_routes_must_return_400()
    {
        // Binding I5 (M6_SPEC.md:55 + M6_DESIGN_REVIEW.md:198,202):
        // "nenhum sort/filter/minScore sobre assessments (400)" across pipeline, applications list, and assessments list.
        var job = await CreateJobAsync();
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);

        var violations = new List<string>();
        var probes = new[]
        {
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline?sort=objectiveScore",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline?minScore=10",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications?sort=objectiveScore",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications?minScore=10",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments?sort=objectiveScore",
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments?minScore=10"
        };

        foreach (var path in probes)
        {
            using var res = await SendAsync(HttpMethod.Get, path, job.Admin, orgHeader: job.OrgId);
            if (res.StatusCode != HttpStatusCode.BadRequest)
                violations.Add($"GET {path} returned {(int)res.StatusCode} instead of 400");
        }

        Assert.True(violations.Count == 0, "Score sort/filter params not rejected with 400:\n- " + string.Join("\n- ", violations));
    }

    [Fact]
    public async Task Rejected_and_Withdrawn_hide_submitted_answers_and_score_and_cancel_open_assignments_without_resurrection_on_Reopen()
    {
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Reveal Quiz 1", publish: true);
        var v2 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Reveal Quiz 2", publish: true);

        // Candidate 1: submits v1, has v2 InProgress with draft -> Reject -> v1 becomes Hidden (0 canary), v2 becomes Cancelled + draft deleted!
        var c1 = await CreateCandidateReadyAsync("Cand Reject");
        var (app1, app1Tag) = await ApplyAndMoveToAssessmentAsync(c1.Session, job);
        var (a1Sub, _) = await AssignSuccessAsync(job, app1, v1.VersionId);
        var (a1Open, _) = await AssignSuccessAsync(job, app1, v2.VersionId);

        await StartSuccessAsync(c1.Session, a1Sub);
        using (var sub = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a1Sub}/submit",
            c1.Session, new { answers = BuildCorrectAnswers(v1, shortText: "HIDDEN_ON_REJECT_771", longText: "HIDDEN_LONG_772") }))
            Assert.Equal(HttpStatusCode.OK, sub.StatusCode);

        var (a1OpenTag, _) = await StartSuccessAsync(c1.Session, a1Open);
        using (var dr = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{a1Open}/answers",
            c1.Session, new { answers = BuildCorrectAnswers(v2, shortText: "DRAFT_TO_PURGE_773") }, ifMatch: a1OpenTag))
            Assert.Equal(HttpStatusCode.OK, dr.StatusCode);

        // Reject application!
        using (var rej = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/reject",
            job.Admin, new { reasonCode = "PositionFilled" }, ifMatch: app1Tag, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rej.StatusCode);
            app1Tag = rej.Headers.ETag!.Tag;
        }

        // Submitted v1 MUST now be Hidden even for Admin!
        using (var rejDetail = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/assessments/{a1Sub}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, rejDetail.StatusCode);
            var raw = await rejDetail.Content.ReadAsStringAsync();
            Assert.DoesNotContain("HIDDEN_ON_REJECT_771", raw);
            Assert.DoesNotContain("HIDDEN_LONG_772", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("Hidden", doc.RootElement.GetProperty("reveal").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("answers").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("result").ValueKind);
        }

        // Open v2 MUST be Cancelled AND its draft answers DELETED from DB!
        var a1OpenStatus = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a1Open).Select(x => x.Status).SingleAsync());
        Assert.Equal(Domain.Assessments.AssignmentStatus.Cancelled, a1OpenStatus);
        var a1OpenAnswers = await InDbAsync(db => db.AssessmentAnswers.IgnoreQueryFilters().CountAsync(x => x.AssignmentId == a1Open));
        Assert.Equal(0, a1OpenAnswers);

        // Reopen -> v1 becomes Visible again, v2 stays Cancelled (NOT resurrected)!
        using (var reopen = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/reopen",
            job.Admin, new { reasonCode = "Reconsidered" }, ifMatch: app1Tag, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, reopen.StatusCode);
            app1Tag = reopen.Headers.ETag!.Tag;
        }
        using (var reopenedDetail = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/assessments/{a1Sub}", job.Admin, orgHeader: job.OrgId))
        {
            var raw = await reopenedDetail.Content.ReadAsStringAsync();
            Assert.Contains("HIDDEN_ON_REJECT_771", raw);
        }
        Assert.Equal(Domain.Assessments.AssignmentStatus.Cancelled,
            await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a1Open).Select(x => x.Status).SingleAsync()));

        // Move to Offer -> Hire -> Submitted v1 stays Visible in Hired!
        using (var toOffer = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/move",
            job.Admin, new { targetStageId = job.Stages["Offer"].Id, reasonCode = "FastTrack" }, ifMatch: app1Tag, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, toOffer.StatusCode);
            app1Tag = toOffer.Headers.ETag!.Tag;
        }
        using (var hire = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/hire",
            job.Admin, null, ifMatch: app1Tag, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.OK, hire.StatusCode);
        using (var hiredDetail = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app1}/assessments/{a1Sub}", job.Admin, orgHeader: job.OrgId))
            Assert.Contains("HIDDEN_ON_REJECT_771", await hiredDetail.Content.ReadAsStringAsync());

        // Candidate 2: submits v1, has v2 Pending -> Withdraw -> v1 Hidden, v2 Cancelled!
        var c2 = await CreateCandidateReadyAsync("Cand Withdraw");
        var (app2, app2Tag) = await ApplyAndMoveToAssessmentAsync(c2.Session, job);
        var (a2Sub, _) = await AssignSuccessAsync(job, app2, v1.VersionId);
        var (a2Open, _) = await AssignSuccessAsync(job, app2, v2.VersionId);
        await StartSuccessAsync(c2.Session, a2Sub);
        using (var sub2 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a2Sub}/submit",
            c2.Session, new { answers = BuildCorrectAnswers(v1, shortText: "HIDDEN_ON_WITHDRAW_881") }))
            Assert.Equal(HttpStatusCode.OK, sub2.StatusCode);

        using (var w = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{app2}/withdraw",
            c2.Session, new { reason = "Leaving" }, ifMatch: app2Tag))
            Assert.Equal(HttpStatusCode.OK, w.StatusCode);

        using (var wdDetail = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app2}/assessments/{a2Sub}", job.Admin, orgHeader: job.OrgId))
        {
            var raw = await wdDetail.Content.ReadAsStringAsync();
            Assert.DoesNotContain("HIDDEN_ON_WITHDRAW_881", raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("Hidden", doc.RootElement.GetProperty("reveal").GetString());
        }
        Assert.Equal(Domain.Assessments.AssignmentStatus.Cancelled,
            await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a2Open).Select(x => x.Status).SingleAsync()));
    }
}
