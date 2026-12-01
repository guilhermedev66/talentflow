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

namespace TalentFlow.IntegrationTests.Adversarial.M6;

public sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
    public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    public void Set(DateTimeOffset value) => Interlocked.Exchange(ref _utcTicks, value.UtcTicks);
}

public abstract class AssessmentAdversarialTestBase(PostgresFixture postgres)
    : AdversarialTestBase(postgres), IAsyncLifetime
{
    protected string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "tf-m6-adv-" + Guid.NewGuid().ToString("N"));
    protected MutableTimeProvider? FakeClock { get; private set; }
    protected virtual bool UseFakeClock => false;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Storage:Root", StorageRoot);
        if (UseFakeClock)
        {
            FakeClock = new MutableTimeProvider(DateTimeOffset.UtcNow);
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
    protected sealed record VersionFixture(Guid QuestionnaireId, Guid VersionId, string ETag, List<QuestionFixture> Questions);
    protected sealed record QuestionFixture(Guid Id, string Kind, List<OptionFixture> Options);
    protected sealed record OptionFixture(Guid Id, string Text, bool IsCorrect);

    protected static byte[] MakeValidPdf(string marker = "m6") =>
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {marker}\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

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

    protected async Task<(Guid Id, string Email)> RegisterWithNameAsync(string? email = null, string displayName = "QA User")
    {
        email ??= $"qa-m6-{Guid.NewGuid():N}@example.test";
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

    protected async Task<Session> CreateRecruiterAsync(Session admin, Guid orgId, string? displayName = null)
    {
        var reg = await RegisterWithNameAsync(null, displayName ?? "Recruiter M6");
        await AddMemberAsync(admin, orgId, reg.Email, "Recruiter");
        var session = await LoginAsync(reg.Email);
        return session with { UserId = reg.Id, Email = reg.Email };
    }

    protected async Task<Session> CreateSecondAdminAsync(Session admin, Guid orgId, string? displayName = null)
    {
        var reg = await RegisterWithNameAsync(null, displayName ?? "Second Admin M6");
        await AddMemberAsync(admin, orgId, reg.Email, "OrganizationAdmin");
        var session = await LoginAsync(reg.Email);
        return session with { UserId = reg.Id, Email = reg.Email };
    }

    protected async Task<JobFixture> CreateJobAsync(Session? admin = null, Guid? orgId = null, string title = "Backend Engineer M6")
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
        var session = await CreateSessionAsync();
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

    protected async Task<(Guid AppId, string AppETag)> ApplyAndMoveToAssessmentAsync(Session candidate, JobFixture job)
    {
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", candidate,
            new { coverLetter = "Excited.", shareContactInfo = true, shareProfileDetails = true });
        Assert.True(apply.StatusCode == HttpStatusCode.Created, $"Apply failed: {(int)apply.StatusCode} {await apply.Content.ReadAsStringAsync()}");
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = apply.Headers.ETag!.Tag;

        using var move = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/move",
            job.Admin,
            new { targetStageId = job.Stages["Assessment"].Id, reasonCode = "FastTrack" },
            ifMatch: etag,
            orgHeader: job.OrgId);
        Assert.True(move.StatusCode == HttpStatusCode.OK, $"Move to Assessment failed: {(int)move.StatusCode} {await move.Content.ReadAsStringAsync()}");
        return (appId, move.Headers.ETag!.Tag);
    }

    protected static object[] DefaultQuestions(string marker = "Q") =>
    [
        new
        {
            kind = "SingleChoice",
            prompt = $"{marker}: Which HTTP status indicates Created?",
            required = true,
            points = 10,
            options = new[]
            {
                new { text = "200 OK", isCorrect = false },
                new { text = "201 Created", isCorrect = true },
                new { text = "204 No Content", isCorrect = false }
            }
        },
        new
        {
            kind = "MultiChoice",
            prompt = $"{marker}: Select all ACID properties.",
            required = true,
            points = 20,
            options = new[]
            {
                new { text = "Atomicity", isCorrect = true },
                new { text = "Durability", isCorrect = true },
                new { text = "Eventual", isCorrect = false }
            }
        },
        new
        {
            kind = "ShortText",
            prompt = $"{marker}: Name your favorite SQL isolation level.",
            required = false,
            points = (int?)null,
            options = Array.Empty<object>()
        },
        new
        {
            kind = "LongText",
            prompt = $"{marker}: Describe how you debug deadlocks.",
            required = true,
            points = (int?)null,
            options = Array.Empty<object>()
        }
    ];

    protected async Task<VersionFixture> CreateQuestionnaireAsync(
        Session actor, Guid orgId, string? title = null, int? timeLimitMinutes = 30, object[]? questions = null, bool publish = true, Session? publisher = null)
    {
        title ??= $"Tech Assessment {Guid.NewGuid():N}"[..36];
        using var created = await SendAsync(HttpMethod.Post, $"/api/organizations/{orgId}/questionnaires", actor, new
        {
            title,
            timeLimitMinutes,
            questions = questions ?? DefaultQuestions()
        }, orgHeader: orgId);
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"Create questionnaire failed: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        AssertNoStore(created);

        var raw = await created.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var qId = doc.RootElement.GetProperty("id").GetGuid();
        var ver = doc.RootElement.GetProperty("version");
        var vId = ver.GetProperty("id").GetGuid();
        var etag = created.Headers.ETag!.Tag;
        var parsedQuestions = ParseQuestions(ver);

        if (publish)
        {
            using var pub = await SendAsync(HttpMethod.Post, $"/api/organizations/{orgId}/questionnaires/{qId}/versions/{vId}/publish",
                publisher ?? actor, null, ifMatch: etag, orgHeader: orgId);
            Assert.True(pub.StatusCode == HttpStatusCode.OK,
                $"Publish failed: {(int)pub.StatusCode} {await pub.Content.ReadAsStringAsync()}");
            etag = pub.Headers.ETag!.Tag;
        }

        return new VersionFixture(qId, vId, etag, parsedQuestions);
    }

    protected static List<QuestionFixture> ParseQuestions(JsonElement versionElement)
    {
        var list = new List<QuestionFixture>();
        foreach (var q in versionElement.GetProperty("questions").EnumerateArray())
        {
            var opts = new List<OptionFixture>();
            foreach (var o in q.GetProperty("options").EnumerateArray())
            {
                var isCorrect = o.TryGetProperty("isCorrect", out var ic) && ic.GetBoolean();
                opts.Add(new OptionFixture(o.GetProperty("id").GetGuid(), o.GetProperty("text").GetString()!, isCorrect));
            }
            list.Add(new QuestionFixture(q.GetProperty("id").GetGuid(), q.GetProperty("kind").GetString()!, opts));
        }
        return list;
    }

    protected async Task<(Guid AssignmentId, string ETag)> AssignSuccessAsync(
        JobFixture job, Guid appId, Guid versionId, int dueInDays = 7, Session? by = null)
    {
        using var res = await SendAsync(HttpMethod.Post,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/assessments",
            by ?? job.Admin,
            new { versionId, dueInDays },
            orgHeader: job.OrgId);
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"Assign failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        var id = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        return (id, res.Headers.ETag!.Tag);
    }

    protected async Task<(string ETag, string RawBody)> StartSuccessAsync(Session candidate, Guid assignmentId)
    {
        using var res = await SendAsync(HttpMethod.Post, $"/api/candidates/me/assessments/{assignmentId}/start",
            candidate, new { acceptNotice = true });
        Assert.True(res.StatusCode == HttpStatusCode.OK,
            $"Start failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        return (res.Headers.ETag!.Tag, await res.Content.ReadAsStringAsync());
    }

    protected static object[] BuildCorrectAnswers(VersionFixture version, string shortText = "Read Committed", string longText = "Inspect pg_locks\nand lock order.")
    {
        var answers = new List<object>();
        foreach (var q in version.Questions)
        {
            if (q.Kind is "SingleChoice" or "MultiChoice")
            {
                answers.Add(new
                {
                    questionId = q.Id,
                    selectedOptionIds = q.Options.Where(o => o.IsCorrect).Select(o => o.Id).ToList(),
                    text = (string?)null
                });
            }
            else if (q.Kind == "ShortText")
            {
                answers.Add(new { questionId = q.Id, selectedOptionIds = (List<Guid>?)null, text = shortText });
            }
            else
            {
                answers.Add(new { questionId = q.Id, selectedOptionIds = (List<Guid>?)null, text = longText });
            }
        }
        return [.. answers];
    }

    protected async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, Session Admin)> CreatePlatformAdminHostAsync()
    {
        var adminEmail = $"platform-admin-m6-{Guid.NewGuid():N}@example.test";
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
