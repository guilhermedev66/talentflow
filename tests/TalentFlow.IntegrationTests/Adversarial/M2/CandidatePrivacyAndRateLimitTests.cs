using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.IntegrationTests.Adversarial.M2;

[Collection(AdversarialCollection.Name)]
public sealed class CandidatePrivacyAndRateLimitTests(PostgresFixture postgres) : CandidateAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Export_and_deletion_require_password_enforce_lockout_and_never_echo_password()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user, "Locked Candidate");

        var wrongSecret = "WRONG_SECRET_PASSWORD_7731";

        // 3 wrong passwords on data-export (3/h) + 2 wrong passwords on deletion-request (2/3 per day) = 5 failures -> lockout!
        for (var i = 0; i < 3; i++)
        {
            using var res = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/data-export", user, new { password = wrongSecret });
            AssertProblemJson(res, HttpStatusCode.Unauthorized);
            Assert.DoesNotContain(wrongSecret, await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        for (var i = 0; i < 2; i++)
        {
            using var res = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = wrongSecret });
            AssertProblemJson(res, HttpStatusCode.Unauthorized);
            Assert.DoesNotContain(wrongSecret, await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Account is now locked out: even the CORRECT password must fail with 401 on deletion-request (3rd of 3/day) and on /api/auth/login.
        using var lockedDeletion = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = DefaultPassword });
        AssertProblemJson(lockedDeletion, HttpStatusCode.Unauthorized);

        using var lockedLogin = await SendJsonAsync(HttpMethod.Post, "/api/auth/login", null, new { email = user.Email, password = DefaultPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, lockedLogin.StatusCode);

        // Zero DataRequests were created by failed attempts; failures were audited without password or PII.
        Assert.Equal(0, await InDbAsync(db => db.DataRequests.CountAsync(r => r.UserId == user.UserId)));
        var audits = await InDbAsync(db => db.AuditEvents.Where(a => a.ActorUserId == user.UserId).ToListAsync());
        Assert.Contains(audits, a => a.Action == "candidate.reauth.failed");
        Assert.Contains(audits, a => a.Action == "candidate.deletion_request.failed");
        Assert.All(audits, a =>
        {
            var combined = $"{a.Action}|{a.TargetType}|{a.TargetId}";
            Assert.DoesNotContain(wrongSecret, combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Locked Candidate", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(user.Email, combined, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Deletion_request_is_idempotent_under_concurrency_cancellable_and_preserves_data_and_session()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user, "Grace Period Candidate");
        using var up = await UploadResumeAsync(user, MakeValidPdf("grace"), "grace-cv.pdf", "application/pdf");
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);

        // Two concurrent valid deletion requests -> one 201 and one 200 with the EXACT same DataRequest id.
        var gate = new TaskCompletionSource();
        var t1 = Task.Run(async () => { await gate.Task; return await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = DefaultPassword }); });
        var t2 = Task.Run(async () => { await gate.Task; return await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/deletion-request", user, new { password = DefaultPassword }); });
        gate.SetResult();
        var responses = await Task.WhenAll(t1, t2);
        Guid requestId;
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            var ids = new List<Guid>();
            foreach (var r in responses)
            {
                AssertNoStore(r);
                using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                Assert.Equal("Pending", doc.RootElement.GetProperty("status").GetString());
                var requestedAt = doc.RootElement.GetProperty("requestedAt").GetDateTimeOffset();
                var scheduledFor = doc.RootElement.GetProperty("scheduledFor").GetDateTimeOffset();
                Assert.InRange((scheduledFor - requestedAt).TotalDays, 13.9, 14.1);
                ids.Add(doc.RootElement.GetProperty("id").GetGuid());
            }
            Assert.Equal(ids[0], ids[1]);
            requestId = ids[0];
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }

        Assert.Equal(1, await InDbAsync(db => db.DataRequests.CountAsync(r => r.UserId == user.UserId && r.Status == DataRequestStatus.Pending)));

        // Session stays valid and profile stays editable during grace period.
        using var getProfile = await SendJsonAsync(HttpMethod.Get, "/api/candidates/me/profile", user);
        Assert.Equal(HttpStatusCode.OK, getProfile.StatusCode);
        using var editProfile = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user,
            ValidProfileBody("Edited During Grace"), ifMatch: getProfile.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, editProfile.StatusCode);

        // Cancel pending deletion request -> 204; second cancel -> 404.
        using var cancel1 = await SendJsonAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", user);
        Assert.Equal(HttpStatusCode.NoContent, cancel1.StatusCode);
        AssertNoStore(cancel1);

        using var cancel2 = await SendJsonAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", user);
        AssertProblemJson(cancel2, HttpStatusCode.NotFound);

        var dbReq = await InDbAsync(db => db.DataRequests.SingleAsync(r => r.Id == requestId));
        Assert.Equal(DataRequestStatus.Cancelled, dbReq.Status);
        Assert.NotNull(dbReq.CancelledAt);
    }

    [Fact]
    public async Task Export_contains_only_owner_active_data_and_audit_events_contain_no_pii_or_original_filename()
    {
        var owner = await CreateSessionAsync();
        var other = await CreateSessionAsync();
        await CreateProfileAsync(owner, "Owner Private Name");
        await CreateProfileAsync(other, "OTHER_USER_LEAK_SENTINEL");

        await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/skills", owner, new { name = "OwnerSkill" });
        await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/skills", other, new { name = "OTHER_SKILL_SENTINEL" });

        using var activeUp = await UploadResumeAsync(owner, MakeValidPdf("active"), "owner-active-secret-name.pdf", "application/pdf");
        Assert.Equal(HttpStatusCode.Created, activeUp.StatusCode);
        using var deletedUp = await UploadResumeAsync(owner, MakeValidPdf("deleted"), "owner-deleted-secret-name.pdf", "application/pdf");
        Assert.Equal(HttpStatusCode.Created, deletedUp.StatusCode);
        var deletedId = JsonDocument.Parse(await deletedUp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        using var delRes = await SendJsonAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{deletedId}", owner);
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);

        using var exportRes = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/data-export", owner, new { password = DefaultPassword });
        Assert.Equal(HttpStatusCode.OK, exportRes.StatusCode);
        AssertNoStore(exportRes);
        var json = await exportRes.Content.ReadAsStringAsync();

        Assert.Contains("Owner Private Name", json);
        Assert.Contains("OwnerSkill", json);
        Assert.Contains("owner-active-secret-name.pdf", json);
        Assert.DoesNotContain("owner-deleted-secret-name", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OTHER_USER_LEAK_SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OTHER_SKILL_SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        foreach (var forbidden in new[] { "storageKey", "passwordHash", "securityStamp", "tokenHash", "rowVersion" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);

        // Verify AuditEvents contain no PII or original file names.
        var audits = await InDbAsync(db => db.AuditEvents.Where(a => a.ActorUserId == owner.UserId).ToListAsync());
        Assert.Contains(audits, a => a.Action == "candidate.resume.uploaded");
        Assert.Contains(audits, a => a.Action == "candidate.resume.deleted");
        Assert.Contains(audits, a => a.Action == "candidate.data_export");
        Assert.All(audits, a =>
        {
            var fields = $"{a.Action}|{a.TargetType}|{a.TargetId}";
            Assert.DoesNotContain("Owner Private Name", fields, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("98765-4321", fields, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("owner-active-secret-name", fields, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("owner-deleted-secret-name", fields, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(DefaultPassword, fields, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Export_rate_limit_enforces_per_user_and_chained_ip_ceiling_across_path_variants()
    {
        // Per-user: 3/hour; Chained per-IP: 10/hour.
        // 4 users x 3 requests = 12 requests (each <= 3/user), mixing trailing slash and casing -> strictly 10 admitted, 2x429.
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        var paths = new[] { "/api/candidates/me/data-export", "/api/candidates/me/data-export/", "/API/CANDIDATES/ME/DATA-EXPORT", "/api/candidates/me/Data-Export/" };

        var ok = 0;
        var limited = 0;
        var idx = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < 3; i++)
            {
                using var res = await SendJsonAsync(HttpMethod.Post, paths[idx++ % paths.Length], user, new { password = DefaultPassword });
                if (res.StatusCode == HttpStatusCode.OK) ok++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    Assert.True(res.Headers.Contains("Retry-After"));
                    limited++;
                }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(10, ok);
        Assert.Equal(2, limited);

        // Semicolon and encoded %2F path tricks must NOT execute the action (404, never 200).
        using var semi = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me/data-export;x=1", users[0], new { password = DefaultPassword });
        Assert.Equal(HttpStatusCode.NotFound, semi.StatusCode);
        using var encoded = await SendJsonAsync(HttpMethod.Post, "/api/candidates/me%2Fdata-export", users[0], new { password = DefaultPassword });
        Assert.Equal(HttpStatusCode.NotFound, encoded.StatusCode);
    }

    [Fact]
    public async Task Upload_rate_limit_enforces_per_user_and_chained_ip_ceiling_across_path_variants()
    {
        // Per-user: 10/hour; Chained per-IP: 30/hour.
        // 4 users x 8 invalid tiny uploads = 32 requests (each < 10/user) mixing trailing slash & casing -> 30 admitted (400), 2x429.
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        foreach (var u in users) await CreateProfileAsync(u);

        var paths = new[] { "/api/candidates/me/resumes", "/api/candidates/me/resumes/", "/API/CANDIDATES/ME/RESUMES", "/api/candidates/me/Resumes/" };
        var badBytes = "not-a-pdf"u8.ToArray();
        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < 8; i++)
            {
                using var res = await UploadResumeAsync(user, badBytes, "bad.pdf", "application/pdf", path: paths[idx++ % paths.Length]);
                if (res.StatusCode == HttpStatusCode.BadRequest) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    limited++;
                }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(30, admitted);
        Assert.Equal(2, limited);
    }

    [Fact]
    public async Task Deletion_request_rate_limit_enforces_per_user_and_chained_ip_ceiling_across_path_variants()
    {
        // Per-user: 3/day; Chained per-IP: 10/day.
        // 4 users x 3 requests = 12 requests (each <= 3/user) mixing trailing slash & casing -> strictly 10 admitted, 2x429.
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        var paths = new[] { "/api/candidates/me/deletion-request", "/api/candidates/me/deletion-request/", "/API/CANDIDATES/ME/DELETION-REQUEST", "/api/candidates/me/Deletion-Request/" };

        var admitted = 0;
        var limited = 0;
        var idx = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < 3; i++)
            {
                using var res = await SendJsonAsync(HttpMethod.Post, paths[idx++ % paths.Length], user, new { password = DefaultPassword });
                if (res.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    limited++;
                }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(10, admitted);
        Assert.Equal(2, limited);
    }

    [Fact]
    public async Task Download_rate_limit_enforces_per_user_and_chained_ip_ceiling_across_path_variants()
    {
        // Per-user: 60/hour; Chained per-IP: 180/hour.
        // 4 users x 50 requests = 200 requests (each < 60/user) mixing trailing slash & casing -> strictly 180 admitted, 20x429.
        var users = new[] { await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync(), await CreateSessionAsync() };
        var resumeIds = new Guid[users.Length];
        for (var u = 0; u < users.Length; u++)
        {
            await CreateProfileAsync(users[u]);
            using var up = await UploadResumeAsync(users[u], MakeValidPdf($"dl-{u}"), "dl.pdf", "application/pdf");
            Assert.Equal(HttpStatusCode.Created, up.StatusCode);
            resumeIds[u] = JsonDocument.Parse(await up.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        }

        var admitted = 0;
        var limited = 0;
        for (var u = 0; u < users.Length; u++)
        {
            var id = resumeIds[u];
            var paths = new[]
            {
                $"/api/candidates/me/resumes/{id}/download",
                $"/api/candidates/me/resumes/{id}/download/",
                $"/API/CANDIDATES/ME/RESUMES/{id}/DOWNLOAD",
                $"/api/candidates/me/Resumes/{id}/Download/"
            };
            for (var i = 0; i < 50; i++)
            {
                using var res = await SendJsonAsync(HttpMethod.Get, paths[i % paths.Length], users[u]);
                if (res.StatusCode == HttpStatusCode.OK) admitted++;
                else if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                    limited++;
                }
                else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
            }
        }
        Assert.Equal(180, admitted);
        Assert.Equal(20, limited);
    }

    [Fact]
    public async Task Candidate_write_rate_limit_enforces_120_per_minute_across_path_variants()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        // Per-user: 120/min (121st request must be 429), mixing trailing slash and casing on DELETE non-existent skill (fast 404).
        var id = Guid.NewGuid();
        var paths = new[]
        {
            $"/api/candidates/me/skills/{id}",
            $"/api/candidates/me/skills/{id}/",
            $"/API/CANDIDATES/ME/SKILLS/{id}",
            $"/api/candidates/me/Skills/{id}/"
        };
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        for (var i = 0; i < 125; i++)
        {
            using var res = await SendJsonAsync(HttpMethod.Delete, paths[i % paths.Length], user);
            if (res.StatusCode == HttpStatusCode.NotFound) admitted++;
            else if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                AssertProblemJson(res, HttpStatusCode.TooManyRequests);
                limited++;
            }
            else Assert.Fail($"Unexpected status {(int)res.StatusCode}");
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Run too slow for a single 1-minute window.");
        // CreateProfileAsync already consumed 1 of the 120 candidate-write permits for this user.
        Assert.Equal(119, admitted);
        Assert.Equal(6, limited);
    }

    [Fact]
    [Trait("finding", "M2-ADV-001")]
    public async Task Cancel_deletion_request_should_enforce_candidate_deletion_3_per_day_contract()
    {
        // docs/API_CONTRACTS.md:103 specifies policy `candidate-deletion` (3/day per user, 10/day per IP)
        // for "POST (and cancel) deletion-request".
        // In src/TalentFlow.Api/Controllers/CandidateDataRightsController.cs:106, CancelDeletion uses
        // [EnableRateLimiting("candidate-write")] (120/min) instead of "candidate-deletion" (3/day).
        var user = await CreateSessionAsync();
        for (var i = 0; i < 3; i++)
        {
            using var res = await SendJsonAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", user);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using var fourth = await SendJsonAsync(HttpMethod.Delete, "/api/candidates/me/deletion-request", user);
        AssertProblemJson(fourth, HttpStatusCode.TooManyRequests);
    }
}
