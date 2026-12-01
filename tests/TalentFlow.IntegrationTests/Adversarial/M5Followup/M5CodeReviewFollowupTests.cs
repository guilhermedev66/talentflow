using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace TalentFlow.IntegrationTests.Adversarial.M5Followup;

/// <summary>Regression tests for docs/security/M5_CODE_REVIEW.md I1 (own application in lists/Kanban/counts) and I2 (comma-combined enums).</summary>
[Collection(AdversarialCollection.Name)]
public sealed class M5CodeReviewFollowupTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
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

    private async Task<HttpResponseMessage> ActAsync(Setup s, Guid appId, string action, object? body)
    {
        var etag = (await Send(HttpMethod.Get, AppPath(s, appId), s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        return await Send(HttpMethod.Post, $"{AppPath(s, appId)}/{action}", s.Admin, body, etag, s.OrgId);
    }

    // ===================== I1 =====================

    [Fact]
    [Trait("finding", "M5-CR-I1")]
    public async Task A_candidate_later_added_as_member_never_sees_their_own_application_in_the_kanban_the_list_or_the_stage_counts()
    {
        var s = await JobAsync();
        var candidate = await CandidateAsync();
        var apply = await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true });
        var ownId = (await Json(apply)).GetProperty("id").GetGuid();
        // A second, unrelated candidate: proves the endpoints still list everyone else.
        var other = await CandidateAsync();
        var otherId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", other, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        // Into a stage hidden from the candidate.
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(s, ownId, "move", new { targetStageId = s.Stages["Resume Screening"] })).StatusCode);

        await AddMemberAsync(s.Admin, s.OrgId, candidate.Email, "Recruiter");
        var asMember = await LoginAsync(candidate.Email) with { UserId = candidate.UserId, Email = candidate.Email };
        var basePath = $"/api/organizations/{s.OrgId}/jobs/{s.JobId}";

        foreach (var path in new[] { $"{basePath}/pipeline", $"{basePath}/pipeline?pageSize=50", $"{basePath}/applications" })
        {
            var body = await (await Send(HttpMethod.Get, path, asMember, orgHeader: s.OrgId)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(ownId.ToString(), body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(otherId.ToString(), body, StringComparison.OrdinalIgnoreCase);   // everybody else is still listed
        }
        // The count of the hidden stage does not reveal the member's own placement.
        var kanban = await Json(await Send(HttpMethod.Get, $"{basePath}/pipeline", asMember, orgHeader: s.OrgId));
        var screening = kanban.GetProperty("stages").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Resume Screening");
        Assert.Equal(0, screening.GetProperty("count").GetInt32());
        var stageList = await Json(await Send(HttpMethod.Get, $"{basePath}/stages", asMember, orgHeader: s.OrgId));
        Assert.Equal(0, stageList.EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Resume Screening").GetProperty("applicationCount").GetInt32());

        // The internal Rejected status is not reachable either.
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(s, ownId, "reject", new { reasonCode = "RequirementsNotMet" })).StatusCode);
        foreach (var path in new[] { $"{basePath}/pipeline?status=Rejected", $"{basePath}/applications?status=Rejected" })
            Assert.DoesNotContain(ownId.ToString(), await (await Send(HttpMethod.Get, path, asMember, orgHeader: s.OrgId)).Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        // An administrator who is not that candidate still sees the application.
        Assert.Contains(ownId.ToString(), await (await Send(HttpMethod.Get, $"{basePath}/applications?status=Rejected", s.Admin, orgHeader: s.OrgId)).Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    // ===================== I2 =====================

    [Fact]
    [Trait("finding", "M5-CR-I2")]
    public async Task Comma_combined_and_numeric_enum_strings_are_rejected_everywhere_enums_are_parsed()
    {
        var s = await JobAsync();
        var candidate = await CandidateAsync();
        var appId = (await Json(await Send(HttpMethod.Post, $"/api/jobs/{s.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true }))).GetProperty("id").GetGuid();
        var basePath = $"/api/organizations/{s.OrgId}/jobs/{s.JobId}";
        var violations = new List<string>();
        async Task Expect400(string label, Task<HttpResponseMessage> call)
        {
            using var res = await call;
            if (res.StatusCode != HttpStatusCode.BadRequest) violations.Add($"{label} -> {(int)res.StatusCode}");
        }

        foreach (var bad in new[] { "Active, Withdrawn", "Active,Withdrawn", "Active ,Rejected", "1", "+1" })
        {
            var q = Uri.EscapeDataString(bad);
            await Expect400($"GET pipeline?status='{bad}'", Send(HttpMethod.Get, $"{basePath}/pipeline?status={q}", s.Admin, orgHeader: s.OrgId));
            await Expect400($"GET applications?status='{bad}'", Send(HttpMethod.Get, $"{basePath}/applications?status={q}", s.Admin, orgHeader: s.OrgId));
            await Expect400($"GET candidate applications?status='{bad}'", Send(HttpMethod.Get, $"/api/candidates/me/applications?status={q}", candidate));
        }
        await Expect400("POST evaluations 'StrongNo, No'", Send(HttpMethod.Post, $"{AppPath(s, appId)}/evaluations", s.Admin,
            new { stageId = s.Stages["Application"], recommendation = "StrongNo, No" }, orgHeader: s.OrgId));
        await Expect400("POST notes visibility 'Author, Team'", Send(HttpMethod.Post, $"{AppPath(s, appId)}/notes", s.Admin, new { text = "x", visibility = "Author, Team" }, orgHeader: s.OrgId));
        await Expect400("POST reject 'RequirementsNotMet, PositionFilled'", ActAsync(s, appId, "reject", new { reasonCode = "RequirementsNotMet, PositionFilled" }));
        var jobEtag = (await Send(HttpMethod.Get, basePath, s.Admin, orgHeader: s.OrgId)).Headers.ETag!.Tag;
        // stage kind: the job is Published, so a configuration error would be 409; the kind is validated first and must be a 400 either way.
        await Expect400("POST stages kind 'Application, ResumeScreening'", Send(HttpMethod.Post, $"{basePath}/stages", s.Admin,
            new { name = "X", kind = "Application, ResumeScreening", visibleToCandidate = true, position = 2 }, jobEtag, s.OrgId));
        foreach (var role in new[] { "Recruiter, OrganizationAdmin", "1", "+1", "2", "OrganizationAdmin" })
            await Expect400($"POST invitations role '{role}'", Send(HttpMethod.Post, $"/api/organizations/{s.OrgId}/invitations", s.Admin,
                new { email = $"nobody-{Guid.NewGuid():N}@example.test", role }, orgHeader: s.OrgId));
        await Expect400("PUT profile visibility 'Private, VisibleToApplied'", Send(HttpMethod.Put, "/api/candidates/me/profile", candidate, new
        {
            fullName = "Ada Candidate", headline = "Engineer", summary = "x", phone = "+55 11 99999-0000", city = "Sao Paulo", state = "SP", country = "BR",
            visibility = "Private, VisibleToApplied"
        }));

        Assert.True(violations.Count == 0, "Enum strings accepted:\n- " + string.Join("\n- ", violations));
    }
}
