using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Api.Controllers;
using TalentFlow.Domain.Assessments;

namespace TalentFlow.IntegrationTests.Adversarial.M6;

[Collection(AdversarialCollection.Name)]
public sealed class AssessmentClockTimerIdempotencyAndValidationTests(PostgresFixture postgres) : AssessmentAdversarialTestBase(postgres)
{
    protected override bool UseFakeClock => true;

    private async Task<Session> RefreshLoginAsync(Session s)
    {
        using var res = await SendAsync(HttpMethod.Post, "/api/auth/refresh", null, new { refreshToken = s.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var refreshed = await ReadSessionAsync(res);
        return refreshed with { UserId = s.UserId, Email = s.Email };
    }

    [Fact]
    public async Task Server_timer_DueAt_ExpiresAt_and_30s_tolerance_only_for_TimeLimit_are_strictly_enforced()
    {
        var job = await CreateJobAsync();
        var vTimed = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Timed 30m Quiz", timeLimitMinutes: 30, publish: true);
        var vLongLimit = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Long 240m Quiz", timeLimitMinutes: 240, publish: true);

        // 1. Case A: TimeLimit (30m) ends BEFORE DueAt (2 days) -> +29s tolerated (200), +31s expired (409 assessment_expired).
        var c1 = await CreateCandidateReadyAsync("Timer Ok");
        var (app1, _) = await ApplyAndMoveToAssessmentAsync(c1.Session, job);
        var (a1, a1Tag) = await AssignSuccessAsync(job, app1, vTimed.VersionId, dueInDays: 2);

        // Submit/PUT BEFORE start -> 409 assessment_not_started!
        using (var subPre = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a1}/submit", c1.Session, new { answers = BuildCorrectAnswers(vTimed) }))
            await AssertProblemCodeAsync(subPre, HttpStatusCode.Conflict, "assessment_not_started");
        using (var putPre = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{a1}/answers", c1.Session, new { answers = BuildCorrectAnswers(vTimed) }, ifMatch: a1Tag))
            await AssertProblemCodeAsync(putPre, HttpStatusCode.Conflict, "assessment_not_started");

        // Start without accepting notice -> 400!
        using (var noNotice = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a1}/start", c1.Session, new { acceptNotice = false }))
            AssertProblemJson(noNotice, HttpStatusCode.BadRequest);

        // Start accepted -> check startedAt & expiresAt; repeat start after +5m MUST NOT move startedAt/expiresAt!
        var (_, startBody1) = await StartSuccessAsync(c1.Session, a1);
        using var startDoc1 = JsonDocument.Parse(startBody1);
        var startedAt1 = startDoc1.RootElement.GetProperty("assessment").GetProperty("startedAt").GetDateTimeOffset();
        var expiresAt1 = startDoc1.RootElement.GetProperty("assessment").GetProperty("expiresAt").GetDateTimeOffset();
        Assert.Equal(startedAt1.AddMinutes(30), expiresAt1);

        FakeClock!.Advance(TimeSpan.FromMinutes(5));
        var (_, startBodyRepeat) = await StartSuccessAsync(c1.Session, a1);
        using var startDocRepeat = JsonDocument.Parse(startBodyRepeat);
        Assert.Equal(startedAt1, startDocRepeat.RootElement.GetProperty("assessment").GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(expiresAt1, startDocRepeat.RootElement.GetProperty("assessment").GetProperty("expiresAt").GetDateTimeOffset());

        // Advance to ExpiresAt + 29s (still inside 30s time-limit tolerance) -> submit succeeds (200)!
        FakeClock.Set(expiresAt1.AddSeconds(29));
        var c1Fresh = await RefreshLoginAsync(c1.Session);
        using (var sub29 = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a1}/submit", c1Fresh,
            new { answers = BuildCorrectAnswers(vTimed) }))
            Assert.Equal(HttpStatusCode.OK, sub29.StatusCode);

        // 2. Case B: ExpiresAt + 31s -> 409 assessment_expired, status persisted as Expired, draft answers deleted!
        job = job with { Admin = await RefreshLoginAsync(job.Admin) };
        var c2 = await CreateCandidateReadyAsync("Timer Late");
        var (app2, _) = await ApplyAndMoveToAssessmentAsync(c2.Session, job);
        var (a2, _) = await AssignSuccessAsync(job, app2, vTimed.VersionId, dueInDays: 2);
        var (a2Tag, a2Start) = await StartSuccessAsync(c2.Session, a2);
        var a2Expires = JsonDocument.Parse(a2Start).RootElement.GetProperty("assessment").GetProperty("expiresAt").GetDateTimeOffset();

        using (var saveDraft = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{a2}/answers", c2.Session,
            new { answers = BuildCorrectAnswers(vTimed, shortText: "EXPIRED_DRAFT") }, ifMatch: a2Tag))
        {
            Assert.Equal(HttpStatusCode.OK, saveDraft.StatusCode);
            a2Tag = saveDraft.Headers.ETag!.Tag;
        }
        FakeClock.Set(a2Expires.AddSeconds(31));
        var c2Fresh = await RefreshLoginAsync(c2.Session);
        using (var latePut = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{a2}/answers", c2Fresh,
            new { answers = BuildCorrectAnswers(vTimed) }, ifMatch: a2Tag))
            await AssertProblemCodeAsync(latePut, HttpStatusCode.Conflict, "assessment_expired");

        Assert.Equal(AssignmentStatus.Expired,
            await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a2).Select(x => x.Status).SingleAsync()));
        Assert.Equal(0, await InDbAsync(db => db.AssessmentAnswers.IgnoreQueryFilters().CountAsync(x => x.AssignmentId == a2)));

        // 3. Case C: DueAt ends BEFORE StartedAt + TimeLimit (240m) -> NO 30s tolerance on DueAt! DueAt + 1s -> 409 assessment_expired!
        job = job with { Admin = await RefreshLoginAsync(job.Admin) };
        var c3 = await CreateCandidateReadyAsync("DueAt Clamp");
        var (app3, _) = await ApplyAndMoveToAssessmentAsync(c3.Session, job);
        var (a3, _) = await AssignSuccessAsync(job, app3, vLongLimit.VersionId, dueInDays: 1);
        var dueAt3 = await InDbAsync(db => db.AssessmentAssignments.IgnoreQueryFilters().Where(x => x.Id == a3).Select(x => x.DueAt).SingleAsync());

        // Start 10 minutes before DueAt -> ExpiresAt == DueAt (not +240m!).
        FakeClock.Set(dueAt3.AddMinutes(-10));
        var c3Fresh = await RefreshLoginAsync(c3.Session);
        var (_, a3Start) = await StartSuccessAsync(c3Fresh, a3);
        var a3Expires = JsonDocument.Parse(a3Start).RootElement.GetProperty("assessment").GetProperty("expiresAt").GetDateTimeOffset();
        Assert.Equal(dueAt3, a3Expires);

        // Advance to DueAt + 1s -> MUST fail with 409 assessment_expired (zero tolerance on DueAt)!
        FakeClock.Set(dueAt3.AddSeconds(1));
        c3Fresh = await RefreshLoginAsync(c3Fresh);
        using (var lateDue = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a3}/submit", c3Fresh,
            new { answers = BuildCorrectAnswers(vLongLimit) }))
            await AssertProblemCodeAsync(lateDue, HttpStatusCode.Conflict, "assessment_expired");

        // 4. Case D: Start AFTER DueAt -> 409 assessment_expired!
        job = job with { Admin = await RefreshLoginAsync(job.Admin) };
        var c4 = await CreateCandidateReadyAsync("Start Past Due");
        var (app4, _) = await ApplyAndMoveToAssessmentAsync(c4.Session, job);
        var (a4, _) = await AssignSuccessAsync(job, app4, vTimed.VersionId, dueInDays: 1);
        FakeClock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromSeconds(2)));
        var c4Fresh = await RefreshLoginAsync(c4.Session);
        using (var startPastDue = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{a4}/start", c4Fresh, new { acceptNotice = true }))
            await AssertProblemCodeAsync(startPastDue, HttpStatusCode.Conflict, "assessment_expired");
    }

    [Fact]
    public async Task Single_submission_idempotency_replay_422_mismatch_and_24h_expiry_work_strictly()
    {
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Idempotent Quiz", publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var (assignId, _) = await AssignSuccessAsync(job, appId, v1.VersionId, dueInDays: 5);
        await StartSuccessAsync(cand.Session, assignId);

        var body1 = new { answers = BuildCorrectAnswers(v1, shortText: "Alpha", longText: "First body") };
        var body2 = new { answers = BuildCorrectAnswers(v1, shortText: "Beta", longText: "Different body") };

        // First submit with key -> 200.
        string firstRaw;
        using (var first = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", cand.Session, body1, idempotencyKey: "idem-key-1"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            firstRaw = await first.Content.ReadAsStringAsync();
        }

        // Exact replay within 24h -> 200 byte-identical body!
        FakeClock!.Advance(TimeSpan.FromHours(12));
        var candFresh = await RefreshLoginAsync(cand.Session);
        using (var replay = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", candFresh, body1, idempotencyKey: "idem-key-1"))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(firstRaw, await replay.Content.ReadAsStringAsync());
        }

        // Same key with DIFFERENT body -> 422 idempotency_key_reused!
        using (var mismatch = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", candFresh, body2, idempotencyKey: "idem-key-1"))
            await AssertProblemCodeAsync(mismatch, HttpStatusCode.UnprocessableEntity, "idempotency_key_reused");

        // Different key or no key -> 409 assessment_already_submitted!
        using (var diffKey = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", candFresh, body1, idempotencyKey: "idem-key-2"))
            await AssertProblemCodeAsync(diffKey, HttpStatusCode.Conflict, "assessment_already_submitted");
        using (var noKey = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", candFresh, body1))
            await AssertProblemCodeAsync(noKey, HttpStatusCode.Conflict, "assessment_already_submitted");

        // Same key AFTER 24h window -> 409 assessment_already_submitted!
        FakeClock.Advance(TimeSpan.FromHours(13));
        candFresh = await RefreshLoginAsync(candFresh);
        using (var expiredKey = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignId}/submit", candFresh, body1, idempotencyKey: "idem-key-1"))
            await AssertProblemCodeAsync(expiredKey, HttpStatusCode.Conflict, "assessment_already_submitted");

        // Submitting without body uses saved draft!
        job = job with { Admin = await RefreshLoginAsync(job.Admin) };
        var cand2 = await CreateCandidateReadyAsync("Draft Submitter");
        var (app2, _) = await ApplyAndMoveToAssessmentAsync(cand2.Session, job);
        var (assign2, _) = await AssignSuccessAsync(job, app2, v1.VersionId, dueInDays: 5);
        var (tag2, _) = await StartSuccessAsync(cand2.Session, assign2);
        using (var putDraft = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assign2}/answers", cand2.Session,
            new { answers = BuildCorrectAnswers(v1, shortText: "FROM_DRAFT") }, ifMatch: tag2))
            Assert.Equal(HttpStatusCode.OK, putDraft.StatusCode);
        using (var subDraft = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assign2}/submit", cand2.Session, null, idempotencyKey: "draft-sub-1"))
            Assert.Equal(HttpStatusCode.OK, subDraft.StatusCode);
    }

    [Fact]
    public async Task Candidate_answer_validation_and_publish_sensitive_terms_and_completeness_enforce_generic_400_without_echo()
    {
        var job = await CreateJobAsync();
        var v1 = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Valid Quiz", publish: true);
        var vOther = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Other Quiz", publish: true);
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplyAndMoveToAssessmentAsync(cand.Session, job);
        var (assignId, assignTag) = await AssignSuccessAsync(job, appId, v1.VersionId);

        // 1. Order 404 -> 428/412 -> 409 -> 400 on PUT /candidates/me/assessments/{id}/answers:
        using (var r404 = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{Guid.NewGuid()}/answers", cand.Session, new { answers = Array.Empty<object>() }, ifMatch: null))
            AssertProblemJson(r404, HttpStatusCode.NotFound);
        using (var r428 = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers", cand.Session, new { answers = Array.Empty<object>() }, ifMatch: null))
            AssertProblemJson(r428, (HttpStatusCode)428);
        using (var r412 = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers", cand.Session, new { answers = Array.Empty<object>() }, ifMatch: "\"1\""))
            AssertProblemJson(r412, HttpStatusCode.PreconditionFailed);
        using (var r409 = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers", cand.Session,
            new { answers = new[] { new { questionId = Guid.NewGuid() } } }, ifMatch: assignTag))
            await AssertProblemCodeAsync(r409, HttpStatusCode.Conflict, "assessment_not_started");

        // Start, then test uniform generic 400 on invalid answers (no oracle between unknown option, other question's option, other version's option, bidi/control, length)!
        var (tag, _) = await StartSuccessAsync(cand.Session, assignId);
        var qSingle = v1.Questions[0];
        var qMulti = v1.Questions[1];
        var qShort = v1.Questions[2];
        var qLong = v1.Questions[3];

        var invalidPayloads = new object[]
        {
            // Unknown questionId
            new { answers = new[] { new { questionId = Guid.NewGuid(), text = "CANARY_NO_ECHO_1" } } },
            // Option belonging to ANOTHER question of same version
            new { answers = new[] { new { questionId = qSingle.Id, selectedOptionIds = new[] { qMulti.Options[0].Id } } } },
            // Option belonging to ANOTHER version
            new { answers = new[] { new { questionId = qSingle.Id, selectedOptionIds = new[] { vOther.Questions[0].Options[0].Id } } } },
            // Duplicate optionId
            new { answers = new[] { new { questionId = qMulti.Id, selectedOptionIds = new[] { qMulti.Options[0].Id, qMulti.Options[0].Id } } } },
            // Multiple options on SingleChoice
            new { answers = new[] { new { questionId = qSingle.Id, selectedOptionIds = new[] { qSingle.Options[0].Id, qSingle.Options[1].Id } } } },
            // Text on choice question
            new { answers = new[] { new { questionId = qSingle.Id, selectedOptionIds = new[] { qSingle.Options[0].Id }, text = "CANARY_NO_ECHO_2" } } },
            // Options on text question
            new { answers = new[] { new { questionId = qShort.Id, selectedOptionIds = new[] { qSingle.Options[0].Id } } } },
            // ShortText > 500
            new { answers = new[] { new { questionId = qShort.Id, text = new string('a', 501) } } },
            // ShortText with newline
            new { answers = new[] { new { questionId = qShort.Id, text = "line1\nline2" } } },
            // LongText with NUL or bidi RTLO
            new { answers = new[] { new { questionId = qLong.Id, text = "ok\u0000CANARY_NO_ECHO_3" } } },
            new { answers = new[] { new { questionId = qLong.Id, text = "ok\u202ECANARY_NO_ECHO_4" } } }
        };

        string? baselineError = null;
        foreach (var payload in invalidPayloads)
        {
            using var bad = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers", cand.Session, payload, ifMatch: tag);
            AssertProblemJson(bad, HttpStatusCode.BadRequest);
            var raw = await bad.Content.ReadAsStringAsync();
            Assert.DoesNotContain("CANARY_NO_ECHO", raw);
            baselineError ??= raw;
            Assert.Equal(baselineError, raw); // Uniform generic 400 body: zero oracle!
        }

        // Control: LongText WITH newline succeeds!
        using (var okNewline = await SendAsync(HttpMethod.Put, $"/api/candidates/me/assessments/{assignId}/answers", cand.Session,
            new { answers = new[] { new { questionId = qLong.Id, text = "Step 1\nStep 2\tOK" } } }, ifMatch: tag))
            Assert.Equal(HttpStatusCode.OK, okNewline.StatusCode);

        // Enum with '+' MUST be rejected (400).
        using (var plusKind = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin, new
        {
            title = "Plus Kind Quiz",
            questions = new[] { new { kind = "+1", prompt = "Q", required = true, options = new[] { new { text = "A", isCorrect = true }, new { text = "B", isCorrect = false } } } }
        }, orgHeader: job.OrgId))
            AssertProblemJson(plusKind, HttpStatusCode.BadRequest);

        // Bidi/control in questionnaire prompt -> 400 without echo!
        using (var bidiPrompt = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin, new
        {
            title = "Bidi Quiz",
            questions = new[] { new { kind = "ShortText", prompt = "Hi\u202ECANARY_BIDI_PROMPT", required = true } }
        }, orgHeader: job.OrgId))
        {
            AssertProblemJson(bidiPrompt, HttpStatusCode.BadRequest);
            Assert.DoesNotContain("CANARY_BIDI_PROMPT", await bidiPrompt.Content.ReadAsStringAsync());
        }

        // 2. Sensitive-attribute heuristic on Publish (Prompt and Option text, plus NFKD/invisible format chars) -> 400 version_invalid without echo!
        var sensitiveCases = new (string Label, object[] Questions)[]
        {
            ("prompt age", [new { kind = "ShortText", prompt = "Qual a sua idade e estado civil?", required = true }]),
            ("option religion", [new { kind = "SingleChoice", prompt = "Escolha", required = true, points = 10, options = new[] { new { text = "Católico", isCorrect = true }, new { text = "Outro", isCorrect = false } } }]),
            ("prompt nfkd", [new { kind = "ShortText", prompt = "Informe sua \uFF49\uFF44\uFF41\uFF44\uFF45 atual", required = true }])
        };
        foreach (var (label, qs) in sensitiveCases)
        {
            var draft = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"Sens {label} {Guid.NewGuid():N}"[..35], questions: qs, publish: false);
            using var pub = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/publish",
                job.Admin, null, ifMatch: draft.ETag, orgHeader: job.OrgId);
            await AssertProblemCodeAsync(pub, HttpStatusCode.BadRequest, "version_invalid");
            var raw = await pub.Content.ReadAsStringAsync();
            Assert.DoesNotContain("idade", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Católico", raw, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Publish completeness rules -> 400 version_invalid: 0 questions, SingleChoice with 0 or 2 correct, MultiChoice with 0 correct, duplicate options, total points > 1000.
        var badPublishDrafts = new object[][]
        {
            [],
            [new { kind = "SingleChoice", prompt = "No correct", required = true, points = 10, options = new[] { new { text = "A", isCorrect = false }, new { text = "B", isCorrect = false } } }],
            [new { kind = "SingleChoice", prompt = "Two correct", required = true, points = 10, options = new[] { new { text = "A", isCorrect = true }, new { text = "B", isCorrect = true } } }],
            [new { kind = "MultiChoice", prompt = "Zero correct", required = true, points = 10, options = new[] { new { text = "A", isCorrect = false }, new { text = "B", isCorrect = false } } }],
            [new { kind = "SingleChoice", prompt = "Dup opt", required = true, points = 10, options = new[] { new { text = "Same", isCorrect = true }, new { text = "same", isCorrect = false } } }],
            Enumerable.Range(1, 11).Select(i => (object)new { kind = "SingleChoice", prompt = $"Big {i}", required = true, points = 100, options = new[] { new { text = "Y", isCorrect = true }, new { text = "N", isCorrect = false } } }).ToArray()
        };
        foreach (var qs in badPublishDrafts)
        {
            var draft = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: $"BadPub {Guid.NewGuid():N}"[..30], questions: qs, publish: false);
            using var pub = await SendAsync(HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/questionnaires/{draft.QuestionnaireId}/versions/{draft.VersionId}/publish",
                job.Admin, null, ifMatch: draft.ETag, orgHeader: job.OrgId);
            await AssertProblemCodeAsync(pub, HttpStatusCode.BadRequest, "version_invalid");
        }

        // 4. Verify 256 KB RequestSizeLimit attribute is declared on Replace, SaveDraft, Submit.
        static long DeclaredMaxBytes(Type controller, string method) =>
            (long)controller.GetMethod(method)!.CustomAttributes
                .Single(a => a.AttributeType == typeof(RequestSizeLimitAttribute))
                .ConstructorArguments[0].Value!;
        Assert.Equal(AssessmentLimits.MaxRequestBytes, DeclaredMaxBytes(typeof(QuestionnairesController), nameof(QuestionnairesController.Replace)));
        Assert.Equal(AssessmentLimits.MaxRequestBytes, DeclaredMaxBytes(typeof(CandidateAssessmentsController), nameof(CandidateAssessmentsController.SaveDraft)));
        Assert.Equal(AssessmentLimits.MaxRequestBytes, DeclaredMaxBytes(typeof(CandidateAssessmentsController), nameof(CandidateAssessmentsController.Submit)));
    }

    [Fact]
    [Trait("finding", "M6-ADV-003")]
    public async Task Replace_version_must_enforce_404_before_428_412_before_409_before_400_even_with_invalid_question_kind()
    {
        // API_CONTRACTS.md:310 & M6_SPEC.md:51: "Answers always follow 404 -> 428/412 -> 409 -> 400."
        var job = await CreateJobAsync();
        var published = await CreateQuestionnaireAsync(job.Admin, job.OrgId, title: "Order Test Quiz", publish: true);
        var badBody = new
        {
            title = "Updated",
            timeLimitMinutes = 30,
            questions = new[] { new { kind = "NotAKind", prompt = "Q", required = true } }
        };

        var violations = new List<string>();
        // 1. Unknown questionnaire/version WITHOUT If-Match and bad kind -> MUST be 404 (not 400)!
        using (var r404 = await SendAsync(HttpMethod.Put,
            $"/api/organizations/{job.OrgId}/questionnaires/{Guid.NewGuid()}/versions/{Guid.NewGuid()}",
            job.Admin, badBody, ifMatch: null, orgHeader: job.OrgId))
            if (r404.StatusCode != HttpStatusCode.NotFound) violations.Add($"Unknown version returned {(int)r404.StatusCode} instead of 404");

        // 2. Existing Published version WITHOUT If-Match and bad kind -> MUST be 428 (not 400)!
        using (var r428 = await SendAsync(HttpMethod.Put,
            $"/api/organizations/{job.OrgId}/questionnaires/{published.QuestionnaireId}/versions/{published.VersionId}",
            job.Admin, badBody, ifMatch: null, orgHeader: job.OrgId))
            if (r428.StatusCode != (HttpStatusCode)428) violations.Add($"Missing If-Match returned {(int)r428.StatusCode} instead of 428");

        // 3. Existing Published version WITH valid If-Match and bad kind -> MUST be 409 version_not_draft (not 400)!
        using (var r409 = await SendAsync(HttpMethod.Put,
            $"/api/organizations/{job.OrgId}/questionnaires/{published.QuestionnaireId}/versions/{published.VersionId}",
            job.Admin, badBody, ifMatch: published.ETag, orgHeader: job.OrgId))
            if (r409.StatusCode != HttpStatusCode.Conflict) violations.Add($"Published version returned {(int)r409.StatusCode} instead of 409");

        Assert.True(violations.Count == 0, "Order 404->428/412->409->400 violated on PUT /versions/{id}:\n- " + string.Join("\n- ", violations));
    }

    [Fact]
    [Trait("finding", "M6-ADV-005")]
    public async Task Comma_combined_enum_string_in_question_kind_must_be_rejected_with_400()
    {
        // JobApiSupport.TryParseNamedEnum only checks char.IsAsciiLetter(text[0]), so .NET Enum.TryParse accepts
        // "SingleChoice, MultiChoice" as bitwise-OR (1 | 2 = 3 = QuestionKind.ShortText)!
        var job = await CreateJobAsync();
        using var res = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/questionnaires", job.Admin, new
        {
            title = "Comma Enum Probe",
            questions = new[] { new { kind = "SingleChoice, MultiChoice", prompt = "Should fail", required = true } }
        }, orgHeader: job.OrgId);

        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }
}
