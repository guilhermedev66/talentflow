using System.Net;
using System.Text.Json;

namespace TalentFlow.IntegrationTests.Adversarial.M5;

[Collection(AdversarialCollection.Name)]
public sealed class PipelineContractsAndRateLimitTests(PostgresFixture postgres) : PipelineAdversarialTestBase(postgres)
{
    // ===================== Contract & validation checks vs API_CONTRACTS.md =====================

    [Fact]
    public async Task Validation_rejects_bad_criteria_scores_control_and_bidi_chars_without_echoing_input()
    {
        var job = await CreateJobAsync(publish: false);
        var stagesPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";

        // Control and bidi chars in stage name -> 400 without echo.
        var secretBidi = "Stage\u202ECANARY_BIDI_STAGE";
        using (var badStage = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = secretBidi, kind = "Custom", visibleToCandidate = true, position = 2 }, job.JobETag, job.OrgId))
        {
            AssertProblemJson(badStage, HttpStatusCode.BadRequest);
            var raw = await badStage.Content.ReadAsStringAsync();
            Assert.DoesNotContain("CANARY_BIDI_STAGE", raw);
        }

        await TransitionJobAsync(job, "publish", job.JobETag);
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);
        var stageId = job.Stages["Application"].Id;

        // 11 criteria (> 10) -> 400.
        var eleven = Enumerable.Range(1, 11).Select(i => new { criterion = $"Crit {i}", score = 3 }).ToArray();
        using (var tooMany = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
            new { stageId, recommendation = "Yes", criteriaScores = eleven }, orgHeader: job.OrgId))
            AssertProblemJson(tooMany, HttpStatusCode.BadRequest);

        // Score out of range (0 and 6) -> 400.
        foreach (var badScore in new[] { 0, 6, -1 })
        {
            using var res = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
                new { stageId, recommendation = "Yes", criteriaScores = new[] { new { criterion = "Design", score = badScore } } }, orgHeader: job.OrgId);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
        }

        // Duplicate criterion (case-insensitive) -> 400.
        using (var dupCrit = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin, new
        {
            stageId,
            recommendation = "Yes",
            criteriaScores = new[] { new { criterion = "System Design", score = 4 }, new { criterion = "system design", score = 5 } }
        }, orgHeader: job.OrgId))
            AssertProblemJson(dupCrit, HttpStatusCode.BadRequest);

        // Control/bidi characters in Comment, Note, Move.Note -> 400 without echo.
        using (var badComment = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
            new { stageId, recommendation = "Yes", comment = "Bad\u0000CANARY_ZERO_COMMENT" }, orgHeader: job.OrgId))
        {
            AssertProblemJson(badComment, HttpStatusCode.BadRequest);
            Assert.DoesNotContain("CANARY_ZERO_COMMENT", await badComment.Content.ReadAsStringAsync());
        }
        using (var badNote = await SendAsync(HttpMethod.Post, $"{basePath}/notes", job.Admin,
            new { text = "Bad\u202ECANARY_BIDI_NOTE", visibility = "Team" }, orgHeader: job.OrgId))
        {
            AssertProblemJson(badNote, HttpStatusCode.BadRequest);
            Assert.DoesNotContain("CANARY_BIDI_NOTE", await badNote.Content.ReadAsStringAsync());
        }
        using (var badMoveNote = await SendAsync(HttpMethod.Post, $"{basePath}/move", job.Admin,
            new { targetStageId = job.Stages["Resume Screening"].Id, note = "Bad\u202ECANARY_MOVE_BIDI" }, appTag, job.OrgId))
        {
            AssertProblemJson(badMoveNote, HttpStatusCode.BadRequest);
            Assert.DoesNotContain("CANARY_MOVE_BIDI", await badMoveNote.Content.ReadAsStringAsync());
        }

        // Kanban paging limits: page=0, pageSize=0, pageSize=51, page*pageSize > 1000, from > to, status=1 -> 400.
        var pipeBase = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline";
        foreach (var q in new[]
        {
            "?page=0", "?pageSize=0", "?pageSize=51", "?page=21&pageSize=50",
            "?from=2030-01-02T00:00:00Z&to=2030-01-01T00:00:00Z", "?status=Invalid", "?status=1"
        })
        {
            using var res = await SendAsync(HttpMethod.Get, pipeBase + q, job.Admin, orgHeader: job.OrgId);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Application_actions_enforce_404_before_428_412_before_409()
    {
        var job = await CreateJobAsync(publish: true);
        var rec = await CreateRecruiterAsync(job.Admin, job.OrgId);
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);

        // Unknown appId without If-Match -> 404 (not 428!).
        using (var missingApp = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, Guid.NewGuid())}/move",
            job.Admin, new { targetStageId = job.Stages["Resume Screening"].Id }, ifMatch: null, orgHeader: job.OrgId))
            AssertProblemJson(missingApp, HttpStatusCode.NotFound);

        // Recruiter calling hire without If-Match -> 404 (not 428!).
        using (var recHire = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, appId)}/hire",
            rec, null, ifMatch: null, orgHeader: job.OrgId))
            AssertProblemJson(recHire, HttpStatusCode.NotFound);

        // Existing appId without If-Match -> 428; malformed or stale If-Match -> 412 (even when transition would be 409).
        using (var noTag = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, appId)}/hire",
            job.Admin, null, ifMatch: null, orgHeader: job.OrgId))
            AssertProblemJson(noTag, (HttpStatusCode)428);
        using (var wildcard = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, appId)}/hire",
            job.Admin, null, ifMatch: "*", orgHeader: job.OrgId))
            AssertProblemJson(wildcard, HttpStatusCode.PreconditionFailed);
        using (var stale = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, appId)}/hire",
            job.Admin, null, ifMatch: "\"1\"", orgHeader: job.OrgId))
            AssertProblemJson(stale, HttpStatusCode.PreconditionFailed);
        using (var validTagWrongState = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, appId)}/hire",
            job.Admin, null, ifMatch: appTag, orgHeader: job.OrgId))
            await AssertProblemCodeAsync(validTagWrongState, HttpStatusCode.Conflict, "invalid_transition");
    }

    [Fact]
    [Trait("finding", "M5-ADV-002")]
    public async Task Signed_positive_numeric_enum_strings_must_be_rejected_with_400_across_M5_endpoints()
    {
        // Binding O4 (M5_SPEC.md:53,62 + M5_DESIGN_REVIEW.md:358-359):
        // Reject numeric enum strings INCLUDING "+1" across Kind, Recommendation, Visibility, ReasonCode, Status.
        var job = await CreateJobAsync(publish: false);
        var stagesPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";
        var violations = new List<string>();
        var jobTag = job.JobETag;

        // 1. Stage Kind = "+7" (Custom)
        using (var res = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "PlusKind", kind = "+7", visibleToCandidate = true, position = 2 }, jobTag, job.OrgId))
        {
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"POST /stages kind='+7' -> {(int)res.StatusCode}");
            if (res.Headers.ETag is not null) jobTag = res.Headers.ETag.Tag;
        }

        await TransitionJobAsync(job, "publish", jobTag);
        var cand = await CreateCandidateReadyAsync();
        var (appId, appTag) = await ApplySuccessAsync(cand.Session, job.JobId);
        var basePath = AppPath(job.OrgId, job.JobId, appId);

        // 2. Pipeline Kanban status = "+1" (Active)
        using (var res = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline?status=%2B1", job.Admin, orgHeader: job.OrgId))
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"GET /pipeline?status=+1 -> {(int)res.StatusCode}");

        // 3. Candidate applications status = "+1" (Active)
        using (var res = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications?status=%2B1", cand.Session))
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"GET /candidates/me/applications?status=+1 -> {(int)res.StatusCode}");

        // 4. Evaluation recommendation = "+4" (StrongYes)
        using (var res = await SendAsync(HttpMethod.Post, $"{basePath}/evaluations", job.Admin,
            new { stageId = job.Stages["Application"].Id, recommendation = "+4" }, orgHeader: job.OrgId))
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"POST /evaluations recommendation='+4' -> {(int)res.StatusCode}");

        // 5. Note visibility = "+2" (Team)
        using (var res = await SendAsync(HttpMethod.Post, $"{basePath}/notes", job.Admin,
            new { text = "Plus visibility", visibility = "+2" }, orgHeader: job.OrgId))
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"POST /notes visibility='+2' -> {(int)res.StatusCode}");

        // 6. Reject reasonCode = "+1" (RequirementsNotMet)
        using (var res = await SendAsync(HttpMethod.Post, $"{basePath}/reject", job.Admin,
            new { reasonCode = "+1" }, appTag, job.OrgId))
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"POST /reject reasonCode='+1' -> {(int)res.StatusCode}");

        Assert.True(violations.Count == 0, "Signed numeric enums accepted:\n- " + string.Join("\n- ", violations));
    }

    [Fact]
    [Trait("finding", "M5-ADV-004")]
    public async Task Stage_mutations_should_check_job_hierarchy_404_before_IfMatch_428_412()
    {
        // API_CONTRACTS.md:233,235 & JobStageService.cs:18: "404 -> 428/412 -> state".
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var otherJob = await CreateJobAsync(publish: false); // belongs to ANOTHER org!

        // Unknown jobId or foreign org's jobId without If-Match -> MUST be 404, not 428!
        using var unknownNoTag = await SendAsync(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{Guid.NewGuid()}/stages",
            admin, new { name = "X", kind = "Custom", visibleToCandidate = true, position = 2 }, ifMatch: null, orgHeader: org.Id);
        AssertProblemJson(unknownNoTag, HttpStatusCode.NotFound);

        using var foreignNoTag = await SendAsync(HttpMethod.Delete,
            $"/api/organizations/{org.Id}/jobs/{otherJob.JobId}/stages/{otherJob.Stages["Assessment"].Id}",
            admin, null, ifMatch: null, orgHeader: org.Id);
        AssertProblemJson(foreignNoTag, HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("finding", "M5-ADV-006")]
    public async Task Stage_POST_and_PUT_response_body_should_match_API_CONTRACTS_single_stage_object()
    {
        // API_CONTRACTS.md:259-260:
        // POST .../stages -> "201 stage" (single object); PUT .../stages/{stageId} -> "200 stage" (single object);
        // GET .../stages and PUT .../stages/order -> "200 ordered list" (array).
        var job = await CreateJobAsync(publish: false);
        var stagesPath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";

        using var created = await SendAsync(HttpMethod.Post, stagesPath, job.Admin,
            new { name = "Pair Programming", kind = "Custom", visibleToCandidate = true, position = 4 }, job.JobETag, job.OrgId);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Object, createdDoc.RootElement.ValueKind);
        Assert.Equal("Pair Programming", createdDoc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    [Trait("finding", "M5-ADV-007")]
    public async Task Kanban_pipeline_should_expose_contracted_Core_card_fields_and_reject_score_sorting_with_400()
    {
        // API_CONTRACTS.md:268 + binding I5 (M5_DESIGN_REVIEW.md:216-222):
        // Cards carry: applicationId, status, appliedAt, stageEnteredAt, fullName, headline, city, state, country.
        // Ordering allowlist: appliedAt, stageEnteredAt; ?sort=score / ?sort=strongYes / ?minScore=4 MUST return 400.
        var job = await CreateJobAsync(publish: true);
        var cand = await CreateCandidateReadyAsync(headline: "Principal Architect", city: "Curitiba", state: "PR", country: "Brazil");
        await ApplySuccessAsync(cand.Session, job.JobId);
        var pipePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline";

        var violations = new List<string>();
        using (var ok = await SendAsync(HttpMethod.Get, pipePath, job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
            var card = doc.RootElement.GetProperty("stages")[0].GetProperty("cards")[0];
            if (!card.TryGetProperty("headline", out var hl) || hl.GetString() != "Principal Architect")
                violations.Add($"Card missing contracted Core field 'headline': {card}");
            if (!card.TryGetProperty("state", out var st) || st.GetString() != "PR")
                violations.Add($"Card missing contracted Core field 'state': {card}");
            if (!card.TryGetProperty("country", out var ct) || ct.GetString() != "Brazil")
                violations.Add($"Card missing contracted Core field 'country': {card}");
        }

        foreach (var forbiddenQuery in new[] { "?sort=score", "?sort=strongYes", "?minScore=4" })
        {
            using var res = await SendAsync(HttpMethod.Get, pipePath + forbiddenQuery, job.Admin, orgHeader: job.OrgId);
            if (res.StatusCode != HttpStatusCode.BadRequest)
                violations.Add($"GET /pipeline{forbiddenQuery} returned {(int)res.StatusCode} instead of 400");
        }

        Assert.True(violations.Count == 0, "Kanban contract violations:\n- " + string.Join("\n- ", violations));
    }

    // ===================== M5 Rate Limits (all 4 policies + IP ceiling + path bypass) =====================

    [Fact]
    public async Task Rate_limit_pipeline_stage_config_enforces_30_per_user_without_path_bypass()
    {
        var job = await CreateJobAsync(publish: true);
        var basePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";
        string[] variants =
        [
            basePath,
            $"{basePath}/",
            basePath.ToUpperInvariant(),
            $"/api/Organizations/{job.OrgId}/Jobs/{job.JobId}/Stages/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 35; i++)
        {
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], job.Admin,
                new { name = $"RL {i}", kind = "Custom", visibleToCandidate = true, position = 2 }, job.JobETag, job.OrgId);
            if (res.StatusCode == HttpStatusCode.Conflict) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(30, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Post, $"{basePath};x=1", job.Admin, new { name = "X", kind = "Custom", visibleToCandidate = true, position = 2 }, job.JobETag, job.OrgId))
            Assert.True(semi.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"Unexpected {(int)semi.StatusCode}");
        using (var enc = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}%2Fstages", job.Admin, new { name = "X", kind = "Custom", visibleToCandidate = true, position = 2 }, job.JobETag, job.OrgId))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"Unexpected {(int)enc.StatusCode}");
    }

    [Fact]
    public async Task Rate_limit_pipeline_stage_config_enforces_chained_90_per_ip_ceiling()
    {
        var job = await CreateJobAsync(publish: true);
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var basePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";

        // 4 users x 25 requests = 100 (each < 30/user) -> strictly 90 admitted, 10x429.
        var admitted = 0;
        var limited = 0;
        for (var u = 0; u < users.Length; u++)
        {
            for (var i = 0; i < 25; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, basePath, users[u],
                    new { name = "X", kind = "Custom", visibleToCandidate = true, position = 2 }, job.JobETag, job.OrgId);
                if (res.StatusCode == HttpStatusCode.Conflict) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(90, admitted);
        Assert.Equal(10, limited);
    }

    [Fact]
    public async Task Rate_limit_pipeline_move_enforces_120_per_user_without_path_bypass()
    {
        var job = await CreateJobAsync(publish: true);
        var missingApp = Guid.NewGuid();
        var basePath = $"{AppPath(job.OrgId, job.JobId, missingApp)}/move";
        string[] variants =
        [
            basePath,
            $"{basePath}/",
            basePath.ToUpperInvariant(),
            $"/api/Organizations/{job.OrgId}/Jobs/{job.JobId}/Applications/{missingApp}/Move/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 125; i++)
        {
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], job.Admin,
                new { targetStageId = job.Stages["Resume Screening"].Id }, "\"1\"", job.OrgId);
            if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(120, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Post, $"{basePath};x=1", job.Admin, new { targetStageId = job.Stages["Resume Screening"].Id }, "\"1\"", job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, missingApp)}%2Fmove", job.Admin, new { targetStageId = job.Stages["Resume Screening"].Id }, "\"1\"", job.OrgId))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Rate_limit_pipeline_move_enforces_chained_360_per_ip_ceiling()
    {
        var job = await CreateJobAsync(publish: true);
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var basePath = $"{AppPath(job.OrgId, job.JobId, Guid.NewGuid())}/move";

        // 4 users x 100 requests = 400 (each < 120/user) -> strictly 360 admitted, 40x429.
        var admitted = 0;
        var limited = 0;
        for (var u = 0; u < users.Length; u++)
        {
            for (var i = 0; i < 100; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, basePath, users[u],
                    new { targetStageId = job.Stages["Resume Screening"].Id }, "\"1\"", job.OrgId);
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(360, admitted);
        Assert.Equal(40, limited);
    }

    [Fact]
    public async Task Rate_limit_pipeline_feedback_enforces_60_per_user_without_path_bypass()
    {
        var job = await CreateJobAsync(publish: true);
        var missingApp = Guid.NewGuid();
        var evalPath = $"{AppPath(job.OrgId, job.JobId, missingApp)}/evaluations";
        var notePath = $"{AppPath(job.OrgId, job.JobId, missingApp)}/notes";
        string[] variants =
        [
            evalPath,
            $"{evalPath}/",
            notePath.ToUpperInvariant(),
            $"{notePath}/"
        ];

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 65; i++)
        {
            var isEval = i % 4 < 2;
            object body = isEval
                ? new { stageId = job.Stages["Application"].Id, recommendation = "Yes" }
                : new { text = "hello", visibility = "Team" };
            using var res = await SendAsync(HttpMethod.Post, variants[i % variants.Length], job.Admin, body, orgHeader: job.OrgId);
            if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(60, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Post, $"{notePath};x=1", job.Admin, new { text = "x", visibility = "Team" }, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Post, $"{AppPath(job.OrgId, job.JobId, missingApp)}%2Fnotes", job.Admin, new { text = "x", visibility = "Team" }, orgHeader: job.OrgId))
            Assert.True(enc.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Rate_limit_pipeline_feedback_enforces_chained_180_per_ip_ceiling()
    {
        var job = await CreateJobAsync(publish: true);
        var users = new[]
        {
            job.Admin,
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var notePath = $"{AppPath(job.OrgId, job.JobId, Guid.NewGuid())}/notes";

        // 4 users x 50 requests = 200 (each < 60/user) -> strictly 180 admitted, 20x429.
        var admitted = 0;
        var limited = 0;
        for (var u = 0; u < users.Length; u++)
        {
            for (var i = 0; i < 50; i++)
            {
                using var res = await SendAsync(HttpMethod.Post, notePath, users[u], new { text = "x", visibility = "Team" }, orgHeader: job.OrgId);
                if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(180, admitted);
        Assert.Equal(20, limited);
    }

    [Fact]
    public async Task Rate_limit_pipeline_read_enforces_120_per_user_without_path_bypass()
    {
        var job = await CreateJobAsync(publish: true);
        var pipePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline";
        var stagePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/stages";
        string[] variants =
        [
            pipePath,
            $"{pipePath}/",
            stagePath.ToUpperInvariant(),
            $"{stagePath}/"
        ];

        // CreateJobAsync already consumed 1 pipeline-read call for GetStagesAsync on job.Admin, so use a fresh Recruiter!
        var rec = await CreateRecruiterAsync(job.Admin, job.OrgId);

        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 125; i++)
        {
            using var res = await SendAsync(HttpMethod.Get, variants[i % variants.Length], rec, orgHeader: job.OrgId);
            if (res.StatusCode == HttpStatusCode.OK) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                Assert.True(res.Headers.Contains("Retry-After"));
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.Equal(120, admitted);
        Assert.Equal(5, limited);

        using (var semi = await SendAsync(HttpMethod.Get, $"{pipePath};x=1", rec, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using (var enc = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}%2Fpipeline", rec, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.NotFound, enc.StatusCode);
    }

    [Fact]
    public async Task Rate_limit_pipeline_read_enforces_chained_360_per_ip_ceiling()
    {
        var job = await CreateJobAsync(publish: true);
        var users = new[]
        {
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId),
            await CreateRecruiterAsync(job.Admin, job.OrgId)
        };
        var pipePath = $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pipeline";

        // 1 pipeline-read was already consumed by CreateJobAsync's GetStagesAsync on this IP,
        // so 4 users x 100 requests = 400 -> 359 admitted + 41 limited (total 360 on this IP).
        var admitted = 0;
        var limited = 0;
        for (var u = 0; u < users.Length; u++)
        {
            for (var i = 0; i < 100; i++)
            {
                using var res = await SendAsync(HttpMethod.Get, pipePath, users[u], orgHeader: job.OrgId);
                if (res.StatusCode == HttpStatusCode.OK) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests) { AssertProblemJson(res, HttpStatusCode.TooManyRequests); limited++; }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(359, admitted);
        Assert.Equal(41, limited);
    }
}
