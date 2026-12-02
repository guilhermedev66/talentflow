using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial.M6;

[Collection(AdversarialCollection.Name)]
public sealed class AssessmentIdorRbacAndImmutabilityTests(PostgresFixture postgres) : AssessmentAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Cross_tenant_cross_job_cross_version_and_cross_candidate_IDOR_return_uniform_404()
    {
        var jobA = await CreateJobAsync(title: "Org A Job 1");
        var jobA2 = await CreateJobAsync(admin: jobA.Admin, orgId: jobA.OrgId, title: "Org A Job 2");
        var jobB = await CreateJobAsync(title: "Org B Job 1");
        var outsider = await CreateSessionAsync();

        var vA = await CreateQuestionnaireAsync(jobA.Admin, jobA.OrgId, title: "Org A Quiz", publish: true);
        var vAOther = await CreateQuestionnaireAsync(jobA.Admin, jobA.OrgId, title: "Org A Quiz 2", publish: false);
        var vB = await CreateQuestionnaireAsync(jobB.Admin, jobB.OrgId, title: "Org B Quiz", publish: true);

        var cand1 = await CreateCandidateReadyAsync("Cand One");
        var cand2 = await CreateCandidateReadyAsync("Cand Two");
        var (appA1, _) = await ApplyAndMoveToAssessmentAsync(cand1.Session, jobA);
        var (appA2, _) = await ApplyAndMoveToAssessmentAsync(cand2.Session, jobA);
        var (assignA1, assignA1Tag) = await AssignSuccessAsync(jobA, appA1, vA.VersionId);

        // 1. Cross-tenant (Org B Admin with Org B header or Org A header, outsider, candidate) on ALL M6 org routes -> 404.
        var orgRoutes = new (HttpMethod Method, string Path, object? Body, string? IfMatch)[]
        {
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/questionnaires", null, null),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/questionnaires", new { title = "Evil" }, null),
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/questionnaires/{vA.QuestionnaireId}", null, null),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/questionnaires/{vA.QuestionnaireId}/archive", null, null),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/questionnaires/{vA.QuestionnaireId}/versions", new { }, null),
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/questionnaires/{vA.QuestionnaireId}/versions/{vA.VersionId}", null, null),
            (HttpMethod.Put, $"/api/organizations/{jobA.OrgId}/questionnaires/{vAOther.QuestionnaireId}/versions/{vAOther.VersionId}", new { title = "X", questions = DefaultQuestions() }, vAOther.ETag),
            (HttpMethod.Delete, $"/api/organizations/{jobA.OrgId}/questionnaires/{vAOther.QuestionnaireId}/versions/{vAOther.VersionId}", null, vAOther.ETag),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/questionnaires/{vAOther.QuestionnaireId}/versions/{vAOther.VersionId}/publish", null, vAOther.ETag),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/questionnaires/{vA.QuestionnaireId}/versions/{vA.VersionId}/retire", null, vA.ETag),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA1}/assessments", new { versionId = vA.VersionId, dueInDays = 5 }, null),
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA1}/assessments", null, null),
            (HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA1}/assessments/{assignA1}", null, null),
            (HttpMethod.Post, $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA1}/assessments/{assignA1}/cancel", null, assignA1Tag)
        };

        foreach (var (method, path, body, ifMatch) in orgRoutes)
        {
            using var rB1 = await SendAsync(method, path, jobB.Admin, body, ifMatch, orgHeader: jobB.OrgId);
            AssertProblemJson(rB1, HttpStatusCode.NotFound);
            using var rB2 = await SendAsync(method, path, jobB.Admin, body, ifMatch, orgHeader: jobA.OrgId);
            AssertProblemJson(rB2, HttpStatusCode.NotFound);
            using var rOut = await SendAsync(method, path, outsider, body, ifMatch, orgHeader: jobA.OrgId);
            AssertProblemJson(rOut, HttpStatusCode.NotFound);
            using var rCand = await SendAsync(method, path, cand1.Session, body, ifMatch, orgHeader: jobA.OrgId);
            AssertProblemJson(rCand, HttpStatusCode.NotFound);
        }

        // PlatformAdmin: 404 on org routes, 403 on candidate assessment routes!
        var (pfFactory, pfClient, pfAdmin) = await CreatePlatformAdminHostAsync();
        await using (pfFactory)
        using (pfClient)
        {
            using (var req = OrgRequest(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/questionnaires", pfAdmin, jobA.OrgId))
            using (var res = await pfClient.SendAsync(req))
                AssertProblemJson(res, HttpStatusCode.NotFound);

            using (var req = AuthorizedRequest(HttpMethod.Get, "/api/candidates/me/assessments", pfAdmin))
            using (var res = await pfClient.SendAsync(req))
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // 2. Intra-org hierarchical IDOR:
        //    - versionId from Org B assigned in Org A -> 404 (NEVER 400!)
        using (var assignForeignVer = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA1}/assessments",
            jobA.Admin, new { versionId = vB.VersionId, dueInDays = 5 }, orgHeader: jobA.OrgId))
            AssertProblemJson(assignForeignVer, HttpStatusCode.NotFound);

        //    - vA.VersionId accessed via vAOther.QuestionnaireId -> 404!
        using (var wrongQ = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA.OrgId}/questionnaires/{vAOther.QuestionnaireId}/versions/{vA.VersionId}", jobA.Admin, orgHeader: jobA.OrgId))
            AssertProblemJson(wrongQ, HttpStatusCode.NotFound);
        using (var wrongCopy = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA.OrgId}/questionnaires/{vA.QuestionnaireId}/versions", jobA.Admin,
            new { copyFromVersionId = vB.VersionId }, orgHeader: jobA.OrgId))
            AssertProblemJson(wrongCopy, HttpStatusCode.NotFound);

        //    - assignA1 accessed via wrong jobId (jobA2) or wrong applicationId (appA2) -> 404!
        using (var wrongJobGet = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA2.JobId}/applications/{appA1}/assessments/{assignA1}", jobA.Admin, orgHeader: jobA.OrgId))
            AssertProblemJson(wrongJobGet, HttpStatusCode.NotFound);
        using (var wrongAppGet = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA2}/assessments/{assignA1}", jobA.Admin, orgHeader: jobA.OrgId))
            AssertProblemJson(wrongAppGet, HttpStatusCode.NotFound);
        using (var wrongAppCancel = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{jobA.OrgId}/jobs/{jobA.JobId}/applications/{appA2}/assessments/{assignA1}/cancel", jobA.Admin, null, assignA1Tag, jobA.OrgId))
            AssertProblemJson(wrongAppCancel, HttpStatusCode.NotFound);

        // 3. Cross-candidate IDOR (Candidate 2 accessing Candidate 1's assignment, with and without forged X-Organization-Id) -> 404 identical to unknown!
        using var unknownCand = await SendAsync(HttpMethod.Get, $"/api/candidates/me/assessments/{Guid.NewGuid()}", cand2.Session);
        var unknownBody = await unknownCand.Content.ReadAsStringAsync();
        AssertProblemJson(unknownCand, HttpStatusCode.NotFound);

        foreach (var (method, suffix, body, tag) in new (HttpMethod, string, object?, string?)[]
        {
            (HttpMethod.Get, "", null, null),
            (HttpMethod.Post, "/start", new { acceptNotice = true }, null),
            (HttpMethod.Put, "/answers", new { answers = Array.Empty<object>() }, assignA1Tag),
            (HttpMethod.Post, "/submit", new { answers = Array.Empty<object>() }, null)
        })
        {
            using var res = await SendAsync(method, $"/api/candidates/me/assessments/{assignA1}{suffix}", cand2.Session, body, tag, orgHeader: jobA.OrgId);
            AssertProblemJson(res, HttpStatusCode.NotFound);
            if (method == HttpMethod.Get) Assert.Equal(unknownBody, await res.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Mass_assignment_fields_in_request_bodies_are_ignored_on_server()
    {
        var job = await CreateJobAsync();
        var fakeOrgId = Guid.NewGuid();
        var fakeId = Guid.NewGuid();

        // Create questionnaire with forged id, organizationId, status="Published", createdByUserId -> server ignores them!
        using var qRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin, new
        {
            id = fakeId,
            organizationId = fakeOrgId,
            status = "Published",
            createdByUserId = Guid.NewGuid(),
            title = "Mass Assignment Quiz",
            timeLimitMinutes = 30,
            questions = DefaultQuestions()
        }, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.Created, qRes.StatusCode);
        using var qDoc = JsonDocument.Parse(await qRes.Content.ReadAsStringAsync());
        var qId = qDoc.RootElement.GetProperty("id").GetGuid();
        var vEl = qDoc.RootElement.GetProperty("version");
        var vId = vEl.GetProperty("id").GetGuid();
        Assert.NotEqual(fakeId, qId);
        Assert.Equal("Draft", vEl.GetProperty("status").GetString());

        var dbOrg = await InDbAsync(db => db.Questionnaires.IgnoreQueryFilters().Where(x => x.Id == qId).Select(x => x.OrganizationId).SingleAsync());
        Assert.Equal(job.OrgId, dbOrg);

        // Publish, assign with forged dueAt/status/organizationId, start and submit with forged objectiveScore/status/organizationId!
        using var pub = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires/{qId}/versions/{vId}/publish",
            job.Admin, null, ifMatch: qRes.Headers.ETag!.Tag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);

        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        using var assignRes = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments", job.Admin, new
            {
                versionId = vId,
                dueInDays = 5,
                organizationId = fakeOrgId,
                status = "Submitted",
                dueAt = DateTimeOffset.UtcNow.AddYears(10),
                assignedByUserId = Guid.NewGuid()
            }, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.Created, assignRes.StatusCode);
        var assignId = JsonDocument.Parse(await assignRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var assignRow = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().SingleAsync(x => x.Id == assignId));
        Assert.Equal(job.OrgId, assignRow.OrganizationId);
        Assert.Equal(Domain.Assessments.AssignmentStatus.Pending, assignRow.Status);
        Assert.True(assignRow.DueAt < DateTimeOffset.UtcNow.AddDays(6));

        var (_, startBody) = await StartSuccessAsync(cand.Session, assignId);
        var versionParsed = new VersionFixture(qId, vId, pub.Headers.ETag!.Tag, ParseQuestions(vEl));

        // Candidate sends wrong answers + forged objectiveScore=9999 + organizationId=fakeOrgId -> score MUST be 0 (not 9999) and org MUST be job.OrgId!
        var wrongAnswers = new object[]
        {
            new { questionId = versionParsed.Questions[0].Id, selectedOptionIds = new[] { versionParsed.Questions[0].Options.First(o => !o.IsCorrect).Id } },
            new { questionId = versionParsed.Questions[1].Id, selectedOptionIds = new[] { versionParsed.Questions[1].Options.First(o => !o.IsCorrect).Id } },
            new { questionId = versionParsed.Questions[3].Id, text = "My answer" }
        };
        using var sub = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", cand.Session, new
        {
            organizationId = fakeOrgId,
            objectiveScore = 9999,
            objectiveMax = 9999,
            status = "Hired",
            answers = wrongAnswers
        });
        Assert.Equal(HttpStatusCode.OK, sub.StatusCode);
        var resultRow = await InDbAsync(db => db.AssessmentResults.IgnoreQueryFilters().SingleAsync(r => r.AssignmentId == assignId));
        Assert.Equal(job.OrgId, resultRow.OrganizationId);
        Assert.Equal(0, resultRow.ObjectiveScore);
        Assert.Equal(30, resultRow.ObjectiveMax);
    }

    [Fact]
    public async Task RBAC_blocks_Recruiter_from_publish_retire_and_archive_with_uniform_404()
    {
        var job = await CreateJobAsync();
        var recruiter = await CreateRecruiterAsync(job.Admin, job.OrgId);

        // Recruiter CAN create a draft, edit it, and discard it.
        var draft = await CreateQuestionnaireAsync(recruiter, job.OrgId, title: "Recruiter Draft", publish: false);

        // Recruiter CANNOT publish or archive -> 404 uniform!
        using (var recPub = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/publish",
            recruiter, null, ifMatch: draft.ETag, orgHeader: job.OrgId))
            AssertProblemJson(recPub, HttpStatusCode.NotFound);

        using (var recArch = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/archive",
            recruiter, null, orgHeader: job.OrgId))
            AssertProblemJson(recArch, HttpStatusCode.NotFound);

        // Admin publishes -> Recruiter CANNOT retire -> 404 uniform!
        using var adminPub = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/publish",
            job.Admin, null, ifMatch: draft.ETag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, adminPub.StatusCode);
        var pubTag = adminPub.Headers.ETag!.Tag;

        using (var recRetire = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/retire",
            recruiter, null, ifMatch: pubTag, orgHeader: job.OrgId))
            AssertProblemJson(recRetire, HttpStatusCode.NotFound);

        // Admin CAN retire and archive!
        using (var adminRetire = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/retire",
            job.Admin, null, ifMatch: pubTag, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.OK, adminRetire.StatusCode);

        using (var adminArch = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/archive",
            job.Admin, null, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.OK, adminArch.StatusCode);
    }

    [Fact]
    public async Task Member_with_own_assignment_gets_404_on_version_answer_key_clone_and_own_assignment_routes()
    {
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Secret Key Test", publish: true);
        var vOther = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Unassigned Test", publish: true);

        var candU = await CreateCandidateReadyAsync("Member Candidate");
        var (appU, _) = await ApplyAndMoveToAssessmentAsync(candU.Session, job);
        var (assignU, assignUTag) = await AssignSuccessAsync(job, appU, v1.VersionId);

        // Candidate U is now added as Recruiter (and even Admin) in the organization.
        await AddMemberAsync(job.Admin, job.OrgId, candU.Session.Email, "OrganizationAdmin");
        var uAdmin = await LoginAsync(candU.Session.Email) with { UserId = candU.Session.UserId, Email = candU.Session.Email };

        // 1. Reading v1 (with answer key & points) -> 404!
        using (var getKey = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/questionnaires/{v1.QuestionnaireId}/versions/{v1.VersionId}", uAdmin, orgHeader: job.OrgId))
            AssertProblemJson(getKey, HttpStatusCode.NotFound);

        // 2. Cloning v1 into a new draft (explicit or default latest) -> 404!
        using (var cloneExplicit = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{v1.QuestionnaireId}/versions", uAdmin,
            new { copyFromVersionId = v1.VersionId }, orgHeader: job.OrgId))
            AssertProblemJson(cloneExplicit, HttpStatusCode.NotFound);
        using (var cloneDefault = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{v1.QuestionnaireId}/versions", uAdmin,
            new { }, orgHeader: job.OrgId))
            AssertProblemJson(cloneDefault, HttpStatusCode.NotFound);

        // 3. Recruiter assignment routes on OWN application -> 404!
        var ownPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appU}/assessments";
        using (var listOwn = await SendAsync(HttpMethod.Get, ownPath, uAdmin, orgHeader: job.OrgId))
            AssertProblemJson(listOwn, HttpStatusCode.NotFound);
        using (var getOwn = await SendAsync(HttpMethod.Get, $"{ownPath}/{assignU}", uAdmin, orgHeader: job.OrgId))
            AssertProblemJson(getOwn, HttpStatusCode.NotFound);
        using (var assignOwn = await SendAsync(HttpMethod.Post, ownPath, uAdmin, new { versionId = vOther.VersionId, dueInDays = 5 }, orgHeader: job.OrgId))
            AssertProblemJson(assignOwn, HttpStatusCode.NotFound);
        using (var cancelOwn = await SendAsync(HttpMethod.Post, $"{ownPath}/{assignU}/cancel", uAdmin, null, assignUTag, job.OrgId))
            AssertProblemJson(cancelOwn, HttpStatusCode.NotFound);

        // 4. Positive control: version vOther NOT assigned to U IS readable (200).
        using (var getOther = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/questionnaires/{vOther.QuestionnaireId}/versions/{vOther.VersionId}", uAdmin, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.OK, getOther.StatusCode);
    }

    [Fact]
    [Trait("finding", "M6-ADV-001")]
    public async Task Member_taking_a_version_must_not_read_prompts_answers_or_score_of_that_same_version_via_a_peer_assignment()
    {
        // Binding I2 (M6_SPEC.md:47,53 + M6_DESIGN_REVIEW.md:143):
        // "Em toda rota de recrutador que devolve IsCorrect/Points/enunciado de uma versão atribuída:
        //  se o ator possui qualquer candidatura com atribuição daquela versão, responder 404 uniforme."
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Shared Version Quiz",
            questions: DefaultQuestions("SECRET_PROMPT_CANARY"), publish: true);

        // Peer completes and submits v1; U receives v1 (still Pending — U hasn't even started the timer!).
        var peer = await CreateCandidateReadyAsync("Peer Candidate");
        var (peerApp, _) = await ApplyAndMoveToAssessmentAsync(peer.Session, job);
        var (peerAssign, _) = await AssignSuccessAsync(job, peerApp, v1.VersionId);
        await StartSuccessAsync(peer.Session, peerAssign);
        using (var peerSub = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{peerAssign}/submit",
            peer.Session, new { answers = BuildCorrectAnswers(v1) }))
            Assert.Equal(HttpStatusCode.OK, peerSub.StatusCode);

        var candU = await CreateCandidateReadyAsync("Candidate U");
        var (appU, _) = await ApplyAndMoveToAssessmentAsync(candU.Session, job);
        await AssignSuccessAsync(job, appU, v1.VersionId);

        // U is added as OrganizationAdmin -> U calls GET .../applications/{peerApp}/assessments/{peerAssign}!
        await AddMemberAsync(job.Admin, job.OrgId, candU.Session.Email, "OrganizationAdmin");
        var uAdmin = await LoginAsync(candU.Session.Email) with { UserId = candU.Session.UserId, Email = candU.Session.Email };

        using var leak = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{peerApp}/assessments/{peerAssign}",
            uAdmin, orgHeader: job.OrgId);
        var body = await leak.Content.ReadAsStringAsync();
        Assert.True(leak.StatusCode == HttpStatusCode.NotFound,
            $"Member taking v1 read peer's submitted v1 prompts/answers/score with {(int)leak.StatusCode}: {body}");
        Assert.DoesNotContain("SECRET_PROMPT_CANARY", body);
    }

    [Fact]
    public async Task Published_version_is_immutable_in_API_and_DbContext_and_assignment_uniqueness_and_limits_are_enforced()
    {
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Immutable Quiz", publish: true);
        var qPath = $"/api/organizations/{job.OrgId}/questionnaires/{v1.QuestionnaireId}";

        // 1. Published version cannot be replaced or discarded via API (409 version_not_draft).
        using (var putPub = await SendAsync(HttpMethod.Put, $"{qPath}/versions/{v1.VersionId}", job.Admin,
            new { title = "Mutated", timeLimitMinutes = 20, questions = DefaultQuestions() }, v1.ETag, job.OrgId))
            await AssertProblemCodeAsync(putPub, HttpStatusCode.Conflict, "version_not_draft");

        using (var delPub = await SendAsync(HttpMethod.Delete, $"{qPath}/versions/{v1.VersionId}", job.Admin, null, v1.ETag, job.OrgId))
            await AssertProblemCodeAsync(delPub, HttpStatusCode.Conflict, "version_not_draft");

        // 2. Published version, Question, QuestionOption are immutable in ApplicationDbContext!
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var q = await db.Questions.IgnoreQueryFilters().FirstAsync(x => x.VersionId == v1.VersionId);
            db.Questions.Remove(q);
            await db.SaveChangesAsync();
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var o = await db.QuestionOptions.IgnoreQueryFilters().FirstAsync(x => x.VersionId == v1.VersionId);
            db.Entry(o).State = EntityState.Modified;
            await db.SaveChangesAsync();
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var ver = await db.QuestionnaireVersions.IgnoreQueryFilters().SingleAsync(x => x.Id == v1.VersionId);
            db.QuestionnaireVersions.Remove(ver);
            await db.SaveChangesAsync();
        }));

        // 3. Only ONE Draft at a time (409 draft_exists); discard draft works (204).
        Guid v2Id;
        string v2Tag;
        using (var d1 = await SendAsync(HttpMethod.Post, $"{qPath}/versions", job.Admin, new { }, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.Created, d1.StatusCode);
            v2Id = JsonDocument.Parse(await d1.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            v2Tag = d1.Headers.ETag!.Tag;
        }
        using (var d2 = await SendAsync(HttpMethod.Post, $"{qPath}/versions", job.Admin, new { }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(d2, HttpStatusCode.Conflict, "draft_exists");
        using (var disc = await SendAsync(HttpMethod.Delete, $"{qPath}/versions/{v2Id}", job.Admin, null, v2Tag, job.OrgId))
            Assert.Equal(HttpStatusCode.NoContent, disc.StatusCode);

        // 4. Duplicate title (case-insensitive) -> 409 conflict.
        using (var dupTitle = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin,
            new { title = "  IMMUTABLE QUIZ  ", questions = DefaultQuestions() }, orgHeader: job.OrgId))
            AssertProblemJson(dupTitle, HttpStatusCode.Conflict);

        // 5. Assignment uniqueness, reassignment rule (only if Cancelled/Expired WITHOUT StartedAt), and max 5 per application!
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var assignPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments";

        // Assign v1 -> duplicate active -> 409 already_assigned.
        var (a1Id, a1Tag) = await AssignSuccessAsync(job, appId, v1.VersionId);
        using (var dupAssign = await SendAsync(HttpMethod.Post, assignPath, job.Admin, new { versionId = v1.VersionId, dueInDays = 5 }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(dupAssign, HttpStatusCode.Conflict, "already_assigned");

        // Cancel a1 BEFORE start -> reassigning v1 IS allowed!
        using (var cancel1 = await SendAsync(HttpMethod.Post, $"{assignPath}/{a1Id}/cancel", job.Admin, null, a1Tag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, cancel1.StatusCode);
        var (a2Id, _) = await AssignSuccessAsync(job, appId, v1.VersionId);

        // Start a2, then cancel a2 -> reassigning SAME v1 MUST be rejected with 409 reassign_not_allowed!
        var (a2StartedTag, _) = await StartSuccessAsync(cand.Session, a2Id);
        using (var cancel2 = await SendAsync(HttpMethod.Post, $"{assignPath}/{a2Id}/cancel", job.Admin, null, a2StartedTag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, cancel2.StatusCode);
        using (var reassignStarted = await SendAsync(HttpMethod.Post, assignPath, job.Admin, new { versionId = v1.VersionId, dueInDays = 5 }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(reassignStarted, HttpStatusCode.Conflict, "reassign_not_allowed");

        // Max 5 assignments per application (we already have 2: a1 and a2; create 3 more versions -> 5 total; 6th -> 409 limit_reached!).
        for (var i = 0; i < 3; i++)
        {
            var vx = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"Cap Quiz {i}", publish: true);
            await AssignSuccessAsync(job, appId, vx.VersionId);
        }
        var vSixth = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Cap Quiz 6th", publish: true);
        using (var sixth = await SendAsync(HttpMethod.Post, assignPath, job.Admin, new { versionId = vSixth.VersionId, dueInDays = 5 }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(sixth, HttpStatusCode.Conflict, "limit_reached");

        // 6. Retire vSixth -> assigning retired version returns 409 version_not_published!
        using (var retire = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/questionnaires/{vSixth.QuestionnaireId}/versions/{vSixth.VersionId}/retire",
            job.Admin, null, vSixth.ETag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, retire.StatusCode);

        var cand2 = await CreateCandidateReadyAsync("Cand Retired");
        var (app2, _) = await ApplyAndMoveToAssessmentAsync(cand2.Session, job);
        using (var assignRetired = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{app2}/assessments",
            job.Admin, new { versionId = vSixth.VersionId, dueInDays = 5 }, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(assignRetired, HttpStatusCode.Conflict, "version_not_published");
    }

    [Fact]
    public void IgnoreQueryFilters_allowlist_in_src_contains_only_the_four_approved_query_classes()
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

        Assert.Equal(
            ["CandidateApplicationQueries.cs", "CandidateAssessmentQueries.cs", "CandidateInterviewQueries.cs", "DeletionMaintenanceQueries.cs", "InvitationAcceptQueries.cs", "MembershipQueries.cs", "PublicJobQueries.cs", "RetentionMaintenanceQueries.cs"],
            matches);
    }
}
