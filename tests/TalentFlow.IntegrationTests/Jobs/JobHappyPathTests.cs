using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Jobs;

/// <summary>Basic M3 happy-path coverage against real PostgreSQL. Independent adversarial tests are written separately.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class JobHappyPathTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private static object JobBody(string title = "Backend Engineer") => new
    {
        title, description = "Build and operate APIs.", location = "Sao Paulo", workMode = "Hybrid", employmentType = "FullTime",
        seniority = "Senior", salaryMin = 10000, salaryMax = 15000, currency = "BRL", showSalary = true
    };

    private static readonly object Requirement = new { kind = "Skill", text = "C# and ASP.NET Core", isRequired = true, minYears = 3 };

    private async Task<HttpResponseMessage> OrgSend(HttpMethod method, string path, Session user, Guid orgId, object? body = null, string? ifMatch = null)
    {
        using var request = OrgRequest(method, $"/api/organizations/{orgId}/jobs{path}", user, orgId);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    private async Task<(Guid Id, string ETag)> CreateJobAsync(Session admin, Guid orgId, object? body = null)
    {
        var created = await OrgSend(HttpMethod.Post, "", admin, orgId, body ?? JobBody());
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"create: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        return (id, created.Headers.ETag!.Tag);
    }

    private async Task<string> AddRequirementAsync(Session admin, Guid orgId, Guid jobId, string etag)
    {
        var res = await OrgSend(HttpMethod.Post, $"/{jobId}/requirements", admin, orgId, Requirement, etag);
        Assert.True(res.StatusCode == HttpStatusCode.Created, $"requirement: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return res.Headers.ETag?.Tag ?? (await GetEtag(admin, orgId, jobId));
    }

    private async Task<string> GetEtag(Session admin, Guid orgId, Guid jobId) =>
        (await OrgSend(HttpMethod.Get, $"/{jobId}", admin, orgId)).Headers.ETag!.Tag;

    private async Task<string> TransitionAsync(Session user, Guid orgId, Guid jobId, string action, string etag, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var res = await OrgSend(HttpMethod.Post, $"/{jobId}/{action}", user, orgId, new { reason = "test" }, etag);
        Assert.True(res.StatusCode == expected, $"{action}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return res.Headers.ETag?.Tag ?? string.Empty;
    }

    [Fact]
    public async Task Full_lifecycle_with_history_and_etags()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);

        // Publishing without a requirement is rejected; without If-Match it is 428; with a stale tag 412.
        Assert.Equal(HttpStatusCode.BadRequest, (await OrgSend(HttpMethod.Post, $"/{jobId}/publish", admin, org.Id, null, etag)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await OrgSend(HttpMethod.Post, $"/{jobId}/publish", admin, org.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await OrgSend(HttpMethod.Post, $"/{jobId}/publish", admin, org.Id, null, "\"1\"")).StatusCode);

        etag = await AddRequirementAsync(admin, org.Id, jobId, etag);
        etag = await TransitionAsync(admin, org.Id, jobId, "publish", etag);
        etag = await TransitionAsync(admin, org.Id, jobId, "pause", etag);
        etag = await TransitionAsync(admin, org.Id, jobId, "resume", etag);
        etag = await TransitionAsync(admin, org.Id, jobId, "close", etag);
        // Closed -> pause is an invalid transition.
        await TransitionAsync(admin, org.Id, jobId, "pause", etag, HttpStatusCode.Conflict);
        await TransitionAsync(admin, org.Id, jobId, "archive", etag);

        var history = await OrgSend(HttpMethod.Get, $"/{jobId}/history", admin, org.Id);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        Assert.Contains("no-store", history.Headers.CacheControl?.ToString());
        using var json = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
        Assert.Equal(5, json.RootElement.GetProperty("items").GetArrayLength());

        // There is no DELETE of a job.
        var delete = await OrgSend(HttpMethod.Delete, $"/{jobId}", admin, org.Id);
        Assert.True(delete.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Recruiter_manages_jobs_but_cannot_archive_and_other_org_gets_404()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var recruiterReg = await RegisterAsync();
        await AddMemberAsync(admin, org.Id, recruiterReg.Email, "Recruiter");
        var recruiter = await LoginAsync(recruiterReg.Email) with { UserId = recruiterReg.Id, Email = recruiterReg.Email };

        var (jobId, etag) = await CreateJobAsync(recruiter, org.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgSend(HttpMethod.Post, $"/{jobId}/archive", recruiter, org.Id, null, etag)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await OrgSend(HttpMethod.Post, $"/{jobId}/archive", admin, org.Id, null, etag)).StatusCode);

        var otherAdmin = await CreateSessionAsync();
        var otherOrg = await CreateOrgAsync(otherAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgSend(HttpMethod.Get, $"/{jobId}", otherAdmin, otherOrg.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await OrgSend(HttpMethod.Get, $"/{jobId}", otherAdmin, org.Id)).StatusCode);
        var outsider = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await OrgSend(HttpMethod.Get, "", outsider, org.Id)).StatusCode);
    }

    [Fact]
    public async Task Sensitive_requirement_terms_are_rejected_without_echo()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);
        var res = await OrgSend(HttpMethod.Post, $"/{jobId}/requirements", admin, org.Id,
            new { kind = "Other", text = "Candidatos solteiros com ate 30 anos de idade", isRequired = true }, etag);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.DoesNotContain("solteiros", await res.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Public_search_shows_only_open_jobs_with_allowlisted_fields()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (draftId, _) = await CreateJobAsync(admin, org.Id, JobBody("Hidden Draft Role"));
        var (pubId, pubTag) = await CreateJobAsync(admin, org.Id, new
        {
            title = "Visible Platform Engineer", description = "Public description.", location = "Remote - Brazil", workMode = "Remote",
            employmentType = "FullTime", seniority = "Mid", salaryMin = 5000, salaryMax = 8000, currency = "BRL", showSalary = false
        });
        pubTag = await AddRequirementAsync(admin, org.Id, pubId, pubTag);
        await TransitionAsync(admin, org.Id, pubId, "publish", pubTag);

        var anonymous = await Client.GetAsync("/api/jobs?q=Platform");
        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Contains("max-age=30", anonymous.Headers.CacheControl?.ToString());
        var body = await anonymous.Content.ReadAsStringAsync();
        Assert.Contains("Visible Platform Engineer", body);
        Assert.DoesNotContain("Hidden Draft Role", body);
        foreach (var forbidden in new[] { "createdByUserId", "organizationId", "5000", "8000", "BRL" })
            Assert.DoesNotContain(forbidden, body, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync($"/api/jobs/{pubId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/api/jobs/{draftId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/api/jobs/{Guid.NewGuid()}")).StatusCode);
        // Wildcards and oversized parameters do not break or leak.
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync("/api/jobs?q=%25%5F%27%22")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync($"/api/jobs?q={new string('a', 101)}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync("/api/jobs?pageSize=51")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client.GetAsync("/api/jobs?page=30&pageSize=50")).StatusCode);

        // Pausing removes it from the public view immediately.
        var etag = await GetEtag(admin, org.Id, pubId);
        await TransitionAsync(admin, org.Id, pubId, "pause", etag);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync($"/api/jobs/{pubId}")).StatusCode);
    }

    [Fact]
    public async Task Favorites_are_idempotent_owner_scoped_and_hide_jobs_that_stop_being_public()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);
        etag = await AddRequirementAsync(admin, org.Id, jobId, etag);
        etag = await TransitionAsync(admin, org.Id, jobId, "publish", etag);
        var (draftId, _) = await CreateJobAsync(admin, org.Id, JobBody("Draft Not Public"));

        var candidate = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await Favorite(HttpMethod.Put, candidate, jobId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Favorite(HttpMethod.Put, candidate, jobId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Favorite(HttpMethod.Put, candidate, draftId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Favorite(HttpMethod.Put, candidate, Guid.NewGuid())).StatusCode);

        var list = await Favorite(HttpMethod.Get, candidate, null);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("no-store", list.Headers.CacheControl?.ToString());
        using (var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
            Assert.Equal(1, json.RootElement.GetArrayLength());
        Assert.Equal("[]", (await (await Favorite(HttpMethod.Get, other, null)).Content.ReadAsStringAsync()).Trim());

        await TransitionAsync(admin, org.Id, jobId, "pause", etag);
        var after = await (await Favorite(HttpMethod.Get, candidate, null)).Content.ReadAsStringAsync();
        Assert.Contains("\"available\":false", after.Replace(" ", ""));
        Assert.DoesNotContain("Backend Engineer", after);

        Assert.Equal(HttpStatusCode.NoContent, (await Favorite(HttpMethod.Delete, candidate, jobId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Favorite(HttpMethod.Delete, candidate, jobId)).StatusCode);
    }

    private async Task<HttpResponseMessage> Favorite(HttpMethod method, Session user, Guid? jobId)
    {
        using var request = AuthorizedRequest(method, jobId is null ? "/api/candidates/me/favorites" : $"/api/candidates/me/favorites/{jobId}", user);
        return await Client.SendAsync(request);
    }
}
