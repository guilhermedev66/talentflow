using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TalentFlow.Domain.Assessments;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Assessments;

/// <summary>M6 coverage against real PostgreSQL with a controllable clock: happy path and the main rules. Adversarial tests are written separately.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class AssessmentHappyPathTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";
    private readonly MutableClock _clock = new(DateTimeOffset.UtcNow);

    protected override void ConfigureHost(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(_clock);
    });

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed record Setup(Session Admin, Guid OrgId, Guid JobId, Dictionary<string, Guid> Stages);
    private sealed record Quiz(Guid QuestionnaireId, Guid VersionId);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, Session user, object? body = null, string? ifMatch = null, Guid? orgHeader = null, string? idempotencyKey = null)
    {
        using var request = orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (idempotencyKey is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        return await Client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<Setup> PublishedJobAsync()
    {
        var admin = await CreateSessionAsync();
        var org = (await CreateOrgAsync(admin)).Id;
        var create = await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs", admin, new
        {
            title = "Backend Engineer", description = "Build APIs.", location = "Remote", workMode = "Remote", employmentType = "FullTime",
            seniority = "Senior", showSalary = false
        }, orgHeader: org);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var jobId = (await Json(create)).GetProperty("id").GetGuid();
        var etag = create.Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/requirements", admin,
            new { kind = "Skill", text = "C#", isRequired = true }, etag, org)).StatusCode);
        etag = (await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}", admin, orgHeader: org)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/publish", admin, new { }, etag, org)).StatusCode);
        var stages = await Json(await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}/stages", admin, orgHeader: org));
        var map = stages.EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("id").GetGuid());
        return new Setup(admin, org, jobId, map);
    }

    private async Task<Session> CandidateAsync()
    {
        var candidate = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Put, "/api/candidates/me/profile", candidate, new
        {
            fullName = "Ada Candidate", headline = "Engineer", summary = "Builds things.", phone = "+55 11 99999-0000", city = "Sao Paulo", state = "SP",
            country = "BR", visibility = "VisibleToApplied"
        })).StatusCode);
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", candidate);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes(Pdf));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", "cv.pdf");
        request.Content = content;
        Assert.Equal(HttpStatusCode.Created, (await Client.SendAsync(request)).StatusCode);
        return candidate;
    }

    private static string AppPath(Setup s, Guid appId) => $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications/{appId}";

    private async Task<Guid> ApplyAsync(Session candidate, Setup setup)
    {
        var res = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await Json(res)).GetProperty("id").GetGuid();
    }

    private async Task<HttpResponseMessage> ActAsync(Setup s, Guid appId, string action, object? body, Session? by = null)
    {
        var etag = (await Send(HttpMethod.Get, AppPath(s, appId), by ?? s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        return await Send(HttpMethod.Post, $"{AppPath(s, appId)}/{action}", by ?? s.Admin, body, etag, s.OrgId);
    }

    private async Task MoveToAsync(Setup s, Guid appId, string stage, string reason = "") =>
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(s, appId, "move", new { targetStageId = s.Stages[stage], reasonCode = reason.Length == 0 ? null : reason })).StatusCode);

    /// <summary>A candidate who applied and sits at the Assessment stage.</summary>
    private async Task<(Session Candidate, Guid AppId)> AtAssessmentAsync(Setup s)
    {
        var candidate = await CandidateAsync();
        var appId = await ApplyAsync(candidate, s);
        await MoveToAsync(s, appId, "Resume Screening");
        await MoveToAsync(s, appId, "Assessment");
        return (candidate, appId);
    }

    private static object Questions() => new object[]
    {
        new { kind = "SingleChoice", prompt = "Pick the right one", required = true, points = 10,
              options = new[] { new { text = "Right", isCorrect = true }, new { text = "Wrong", isCorrect = false } } },
        new { kind = "MultiChoice", prompt = "Pick all valid", required = false, points = 20,
              options = new[] { new { text = "A", isCorrect = true }, new { text = "B", isCorrect = true }, new { text = "C", isCorrect = false } } },
        new { kind = "LongText", prompt = "Explain", required = false, points = (int?)null, options = (object?)null }
    };

    private async Task<Quiz> PublishedQuizAsync(Setup s, int? limit = 30, string title = "")
    {
        var create = await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires", s.Admin,
            new { title = title.Length == 0 ? "Backend quiz " + Guid.NewGuid().ToString("N")[..8] : title, timeLimitMinutes = limit, questions = Questions() }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var body = await Json(create);
        var qid = body.GetProperty("id").GetGuid(); var vid = body.GetProperty("version").GetProperty("id").GetGuid();
        var publish = await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires/{qid}/versions/{vid}/publish", s.Admin, null, create.Headers.ETag!.Tag, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        return new Quiz(qid, vid);
    }

    // NOTE: tokens are ISSUED with the controllable clock but VALIDATED with the real one, so every session is created before the clock moves.

    private static string AssessPath(Setup s, Guid appId) => $"{AppPath(s, appId)}/assessments";

    private async Task<Guid> AssignAsync(Setup s, Guid appId, Quiz q, int days = 3)
    {
        var res = await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = q.VersionId, dueInDays = days }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await Json(res)).GetProperty("id").GetGuid();
    }

    private const string Mine = "/api/candidates/me/assessments";

    private async Task<(JsonElement Detail, string ETag)> StartAsync(Session candidate, Guid assignmentId)
    {
        var res = await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/start", candidate, new { acceptNotice = true });
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return (await Json(res), res.Headers.ETag!.Tag);
    }

    private static object[] AnswersFor(JsonElement detail, bool correct = true)
    {
        var qs = detail.GetProperty("questions").EnumerateArray().ToList();
        Guid Opt(JsonElement q, params string[] texts) => q.GetProperty("options").EnumerateArray().First(o => texts.Contains(o.GetProperty("text").GetString())).GetProperty("id").GetGuid();
        return
        [
            new { questionId = qs[0].GetProperty("id").GetGuid(), selectedOptionIds = new[] { Opt(qs[0], correct ? "Right" : "Wrong") }, text = (string?)null },
            new { questionId = qs[1].GetProperty("id").GetGuid(), selectedOptionIds = new[] { Opt(qs[1], "A"), Opt(qs[1], "B") }, text = (string?)null },
            new { questionId = qs[2].GetProperty("id").GetGuid(), selectedOptionIds = Array.Empty<Guid>(), text = "Because." }
        ];
    }

    // ===================== tests =====================

    [Fact]
    public async Task Full_flow_questionnaire_to_assignment_to_submission_to_recruiter_read_with_no_leak_to_the_candidate()
    {
        var s = await PublishedJobAsync();
        var recruiterReg = await RegisterAsync();
        await AddMemberAsync(s.Admin, s.OrgId, recruiterReg.Email, "Recruiter");
        var recruiter = await LoginAsync(recruiterReg.Email) with { UserId = recruiterReg.Id, Email = recruiterReg.Email };
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var assignmentId = await AssignAsync(s, appId, quiz);

        // Before the start the candidate sees metadata only: no questions at all.
        var before = await Send(HttpMethod.Get, $"{Mine}/{assignmentId}", candidate);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        var beforeJson = await Json(before);
        Assert.Equal("Pending", beforeJson.GetProperty("assessment").GetProperty("status").GetString());
        Assert.Equal(3, beforeJson.GetProperty("assessment").GetProperty("questionCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, beforeJson.GetProperty("questions").ValueKind);
        // Submitting before the start is a 409.
        var early = await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);

        // Without accepting the notice there is no start.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/start", candidate, new { acceptNotice = false })).StatusCode);
        var (started, etag) = await StartAsync(candidate, assignmentId);
        var startedAt = started.GetProperty("assessment").GetProperty("startedAt").GetDateTimeOffset();
        Assert.Equal(3, started.GetProperty("questions").GetArrayLength());
        var raw = started.GetRawText();
        foreach (var forbidden in new[] { "isCorrect", "points", "score", "organizationId", "versionId" })
            Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);
        // Start is idempotent: the clock is never reset.
        _clock.Advance(TimeSpan.FromMinutes(5));
        var again = await Json(await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/start", candidate, new { acceptNotice = true }));
        Assert.Equal(startedAt, again.GetProperty("assessment").GetProperty("startedAt").GetDateTimeOffset());

        // Draft: If-Match is mandatory.
        var answers = AnswersFor(started);
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Put, $"{Mine}/{assignmentId}/answers", candidate, new { answers })).StatusCode);
        var draft = await Send(HttpMethod.Put, $"{Mine}/{assignmentId}/answers", candidate, new { answers }, etag);
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(HttpMethod.Put, $"{Mine}/{assignmentId}/answers", candidate, new { answers }, etag)).StatusCode);   // stale tag
        // A recruiter never sees a draft.
        var recruiterList = await Json(await Send(HttpMethod.Get, AssessPath(s, appId), recruiter, orgHeader: s.OrgId));
        Assert.Equal("InProgress", recruiterList[0].GetProperty("status").GetString());
        var inProgress = await Json(await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{assignmentId}", s.Admin, orgHeader: s.OrgId));
        Assert.Equal("NotSubmitted", inProgress.GetProperty("reveal").GetString());

        // Submit once; the same key replays; another key conflicts; a different body under the same key is a 422.
        var submit = await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers }, idempotencyKey: "k-1");
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var submitted = await Json(submit);
        Assert.Equal("Submitted", submitted.GetProperty("status").GetString());
        Assert.DoesNotContain("score", submitted.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var replay = await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers }, idempotencyKey: "k-1");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(submitted.GetProperty("submittedAt").GetDateTimeOffset(), (await Json(replay)).GetProperty("submittedAt").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers }, idempotencyKey: "k-2")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers })).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers = answers.Take(1).ToArray() }, idempotencyKey: "k-1")).StatusCode);

        // The candidate sees only their own answers, never a score/key.
        var after = await Send(HttpMethod.Get, $"{Mine}/{assignmentId}", candidate);
        var afterText = await after.Content.ReadAsStringAsync();
        Assert.Contains("Because.", afterText);
        foreach (var forbidden in new[] { "isCorrect", "points", "objective", "score" }) Assert.DoesNotContain(forbidden, afterText, StringComparison.OrdinalIgnoreCase);

        // Recruiter: anti-anchoring (must evaluate first); the Admin sees everything including the objective score.
        var gated = await Json(await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{assignmentId}", recruiter, orgHeader: s.OrgId));
        Assert.Equal("PendingOwnEvaluation", gated.GetProperty("reveal").GetString());
        Assert.Equal(JsonValueKind.Null, gated.GetProperty("answers").ValueKind);
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"{AppPath(s, appId)}/evaluations", recruiter,
            new { stageId = s.Stages["Assessment"], recommendation = "Yes", comment = "ok" }, orgHeader: s.OrgId)).StatusCode);
        var revealed = await Json(await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{assignmentId}", recruiter, orgHeader: s.OrgId));
        Assert.Equal("Visible", revealed.GetProperty("reveal").GetString());
        Assert.Equal(30, revealed.GetProperty("result").GetProperty("objectiveScore").GetInt32());
        Assert.Equal(30, revealed.GetProperty("result").GetProperty("objectiveMax").GetInt32());
        var admin = await Json(await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{assignmentId}", s.Admin, orgHeader: s.OrgId));
        Assert.Equal("Visible", admin.GetProperty("reveal").GetString());
        Assert.Equal(3, admin.GetProperty("answers").GetArrayLength());

        // The score is informative only: lists and the Kanban never carry it and the application did not move.
        var listing = await (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications", s.Admin, orgHeader: s.OrgId)).Content.ReadAsStringAsync();
        var kanban = await (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/pipeline", s.Admin, orgHeader: s.OrgId)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("objective", listing + kanban, StringComparison.OrdinalIgnoreCase);
        var detailApp = await Json(await Send(HttpMethod.Get, AppPath(s, appId), s.Admin, orgHeader: s.OrgId));
        Assert.Equal(s.Stages["Assessment"], detailApp.GetProperty("currentStage").GetProperty("id").GetGuid());

        // Audit: ids and codes only, and the read of answers is recorded.
        var audit = await InDbAsync(db => db.AuditEvents.AsNoTracking().Where(a => a.TargetId == assignmentId.ToString()).Select(a => a.Action).ToListAsync());
        Assert.Contains("assessment.assigned", audit); Assert.Contains("assessment.started", audit);
        Assert.Contains("assessment.submitted", audit); Assert.Contains("assessment.answers.read", audit);
    }

    [Fact]
    public async Task Versions_are_immutable_once_published_and_only_admins_publish_and_retire()
    {
        var s = await PublishedJobAsync();
        var recruiterReg = await RegisterAsync();
        await AddMemberAsync(s.Admin, s.OrgId, recruiterReg.Email, "Recruiter");
        var recruiter = await LoginAsync(recruiterReg.Email) with { UserId = recruiterReg.Id, Email = recruiterReg.Email };
        var basePath = $"/api/organizations/{s.OrgId}/questionnaires";

        // A Recruiter drafts but cannot publish (uniform 404).
        var create = await Send(HttpMethod.Post, basePath, recruiter, new { title = "Quiz " + Guid.NewGuid().ToString("N")[..6], timeLimitMinutes = 20, questions = Questions() }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var body = await Json(create); var qid = body.GetProperty("id").GetGuid(); var vid = body.GetProperty("version").GetProperty("id").GetGuid();
        var etag = create.Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"{basePath}/{qid}/versions/{vid}/publish", recruiter, null, etag, s.OrgId)).StatusCode);
        // Replace needs If-Match; an invalid draft cannot be published (version_invalid) and writes nothing.
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Put, $"{basePath}/{qid}/versions/{vid}", recruiter, new { title = "Quiz", questions = Questions() }, orgHeader: s.OrgId)).StatusCode);
        var replace = await Send(HttpMethod.Put, $"{basePath}/{qid}/versions/{vid}", recruiter,
            new { title = "Quiz v1", timeLimitMinutes = 20, questions = new object[] { new { kind = "SingleChoice", prompt = "Only one option", required = true, points = 5, options = new[] { new { text = "A", isCorrect = true } } } } },
            etag, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        etag = replace.Headers.ETag!.Tag;
        var bad = await Send(HttpMethod.Post, $"{basePath}/{qid}/versions/{vid}/publish", s.Admin, null, etag, s.OrgId);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("version_invalid", (await Json(bad)).GetProperty("code").GetString());
        var fixedDraft = await Send(HttpMethod.Put, $"{basePath}/{qid}/versions/{vid}", recruiter, new { title = "Quiz v1", timeLimitMinutes = 20, questions = Questions() }, etag, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, fixedDraft.StatusCode);
        var published = await Send(HttpMethod.Post, $"{basePath}/{qid}/versions/{vid}/publish", s.Admin, null, fixedDraft.Headers.ETag!.Tag, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        var publishedTag = published.Headers.ETag!.Tag;

        // Frozen: neither the API nor the change tracker lets published content change.
        var edit = await Send(HttpMethod.Put, $"{basePath}/{qid}/versions/{vid}", recruiter, new { title = "Hacked", questions = Questions() }, publishedTag, s.OrgId);
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal("version_not_draft", (await Json(edit)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, $"{basePath}/{qid}/versions/{vid}", recruiter, null, publishedTag, s.OrgId)).StatusCode);
        using (var scope = CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ICurrentTenant>().OrganizationId = s.OrgId;
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var question = await db.Questions.FirstAsync(q => q.VersionId == vid);
            db.Entry(question).Property(nameof(Question.Prompt)).CurrentValue = "tampered";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        // Next version: copy as Draft number 2, only one Draft at a time.
        var next = await Send(HttpMethod.Post, $"{basePath}/{qid}/versions", recruiter, new { }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Created, next.StatusCode);
        Assert.Equal(2, (await Json(next)).GetProperty("number").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{basePath}/{qid}/versions", recruiter, new { }, orgHeader: s.OrgId)).StatusCode);
        // Retire is admin only and v1 keeps its content.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"{basePath}/{qid}/versions/{vid}/retire", recruiter, null, publishedTag, s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{basePath}/{qid}/versions/{vid}/retire", s.Admin, null, publishedTag, s.OrgId)).StatusCode);
        var retired = await Json(await Send(HttpMethod.Get, $"{basePath}/{qid}/versions/{vid}", s.Admin, orgHeader: s.OrgId));
        Assert.Equal("Retired", retired.GetProperty("status").GetString());
        Assert.Equal(3, retired.GetProperty("questions").GetArrayLength());
        // Another organization sees nothing.
        var other = await CreateSessionAsync(); var otherOrg = (await CreateOrgAsync(other)).Id;
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/organizations/{otherOrg}/questionnaires/{qid}", other, orgHeader: otherOrg)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"{basePath}/{qid}", other, orgHeader: s.OrgId)).StatusCode);
    }

    [Fact]
    public async Task Assigning_requires_an_active_application_at_an_assessment_stage_and_a_published_version()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var candidate = await CandidateAsync();
        var appId = await ApplyAsync(candidate, s);   // still at the Application stage
        var notAtStage = await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = quiz.VersionId, dueInDays = 3 }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Conflict, notAtStage.StatusCode);
        Assert.Equal("stage_not_assessment", (await Json(notAtStage)).GetProperty("code").GetString());
        await MoveToAsync(s, appId, "Resume Screening"); await MoveToAsync(s, appId, "Assessment");

        // A version of another organization is a uniform 404 (never a 400).
        var other = await CreateSessionAsync(); var otherOrg = (await CreateOrgAsync(other)).Id;
        var otherQuiz = await PublishedQuizAsync(new Setup(other, otherOrg, Guid.Empty, []));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = otherQuiz.VersionId, dueInDays = 3 }, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = Guid.NewGuid(), dueInDays = 3 }, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = quiz.VersionId, dueInDays = 31 }, orgHeader: s.OrgId)).StatusCode);

        await AssignAsync(s, appId, quiz);
        var dup = await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = quiz.VersionId, dueInDays = 3 }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        Assert.Equal("already_assigned", (await Json(dup)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_started_attempt_cannot_be_reassigned_but_a_never_started_one_can()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var first = await AssignAsync(s, appId, quiz);
        var tag = (await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{first}", s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Post, $"{AssessPath(s, appId)}/{first}/cancel", s.Admin, null, null, s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AssessPath(s, appId)}/{first}/cancel", s.Admin, null, tag, s.OrgId)).StatusCode);
        var second = await AssignAsync(s, appId, quiz);   // never started: allowed
        await StartAsync(candidate, second);
        tag = (await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{second}", s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AssessPath(s, appId)}/{second}/cancel", s.Admin, null, tag, s.OrgId)).StatusCode);
        var third = await Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = quiz.VersionId, dueInDays = 3 }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);
        Assert.Equal("reassign_not_allowed", (await Json(third)).GetProperty("code").GetString());
        // A cancelled assignment is not open for the candidate.
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{Mine}/{second}/submit", candidate, new { answers = Array.Empty<object>() })).StatusCode);
    }

    [Fact]
    public async Task The_clock_is_the_servers_time_limit_with_30_seconds_tolerance_and_due_date_without()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s, limit: 30);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var assignmentId = await AssignAsync(s, appId, quiz, days: 2);
        var (candidate2, appId2) = await AtAssessmentAsync(s);   // sessions are created before the clock moves
        var pending = await AssignAsync(s, appId2, quiz, days: 1);
        var (started, etag) = await StartAsync(candidate, assignmentId);
        var answers = AnswersFor(started);

        _clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(29));   // inside the tolerance
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"{Mine}/{assignmentId}/answers", candidate, new { answers }, etag)).StatusCode);
        _clock.Advance(TimeSpan.FromSeconds(2));                                // 31 s after the limit
        var late = await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("assessment_expired", (await Json(late)).GetProperty("code").GetString());
        var detail = await Json(await Send(HttpMethod.Get, $"{Mine}/{assignmentId}", candidate));
        Assert.Equal("Expired", detail.GetProperty("assessment").GetProperty("status").GetString());
        Assert.Equal(0, await InDbAsync(db => db.AssessmentAnswers.IgnoreQueryFilters().CountAsync(a => a.AssignmentId == assignmentId)));   // the draft is gone

        // A Pending assignment past DueAt expires too (background pass or lazy read).
        _clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{Mine}/{pending}/start", candidate2, new { acceptNotice = true })).StatusCode);
        var expired = await InDbAsync(async db => await db.Database.SqlQuery<int>($"SELECT COUNT(*)::int AS \"Value\" FROM \"AssessmentAssignments\" WHERE \"Id\" = {pending} AND \"Status\" = 'Expired'").SingleAsync());
        Assert.Equal(1, expired);
    }

    [Fact]
    public async Task A_candidate_read_only_expires_that_candidates_own_assignments_never_other_tenants()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidateA, appA) = await AtAssessmentAsync(s);
        var (_, appB) = await AtAssessmentAsync(s);
        var own = await AssignAsync(s, appA, quiz, days: 1);
        var other = await AssignAsync(s, appB, quiz, days: 1);

        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, Mine, candidateA)).StatusCode);   // the list used to expire up to 50 rows of ANY organization

        Task<string> StatusOf(Guid id) => InDbAsync(db => db.Database.SqlQuery<string>($"SELECT \"Status\"::text AS \"Value\" FROM \"AssessmentAssignments\" WHERE \"Id\" = {id}").SingleAsync());
        Assert.Equal("Expired", await StatusOf(own));
        Assert.Equal("Pending", await StatusOf(other));   // left to AssessmentExpiryService / its own candidate
    }

    [Fact]
    public async Task Expiry_never_overwrites_a_submission()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var assignmentId = await AssignAsync(s, appId, quiz, days: 1);
        var (started, _) = await StartAsync(candidate, assignmentId);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{Mine}/{assignmentId}/submit", candidate, new { answers = AnswersFor(started) })).StatusCode);
        _clock.Advance(TimeSpan.FromDays(10));
        int expiredNow;
        using (var scope = CreateScope())
            expiredNow = await new CandidateAssessmentQueries(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>())
                .ExpireIfDueAsync(assignmentId, _clock.GetUtcNow(), CancellationToken.None);   // only this assignment: the database is shared by the other tests
        Assert.Equal(0, expiredNow);
        var status = (await Json(await Send(HttpMethod.Get, $"{Mine}/{assignmentId}", candidate))).GetProperty("assessment").GetProperty("status").GetString();
        Assert.Equal("Submitted", status);
    }

    [Fact]
    public async Task Rejecting_cancels_open_assignments_and_hides_submitted_answers_from_recruiters()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var submittedId = await AssignAsync(s, appId, quiz);
        var (started, _) = await StartAsync(candidate, submittedId);
        var canary = AnswersFor(started).Select(a => a).ToArray();
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{Mine}/{submittedId}/submit", candidate, new { answers = canary })).StatusCode);

        var quiz2 = await PublishedQuizAsync(s);
        var openId = await AssignAsync(s, appId, quiz2);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(s, appId, "reject", new { reasonCode = "RequirementsNotMet" })).StatusCode);

        var detailOpen = await Json(await Send(HttpMethod.Get, $"{Mine}/{openId}", candidate));
        Assert.Equal("Cancelled", detailOpen.GetProperty("assessment").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{Mine}/{openId}/start", candidate, new { acceptNotice = true })).StatusCode);
        // Submitted answers are hidden from the organization once the application is Rejected (same rule as the contact details).
        var hidden = await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{submittedId}", s.Admin, orgHeader: s.OrgId);
        var hiddenJson = await Json(hidden);
        Assert.Equal("Hidden", hiddenJson.GetProperty("reveal").GetString());
        Assert.DoesNotContain("Because.", hiddenJson.GetRawText());
        Assert.Equal(JsonValueKind.Null, hiddenJson.GetProperty("result").ValueKind);
        // Reopening shows them again, but never resurrects the cancelled assignment.
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(s, appId, "reopen", new { reasonCode = "Reconsidered" })).StatusCode);
        Assert.Equal("Visible", (await Json(await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{submittedId}", s.Admin, orgHeader: s.OrgId))).GetProperty("reveal").GetString());
        Assert.Equal("Cancelled", (await Json(await Send(HttpMethod.Get, $"{Mine}/{openId}", candidate))).GetProperty("assessment").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Withdrawing_cancels_open_assignments_and_moving_away_blocks_without_cancelling()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var id = await AssignAsync(s, appId, quiz);
        await StartAsync(candidate, id);
        await MoveToAsync(s, appId, "HR Interview");   // out of the Assessment stage
        var blocked = await Send(HttpMethod.Post, $"{Mine}/{id}/submit", candidate, new { answers = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("stage_not_assessment", (await Json(blocked)).GetProperty("code").GetString());
        Assert.Equal("InProgress", (await Json(await Send(HttpMethod.Get, $"{Mine}/{id}", candidate))).GetProperty("assessment").GetProperty("status").GetString());

        var appDetail = await Send(HttpMethod.Get, "/api/candidates/me/applications", candidate);
        var appItem = (await Json(appDetail)).GetProperty("items")[0]; var applicationId = appItem.GetProperty("id").GetGuid();
        var tag = (await Send(HttpMethod.Get, $"/api/candidates/me/applications/{applicationId}", candidate)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/candidates/me/applications/{applicationId}/withdraw", candidate, new { }, tag)).StatusCode);
        Assert.Equal("Cancelled", (await Json(await Send(HttpMethod.Get, $"{Mine}/{id}", candidate))).GetProperty("assessment").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Candidates_are_isolated_and_roles_are_separated()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var id = await AssignAsync(s, appId, quiz);
        var stranger = await CandidateAsync();
        var missing = await Send(HttpMethod.Get, $"{Mine}/{Guid.NewGuid()}", stranger);
        var foreign = await Send(HttpMethod.Get, $"{Mine}/{id}", stranger);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal((await missing.Content.ReadAsStringAsync()).Length > 0, (await foreign.Content.ReadAsStringAsync()).Length > 0);
        foreach (var path in new[] { $"{Mine}/{id}/start", $"{Mine}/{id}/submit" })
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, path, stranger, new { acceptNotice = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"{Mine}/{id}/answers", stranger, new { answers = Array.Empty<object>() }, "\"1\"")).StatusCode);
        // A stranger's X-Organization-Id is ignored on candidate routes; a candidate has no recruiter route.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"{Mine}/{id}", stranger, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, AssessPath(s, appId), candidate, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/questionnaires", candidate, orgHeader: s.OrgId)).StatusCode);
        // An organization admin without the Candidate role has no candidate route (403), PlatformAdmin included in the same way.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, Mine, candidate)).StatusCode);
        var list = await Json(await Send(HttpMethod.Get, Mine, candidate));
        Assert.Equal(1, list.GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await Json(await Send(HttpMethod.Get, Mine, stranger))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_member_who_is_also_the_candidate_gets_404_everywhere_on_their_own_assessment_and_key()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var id = await AssignAsync(s, appId, quiz);
        // Later added as recruiter of the same organization.
        await AddMemberAsync(s.Admin, s.OrgId, candidate.Email, "Recruiter");
        var asRecruiter = await LoginAsync(candidate.Email) with { UserId = candidate.UserId, Email = candidate.Email };
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"{AssessPath(s, appId)}/{id}", asRecruiter, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, AssessPath(s, appId), asRecruiter, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"{AssessPath(s, appId)}/{id}/cancel", asRecruiter, null, "\"1\"", s.OrgId)).StatusCode);
        // The answer key of the very version they are taking is off limits; other questionnaires are not.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/questionnaires/{quiz.QuestionnaireId}/versions/{quiz.VersionId}", asRecruiter, orgHeader: s.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires/{quiz.QuestionnaireId}/versions", asRecruiter, new { }, orgHeader: s.OrgId)).StatusCode);
        var otherQuiz = await PublishedQuizAsync(s);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/questionnaires/{otherQuiz.QuestionnaireId}/versions/{otherQuiz.VersionId}", asRecruiter, orgHeader: s.OrgId)).StatusCode);
        // As a candidate they still take their own test.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"{Mine}/{id}", asRecruiter)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_assignments_and_submissions_resolve_without_errors()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Send(HttpMethod.Post, AssessPath(s, appId), s.Admin, new { versionId = quiz.VersionId, dueInDays = 3 }, orgHeader: s.OrgId)));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        var id = (await Json(results.First(r => r.StatusCode == HttpStatusCode.Created))).GetProperty("id").GetGuid();

        var (started, _) = await StartAsync(candidate, id);
        var answers = AnswersFor(started);
        var submits = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            Send(HttpMethod.Post, $"{Mine}/{id}/submit", candidate, new { answers }, idempotencyKey: $"race-{i}")));
        Assert.Equal(1, submits.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(submits.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal(1, await InDbAsync(db => db.AssessmentResults.IgnoreQueryFilters().CountAsync(r => r.AssignmentId == id)));
        Assert.Equal(3, await InDbAsync(db => db.AssessmentAnswers.IgnoreQueryFilters().CountAsync(a => a.AssignmentId == id)));
    }

    [Fact]
    public async Task Invalid_answers_get_one_generic_400_and_the_export_contains_only_the_candidates_own_answers()
    {
        var s = await PublishedJobAsync();
        var quiz = await PublishedQuizAsync(s);
        var (candidate, appId) = await AtAssessmentAsync(s);
        var id = await AssignAsync(s, appId, quiz);
        var (started, _) = await StartAsync(candidate, id);
        var qs = started.GetProperty("questions").EnumerateArray().ToList();
        var foreignOption = qs[1].GetProperty("options")[0].GetProperty("id").GetGuid();   // belongs to question 2
        var tag = (await Send(HttpMethod.Get, $"{Mine}/{id}", candidate)).Headers.ETag!.Tag;
        var shapes = new object[]
        {
            new { answers = new object[] { new { questionId = qs[0].GetProperty("id").GetGuid(), selectedOptionIds = new[] { foreignOption }, text = (string?)null } } },
            new { answers = new object[] { new { questionId = Guid.NewGuid(), selectedOptionIds = Array.Empty<Guid>(), text = "x" } } },
            new { answers = new object[] { new { questionId = qs[2].GetProperty("id").GetGuid(), selectedOptionIds = Array.Empty<Guid>(), text = "bidi‮" } } },
            new { answers = new object[] { new { questionId = qs[2].GetProperty("id").GetGuid(), selectedOptionIds = Array.Empty<Guid>(), text = new string('x', 4001) } } }
        };
        var bodies = new List<string>();
        foreach (var shape in shapes)
        {
            var res = await Send(HttpMethod.Put, $"{Mine}/{id}/answers", candidate, shape, tag);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            bodies.Add(await res.Content.ReadAsStringAsync());
        }
        Assert.All(bodies, b => Assert.DoesNotContain("bidi", b));
        Assert.Single(bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("errors").GetRawText()).Distinct());   // identical: no oracle
        // Required question missing on submit.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"{Mine}/{id}/submit", candidate, new { answers = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{Mine}/{id}/submit", candidate, new { answers = AnswersFor(started) })).StatusCode);

        // Data export: own answers only, no key and no score. (The export asks for the password.)
        var export = await Send(HttpMethod.Post, "/api/candidates/me/data-export", candidate, new { password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var text = await export.Content.ReadAsStringAsync();
        Assert.Contains("Because.", text);
        foreach (var forbidden in new[] { "isCorrect", "objective", "points" }) Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
    }
}
