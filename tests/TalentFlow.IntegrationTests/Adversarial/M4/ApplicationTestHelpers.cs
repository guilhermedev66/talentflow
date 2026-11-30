using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.IntegrationTests.Adversarial.M4;

public abstract class ApplicationAdversarialTestBase(PostgresFixture postgres)
    : AdversarialTestBase(postgres), IAsyncLifetime
{
    protected string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "tf-m4-adv-" + Guid.NewGuid().ToString("N"));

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

    protected sealed record PublishedJobFixture(Session Admin, Guid OrgId, string OrgName, Guid JobId, string JobETag, string JobTitle);
    protected sealed record CandidateFixture(Session Session, Guid ProfileId, string ProfileETag, Guid? ResumeId, Guid? StorageKey);

    protected static byte[] MakeValidPdf(string marker = "m4") =>
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {marker}\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

    protected static object ValidProfileBody(
        string fullName = "Ada Candidate",
        string headline = "Staff Engineer",
        string summary = "Builds secure distributed systems.",
        string phone = "+55 11 98765-4321",
        string visibility = "VisibleToApplied") => new
    {
        fullName,
        headline,
        summary,
        phone,
        city = "Sao Paulo",
        state = "SP",
        country = "Brazil",
        visibility
    };

    protected async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        Session? user,
        object? body = null,
        string? ifMatch = null,
        Guid? orgHeader = null,
        string? idempotencyKey = null)
    {
        using var request = user is null
            ? new HttpRequestMessage(method, path)
            : orgHeader is null
                ? AuthorizedRequest(method, path, user)
                : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (idempotencyKey is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        return await Client.SendAsync(request);
    }

    protected async Task<PublishedJobFixture> CreatePublishedJobAsync(
        Session? admin = null,
        Guid? orgId = null,
        string title = "Senior Backend Engineer",
        DateTimeOffset? closesAt = null)
    {
        admin ??= await CreateSessionAsync();
        var effectiveOrgId = orgId ?? (await CreateOrgAsync(admin)).Id;
        var orgName = await InDbAsync(db => db.Organizations.Where(o => o.Id == effectiveOrgId).Select(o => o.Name).SingleAsync());

        using var created = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs", admin, new
        {
            title,
            description = "Build resilient APIs.",
            location = "Remote",
            workMode = "Remote",
            employmentType = "FullTime",
            seniority = "Senior",
            showSalary = false,
            closesAt
        }, orgHeader: effectiveOrgId);
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"Create job failed: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        var jobId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = created.Headers.ETag!.Tag;

        using var req = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs/{jobId}/requirements", admin,
            new { kind = "Skill", text = "C# and PostgreSQL", isRequired = true, minYears = 3 }, ifMatch: etag, orgHeader: effectiveOrgId);
        Assert.Equal(HttpStatusCode.Created, req.StatusCode);
        etag = req.Headers.ETag!.Tag;

        using var pub = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs/{jobId}/publish", admin,
            new { reason = "open" }, ifMatch: etag, orgHeader: effectiveOrgId);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);
        etag = pub.Headers.ETag!.Tag;

        return new PublishedJobFixture(admin, effectiveOrgId, orgName, jobId, etag, title);
    }

    protected async Task<Session> CreateRecruiterAsync(Session admin, Guid orgId)
    {
        var reg = await RegisterAsync();
        await AddMemberAsync(admin, orgId, reg.Email, "Recruiter");
        var session = await LoginAsync(reg.Email);
        return session with { UserId = reg.Id, Email = reg.Email };
    }

    protected async Task<CandidateFixture> CreateCandidateReadyAsync(
        string visibility = "VisibleToApplied",
        bool withResume = true,
        bool withChildren = true,
        string fullName = "Ada Candidate",
        string phone = "+55 11 98765-4321",
        string resumeFileName = "my-secret-cv.pdf")
    {
        var session = await CreateSessionAsync();
        using var profileRes = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", session,
            ValidProfileBody(fullName: fullName, phone: phone, visibility: visibility));
        Assert.Equal(HttpStatusCode.Created, profileRes.StatusCode);
        var profileId = JsonDocument.Parse(await profileRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var profileTag = profileRes.Headers.ETag!.Tag;

        if (withChildren)
        {
            using var edu = await SendAsync(HttpMethod.Post, "/api/candidates/me/education", session,
                new { institution = "USP", degree = "BSc Computer Science", fieldOfStudy = "CS", startDate = "2015-01-01", endDate = "2019-12-01" });
            Assert.Equal(HttpStatusCode.Created, edu.StatusCode);
            using var exp = await SendAsync(HttpMethod.Post, "/api/candidates/me/experiences", session,
                new { company = "Acme Corp", title = "Senior Engineer", location = "Sao Paulo", startDate = "2020-01-01", description = "Distributed systems." });
            Assert.Equal(HttpStatusCode.Created, exp.StatusCode);
            using var skill = await SendAsync(HttpMethod.Post, "/api/candidates/me/skills", session, new { name = "C#" });
            Assert.Equal(HttpStatusCode.Created, skill.StatusCode);
        }

        Guid? resumeId = null;
        Guid? storageKey = null;
        if (withResume)
        {
            var uploaded = await UploadResumeAsync(session, MakeValidPdf(session.Email), resumeFileName);
            resumeId = uploaded.ResumeId;
            storageKey = uploaded.StorageKey;
        }

        return new CandidateFixture(session, profileId, profileTag, resumeId, storageKey);
    }

    protected async Task<(Guid ResumeId, Guid StorageKey, string ScanStatus)> UploadResumeAsync(
        Session candidate, byte[] pdfBytes, string fileName = "cv.pdf", HttpClient? customClient = null)
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", candidate);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdfBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", fileName);
        request.Content = content;
        using var res = await (customClient ?? Client).SendAsync(request);
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"Upload resume failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetGuid();
        var scanStatus = doc.RootElement.GetProperty("scanStatus").GetString()!;
        var key = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == id).Select(r => r.StorageKey).SingleAsync());
        return (id, key, scanStatus);
    }

    protected async Task<(Guid AppId, string ETag)> ApplySuccessAsync(
        Session candidate, Guid jobId, string? coverLetter = "Excited to contribute.",
        bool shareContactInfo = false, bool shareProfileDetails = false, string? idempotencyKey = null)
    {
        using var res = await SendAsync(HttpMethod.Post, $"/api/jobs/{jobId}/applications", candidate,
            new { coverLetter, shareContactInfo, shareProfileDetails }, idempotencyKey: idempotencyKey);
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"Apply failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        var id = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        return (id, res.Headers.ETag!.Tag);
    }

    protected async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, Session Admin)> CreatePlatformAdminHostAsync()
    {
        var adminEmail = $"platform-admin-{Guid.NewGuid():N}@example.test";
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
}
