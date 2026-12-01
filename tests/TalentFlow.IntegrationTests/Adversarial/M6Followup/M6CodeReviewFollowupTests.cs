using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TalentFlow.Domain.Assessments;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial.M6Followup;

/// <summary>Regression tests for docs/security/M6_CODE_REVIEW.md I1 (sibling versions, TOCTOU in clone) and I2 (questionnaire cap race).</summary>
[Collection(AdversarialCollection.Name)]
public sealed class M6CodeReviewFollowupTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";
    private sealed record Setup(Session Admin, Guid OrgId, Guid JobId, Dictionary<string, Guid> Stages);
    private sealed record Quiz(Guid QuestionnaireId, Guid VersionId);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, Session user, object? body = null, string? ifMatch = null, Guid? orgHeader = null)
    {
        using var request = orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<Setup> JobAsync()
    {
        var admin = await CreateSessionAsync();
        var org = (await CreateOrgAsync(admin)).Id;
        var create = await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs", admin, new
        {
            title = "Backend Engineer", description = "Build APIs.", location = "Remote", workMode = "Remote", employmentType = "FullTime", seniority = "Senior", showSalary = false
        }, orgHeader: org);
        var jobId = (await Json(create)).GetProperty("id").GetGuid();
        var etag = create.Headers.ETag!.Tag;
        await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/requirements", admin, new { kind = "Skill", text = "C#", isRequired = true }, etag, org);
        etag = (await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}", admin, orgHeader: org)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/publish", admin, new { }, etag, org)).StatusCode);
        var stages = await Json(await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}/stages", admin, orgHeader: org));
        return new Setup(admin, org, jobId, stages.EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("id").GetGuid()));
    }

    private async Task<Session> CandidateAsync()
    {
        var c = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Put, "/api/candidates/me/profile", c, new
        {
            fullName = "Ada Candidate", headline = "Engineer", summary = "x", phone = "+55 11 99999-0000", city = "Sao Paulo", state = "SP", country = "BR", visibility = "VisibleToApplied"
        })).StatusCode);
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", c);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes(Pdf));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", "cv.pdf");
        request.Content = content;
        Assert.Equal(HttpStatusCode.Created, (await Client.SendAsync(request)).StatusCode);
        return c;
    }

    private static string AppPath(Setup s, Guid id) => $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications/{id}";

    private async Task<Guid> AtAssessmentAsync(Setup s, Session candidate)
    {
        var appId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        foreach (var stage in new[] { "Resume Screening", "Assessment" })
        {
            var etag = (await Send(HttpMethod.Get, AppPath(s, appId), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"{AppPath(s, appId)}/move", s.Admin, new { targetStageId = s.Stages[stage] }, etag, s.OrgId)).StatusCode);
        }
        return appId;
    }

    private static object Questions(string prompt) => new object[]
    {
        new { kind = "SingleChoice", prompt, required = true, points = 10, options = new[] { new { text = "Right", isCorrect = true }, new { text = "Wrong", isCorrect = false } } }
    };

    private async Task<Quiz> PublishedQuizAsync(Setup s, string prompt = "Pick the right one")
    {
        var create = await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires", s.Admin,
            new { title = "Quiz " + Guid.NewGuid().ToString("N")[..8], timeLimitMinutes = 30, questions = Questions(prompt) }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var body = await Json(create);
        var qid = body.GetProperty("id").GetGuid(); var vid = body.GetProperty("version").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires/{qid}/versions/{vid}/publish", s.Admin, null, create.Headers.ETag!.Tag, s.OrgId)).StatusCode);
        return new Quiz(qid, vid);
    }

    private async Task<HttpResponseMessage> AssignRaw(Setup s, Guid appId, Guid versionId) =>
        await Send(HttpMethod.Post, $"{AppPath(s, appId)}/assessments", s.Admin, new { versionId, dueInDays = 3 }, orgHeader: s.OrgId);

    // ===================== I1 =====================

    [Fact]
    [Trait("finding", "M6-CR-I1")]
    public async Task A_member_taking_any_version_of_a_questionnaire_gets_404_on_every_route_that_returns_the_content_of_its_sibling_versions()
    {
        var s = await JobAsync();
        var q1 = await PublishedQuizAsync(s, "SECRET_PROMPT_CANARY");
        var other = await PublishedQuizAsync(s, "UNRELATED_QUESTIONNAIRE");
        var taker = await CandidateAsync();
        var takerApp = await AtAssessmentAsync(s, taker);
        Assert.Equal(HttpStatusCode.Created, (await AssignRaw(s, takerApp, q1.VersionId)).StatusCode);   // Pending is enough

        // A colleague clones v1 into v2 (Draft, then published).
        var clone = await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires/{q1.QuestionnaireId}/versions", s.Admin, new { }, orgHeader: s.OrgId);
        Assert.Equal(HttpStatusCode.Created, clone.StatusCode);
        var v2 = (await Json(clone)).GetProperty("id").GetGuid();
        var v2Tag = clone.Headers.ETag!.Tag;
        var publish = await Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires/{q1.QuestionnaireId}/versions/{v2}/publish", s.Admin, null, v2Tag, s.OrgId);
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        // A peer submits v2 so there is a peer assignment to try to read.
        var peer = await CandidateAsync();
        var peerApp = await AtAssessmentAsync(s, peer);
        var peerAssign = (await Json(await AssignRaw(s, peerApp, v2))).GetProperty("id").GetGuid();
        var started = await Json(await Send(HttpMethod.Post, $"/api/candidates/me/assessments/{peerAssign}/start", peer, new { acceptNotice = true }));
        var q = started.GetProperty("questions")[0];
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/candidates/me/assessments/{peerAssign}/submit", peer, new
        {
            answers = new[] { new { questionId = q.GetProperty("id").GetGuid(), selectedOptionIds = new[] { q.GetProperty("options").EnumerateArray().First(o => o.GetProperty("text").GetString() == "Right").GetProperty("id").GetGuid() }, text = (string?)null } }
        })).StatusCode);

        await AddMemberAsync(s.Admin, s.OrgId, taker.Email, "OrganizationAdmin");
        var asMember = await LoginAsync(taker.Email) with { UserId = taker.UserId, Email = taker.Email };
        var qPath = $"/api/organizations/{s.OrgId}/questionnaires/{q1.QuestionnaireId}";
        var violations = new List<string>();
        async Task Expect404(string label, Task<HttpResponseMessage> call)
        {
            using var res = await call;
            var body = await res.Content.ReadAsStringAsync();
            if (res.StatusCode != HttpStatusCode.NotFound || body.Contains("SECRET_PROMPT_CANARY", StringComparison.Ordinal))
                violations.Add($"{label} -> {(int)res.StatusCode}");
        }
        await Expect404("GET sibling version v2", Send(HttpMethod.Get, $"{qPath}/versions/{v2}", asMember, orgHeader: s.OrgId));
        await Expect404("GET own version v1", Send(HttpMethod.Get, $"{qPath}/versions/{q1.VersionId}", asMember, orgHeader: s.OrgId));
        await Expect404("POST clone (default source)", Send(HttpMethod.Post, $"{qPath}/versions", asMember, new { }, orgHeader: s.OrgId));
        await Expect404("POST clone copyFrom v2", Send(HttpMethod.Post, $"{qPath}/versions", asMember, new { copyFromVersionId = v2 }, orgHeader: s.OrgId));
        await Expect404("GET peer assignment of v2", Send(HttpMethod.Get, $"{AppPath(s, peerApp)}/assessments/{peerAssign}", asMember, orgHeader: s.OrgId));
        Assert.True(violations.Count == 0, "Leaks via the sibling version:\n- " + string.Join("\n- ", violations));

        // Another questionnaire the member is not taking stays readable.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/organizations/{s.OrgId}/questionnaires/{other.QuestionnaireId}/versions/{other.VersionId}", asMember, orgHeader: s.OrgId)).StatusCode);
    }

    [Fact]
    [Trait("finding", "M6-CR-I1")]
    public async Task A_clone_waiting_on_the_questionnaire_lock_rechecks_inside_the_transaction_after_an_assignment_commits()
    {
        var s = await JobAsync();
        var quiz = await PublishedQuizAsync(s, "SECRET_PROMPT_CANARY");
        var taker = await CandidateAsync();
        var takerApp = await AtAssessmentAsync(s, taker);
        await AddMemberAsync(s.Admin, s.OrgId, taker.Email, "Recruiter");
        var asMember = await LoginAsync(taker.Email) with { UserId = taker.UserId, Email = taker.Email };

        // The member is NOT taking anything yet. A shared lock on the questionnaire makes the clone wait for its FOR UPDATE.
        await using var holder = new NpgsqlConnection(Postgres.ConnectionString);
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("SELECT 1 FROM \"Questionnaires\" WHERE \"Id\" = @id FOR SHARE", holder, tx))
        {
            cmd.Parameters.AddWithValue("id", quiz.QuestionnaireId);
            await cmd.ExecuteScalarAsync();
        }
        var cloneTask = Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/questionnaires/{quiz.QuestionnaireId}/versions", asMember, new { }, orgHeader: s.OrgId);
        await Task.Delay(1500);
        Assert.False(cloneTask.IsCompleted, "the clone should be waiting for the questionnaire lock");
        // While it waits, an assignment of the version to the member's own application commits (FOR SHARE is compatible with FOR SHARE).
        Assert.Equal(HttpStatusCode.Created, (await AssignRaw(s, takerApp, quiz.VersionId)).StatusCode);
        await tx.CommitAsync();

        using var clone = await cloneTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.NotFound, clone.StatusCode);
        Assert.DoesNotContain("SECRET_PROMPT_CANARY", await clone.Content.ReadAsStringAsync());
    }

    // ===================== I2 =====================

    [Fact]
    [Trait("finding", "M6-CR-I2")]
    public async Task Concurrent_questionnaire_creation_at_the_cap_yields_exactly_one_201_and_a_final_count_of_100()
    {
        var admin = await CreateSessionAsync();
        var orgId = (await CreateOrgAsync(admin)).Id;
        using (var scope = CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ICurrentTenant>().OrganizationId = orgId;
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            for (var i = 0; i < AssessmentLimits.MaxQuestionnairesPerOrganization - 1; i++)
                db.Questionnaires.Add(new Questionnaire(orgId, admin.UserId, $"Seed {i}", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            Send(HttpMethod.Post, $"/api/organizations/{orgId}/questionnaires", admin, new { title = $"Race {i}", timeLimitMinutes = 10, questions = Questions("Q") }, orgHeader: orgId)));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        using var verify = CreateScope();
        verify.ServiceProvider.GetRequiredService<ICurrentTenant>().OrganizationId = orgId;
        Assert.Equal(100, await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Questionnaires.CountAsync(q => q.ArchivedAt == null));
    }
}
