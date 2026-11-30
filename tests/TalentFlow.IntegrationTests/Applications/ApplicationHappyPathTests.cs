using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Applications;

/// <summary>Basic M4 happy-path coverage against real PostgreSQL. Independent adversarial tests are written separately.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class ApplicationHappyPathTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";

    private static object ProfileBody(string visibility = "VisibleToApplied") => new
    {
        fullName = "Ada Candidate", headline = "Engineer", summary = "Builds things.", phone = "+55 11 99999-0000",
        city = "Sao Paulo", state = "SP", country = "BR", visibility
    };

    private sealed record Setup(Session Admin, Guid OrgId, Guid JobId);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, Session user, object? body = null, string? ifMatch = null,
        Guid? orgHeader = null, string? idempotencyKey = null)
    {
        using var request = orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (idempotencyKey is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        return await Client.SendAsync(request);
    }

    private async Task<Setup> PublishedJobAsync()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var create = await Send(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs", admin, new
        {
            title = "Backend Engineer", description = "Build APIs.", location = "Remote", workMode = "Remote", employmentType = "FullTime",
            seniority = "Senior", showSalary = false
        }, orgHeader: org.Id);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var jobId = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = create.Headers.ETag!.Tag;
        var req = await Send(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{jobId}/requirements", admin,
            new { kind = "Skill", text = "C#", isRequired = true }, etag, org.Id);
        Assert.Equal(HttpStatusCode.Created, req.StatusCode);
        etag = (await Send(HttpMethod.Get, $"/api/organizations/{org.Id}/jobs/{jobId}", admin, orgHeader: org.Id)).Headers.ETag!.Tag;
        var publish = await Send(HttpMethod.Post, $"/api/organizations/{org.Id}/jobs/{jobId}/publish", admin, new { }, etag, org.Id);
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        return new Setup(admin, org.Id, jobId);
    }

    private async Task<Session> CandidateWithResumeAsync(string visibility = "VisibleToApplied", bool withResume = true)
    {
        var candidate = await CreateSessionAsync();
        var profile = await Send(HttpMethod.Put, "/api/candidates/me/profile", candidate, ProfileBody(visibility));
        Assert.Equal(HttpStatusCode.Created, profile.StatusCode);
        await Send(HttpMethod.Post, "/api/candidates/me/skills", candidate, new { name = "C#" });
        if (withResume)
        {
            using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", candidate);
            var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(Encoding.ASCII.GetBytes(Pdf));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            content.Add(file, "file", "cv.pdf");
            request.Content = content;
            Assert.Equal(HttpStatusCode.Created, (await Client.SendAsync(request)).StatusCode);
        }
        return candidate;
    }

    private static string ApplicationsPath(Setup s) => $"/api/organizations/{s.OrgId}/jobs/{s.JobId}/applications";

    [Fact]
    public async Task Apply_requires_a_resume_and_an_open_job_and_rejects_duplicates()
    {
        var setup = await PublishedJobAsync();
        var noResume = await CandidateWithResumeAsync(withResume: false);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", noResume, new { })).StatusCode);

        var candidate = await CandidateWithResumeAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/jobs/{Guid.NewGuid()}/applications", candidate, new { })).StatusCode);
        var first = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { coverLetter = "Hello" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.NotNull(first.Headers.ETag);
        var second = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("application_already_exists", await second.Content.ReadAsStringAsync());

        // Anonymous callers are rejected and the organization's own admin cannot apply to its own job.
        using (var anonymous = await Client.PostAsJsonAsync($"/api/jobs/{setup.JobId}/applications", new { }))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var self = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", setup.Admin, new { });
        Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        Assert.Contains("self_application", await self.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Idempotency_key_replays_the_same_application_and_rejects_a_different_body()
    {
        var setup = await PublishedJobAsync();
        var candidate = await CandidateWithResumeAsync();
        var key = Guid.NewGuid().ToString("N");
        var first = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { coverLetter = "Hi" }, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstId = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var replay = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { coverLetter = "Hi" }, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(firstId, JsonDocument.Parse(await replay.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());
        Assert.Equal((HttpStatusCode)422, (await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate,
            new { coverLetter = "Different" }, idempotencyKey: key)).StatusCode);
    }

    [Fact]
    public async Task Snapshot_consent_and_visibility_rules_are_applied_when_the_recruiter_reads()
    {
        var setup = await PublishedJobAsync();
        var candidate = await CandidateWithResumeAsync();
        var apply = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate,
            new { coverLetter = "Hello", shareContactInfo = true, shareProfileDetails = true });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var list = await Send(HttpMethod.Get, ApplicationsPath(setup), setup.Admin, orgHeader: setup.OrgId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listBody = await list.Content.ReadAsStringAsync();
        Assert.Contains("Ada Candidate", listBody);
        foreach (var forbidden in new[] { "candidateUserId", candidate.UserId.ToString(), "99999", candidate.Email })
            Assert.DoesNotContain(forbidden, listBody, StringComparison.OrdinalIgnoreCase);

        var detail = await Send(HttpMethod.Get, $"{ApplicationsPath(setup)}/{appId}", setup.Admin, orgHeader: setup.OrgId);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var detailBody = await detail.Content.ReadAsStringAsync();
        Assert.DoesNotContain(candidate.UserId.ToString(), detailBody, StringComparison.OrdinalIgnoreCase);
        using (var json = JsonDocument.Parse(detailBody))
        {
            Assert.True(json.RootElement.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.Object);
            Assert.True(json.RootElement.TryGetProperty("contact", out var c) && c.ValueKind == JsonValueKind.Object);
        }

        // Profile goes Private afterwards: Details are hidden in new reads, Core and the stored snapshot remain.
        var profile = await Send(HttpMethod.Get, "/api/candidates/me/profile", candidate);
        var put = await Send(HttpMethod.Put, "/api/candidates/me/profile", candidate, ProfileBody("Private"), profile.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var hidden = await (await Send(HttpMethod.Get, $"{ApplicationsPath(setup)}/{appId}", setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync();
        using (var json = JsonDocument.Parse(hidden))
        {
            Assert.True(!json.RootElement.TryGetProperty("details", out var d) || d.ValueKind == JsonValueKind.Null);
            Assert.Contains("Ada Candidate", hidden);
        }

        // Private profile cannot share details; the candidate sees their own full snapshot.
        var other = await CandidateWithResumeAsync("Private");
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", other,
            new { shareProfileDetails = true })).StatusCode);
        var own = await Send(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", candidate);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Contains("Builds things.", await own.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Withdraw_orders_checks_is_idempotent_and_hides_details_from_the_recruiter()
    {
        var setup = await PublishedJobAsync();
        var candidate = await CandidateWithResumeAsync();
        var other = await CandidateWithResumeAsync();
        var apply = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { shareContactInfo = true, shareProfileDetails = true });
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = apply.Headers.ETag!.Tag;
        var path = $"/api/candidates/me/applications/{appId}/withdraw";

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, path, other, new { }, etag)).StatusCode);      // not the owner
        Assert.Equal((HttpStatusCode)428, (await Send(HttpMethod.Post, path, candidate, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(HttpMethod.Post, path, candidate, new { }, "\"1\"")).StatusCode);
        var done = await Send(HttpMethod.Post, path, candidate, new { reason = "changed my mind" }, etag);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var again = await Send(HttpMethod.Post, path, candidate, new { }, done.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        // A recruiter cannot withdraw on the candidate's behalf, and a withdrawn candidate cannot re-apply.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, path, setup.Admin, new { }, etag)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { })).StatusCode);

        var detail = await (await Send(HttpMethod.Get, $"{ApplicationsPath(setup)}/{appId}", setup.Admin, orgHeader: setup.OrgId)).Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(detail);
        Assert.Equal("Withdrawn", json.RootElement.GetProperty("status").GetString());
        Assert.True(!json.RootElement.TryGetProperty("details", out var d) || d.ValueKind == JsonValueKind.Null);
        Assert.True(!json.RootElement.TryGetProperty("contact", out var c) || c.ValueKind == JsonValueKind.Null);
        using var events = JsonDocument.Parse(await (await Send(HttpMethod.Get, "/api/candidates/me/applications", candidate)).Content.ReadAsStringAsync());
        Assert.Equal(1, events.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Recruiter_resume_download_is_scoped_to_the_owning_organization_and_has_hardened_headers()
    {
        var setup = await PublishedJobAsync();
        var candidate = await CandidateWithResumeAsync();
        var apply = await Send(HttpMethod.Post, $"/api/jobs/{setup.JobId}/applications", candidate, new { });
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var download = await Send(HttpMethod.Get, $"{ApplicationsPath(setup)}/{appId}/resume", setup.Admin, orgHeader: setup.OrgId);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", download.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", download.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("no-store", download.Headers.CacheControl?.ToString());
        Assert.Equal(Pdf, await download.Content.ReadAsStringAsync());

        // Another organization's admin gets a uniform 404 on list, detail and resume.
        var otherAdmin = await CreateSessionAsync();
        var otherOrg = await CreateOrgAsync(otherAdmin);
        foreach (var path in new[] { ApplicationsPath(setup), $"{ApplicationsPath(setup)}/{appId}", $"{ApplicationsPath(setup)}/{appId}/resume" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, path, otherAdmin, orgHeader: otherOrg.Id)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, path, otherAdmin, orgHeader: setup.OrgId)).StatusCode);
        }
        // A candidate cannot use the recruiter routes either.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, ApplicationsPath(setup), candidate, orgHeader: setup.OrgId)).StatusCode);

        // The candidate deleting the resume does not break the retained application download.
        var resumes = JsonDocument.Parse(await (await Send(HttpMethod.Get, "/api/candidates/me/resumes", candidate)).Content.ReadAsStringAsync());
        var resumeId = resumes.RootElement[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/candidates/me/resumes/{resumeId}", candidate)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"{ApplicationsPath(setup)}/{appId}/resume", setup.Admin, orgHeader: setup.OrgId)).StatusCode);
    }
}
