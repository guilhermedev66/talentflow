using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial.M2;

[Collection(AdversarialCollection.Name)]
public sealed class CandidateConcurrencyAndValidationTests(PostgresFixture postgres) : CandidateAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Profile_put_without_if_match_returns_428_and_concurrent_same_if_match_yields_one_200_and_one_412()
    {
        var user = await CreateSessionAsync();
        var (_, initialEtag) = await CreateProfileAsync(user, "Initial Name");

        // Missing If-Match on existing profile -> 428 Precondition Required.
        using var missing = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody("No ETag"));
        AssertProblemJson(missing, (HttpStatusCode)428);

        // Wildcard or malformed If-Match -> 412 Precondition Failed.
        using var wildcard = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody("Wildcard"), ifMatch: "*");
        AssertProblemJson(wildcard, HttpStatusCode.PreconditionFailed);

        // Repeat concurrent updates across 5 iterations to prove deterministic serialization.
        var currentEtag = initialEtag;
        for (var i = 1; i <= 5; i++)
        {
            var gate = new TaskCompletionSource();
            var etagCopy = currentEtag;
            var t1 = Task.Run(async () =>
            {
                await gate.Task;
                return await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody($"WinnerA-{i}"), ifMatch: etagCopy);
            });
            var t2 = Task.Run(async () =>
            {
                await gate.Task;
                return await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody($"WinnerB-{i}"), ifMatch: etagCopy);
            });
            gate.SetResult();
            var responses = await Task.WhenAll(t1, t2);
            try
            {
                var winner = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
                var loser = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.PreconditionFailed);
                AssertProblemJson(loser, HttpStatusCode.PreconditionFailed);
                currentEtag = winner.Headers.ETag!.Tag;
                Assert.NotEqual(etagCopy, currentEtag);
            }
            finally
            {
                foreach (var r in responses) r.Dispose();
            }
        }
    }

    [Fact]
    public async Task Collection_limits_and_skill_uniqueness_hold_under_concurrency()
    {
        var user = await CreateSessionAsync();
        var (profileId, _) = await CreateProfileAsync(user);

        // Fill links to 9 / 10, then race 4 concurrent additions -> strictly 1x201 and 3x409.
        for (var i = 0; i < 9; i++)
        {
            using var res = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/links", user,
                new { type = "Website", url = $"https://example.com/link-{i}" });
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }

        var linkGate = new TaskCompletionSource();
        var linkTasks = Enumerable.Range(10, 4).Select(i => Task.Run(async () =>
        {
            await linkGate.Task;
            return await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/links", user,
                new { type = "Website", url = $"https://example.com/race-{i}" });
        })).ToArray();
        linkGate.SetResult();
        var linkResponses = await Task.WhenAll(linkTasks);
        try
        {
            Assert.Single(linkResponses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Equal(3, linkResponses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var r in linkResponses) r.Dispose();
        }
        Assert.Equal(10, await InDbAsync(db => db.ProfessionalLinks.CountAsync(x => x.CandidateProfileId == profileId)));

        // Concurrent case/whitespace duplicate skills -> strictly 1x201 and 2x409.
        var skillVariants = new[] { "Distributed Systems", "  distributed   systems ", "DISTRIBUTED SYSTEMS" };
        var skillGate = new TaskCompletionSource();
        var skillTasks = skillVariants.Select(name => Task.Run(async () =>
        {
            await skillGate.Task;
            return await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/skills", user, new { name });
        })).ToArray();
        skillGate.SetResult();
        var skillResponses = await Task.WhenAll(skillTasks);
        try
        {
            Assert.Single(skillResponses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Equal(2, skillResponses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var r in skillResponses) r.Dispose();
        }
        Assert.Equal(1, await InDbAsync(db => db.Skills.CountAsync(x => x.CandidateProfileId == profileId)));
    }

    [Fact]
    public async Task Invalid_urls_dates_oversized_text_and_control_chars_return_400_problem_json_without_echoing_values()
    {
        var user = await CreateSessionAsync();
        var (_, etag) = await CreateProfileAsync(user);

        // Invalid URLs on links & certifications (javascript:, data:, userinfo, >2048, protocol-relative, ftp)
        var secretMarker = "SENSITIVE_MARKER_991827";
        var badUrls = new[]
        {
            $"javascript:alert('{secretMarker}')",
            $"data:text/html,{secretMarker}",
            $"https://alice:{secretMarker}@example.com/profile",
            $"ftp://example.com/{secretMarker}",
            $"//evil.example.com/{secretMarker}",
            $"https://example.com/{secretMarker}/" + new string('a', 2040)
        };

        foreach (var badUrl in badUrls)
        {
            using var linkRes = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/links", user, new { type = "Website", url = badUrl });
            AssertProblemJson(linkRes, HttpStatusCode.BadRequest);
            Assert.DoesNotContain(secretMarker, await linkRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using var certRes = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/certifications", user,
                new { name = "Cert", issuer = "Issuer", issuedOn = "2023-01-01", credentialUrl = badUrl });
            AssertProblemJson(certRes, HttpStatusCode.BadRequest);
            Assert.DoesNotContain(secretMarker, await certRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Incoherent dates (end < start, future start, future end, future issuedOn, expiresOn < issuedOn)
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)).ToString("yyyy-MM-dd");
        var dateCases = new (string Path, object Body)[]
        {
            ("/api/candidates/me/education", new { institution = "USP", degree = "BSc", startDate = "2022-05-01", endDate = "2020-01-01" }),
            ("/api/candidates/me/education", new { institution = "USP", degree = "BSc", startDate = tomorrow }),
            ("/api/candidates/me/education", new { institution = "USP", degree = "BSc", startDate = "2020-01-01", endDate = tomorrow }),
            ("/api/candidates/me/experiences", new { company = "Acme", title = "Dev", startDate = "2023-01-01", endDate = "2022-01-01" }),
            ("/api/candidates/me/certifications", new { name = "Cert", issuer = "Org", issuedOn = tomorrow }),
            ("/api/candidates/me/certifications", new { name = "Cert", issuer = "Org", issuedOn = "2023-06-01", expiresOn = "2023-01-01" })
        };
        foreach (var (path, body) in dateCases)
        {
            using var res = await SendJsonAsync(HttpMethod.Post, path, user, body);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
        }

        // Oversized text fields without echoing
        var longName = secretMarker + new string('A', 200);
        using var longNameRes = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user,
            new { fullName = longName, visibility = "Private" }, ifMatch: etag);
        AssertProblemJson(longNameRes, HttpStatusCode.BadRequest);
        Assert.DoesNotContain(secretMarker, await longNameRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var longSummary = secretMarker + new string('B', 3000);
        using var longSummaryRes = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user,
            new { fullName = "Ada", summary = longSummary, visibility = "Private" }, ifMatch: etag);
        AssertProblemJson(longSummaryRes, HttpStatusCode.BadRequest);
        Assert.DoesNotContain(secretMarker, await longSummaryRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Control chars and bidi override (RTLO U+202E) without echoing
        var controlInputs = new[]
        {
            $"Ada\0{secretMarker}",
            $"Ada\x07{secretMarker}",
            $"Ada\n{secretMarker}",       // newline disallowed in single-line fullName
            $"Ada\u202E{secretMarker}"    // RTLO bidi override
        };
        foreach (var badText in controlInputs)
        {
            using var res = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user,
                new { fullName = badText, visibility = "Private" }, ifMatch: etag);
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            Assert.DoesNotContain(secretMarker, await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Control char (\0) and RTLO disallowed even in multiline summary
        using var nullInSummary = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user,
            new { fullName = "Ada", summary = $"Line1\0{secretMarker}", visibility = "Private" }, ifMatch: etag);
        AssertProblemJson(nullInSummary, HttpStatusCode.BadRequest);
        Assert.DoesNotContain(secretMarker, await nullInSummary.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
