using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Pipeline;

/// <summary>Basic M5 happy-path coverage against real PostgreSQL. Independent adversarial tests are written separately.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class PipelineHappyPathTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";

    private sealed record Setup(Session Admin, Guid OrgId, Guid JobId, Dictionary<string, Guid> Stages);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, Session user, object? body = null, string? ifMatch = null, Guid? orgHeader = null)
    {
        using var request = orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    private async Task<Setup> PublishedJobAsync(Session? admin = null, Guid? orgId = null)
    {
        admin ??= await CreateSessionAsync();
        orgId ??= (await CreateOrgAsync(admin)).Id;
        var org = orgId.Value;
        var create = await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs", admin, new
        {
            title = "Backend Engineer", description = "Build APIs.", location = "Remote", workMode = "Remote", employmentType = "FullTime",
            seniority = "Senior", showSalary = false
        }, orgHeader: org);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var jobId = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = create.Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/requirements", admin,
            new { kind = "Skill", text = "C#", isRequired = true }, etag, org)).StatusCode);
        etag = (await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}", admin, orgHeader: org)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"/api/organizations/{org}/jobs/{jobId}/publish", admin, new { }, etag, org)).StatusCode);

        var stages = await Send(HttpMethod.Get, $"/api/organizations/{org}/jobs/{jobId}/stages", admin, orgHeader: org);
        Assert.Equal(HttpStatusCode.OK, stages.StatusCode);
        var map = new Dictionary<string, Guid>();
        using var json = JsonDocument.Parse(await stages.Content.ReadAsStringAsync());
        var items = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement : json.RootElement.GetProperty("items");
        foreach (var s in items.EnumerateArray()) map[s.GetProperty("name").GetString()!] = s.GetProperty("id").GetGuid();
        return new Setup(admin, org, jobId, map);
    }

    private async Task<Session> CandidateAsync(string visibility = "VisibleToApplied")
    {
        var candidate = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Put, "/api/candidates/me/profile", candidate, new
        {
            fullName = "Ada Candidate", headline = "Engineer", summary = "Builds things.", phone = "+55 11 99999-0000", city = "Sao Paulo", state = "SP",
            country = "BR", visibility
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

    private async Task<Guid> ApplyAsync(Session candidate, Setup setup, bool shareDetails = true)
    {
        var res = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { shareContactInfo = shareDetails, shareProfileDetails = shareDetails });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
    }

    private static string AppPath(Setup s, Guid appId) => $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications/{appId}";

    private async Task<string> EtagAsync(Setup s, Guid appId, Session? by = null) =>
        (await Send(HttpMethod.Get, AppPath(s, appId), by ?? s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;

    private async Task<HttpResponseMessage> ActAsync(Setup s, Guid appId, string action, object? body, Session? by = null, string? etag = null) =>
        await Send(HttpMethod.Post, $"{AppPath(s, appId)}/{action}", by ?? s.Admin, body, etag ?? await EtagAsync(s, appId, by), s.OrgId);

    [Fact]
    public async Task New_job_gets_the_seven_stage_template_and_the_application_starts_at_the_first_stage()
    {
        var setup = await PublishedJobAsync();
        Assert.Equal(7, setup.Stages.Count);
        foreach (var name in new[] { "Application", "Resume Screening", "Assessment", "HR Interview", "Technical Interview", "Offer", "Hired" })
            Assert.True(setup.Stages.ContainsKey(name), name);

        var candidate = await CandidateAsync();
        var appId = await ApplyAsync(candidate, setup);
        var detail = JsonDocument.Parse(await (await Send(HttpMethod.Get, AppPath(setup, appId), setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync());
        Assert.Equal(setup.Stages["Application"], detail.RootElement.GetProperty("currentStage").GetProperty("id").GetGuid());
        var kanban = await Send(HttpMethod.Get, $"/api/organizations/{setup.OrgId}/jobs/{setup.JobId}/pipeline", setup.Admin, orgHeader: setup.OrgId);
        Assert.Equal(HttpStatusCode.OK, kanban.StatusCode);
        var body = await kanban.Content.ReadAsStringAsync();
        Assert.Contains("Ada Candidate", body);
        Assert.DoesNotContain(candidate.UserId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("99999", body);
    }

    [Fact]
    public async Task State_machine_rules_are_enforced_by_the_endpoints()
    {
        var setup = await PublishedJobAsync();
        var appId = await ApplyAsync(await CandidateAsync(), setup);
        var s = setup.Stages;

        // Forward by one stage needs no reason; staying put is idempotent.
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "move", new { targetStageId = s["Resume Screening"] })).StatusCode);
        var same = await ActAsync(setup, appId, "move", new { targetStageId = s["Resume Screening"] });
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        // Skipping without a reason is rejected; with FastTrack it works.
        Assert.Equal(HttpStatusCode.BadRequest, (await ActAsync(setup, appId, "move", new { targetStageId = s["Technical Interview"] })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "move", new { targetStageId = s["Technical Interview"], reasonCode = "FastTrack" })).StatusCode);
        // Back more than one stage and moving to Hired are conflicts; back one with a correction is fine.
        Assert.Equal(HttpStatusCode.Conflict, (await ActAsync(setup, appId, "move", new { targetStageId = s["Assessment"], reasonCode = "Correction" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ActAsync(setup, appId, "move", new { targetStageId = s["Hired"], reasonCode = "FastTrack" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "move", new { targetStageId = s["HR Interview"], reasonCode = "Correction" })).StatusCode);
        // A stage that does not belong to this job is a uniform 404; a missing or stale If-Match is 428 / 412.
        Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(setup, appId, "move", new { targetStageId = Guid.NewGuid() })).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Post, $"{AppPath(setup, appId)}/move", setup.Admin, new { targetStageId = s["Offer"] }, null, setup.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await ActAsync(setup, appId, "move", new { targetStageId = s["Offer"], reasonCode = "FastTrack" }, etag: "\"1\"")).StatusCode);
    }

    [Fact]
    public async Task Reject_reopen_and_hire_follow_the_roles_and_the_candidate_view_hides_internal_data()
    {
        var setup = await PublishedJobAsync();
        var recruiterReg = await RegisterAsync();
        await AddMemberAsync(setup.Admin, setup.OrgId, recruiterReg.Email, "Recruiter");
        var recruiter = await LoginAsync(recruiterReg.Email) with { UserId = recruiterReg.Id, Email = recruiterReg.Email };
        var s = setup.Stages;
        var candidate = await CandidateAsync();
        var appId = await ApplyAsync(candidate, setup);

        Assert.Equal(HttpStatusCode.BadRequest, (await ActAsync(setup, appId, "reject", new { }, recruiter)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "reject", new { reasonCode = "RequirementsNotMet", note = "internal note" }, recruiter)).StatusCode);

        // Rejected is shown as Closed, without reasons, notes or recruiter names; the candidate cannot withdraw anymore.
        var view = await Send(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", candidate);
        var viewBody = await view.Content.ReadAsStringAsync();
        Assert.Contains("Closed", viewBody);
        foreach (var forbidden in new[] { "RequirementsNotMet", "internal note", "reasonCode", "displayName", recruiterReg.Email })
            Assert.DoesNotContain(forbidden, viewBody, StringComparison.OrdinalIgnoreCase);
        var withdraw = await Send(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", candidate, new { }, view.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.Conflict, withdraw.StatusCode);

        // Details and contact are hidden for a rejected application; reopening is Admin-only (a Recruiter gets 404).
        var rejectedDetail = await (await Send(HttpMethod.Get, AppPath(setup, appId), setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("99999", rejectedDetail);
        Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(setup, appId, "reopen", new { reasonCode = "Reconsidered" }, recruiter)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "reopen", new { reasonCode = "Reconsidered" })).StatusCode);

        // Hire: a Recruiter gets 404, the Admin can only hire from the Offer stage.
        Assert.Equal(HttpStatusCode.Conflict, (await ActAsync(setup, appId, "hire", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "move", new { targetStageId = s["Offer"], reasonCode = "FastTrack" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ActAsync(setup, appId, "hire", null, recruiter)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(setup, appId, "hire", null)).StatusCode);
        var hiredBody = await (await Send(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", candidate)).Content.ReadAsStringAsync();
        Assert.Contains("Hired", hiredBody);
        // A hired application still shows consented details to the organization.
        Assert.Contains("99999", await (await Send(HttpMethod.Get, AppPath(setup, appId), setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync());
        // Hired is terminal.
        Assert.Equal(HttpStatusCode.Conflict, (await ActAsync(setup, appId, "reject", new { reasonCode = "PositionFilled" })).StatusCode);
    }

    [Fact]
    public async Task Stage_configuration_respects_invariants_and_protects_used_stages()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var setup = await PublishedJobAsync(admin, org.Id);
        var basePath = $"/api/organizations/{setup.OrgId}/jobs/{setup.JobId}/stages";
        // Published jobs are not configurable: pause first.
        var jobTag = (await Send(HttpMethod.Get, $"/api/organizations/{setup.OrgId}/jobs/{setup.JobId}", admin, orgHeader: setup.OrgId)).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, basePath, admin, new { name = "Panel", kind = "Interview", visibleToCandidate = true, position = 5 }, jobTag, setup.OrgId)).StatusCode);
        var pause = await Send(HttpMethod.Post, $"/api/organizations/{setup.OrgId}/jobs/{setup.JobId}/pause", admin, new { }, jobTag, setup.OrgId);
        Assert.Equal(HttpStatusCode.OK, pause.StatusCode);
        jobTag = pause.Headers.ETag!.Tag;

        var add = await Send(HttpMethod.Post, basePath, admin, new { name = "Panel", kind = "Interview", visibleToCandidate = true, position = 5 }, jobTag, setup.OrgId);
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        jobTag = add.Headers.ETag!.Tag;
        // A duplicate name (case-insensitive) is rejected by the pipeline invariants.
        var duplicate = await Send(HttpMethod.Post, basePath, admin, new { name = "panel", kind = "Interview", visibleToCandidate = true, position = 5 }, jobTag, setup.OrgId);
        Assert.True(duplicate.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, $"duplicate stage name returned {(int)duplicate.StatusCode}");

        var stages = JsonDocument.Parse(await (await Send(HttpMethod.Get, basePath, admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync());
        var items = stages.RootElement.ValueKind == JsonValueKind.Array ? stages.RootElement : stages.RootElement.GetProperty("items");
        Assert.Equal(8, items.GetArrayLength());
        var panelId = items.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Panel").GetProperty("id").GetGuid();
        jobTag = (await Send(HttpMethod.Get, $"/api/organizations/{setup.OrgId}/jobs/{setup.JobId}", admin, orgHeader: setup.OrgId)).Headers.ETag!.Tag;

        // Fixed stages cannot be removed; an unused custom stage can.
        var fixedDelete = await Send(HttpMethod.Delete, $"{basePath}/{setup.Stages["Offer"]}", admin, null, jobTag, setup.OrgId);
        Assert.Equal(HttpStatusCode.Conflict, fixedDelete.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"{basePath}/{panelId}", admin, null, jobTag, setup.OrgId)).StatusCode);
    }

    [Fact]
    public async Task Evaluations_use_anti_anchoring_and_author_notes_stay_private()
    {
        var setup = await PublishedJobAsync();
        var aReg = await RegisterAsync();
        var bReg = await RegisterAsync();
        await AddMemberAsync(setup.Admin, setup.OrgId, aReg.Email, "Recruiter");
        await AddMemberAsync(setup.Admin, setup.OrgId, bReg.Email, "Recruiter");
        var a = await LoginAsync(aReg.Email) with { UserId = aReg.Id, Email = aReg.Email };
        var b = await LoginAsync(bReg.Email) with { UserId = bReg.Id, Email = bReg.Email };
        var appId = await ApplyAsync(await CandidateAsync(), setup);
        var stage = setup.Stages["Application"];
        var basePath = AppPath(setup, appId);

        var created = await Send(HttpMethod.Post, $"{basePath}/evaluations", a, new
        {
            stageId = stage, recommendation = "StrongYes", criteriaScores = new[] { new { criterion = "Skills", score = 5 } }, comment = "Very strong candidate."
        }, orgHeader: setup.OrgId);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"{basePath}/evaluations", a, new { stageId = stage, recommendation = "No" }, orgHeader: setup.OrgId)).StatusCode);

        // B cannot see A's evaluation before submitting their own; after submitting, B sees it; the Admin always sees it.
        Assert.DoesNotContain("Very strong candidate.", await (await Send(HttpMethod.Get, $"{basePath}/evaluations", b, orgHeader: setup.OrgId)).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"{basePath}/evaluations", b, new { stageId = stage, recommendation = "No", comment = "Not convinced." }, orgHeader: setup.OrgId)).StatusCode);
        Assert.Contains("Very strong candidate.", await (await Send(HttpMethod.Get, $"{basePath}/evaluations", b, orgHeader: setup.OrgId)).Content.ReadAsStringAsync());
        var adminView = await (await Send(HttpMethod.Get, $"{basePath}/evaluations", setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync();
        Assert.Contains("Very strong candidate.", adminView);
        Assert.Contains("Not convinced.", adminView);

        // Notes: an Author note is readable only by its author (not even by the Admin); a Team note is shared.
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"{basePath}/notes", a, new { text = "PRIVATE-A-NOTE", visibility = "Author" }, orgHeader: setup.OrgId)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, $"{basePath}/notes", a, new { text = "TEAM-A-NOTE", visibility = "Team" }, orgHeader: setup.OrgId)).StatusCode);
        var adminNotes = await (await Send(HttpMethod.Get, $"{basePath}/notes", setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync();
        Assert.Contains("TEAM-A-NOTE", adminNotes);
        Assert.DoesNotContain("PRIVATE-A-NOTE", adminNotes);
        Assert.Contains("PRIVATE-A-NOTE", await (await Send(HttpMethod.Get, $"{basePath}/notes", a, orgHeader: setup.OrgId)).Content.ReadAsStringAsync());
    }
}
