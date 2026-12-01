using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace TalentFlow.IntegrationTests.Adversarial.M5;

public abstract class PipelineAdversarialTestBase(PostgresFixture postgres)
    : AdversarialTestBase(postgres), IAsyncLifetime
{
    protected string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "tf-m5-adv-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Storage:Root", StorageRoot);
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        try { if (Directory.Exists(StorageRoot)) Directory.Delete(StorageRoot, recursive: true); }
        catch { /* best effort cleanup */ }
    }

    protected sealed record StageDto(Guid Id, string Name, int Order, string Kind, bool VisibleToCandidate, int ApplicationCount);
    protected sealed record JobFixture(Session Admin, Guid OrgId, Guid JobId, string JobETag, Dictionary<string, StageDto> Stages);
    protected sealed record CandidateFixture(Session Session, Guid ProfileId, string ProfileETag, Guid ResumeId);

    protected static byte[] MakeValidPdf(string marker = "m5") =>
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {marker}\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

    protected async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        Session? user,
        object? body = null,
        string? ifMatch = null,
        Guid? orgHeader = null)
    {
        using var request = user is null
            ? new HttpRequestMessage(method, path)
            : orgHeader is null
                ? AuthorizedRequest(method, path, user)
                : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    protected async Task<Session> CreateRecruiterAsync(Session admin, Guid orgId, string? email = null, string? displayName = null)
    {
        var reg = await RegisterWithNameAsync(email, displayName ?? "Recruiter User");
        await AddMemberAsync(admin, orgId, reg.Email, "Recruiter");
        var session = await LoginAsync(reg.Email);
        return session with { UserId = reg.Id, Email = reg.Email };
    }

    protected async Task<Session> CreateSecondAdminAsync(Session admin, Guid orgId, string? displayName = null)
    {
        var reg = await RegisterWithNameAsync(null, displayName ?? "Second Admin");
        await AddMemberAsync(admin, orgId, reg.Email, "OrganizationAdmin");
        var session = await LoginAsync(reg.Email);
        return session with { UserId = reg.Id, Email = reg.Email };
    }

    protected async Task<(Guid Id, string Email)> RegisterWithNameAsync(string? email = null, string displayName = "Adversarial QA")
    {
        email ??= $"qa-m5-{Guid.NewGuid():N}@example.test";
        var response = await Client.PostAsJsonAsync("/api/auth/register", new
        {
            email,
            password = "correct horse battery staple",
            displayName
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("id").GetGuid(), email);
    }

    protected async Task<JobFixture> CreateJobAsync(
        Session? admin = null,
        Guid? orgId = null,
        bool publish = true,
        string title = "Senior Backend Engineer")
    {
        admin ??= await CreateSessionAsync();
        var effectiveOrgId = orgId ?? (await CreateOrgAsync(admin)).Id;

        using var created = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs", admin, new
        {
            title,
            description = "Build resilient APIs.",
            location = "Remote",
            workMode = "Remote",
            employmentType = "FullTime",
            seniority = "Senior",
            showSalary = false
        }, orgHeader: effectiveOrgId);
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"Create job failed: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        var jobId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = created.Headers.ETag!.Tag;

        using var req = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs/{jobId}/requirements", admin,
            new { kind = "Skill", text = "C# and PostgreSQL", isRequired = true, minYears = 3 }, ifMatch: etag, orgHeader: effectiveOrgId);
        Assert.Equal(HttpStatusCode.Created, req.StatusCode);
        etag = req.Headers.ETag!.Tag;

        if (publish)
        {
            using var pub = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs/{jobId}/publish", admin,
                new { reason = "open" }, ifMatch: etag, orgHeader: effectiveOrgId);
            Assert.Equal(HttpStatusCode.OK, pub.StatusCode);
            etag = pub.Headers.ETag!.Tag;
        }

        var (stages, stageTag) = await GetStagesAsync(admin, effectiveOrgId, jobId);
        return new JobFixture(admin, effectiveOrgId, jobId, stageTag, stages.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase));
    }

    protected async Task<(List<StageDto> Stages, string JobETag)> GetStagesAsync(Session user, Guid orgId, Guid jobId)
    {
        using var res = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgId}/jobs/{jobId}/stages", user, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AssertNoStore(res);
        var list = new List<StageDto>();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            list.Add(new StageDto(
                s.GetProperty("id").GetGuid(),
                s.GetProperty("name").GetString()!,
                s.GetProperty("order").GetInt32(),
                s.GetProperty("kind").GetString()!,
                s.GetProperty("visibleToCandidate").GetBoolean(),
                s.GetProperty("applicationCount").GetInt32()));
        }
        return (list, res.Headers.ETag!.Tag);
    }

    protected async Task<string> TransitionJobAsync(JobFixture job, string action, string? etag = null)
    {
        var currentTag = etag ?? await GetJobETagAsync(job.Admin, job.OrgId, job.JobId);
        using var res = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/{action}",
            job.Admin, new { reason = action }, ifMatch: currentTag, orgHeader: job.OrgId);
        Assert.True(res.StatusCode == HttpStatusCode.OK,
            $"Job {action} failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return res.Headers.ETag!.Tag;
    }

    protected async Task<string> GetJobETagAsync(Session user, Guid orgId, Guid jobId)
    {
        using var res = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgId}/jobs/{jobId}", user, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return res.Headers.ETag!.Tag;
    }

    protected async Task<CandidateFixture> CreateCandidateReadyAsync(
        string visibility = "VisibleToApplied",
        string fullName = "Ada Candidate",
        string headline = "Staff Engineer",
        string phone = "+55 11 98765-4321",
        string city = "Sao Paulo",
        string state = "SP",
        string country = "Brazil")
    {
        var session = await CreateSessionAsync();
        using var profileRes = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", session, new
        {
            fullName,
            headline,
            summary = "Builds secure distributed systems.",
            phone,
            city,
            state,
            country,
            visibility
        });
        Assert.Equal(HttpStatusCode.Created, profileRes.StatusCode);
        var profileId = JsonDocument.Parse(await profileRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var profileTag = profileRes.Headers.ETag!.Tag;

        using var edu = await SendAsync(HttpMethod.Post, "/api/candidates/me/education", session,
            new { institution = "USP", degree = "BSc Computer Science", fieldOfStudy = "CS", startDate = "2015-01-01", endDate = "2019-12-01" });
        Assert.Equal(HttpStatusCode.Created, edu.StatusCode);

        using var skill = await SendAsync(HttpMethod.Post, "/api/candidates/me/skills", session, new { name = "C#" });
        Assert.Equal(HttpStatusCode.Created, skill.StatusCode);

        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", session);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(MakeValidPdf(session.Email));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", "cv.pdf");
        request.Content = content;
        using var upRes = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, upRes.StatusCode);
        var resumeId = JsonDocument.Parse(await upRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        return new CandidateFixture(session, profileId, profileTag, resumeId);
    }

    protected async Task<string> SetProfileVisibilityAsync(CandidateFixture candidate, string visibility, string? currentETag = null)
    {
        var tag = currentETag;
        if (tag is null)
        {
            using var get = await SendAsync(HttpMethod.Get, "/api/candidates/me/profile", candidate.Session);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            tag = get.Headers.ETag!.Tag;
        }
        using var put = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", candidate.Session, new
        {
            fullName = "Ada Candidate",
            headline = "Staff Engineer",
            summary = "Builds secure distributed systems.",
            phone = "+55 11 98765-4321",
            city = "Sao Paulo",
            state = "SP",
            country = "Brazil",
            visibility
        }, ifMatch: tag);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        return put.Headers.ETag!.Tag;
    }

    protected async Task<(Guid AppId, string ETag)> ApplySuccessAsync(
        Session candidate, Guid jobId, bool shareContactInfo = true, bool shareProfileDetails = true, string? coverLetter = "Excited to contribute.")
    {
        using var res = await SendAsync(HttpMethod.Post, $"/api/jobs/{jobId}/applications", candidate,
            new { coverLetter, shareContactInfo, shareProfileDetails });
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"Apply failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        var id = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        return (id, res.Headers.ETag!.Tag);
    }

    protected static string AppPath(Guid orgId, Guid jobId, Guid appId) =>
        $"/api/organizations/{orgId}/jobs/{jobId}/applications/{appId}";

    protected async Task<string> GetRecruiterAppETagAsync(Session user, Guid orgId, Guid jobId, Guid appId)
    {
        using var res = await SendAsync(HttpMethod.Get, AppPath(orgId, jobId, appId), user, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AssertNoStore(res);
        return res.Headers.ETag!.Tag;
    }

    protected async Task<string> GetCandidateAppETagAsync(Session candidate, Guid appId)
    {
        using var res = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", candidate);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AssertNoStore(res);
        return res.Headers.ETag!.Tag;
    }

    protected async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, Session Admin)> CreatePlatformAdminHostAsync()
    {
        var adminEmail = $"platform-admin-m5-{Guid.NewGuid():N}@example.test";
        var adminPassword = "platform admin secret passphrase";
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.UseSetting("Storage:Root", StorageRoot);
            builder.UseSetting("Seed:PlatformAdmin:Email", adminEmail);
            builder.UseSetting("Seed:PlatformAdmin:Password", adminPassword);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience,
                ["Storage:Root"] = StorageRoot,
                ["Seed:PlatformAdmin:Email"] = adminEmail,
                ["Seed:PlatformAdmin:Password"] = adminPassword
            }));
        });
        var client = factory.CreateClient();
        var loginRes = await client.PostAsJsonAsync("/api/auth/login", new { email = adminEmail, password = adminPassword });
        Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        var session = await ReadSessionAsync(loginRes);
        return (factory, client, session with { Email = adminEmail });
    }

    protected static void AssertNoStore(HttpResponseMessage response)
    {
        var cc = response.Headers.CacheControl?.ToString();
        Assert.NotNull(cc);
        Assert.Contains("no-store", cc, StringComparison.OrdinalIgnoreCase);
    }

    protected static void AssertProblemJson(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        AssertNoStore(response);
    }

    protected static async Task AssertProblemCodeAsync(HttpResponseMessage response, HttpStatusCode expected, string expectedCode)
    {
        AssertProblemJson(response, expected);
        var raw = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        Assert.True(doc.RootElement.TryGetProperty("code", out var codeEl),
            $"Expected 'code' property in ProblemDetails, got: {raw}");
        Assert.Equal(expectedCode, codeEl.GetString());
    }
}
