using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TalentFlow.IntegrationTests.Adversarial.M7;

public sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
    public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    public void Set(DateTimeOffset value) => Interlocked.Exchange(ref _utcTicks, value.UtcTicks);
}

public abstract class InterviewAdversarialTestBase(PostgresFixture postgres)
    : AdversarialTestBase(postgres), IAsyncLifetime
{
    protected string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "tf-m7-adv-" + Guid.NewGuid().ToString("N"));
    protected MutableTimeProvider? FakeClock { get; private set; }
    protected virtual bool UseFakeClock => false;

    protected DateTimeOffset Now => FakeClock?.GetUtcNow() ?? DateTimeOffset.UtcNow;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Storage:Root", StorageRoot);
        if (UseFakeClock)
        {
            FakeClock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(FakeClock);
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.TimeProvider = FakeClock;
                    options.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, _) =>
                    {
                        var now = FakeClock.GetUtcNow().UtcDateTime;
                        return (notBefore is null || now >= notBefore.Value.AddSeconds(-20))
                            && (expires is null || now <= expires.Value.AddSeconds(20));
                    };
                });
            });
        }
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        try { if (Directory.Exists(StorageRoot)) Directory.Delete(StorageRoot, recursive: true); }
        catch { /* best effort cleanup */ }
    }

    protected sealed record StageDto(Guid Id, string Name, int Order, string Kind, bool VisibleToCandidate);
    protected sealed record JobFixture(Session Admin, Guid OrgId, Guid JobId, string JobETag, Dictionary<string, StageDto> Stages);
    protected sealed record CandidateFixture(Session Session, Guid ProfileId, string ProfileETag);
    protected sealed record InterviewFixture(Guid Id, string ETag, DateTimeOffset StartsAt);

    protected static byte[] MakeValidPdf(string marker = "m7") =>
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

    protected async Task<(Guid Id, string Email)> RegisterWithNameAsync(string? email = null, string displayName = "QA M7 User")
    {
        email ??= $"qa-m7-{Guid.NewGuid():N}@example.test";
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

    /// <summary>Adds an already-logged-in user to <paramref name="orgId"/> with ZERO extra login calls (respects auth-login 10/min/IP).</summary>
    protected async Task<Guid> AddMemberSessionAsync(Session admin, Guid orgId, Session invitee, string role = "Recruiter")
    {
        using (var inv = await SendAsync(HttpMethod.Post, $"/api/organizations/{orgId}/invitations", admin,
            new { email = invitee.Email, role = "Recruiter" }, orgHeader: orgId))
        {
            Assert.True(inv.StatusCode == HttpStatusCode.Created,
                $"Invite failed: {(int)inv.StatusCode} {await inv.Content.ReadAsStringAsync()}");
        }
        var msg = InvitationDelivery.Messages.Last(m => m.OrganizationId == orgId && string.Equals(m.Email, invitee.Email, StringComparison.OrdinalIgnoreCase));
        using (var acc = await SendAsync(HttpMethod.Post, "/api/invitations/accept", invitee, new { token = msg.RawToken }))
        {
            Assert.True(acc.StatusCode == HttpStatusCode.OK,
                $"Accept failed: {(int)acc.StatusCode} {await acc.Content.ReadAsStringAsync()}");
        }
        var membershipId = await GetMembershipIdAsync(admin, orgId, invitee.Email);
        if (string.Equals(role, "OrganizationAdmin", StringComparison.OrdinalIgnoreCase))
        {
            using var promote = await SendAsync(HttpMethod.Patch, $"/api/organizations/{orgId}/members/{membershipId}",
                admin, new { role = "OrganizationAdmin" }, orgHeader: orgId);
            Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        }
        return membershipId;
    }

    protected async Task<Session> CreateRecruiterAsync(Session admin, Guid orgId, string? displayName = null)
    {
        var reg = await RegisterWithNameAsync(null, displayName ?? "Recruiter M7");
        var session = await LoginAsync(reg.Email) with { UserId = reg.Id, Email = reg.Email };
        await AddMemberSessionAsync(admin, orgId, session, "Recruiter");
        return session;
    }

    protected async Task<Session> CreateSecondAdminAsync(Session admin, Guid orgId, string? displayName = null)
    {
        var reg = await RegisterWithNameAsync(null, displayName ?? "Second Admin M7");
        var session = await LoginAsync(reg.Email) with { UserId = reg.Id, Email = reg.Email };
        await AddMemberSessionAsync(admin, orgId, session, "OrganizationAdmin");
        return session;
    }

    protected async Task<JobFixture> CreateJobAsync(Session? admin = null, Guid? orgId = null, string title = "Backend Engineer M7")
    {
        admin ??= await CreateSessionAsync();
        var effectiveOrgId = orgId ?? (await CreateOrgAsync(admin)).Id;

        using var created = await SendAsync(HttpMethod.Post, $"/api/organizations/{effectiveOrgId}/jobs", admin, new
        {
            title,
            description = "Build secure APIs.",
            location = "Remote",
            workMode = "Remote",
            employmentType = "FullTime",
            seniority = "Senior",
            showSalary = false
        }, orgHeader: effectiveOrgId);
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"Create job failed: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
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

        using var stagesRes = await SendAsync(HttpMethod.Get, $"/api/organizations/{effectiveOrgId}/jobs/{jobId}/stages", admin, orgHeader: effectiveOrgId);
        Assert.Equal(HttpStatusCode.OK, stagesRes.StatusCode);
        var stages = new Dictionary<string, StageDto>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(await stagesRes.Content.ReadAsStringAsync());
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            var dto = new StageDto(
                s.GetProperty("id").GetGuid(),
                s.GetProperty("name").GetString()!,
                s.GetProperty("order").GetInt32(),
                s.GetProperty("kind").GetString()!,
                s.GetProperty("visibleToCandidate").GetBoolean());
            stages[dto.Name] = dto;
        }
        return new JobFixture(admin, effectiveOrgId, jobId, etag, stages);
    }

    protected async Task<CandidateFixture> CreateCandidateReadyAsync(string fullName = "Ada Candidate")
    {
        var reg = await RegisterWithNameAsync(null, fullName);
        var session = await LoginAsync(reg.Email) with { UserId = reg.Id, Email = reg.Email };
        using var profileRes = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", session, new
        {
            fullName,
            headline = "Staff Engineer",
            summary = "Distributed systems.",
            phone = "+55 11 98765-4321",
            city = "Sao Paulo",
            state = "SP",
            country = "Brazil",
            visibility = "VisibleToApplied"
        });
        Assert.Equal(HttpStatusCode.Created, profileRes.StatusCode);
        var profileId = JsonDocument.Parse(await profileRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var profileTag = profileRes.Headers.ETag!.Tag;

        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", session);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(MakeValidPdf(session.Email));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", "cv.pdf");
        request.Content = content;
        using var upRes = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, upRes.StatusCode);

        return new CandidateFixture(session, profileId, profileTag);
    }

    protected async Task<(Guid AppId, string AppETag)> ApplyAndMoveToStageAsync(Session candidate, JobFixture job, string stageName = "HR Interview")
    {
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", candidate,
            new { coverLetter = "Excited.", shareContactInfo = true, shareProfileDetails = true });
        Assert.True(apply.StatusCode == HttpStatusCode.Created, $"Apply failed: {(int)apply.StatusCode} {await apply.Content.ReadAsStringAsync()}");
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = apply.Headers.ETag!.Tag;

        using var move = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move",
            job.Admin,
            new { targetStageId = job.Stages[stageName].Id, reasonCode = "FastTrack" },
            ifMatch: etag,
            orgHeader: job.OrgId);
        Assert.True(move.StatusCode == HttpStatusCode.OK, $"Move to {stageName} failed: {(int)move.StatusCode} {await move.Content.ReadAsStringAsync()}");
        return (appId, move.Headers.ETag!.Tag);
    }

    protected static string InterviewsPath(JobFixture job, Guid appId) =>
        $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/interviews";

    protected async Task<InterviewFixture> CreateInterviewSuccessAsync(
        JobFixture job,
        Guid appId,
        DateTimeOffset startsAt,
        Guid leadUserId,
        Guid[]? panelUserIds = null,
        int durationMinutes = 45,
        string mode = "Online",
        string? location = null,
        string? meetingUrl = "https://meet.example.com/room/m7-default",
        Session? by = null)
    {
        var participants = new List<object> { new { userId = leadUserId, role = "Lead" } };
        foreach (var p in panelUserIds ?? []) participants.Add(new { userId = p, role = "Panel" });

        using var res = await SendAsync(HttpMethod.Post, InterviewsPath(job, appId), by ?? job.Admin, new
        {
            startsAt = startsAt.ToUniversalTime().ToString("O"),
            durationMinutes,
            mode,
            location = mode == "OnSite" ? (location ?? "Room 402") : null,
            meetingUrl = mode == "Online" ? meetingUrl : null,
            participants
        }, orgHeader: job.OrgId);
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"Create interview failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        var id = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        return new InterviewFixture(id, res.Headers.ETag!.Tag, startsAt.ToUniversalTime());
    }

    protected async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, Session Admin)> CreatePlatformAdminHostAsync()
    {
        var adminEmail = $"platform-admin-m7-{Guid.NewGuid():N}@example.test";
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
        Assert.True(doc.RootElement.TryGetProperty("code", out var codeEl), $"Expected 'code' in ProblemDetails, got: {raw}");
        Assert.Equal(expectedCode, codeEl.GetString());
    }
}
