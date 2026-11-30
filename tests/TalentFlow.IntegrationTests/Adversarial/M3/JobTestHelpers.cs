using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

public abstract class JobAdversarialTestBase(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    protected static object ValidJobBody(
        string title = "Backend Engineer",
        string description = "Design and maintain backend services.",
        string location = "Sao Paulo",
        string workMode = "Hybrid",
        string employmentType = "FullTime",
        string seniority = "Senior",
        decimal? salaryMin = 10000m,
        decimal? salaryMax = 15000m,
        string? currency = "BRL",
        bool showSalary = true,
        DateTimeOffset? closesAt = null) => new
    {
        title,
        description,
        location,
        workMode,
        employmentType,
        seniority,
        salaryMin,
        salaryMax,
        currency,
        showSalary,
        closesAt
    };

    protected static object ValidRequirementBody(
        string kind = "Skill",
        string text = "C# and ASP.NET Core",
        bool isRequired = true,
        int? minYears = 3) => new
    {
        kind,
        text,
        isRequired,
        minYears
    };

    protected async Task<HttpResponseMessage> OrgJobSendAsync(
        HttpMethod method,
        Guid routeOrgId,
        string relativePath,
        Session? caller,
        Guid? headerOrgId = null,
        object? body = null,
        string? ifMatch = null,
        bool includeOrgHeader = true)
    {
        var uri = $"/api/organizations/{routeOrgId}/jobs{relativePath}";
        HttpRequestMessage request;
        if (caller is null)
        {
            request = new HttpRequestMessage(method, uri);
            if (includeOrgHeader && headerOrgId is not null)
                request.Headers.Add("X-Organization-Id", headerOrgId.Value.ToString());
        }
        else if (includeOrgHeader)
        {
            request = OrgRequest(method, uri, caller, headerOrgId ?? routeOrgId);
        }
        else
        {
            request = AuthorizedRequest(method, uri, caller);
        }

        using (request)
        {
            if (body is not null) request.Content = JsonContent.Create(body);
            if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            return await Client.SendAsync(request);
        }
    }

    protected async Task<(Guid JobId, string ETag)> CreateJobAsync(Session caller, Guid orgId, object? body = null)
    {
        using var res = await OrgJobSendAsync(HttpMethod.Post, orgId, "", caller, body: body ?? ValidJobBody());
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"CreateJob failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        var etag = res.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrWhiteSpace(etag));
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("id").GetGuid(), etag!);
    }

    protected async Task<(Guid ReqId, string ETag)> AddRequirementAsync(
        Session caller, Guid orgId, Guid jobId, string etag, object? body = null)
    {
        using var res = await OrgJobSendAsync(
            HttpMethod.Post, orgId, $"/{jobId}/requirements", caller, body: body ?? ValidRequirementBody(), ifMatch: etag);
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"AddRequirement failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        var nextTag = res.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrWhiteSpace(nextTag));
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("id").GetGuid(), nextTag!);
    }

    protected async Task<string> TransitionJobAsync(
        Session caller, Guid orgId, Guid jobId, string action, string etag,
        HttpStatusCode expected = HttpStatusCode.OK, string? reason = "transition")
    {
        using var res = await OrgJobSendAsync(
            HttpMethod.Post, orgId, $"/{jobId}/{action}", caller,
            body: reason is null ? null : new { reason }, ifMatch: etag);
        Assert.True(res.StatusCode == expected,
            $"Transition {action} expected {(int)expected}, got {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        AssertNoStore(res);
        return res.Headers.ETag?.Tag ?? string.Empty;
    }

    protected async Task<(Guid JobId, string ETag, Guid ReqId)> CreatePublishedJobAsync(
        Session caller, Guid orgId, object? body = null, object? requirement = null)
    {
        var (jobId, etag) = await CreateJobAsync(caller, orgId, body);
        var (reqId, nextTag) = await AddRequirementAsync(caller, orgId, jobId, etag, requirement);
        var pubTag = await TransitionJobAsync(caller, orgId, jobId, "publish", nextTag);
        return (jobId, pubTag, reqId);
    }

    protected async Task<string> GetJobEtagAsync(Session caller, Guid orgId, Guid jobId)
    {
        using var res = await OrgJobSendAsync(HttpMethod.Get, orgId, $"/{jobId}", caller);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AssertNoStore(res);
        return res.Headers.ETag!.Tag;
    }

    protected async Task<Session> CreateRecruiterAsync(Session admin, Guid orgId)
    {
        var reg = await RegisterAsync();
        await AddMemberAsync(admin, orgId, reg.Email, "Recruiter");
        var session = await LoginAsync(reg.Email);
        return session with { UserId = reg.Id, Email = reg.Email };
    }

    protected async Task<HttpResponseMessage> FavoriteSendAsync(HttpMethod method, Session? caller, string suffix = "")
    {
        var uri = $"/api/candidates/me/favorites{suffix}";
        using var request = caller is null
            ? new HttpRequestMessage(method, uri)
            : AuthorizedRequest(method, uri, caller);
        return await Client.SendAsync(request);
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
            builder.UseSetting("Seed:PlatformAdmin:Email", adminEmail);
            builder.UseSetting("Seed:PlatformAdmin:Password", adminPassword);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience,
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

    protected static void AssertPublicCache30(HttpResponseMessage response)
    {
        var cc = response.Headers.CacheControl?.ToString();
        Assert.NotNull(cc);
        Assert.Contains("public", cc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("max-age=30", cc, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no-store", cc, StringComparison.OrdinalIgnoreCase);
    }

    protected static void AssertProblemJson(HttpResponseMessage response, HttpStatusCode expected, bool requireNoStore = false)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        if (requireNoStore) AssertNoStore(response);
    }
}
