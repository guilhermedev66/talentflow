using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace TalentFlow.IntegrationTests.Adversarial.M2;

[Collection(AdversarialCollection.Name)]
public sealed class CandidateAccessAndIdorTests(PostgresFixture postgres) : CandidateAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Unauthenticated_requests_to_every_m2_endpoint_return_401_with_no_store()
    {
        var anyId = Guid.NewGuid();
        var calls = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Get, "/api/candidates/me/profile", null),
            (HttpMethod.Put, "/api/candidates/me/profile", ValidProfileBody()),
            (HttpMethod.Get, "/api/candidates/me/education", null),
            (HttpMethod.Post, "/api/candidates/me/education", new { institution = "MIT", degree = "BS", startDate = "2020-01-01" }),
            (HttpMethod.Put, $"/api/candidates/me/education/{anyId}", new { institution = "MIT", degree = "BS", startDate = "2020-01-01" }),
            (HttpMethod.Delete, $"/api/candidates/me/education/{anyId}", null),
            (HttpMethod.Get, "/api/candidates/me/experiences", null),
            (HttpMethod.Get, "/api/candidates/me/certifications", null),
            (HttpMethod.Get, "/api/candidates/me/skills", null),
            (HttpMethod.Get, "/api/candidates/me/languages", null),
            (HttpMethod.Get, "/api/candidates/me/links", null),
            (HttpMethod.Get, "/api/candidates/me/resumes", null),
            (HttpMethod.Get, $"/api/candidates/me/resumes/{anyId}/download", null),
            (HttpMethod.Delete, $"/api/candidates/me/resumes/{anyId}", null),
            (HttpMethod.Post, $"/api/candidates/me/resumes/{anyId}/set-current", null),
            (HttpMethod.Post, "/api/candidates/me/data-export", new { password = DefaultPassword }),
            (HttpMethod.Post, "/api/candidates/me/deletion-request", new { password = DefaultPassword }),
            (HttpMethod.Delete, "/api/candidates/me/deletion-request", null)
        };

        foreach (var (method, path, body) in calls)
        {
            using var response = await SendJsonAsync(method, path, null, body);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            AssertNoStore(response);
        }

        using var upload = await UploadResumeAsync(null, MakeValidPdf(), "cv.pdf");
        Assert.Equal(HttpStatusCode.Unauthorized, upload.StatusCode);
        AssertNoStore(upload);
    }

    [Fact]
    public async Task Candidate_B_and_org_staff_get_uniform_404_on_every_child_and_resume_of_candidate_A()
    {
        var candidateA = await CreateSessionAsync();
        var candidateB = await CreateSessionAsync();
        var staffWithProfile = await CreateSessionAsync();
        var staffWithoutProfile = await CreateSessionAsync();

        var (profileA, _) = await CreateProfileAsync(candidateA, "Victim Candidate A");
        await CreateProfileAsync(candidateB, "Attacker Candidate B");
        await CreateProfileAsync(staffWithProfile, "Org Admin Attacker");
        var orgA = await CreateOrgAsync(staffWithProfile);
        var orgB = await CreateOrgAsync(staffWithoutProfile);

        var childSpecs = new (string Route, object Create, object Update)[]
        {
            ("education",
                new { institution = "USP", degree = "BSc", startDate = "2016-01-01", endDate = "2020-01-01" },
                new { institution = "Hacked", degree = "PhD", startDate = "2016-01-01", endDate = "2020-01-01" }),
            ("experiences",
                new { company = "Contoso", title = "Engineer", startDate = "2020-02-01" },
                new { company = "Hacked", title = "CEO", startDate = "2020-02-01" }),
            ("certifications",
                new { name = "AWS SAA", issuer = "AWS", issuedOn = "2022-01-01", credentialUrl = "https://example.com/cert" },
                new { name = "Hacked", issuer = "Evil", issuedOn = "2022-01-01" }),
            ("skills",
                new { name = "PostgreSQL" },
                new { name = "TamperedSkill" }),
            ("languages",
                new { language = "Portuguese", level = "Native" },
                new { language = "TamperedLang", level = "Basic" }),
            ("links",
                new { type = "GitHub", url = "https://github.com/candidate-a" },
                new { type = "Website", url = "https://evil.example.com" })
        };

        var victimIds = new Dictionary<string, Guid>();
        foreach (var (route, create, _) in childSpecs)
        {
            using var res = await SendJsonAsync(HttpMethod.Post, $"/api/candidates/me/{route}", candidateA, create);
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            AssertNoStore(res);
            using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            victimIds[route] = json.RootElement.GetProperty("id").GetGuid();
        }

        using var uploaded = await UploadResumeAsync(candidateA, MakeValidPdf("victim-a"), "victim-secret-resume.pdf");
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var victimResumeId = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var attackers = new (Session User, Guid? OrgHeader)[]
        {
            (candidateB, null),
            (staffWithProfile, orgA.Id),
            (staffWithoutProfile, orgB.Id)
        };

        foreach (var (attacker, orgHeader) in attackers)
        {
            foreach (var (route, _, update) in childSpecs)
            {
                var victimId = victimIds[route];
                using var put = await SendJsonAsync(HttpMethod.Put, $"/api/candidates/me/{route}/{victimId}", attacker, update, organizationHeader: orgHeader);
                AssertProblemJson(put, HttpStatusCode.NotFound);
                var putBody = await put.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Victim", putBody, StringComparison.OrdinalIgnoreCase);

                using var del = await SendJsonAsync(HttpMethod.Delete, $"/api/candidates/me/{route}/{victimId}", attacker, organizationHeader: orgHeader);
                AssertProblemJson(del, HttpStatusCode.NotFound);
            }

            using var dl = await SendJsonAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{victimResumeId}/download", attacker, organizationHeader: orgHeader);
            AssertProblemJson(dl, HttpStatusCode.NotFound);
            Assert.DoesNotContain("victim-a", await dl.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

            using var setCur = await SendJsonAsync(HttpMethod.Post, $"/api/candidates/me/resumes/{victimResumeId}/set-current", attacker, organizationHeader: orgHeader);
            AssertProblemJson(setCur, HttpStatusCode.NotFound);

            using var delRes = await SendJsonAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{victimResumeId}", attacker, organizationHeader: orgHeader);
            AssertProblemJson(delRes, HttpStatusCode.NotFound);
        }

        // Verify Candidate A's data is completely intact after all IDOR attempts.
        foreach (var (route, _, _) in childSpecs)
        {
            using var list = await SendJsonAsync(HttpMethod.Get, $"/api/candidates/me/{route}", candidateA);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            AssertNoStore(list);
            var text = await list.Content.ReadAsStringAsync();
            Assert.Contains(victimIds[route].ToString(), text);
            Assert.DoesNotContain("Hacked", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Tampered", text, StringComparison.OrdinalIgnoreCase);
        }
        using var verifyDl = await SendJsonAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{victimResumeId}/download", candidateA);
        Assert.Equal(HttpStatusCode.OK, verifyDl.StatusCode);
        Assert.NotEqual(Guid.Empty, profileA);
    }

    [Fact]
    public async Task PlatformAdmin_receives_403_and_has_no_special_access_to_candidate_endpoints()
    {
        var adminEmail = $"platform-admin-{Guid.NewGuid():N}@example.test";
        var adminPassword = "platform admin secret passphrase";
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m2-admin-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
                builder.UseSetting("Jwt:SigningKey", TestSigningKey);
                builder.UseSetting("Jwt:Issuer", TestIssuer);
                builder.UseSetting("Jwt:Audience", TestAudience);
                builder.UseSetting("Storage:Root", tempStorage);
                builder.UseSetting("Seed:PlatformAdmin:Email", adminEmail);
                builder.UseSetting("Seed:PlatformAdmin:Password", adminPassword);
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["Jwt:Issuer"] = TestIssuer,
                    ["Jwt:Audience"] = TestAudience,
                    ["Storage:Root"] = tempStorage,
                    ["Seed:PlatformAdmin:Email"] = adminEmail,
                    ["Seed:PlatformAdmin:Password"] = adminPassword
                }));
            });
            using var client = factory.CreateClient();
            var loginRes = await client.PostAsJsonAsync("/api/auth/login", new { email = adminEmail, password = adminPassword });
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
            var adminSession = await ReadSessionAsync(loginRes);

            var routes = new (HttpMethod Method, string Path, object? Body)[]
            {
                (HttpMethod.Get, "/api/candidates/me/profile", null),
                (HttpMethod.Put, "/api/candidates/me/profile", ValidProfileBody("Admin Attempt")),
                (HttpMethod.Get, "/api/candidates/me/education", null),
                (HttpMethod.Get, "/api/candidates/me/resumes", null),
                (HttpMethod.Post, "/api/candidates/me/data-export", new { password = adminPassword }),
                (HttpMethod.Post, "/api/candidates/me/deletion-request", new { password = adminPassword })
            };

            foreach (var (method, path, body) in routes)
            {
                using var req = new HttpRequestMessage(method, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminSession.AccessToken);
                if (body is not null) req.Content = JsonContent.Create(body);
                using var res = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                AssertNoStore(res);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempStorage)) Directory.Delete(tempStorage, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Mass_assignment_fields_in_profile_children_and_resume_uploads_are_ignored()
    {
        var victim = await CreateSessionAsync();
        var attacker = await CreateSessionAsync();
        var (victimProfileId, _) = await CreateProfileAsync(victim, "Victim Owner");

        // Attempt to hijack profile Id, UserId, CreatedAt, RowVersion, sensitive attributes.
        var forgedProfileId = Guid.NewGuid();
        var forgedCreatedAt = DateTimeOffset.Parse("2000-01-01T00:00:00Z");
        using var createRes = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", attacker, new
        {
            id = forgedProfileId,
            userId = victim.UserId,
            candidateId = victim.UserId,
            createdAt = forgedCreatedAt,
            updatedAt = forgedCreatedAt,
            rowVersion = 999999u,
            dateOfBirth = "1990-01-01",
            gender = "other",
            race = "none",
            fullName = "Attacker Profile",
            headline = "Dev",
            summary = "Summary",
            visibility = "Private"
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var profileJson = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var actualProfileId = profileJson.RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(forgedProfileId, actualProfileId);
        Assert.NotEqual(victimProfileId, actualProfileId);
        Assert.True(profileJson.RootElement.GetProperty("createdAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));

        var dbProfile = await InDbAsync(db => db.CandidateProfiles.SingleAsync(p => p.Id == actualProfileId));
        Assert.Equal(attacker.UserId, dbProfile.UserId);

        // Attempt mass assignment on child creation pointing to victim's profileId and forged item Id.
        var forgedSkillId = Guid.NewGuid();
        using var skillRes = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/skills", attacker, new
        {
            id = forgedSkillId,
            candidateProfileId = victimProfileId,
            profileId = victimProfileId,
            userId = victim.UserId,
            name = "Rust"
        });
        Assert.Equal(HttpStatusCode.Created, skillRes.StatusCode);
        var actualSkillId = JsonDocument.Parse(await skillRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(forgedSkillId, actualSkillId);

        var dbSkill = await InDbAsync(db => db.Skills.SingleAsync(s => s.Id == actualSkillId));
        Assert.Equal(actualProfileId, dbSkill.CandidateProfileId);
        Assert.Equal(0, await InDbAsync(db => db.Skills.CountAsync(s => s.CandidateProfileId == victimProfileId)));

        // Upload 1st resume (becomes current), then 2nd resume with forged form fields trying to set isCurrent=true, storageKey, candidateProfileId.
        using var firstResume = await UploadResumeAsync(attacker, MakeValidPdf("first"), "first.pdf");
        Assert.Equal(HttpStatusCode.Created, firstResume.StatusCode);

        var forgedResumeId = Guid.NewGuid();
        var forgedStorageKey = Guid.NewGuid();
        using var secondResume = await UploadResumeAsync(attacker, MakeValidPdf("second"), "second.pdf",
            extraFields: new Dictionary<string, string>
            {
                ["id"] = forgedResumeId.ToString(),
                ["candidateProfileId"] = victimProfileId.ToString(),
                ["storageKey"] = forgedStorageKey.ToString(),
                ["isCurrent"] = "true",
                ["sha256"] = new string('0', 64)
            });
        Assert.Equal(HttpStatusCode.Created, secondResume.StatusCode);
        using var secondJson = JsonDocument.Parse(await secondResume.Content.ReadAsStringAsync());
        var actualSecondId = secondJson.RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(forgedResumeId, actualSecondId);
        Assert.False(secondJson.RootElement.GetProperty("isCurrent").GetBoolean());

        var dbResume = await InDbAsync(db => db.ResumeFiles.SingleAsync(r => r.Id == actualSecondId));
        Assert.Equal(actualProfileId, dbResume.CandidateProfileId);
        Assert.NotEqual(forgedStorageKey, dbResume.StorageKey);
        Assert.NotEqual(new string('0', 64), dbResume.Sha256);
    }

    [Fact]
    public async Task Every_error_and_success_response_under_candidates_carries_cache_control_no_store()
    {
        var user = await CreateSessionAsync();

        // 404 before profile exists
        using var missing = await SendJsonAsync(HttpMethod.Get, "/api/candidates/me/profile", user);
        AssertProblemJson(missing, HttpStatusCode.NotFound);

        // 201 create
        var (_, etag) = await CreateProfileAsync(user);

        // 428 missing If-Match
        using var noMatch = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody());
        AssertProblemJson(noMatch, (HttpStatusCode)428);

        // 412 stale If-Match
        using var stale = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody(), ifMatch: "\"999999\"");
        AssertProblemJson(stale, HttpStatusCode.PreconditionFailed);

        // 400 validation
        using var bad = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/links", user, new { type = "Website", url = "javascript:alert(1)" });
        AssertProblemJson(bad, HttpStatusCode.BadRequest);

        // 201 + 409 duplicate skill
        using var okSkill = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/skills", user, new { name = "Go" });
        Assert.Equal(HttpStatusCode.Created, okSkill.StatusCode);
        AssertNoStore(okSkill);
        var skillId = JsonDocument.Parse(await okSkill.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        using var dupSkill = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/skills", user, new { name = "  go  " });
        AssertProblemJson(dupSkill, HttpStatusCode.Conflict);

        // 204 delete
        using var delSkill = await SendJsonAsync(HttpMethod.Delete, $"/api/candidates/me/skills/{skillId}", user);
        Assert.Equal(HttpStatusCode.NoContent, delSkill.StatusCode);
        AssertNoStore(delSkill);

        // 200 update
        using var updated = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody("Ada V2"), ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        AssertNoStore(updated);
    }
}
