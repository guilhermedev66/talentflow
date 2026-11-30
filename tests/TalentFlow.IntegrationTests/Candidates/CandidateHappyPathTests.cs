using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TalentFlow.IntegrationTests.Adversarial;

namespace TalentFlow.IntegrationTests.Candidates;

/// <summary>Basic M2 happy-path coverage against real PostgreSQL. Independent adversarial tests are written separately.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class CandidateHappyPathTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const string Pdf = "%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n";
    private static readonly object ProfileBody = new
    {
        fullName = "Ada Candidate", headline = "Engineer", summary = "Builds things.", phone = "+55 11 99999-0000",
        city = "Sao Paulo", state = "SP", country = "BR", visibility = "Private"
    };

    [Fact]
    public async Task Unauthenticated_requests_are_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/candidates/me/profile")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/candidates/me/resumes")).StatusCode);
    }

    [Fact]
    public async Task Profile_create_update_and_optimistic_concurrency()
    {
        var user = await CreateSessionAsync();
        var empty = await SendAsync(HttpMethod.Get, "/api/candidates/me/profile", user);
        Assert.Equal(HttpStatusCode.NotFound, empty.StatusCode);
        Assert.Equal("application/problem+json", empty.Content.Headers.ContentType?.MediaType);

        var created = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var etag = created.Headers.ETag!.Tag;

        Assert.Equal((HttpStatusCode)428, (await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody, ifMatch: "\"1\"")).StatusCode);

        var updated = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user,
            new { fullName = "Ada Updated", headline = "Lead", summary = "", visibility = "VisibleToApplied" }, ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.NotEqual(etag, updated.Headers.ETag!.Tag);
        // The old tag is now stale.
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody, ifMatch: etag)).StatusCode);

        var read = await SendAsync(HttpMethod.Get, "/api/candidates/me/profile", user);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Contains("no-store", read.Headers.CacheControl?.ToString());
        Assert.Contains("Ada Updated", await read.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Child_collections_crud_and_other_owner_gets_404()
    {
        var owner = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", owner, ProfileBody);
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", other, ProfileBody);

        var bodies = new Dictionary<string, (object Create, object Update)>
        {
            ["education"] = (new { institution = "USP", degree = "BSc", startDate = "2015-01-01", endDate = "2019-12-01" },
                             new { institution = "USP", degree = "MSc", startDate = "2015-01-01", endDate = "2019-12-01" }),
            ["experiences"] = (new { company = "Acme", title = "Dev", startDate = "2020-01-01" },
                               new { company = "Acme", title = "Senior Dev", startDate = "2020-01-01" }),
            ["certifications"] = (new { name = "AZ-204", issuer = "Microsoft", issuedOn = "2022-05-01", credentialUrl = "https://example.com/c" },
                                  new { name = "AZ-305", issuer = "Microsoft", issuedOn = "2022-05-01" }),
            ["skills"] = (new { name = "C#" }, new { name = "F#" }),
            ["languages"] = (new { language = "English", level = "Fluent" }, new { language = "English", level = "Native" }),
            ["links"] = (new { type = "GitHub", url = "https://github.com/example" }, new { type = "Website", url = "https://example.com" })
        };

        foreach (var (route, (create, update)) in bodies)
        {
            var path = $"/api/candidates/me/{route}";
            var created = await SendAsync(HttpMethod.Post, path, owner, create);
            Assert.True(created.StatusCode == HttpStatusCode.Created, $"{route} create: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
            var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, path, owner)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, $"{path}/{id}", owner, update)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"{path}/{id}", other, update)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"{path}/{id}", other)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"{path}/{id}", owner)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"{path}/{id}", owner)).StatusCode);
        }
    }

    [Fact]
    public async Task Invalid_input_returns_400_without_echoing_values()
    {
        var user = await CreateSessionAsync();
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody);
        var response = await SendAsync(HttpMethod.Post, "/api/candidates/me/links", user, new { type = "Website", url = "javascript:alert(1)" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("alert(1)", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resume_upload_download_set_current_and_delete()
    {
        var owner = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", owner, ProfileBody);
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", other, ProfileBody);

        var first = await UploadAsync(owner, Encoding.ASCII.GetBytes(Pdf), "../../cv.html");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstId = firstJson.RootElement.GetProperty("id").GetGuid();
        Assert.True(firstJson.RootElement.GetProperty("isCurrent").GetBoolean());
        Assert.False(firstJson.RootElement.TryGetProperty("storageKey", out _));
        var second = await UploadAsync(owner, Encoding.ASCII.GetBytes(Pdf + "% second\n"), "cv2.pdf");
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var secondId = JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var download = await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{firstId}/download", owner);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal($"resume-{firstId:N}.pdf", download.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal("nosniff", download.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", download.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("no-store", download.Headers.CacheControl?.ToString());
        Assert.Equal(Pdf, await download.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{firstId}/download", other)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/candidates/me/resumes/{secondId}/set-current", owner)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{firstId}", owner)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{firstId}/download", owner)).StatusCode);
    }

    [Fact]
    public async Task Resume_with_forged_type_is_rejected_and_sixth_file_is_409()
    {
        var user = await CreateSessionAsync();
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(user, Encoding.ASCII.GetBytes("<html><script>1</script></html>"), "cv.pdf", "application/pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(user, Encoding.ASCII.GetBytes("MZ\u0090\u0000executable"), "cv.pdf", "application/pdf")).StatusCode);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Created, (await UploadAsync(user, Encoding.ASCII.GetBytes(Pdf + $"% {i}\n"), "cv.pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await UploadAsync(user, Encoding.ASCII.GetBytes(Pdf + "% 6\n"), "cv.pdf")).StatusCode);
    }

    [Fact]
    public async Task Export_and_deletion_request_require_password_and_are_idempotent()
    {
        var user = await CreateSessionAsync();
        await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ProfileBody);
        await UploadAsync(user, Encoding.ASCII.GetBytes(Pdf), "cv.pdf");

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/candidates/me/data-export", user, new { password = "wrong password!!" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/candidates/me/data-export", user, new { })).StatusCode);

        var export = await SendAsync(HttpMethod.Post, "/api/candidates/me/data-export", user, new { password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Contains("no-store", export.Headers.CacheControl?.ToString());
        var json = await export.Content.ReadAsStringAsync();
        Assert.Contains("Ada Candidate", json);
        foreach (var forbidden in new[] { "storageKey", "passwordHash", "securityStamp", "tokenHash" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = "wrong password!!" })).StatusCode);
        var first = await SendAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstId = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var again = await SendAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(firstId, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());

        // Nothing is deleted and the profile stays editable during the grace period.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/candidates/me/profile", user)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", user)).StatusCode);
    }

    private async Task<HttpResponseMessage> UploadAsync(Session user, byte[] bytes, string fileName, string contentType = "application/octet-stream")
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", user);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, "file", fileName);
        request.Content = content;
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Session user, object? body = null, string? ifMatch = null)
    {
        using var request = AuthorizedRequest(method, path, user);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }
}
