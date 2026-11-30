using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

[Collection(AdversarialCollection.Name)]
public sealed class PublicSearchAndFavoritesAdversarialTests(PostgresFixture postgres) : JobAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Public_search_and_detail_expose_only_open_published_jobs_of_active_orgs_with_uniform_404_and_strict_dto_allowlist()
    {
        var admin = await CreateSessionAsync();
        var activeSlug = $"active-{Guid.NewGuid():N}"[..24];
        var activeOrg = await CreateOrgAsync(admin, activeSlug);

        var inactiveSlug = $"inactive-{Guid.NewGuid():N}"[..24];
        var inactiveOrg = await CreateOrgAsync(admin, inactiveSlug);

        var uniqueTag = $"PUBTAG{Guid.NewGuid():N}"[..16];

        // 1. Open Published job with ShowSalary = true.
        var (openWithSalId, _, _) = await CreatePublishedJobAsync(admin, activeOrg.Id,
            ValidJobBody(title: $"{uniqueTag} Open Visible Salary", description: $"Details {uniqueTag}",
                salaryMin: 10000m, salaryMax: 15000m, currency: "BRL", showSalary: true,
                closesAt: DateTimeOffset.UtcNow.AddDays(15)));

        // 2. Open Published job with ShowSalary = false.
        var (openHiddenSalId, _, _) = await CreatePublishedJobAsync(admin, activeOrg.Id,
            ValidJobBody(title: $"{uniqueTag} Open Hidden Salary", description: $"Details {uniqueTag}",
                salaryMin: 7000m, salaryMax: 9000m, currency: "USD", showSalary: false));

        // 3. Non-public states in active org: Draft, Paused, Closed, Archived, Expired Published.
        var (draftId, _) = await CreateJobAsync(admin, activeOrg.Id, ValidJobBody(title: $"{uniqueTag} Draft"));

        var (pausedId, pausedTag, _) = await CreatePublishedJobAsync(admin, activeOrg.Id, ValidJobBody(title: $"{uniqueTag} Paused"));
        await TransitionJobAsync(admin, activeOrg.Id, pausedId, "pause", pausedTag);

        var (closedId, closedTag, _) = await CreatePublishedJobAsync(admin, activeOrg.Id, ValidJobBody(title: $"{uniqueTag} Closed"));
        await TransitionJobAsync(admin, activeOrg.Id, closedId, "close", closedTag);

        var (archivedId, archivedTag) = await CreateJobAsync(admin, activeOrg.Id, ValidJobBody(title: $"{uniqueTag} Archived"));
        await TransitionJobAsync(admin, activeOrg.Id, archivedId, "archive", archivedTag);

        var (expiredId, _, _) = await CreatePublishedJobAsync(admin, activeOrg.Id,
            ValidJobBody(title: $"{uniqueTag} Expired", closesAt: DateTimeOffset.UtcNow.AddDays(5)));
        // Move ClosesAt into the past in Postgres to test read-time expiration evaluation.
        await InDbAsync(db => db.Jobs.IgnoreQueryFilters().Where(j => j.Id == expiredId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.ClosesAt, DateTimeOffset.UtcNow.AddMinutes(-2))));

        // 4. Published job in an organization that is then deactivated.
        var (inactiveOrgJobId, _, _) = await CreatePublishedJobAsync(admin, inactiveOrg.Id,
            ValidJobBody(title: $"{uniqueTag} InactiveOrg"));
        await InDbAsync(db => db.Organizations.Where(o => o.Id == inactiveOrg.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false)));

        // Search anonymously for uniqueTag -> ONLY the 2 open jobs appear!
        using var searchRes = await Client.GetAsync($"/api/jobs?q={uniqueTag}");
        Assert.Equal(HttpStatusCode.OK, searchRes.StatusCode);
        AssertPublicCache30(searchRes);
        Assert.Contains("Authorization", searchRes.Headers.Vary.ToString(), StringComparison.OrdinalIgnoreCase);

        var searchRaw = await searchRes.Content.ReadAsStringAsync();
        using var searchDoc = JsonDocument.Parse(searchRaw);
        AssertExactProperties(searchDoc.RootElement, ["items", "page", "pageSize", "total"]);

        var items = searchDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(2, searchDoc.RootElement.GetProperty("total").GetInt32());

        var returnedIds = items.Select(i => i.GetProperty("id").GetGuid()).ToHashSet();
        Assert.Equal([openWithSalId, openHiddenSalId], returnedIds);

        // Strict JSON property allowlist on every list item.
        string[] listItemAllowlist = ["id", "title", "location", "workMode", "employmentType", "seniority", "publishedAt", "closesAt", "salary", "organization"];
        foreach (var item in items)
        {
            AssertExactProperties(item, listItemAllowlist);
            AssertExactProperties(item.GetProperty("organization"), ["name", "slug"]);
            var id = item.GetProperty("id").GetGuid();
            var salary = item.GetProperty("salary");
            if (id == openWithSalId)
            {
                AssertExactProperties(salary, ["min", "max", "currency"]);
                Assert.Equal(10000m, salary.GetProperty("min").GetDecimal());
                Assert.Equal(15000m, salary.GetProperty("max").GetDecimal());
                Assert.Equal("BRL", salary.GetProperty("currency").GetString());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, salary.ValueKind);
            }
        }
        // Hidden salary values & currency must not appear anywhere in search JSON.
        Assert.DoesNotContain("7000", searchRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("9000", searchRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("USD", searchRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(activeOrg.Id.ToString(), searchRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(admin.UserId.ToString(), searchRaw, StringComparison.OrdinalIgnoreCase);

        // Strict JSON property allowlist on GET /api/jobs/{id} (detail).
        string[] detailAllowlist = ["id", "title", "description", "location", "workMode", "employmentType", "seniority", "publishedAt", "closesAt", "salary", "organization", "requirements"];
        string[] reqAllowlist = ["id", "kind", "text", "isRequired", "minYears"];
        foreach (var id in new[] { openWithSalId, openHiddenSalId })
        {
            using var detailRes = await Client.GetAsync($"/api/jobs/{id}");
            Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
            AssertPublicCache30(detailRes);
            Assert.Null(detailRes.Headers.ETag); // Never leak internal xmin/ETag publicly.
            using var doc = JsonDocument.Parse(await detailRes.Content.ReadAsStringAsync());
            AssertExactProperties(doc.RootElement, detailAllowlist);
            AssertExactProperties(doc.RootElement.GetProperty("organization"), ["name", "slug"]);
            foreach (var r in doc.RootElement.GetProperty("requirements").EnumerateArray())
                AssertExactProperties(r, reqAllowlist);
            if (id == openHiddenSalId)
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("salary").ValueKind);
        }

        // Uniform 404 Problem Details for EVERY non-public state, expired, inactive org, and unknown GUID.
        using var unknownRes = await Client.GetAsync($"/api/jobs/{Guid.NewGuid()}");
        AssertProblemJson(unknownRes, HttpStatusCode.NotFound, requireNoStore: true);
        var unknownBody = await unknownRes.Content.ReadAsStringAsync();

        foreach (var hiddenId in new[] { draftId, pausedId, closedId, archivedId, expiredId, inactiveOrgJobId })
        {
            using var res = await Client.GetAsync($"/api/jobs/{hiddenId}");
            AssertProblemJson(res, HttpStatusCode.NotFound, requireNoStore: true);
            Assert.Equal(unknownBody, await res.Content.ReadAsStringAsync());
        }

        // organizationSlug filter: inactive org vs unknown slug return identical empty 200 (no oracle).
        using var inactiveSlugRes = await Client.GetAsync($"/api/jobs?organizationSlug={inactiveSlug}");
        using var unknownSlugRes = await Client.GetAsync($"/api/jobs?organizationSlug=no-such-org-{Guid.NewGuid():N}"[..40]);
        Assert.Equal(HttpStatusCode.OK, inactiveSlugRes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknownSlugRes.StatusCode);
        Assert.Equal(await unknownSlugRes.Content.ReadAsStringAsync(), await inactiveSlugRes.Content.ReadAsStringAsync());

        // Active org slug filter returns the active org's open jobs.
        using var activeSlugRes = await Client.GetAsync($"/api/jobs?organizationSlug={activeSlug}");
        Assert.Equal(HttpStatusCode.OK, activeSlugRes.StatusCode);
        using var activeSlugDoc = JsonDocument.Parse(await activeSlugRes.Content.ReadAsStringAsync());
        Assert.Equal(2, activeSlugDoc.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Hidden_salary_cannot_be_probed_via_salary_filter_or_sort_oracle()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var tag = $"SALORACLE{Guid.NewGuid():N}"[..16];

        var (lowId, _, _) = await CreatePublishedJobAsync(admin, org.Id,
            ValidJobBody(title: $"{tag} Low", salaryMin: 4000m, salaryMax: 5000m, currency: "BRL", showSalary: true));
        var (hiddenId, _, _) = await CreatePublishedJobAsync(admin, org.Id,
            ValidJobBody(title: $"{tag} Hidden", salaryMin: 7000m, salaryMax: 8000m, currency: "BRL", showSalary: false));
        var (highId, _, _) = await CreatePublishedJobAsync(admin, org.Id,
            ValidJobBody(title: $"{tag} High", salaryMin: 12000m, salaryMax: 15000m, currency: "BRL", showSalary: true));

        // Salary range filter strictly targeting hiddenId's actual salary must NOT return hiddenId.
        using (var mid = await Client.GetAsync($"/api/jobs?q={tag}&salaryMin=6500&salaryMax=8500"))
        {
            Assert.Equal(HttpStatusCode.OK, mid.StatusCode);
            using var doc = JsonDocument.Parse(await mid.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("items").EnumerateArray());
        }

        // Broad salary filter still excludes hiddenId and includes lowId & highId.
        using (var broad = await Client.GetAsync($"/api/jobs?q={tag}&salaryMin=1000&salaryMax=20000"))
        {
            Assert.Equal(HttpStatusCode.OK, broad.StatusCode);
            using var doc = JsonDocument.Parse(await broad.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToHashSet();
            Assert.Equal([lowId, highId], ids);
            Assert.DoesNotContain(hiddenId, ids);
        }

        // Any attempt to sort by salary must be rejected with 400.
        foreach (var badSort in new[] { "salary", "salaryMin", "salaryMax", "salary_asc", "salary_desc", "createdAt", "organizationId" })
        {
            using var res = await Client.GetAsync($"/api/jobs?sort={badSort}");
            AssertProblemJson(res, HttpStatusCode.BadRequest, requireNoStore: true);
        }

        // Negative salary filters -> 400.
        using (var negMin = await Client.GetAsync("/api/jobs?salaryMin=-1"))
            AssertProblemJson(negMin, HttpStatusCode.BadRequest, requireNoStore: true);
        using (var negMax = await Client.GetAsync("/api/jobs?salaryMax=-5"))
            AssertProblemJson(negMax, HttpStatusCode.BadRequest, requireNoStore: true);
    }

    [Fact]
    [Trait("finding", "M3-ADV-001")]
    public async Task Public_search_should_reject_inverted_salary_filter_range_with_400()
    {
        // M3_SPEC.md:43 makes M3_DESIGN_REVIEW.md I2 binding:
        // "No filtro público por faixa salarial (minSalary/maxSalary), rejeitar negativos/invertidos (minSalary > maxSalary) ou fora de faixa com 400".
        using var res = await Client.GetAsync("/api/jobs?salaryMin=20000&salaryMax=10000");
        AssertProblemJson(res, HttpStatusCode.BadRequest, requireNoStore: true);
    }

    [Fact]
    public async Task Public_search_escapes_like_wildcards_rejects_deep_paging_control_chars_and_oversized_terms()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var tag = $"ESC{Guid.NewGuid():N}"[..12];

        var (literalId, _, _) = await CreatePublishedJobAsync(admin, org.Id,
            ValidJobBody(title: $"{tag} 100%_real\\slash", description: "Contains literal percent, underscore and backslash."));
        var (plainId, _, _) = await CreatePublishedJobAsync(admin, org.Id,
            ValidJobBody(title: $"{tag} plain job", description: "Normal words only."));

        // Searching with literal % or _ or \ must NOT act as SQL wildcard matching plainId!
        foreach (var (term, shouldMatchLiteral) in new[]
        {
            ($"{tag} 100%", true),
            ($"{tag} 100%_", true),
            ($"{tag} 100%_real\\slash", true),
            ($"{tag} %", false),
            ($"{tag} _", false),
            ($"{tag} \\%", false)
        })
        {
            using var res = await Client.GetAsync($"/api/jobs?q={Uri.EscapeDataString(term)}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToHashSet();
            Assert.DoesNotContain(plainId, ids);
            if (shouldMatchLiteral) Assert.Contains(literalId, ids);
            else Assert.DoesNotContain(literalId, ids);
        }

        // Quotes and SQL-like payloads must return 200 safely without error or SQL leak.
        foreach (var tricky in new[] { "'\"--", "'; DROP TABLE \"Jobs\"; --", "a%b_c\\d'e\"f" })
        {
            using var res = await Client.GetAsync($"/api/jobs?q={Uri.EscapeDataString(tricky)}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // Null byte (%00) and oversized terms (101 chars and 10 KB) -> 400 without echoing term.
        using (var nulRes = await Client.GetAsync("/api/jobs?q=hello%00world"))
        {
            AssertProblemJson(nulRes, HttpStatusCode.BadRequest, requireNoStore: true);
            Assert.DoesNotContain("hello", await nulRes.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        var term10Kb = "SENTINEL10KB_" + new string('a', 10_240);
        using (var bigRes = await Client.GetAsync($"/api/jobs?q={term10Kb}"))
        {
            Assert.True(bigRes.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestUriTooLong);
            Assert.DoesNotContain("SENTINEL10KB_", await bigRes.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
        using (var len101 = await Client.GetAsync($"/api/jobs?q=SENTINEL101_{new string('a', 90)}"))
        {
            AssertProblemJson(len101, HttpStatusCode.BadRequest, requireNoStore: true);
            Assert.DoesNotContain("SENTINEL101_", await len101.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // Pagination caps: pageSize <= 50, page * pageSize <= 1000.
        using (var okEdge = await Client.GetAsync("/api/jobs?page=20&pageSize=50"))
            Assert.Equal(HttpStatusCode.OK, okEdge.StatusCode);
        foreach (var badPaging in new[]
        {
            "/api/jobs?page=0",
            "/api/jobs?pageSize=0",
            "/api/jobs?pageSize=51",
            "/api/jobs?page=21&pageSize=50",
            "/api/jobs?page=101&pageSize=10",
            "/api/jobs?dir=sideways"
        })
        {
            using var res = await Client.GetAsync(badPaging);
            AssertProblemJson(res, HttpStatusCode.BadRequest, requireNoStore: true);
        }
    }

    [Fact]
    public async Task Cache_control_is_public_only_on_anonymous_200_and_no_store_for_credentials_management_and_favorites()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (pubId, _, _) = await CreatePublishedJobAsync(admin, org.Id);

        // Anonymous 200 on list and detail -> public, max-age=30.
        using (var anonList = await Client.GetAsync("/api/jobs"))
        {
            Assert.Equal(HttpStatusCode.OK, anonList.StatusCode);
            AssertPublicCache30(anonList);
        }
        using (var anonDetail = await Client.GetAsync($"/api/jobs/{pubId}"))
        {
            Assert.Equal(HttpStatusCode.OK, anonDetail.StatusCode);
            AssertPublicCache30(anonDetail);
        }

        // Authenticated request to public list/detail -> no-store (never public).
        using (var authListReq = AuthorizedRequest(HttpMethod.Get, "/api/jobs", admin))
        using (var authList = await Client.SendAsync(authListReq))
        {
            Assert.Equal(HttpStatusCode.OK, authList.StatusCode);
            AssertNoStore(authList);
        }
        using (var authDetailReq = AuthorizedRequest(HttpMethod.Get, $"/api/jobs/{pubId}", admin))
        using (var authDetail = await Client.SendAsync(authDetailReq))
        {
            Assert.Equal(HttpStatusCode.OK, authDetail.StatusCode);
            AssertNoStore(authDetail);
        }

        // Management routes & favorites -> no-store.
        using (var mgmtList = await OrgJobSendAsync(HttpMethod.Get, org.Id, "", admin))
        {
            Assert.Equal(HttpStatusCode.OK, mgmtList.StatusCode);
            AssertNoStore(mgmtList);
        }
        using (var favList = await FavoriteSendAsync(HttpMethod.Get, admin))
        {
            Assert.Equal(HttpStatusCode.OK, favList.StatusCode);
            AssertNoStore(favList);
        }
    }

    [Fact]
    [Trait("finding", "M3-ADV-002")]
    public async Task Non_200_public_job_responses_including_model_binding_400_and_invalid_guid_404_should_set_no_store()
    {
        // docs/API_CONTRACTS.md:151:
        // "Cache-Control: public, max-age=30 only on anonymous 200 responses; requests carrying credentials and every non-200 get no-store."
        using (var badInt = await Client.GetAsync("/api/jobs?page=not-an-integer"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badInt.StatusCode);
            AssertNoStore(badInt);
        }
        using (var badGuid = await Client.GetAsync("/api/jobs/not-a-guid"))
        {
            Assert.Equal(HttpStatusCode.NotFound, badGuid.StatusCode);
            AssertNoStore(badGuid);
        }
    }

    [Fact]
    public async Task Favorites_enforce_ownership_idor_idempotency_non_public_404_and_hide_unpublished_jobs_without_leaking_title()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        var (pubId, pubTag, _) = await CreatePublishedJobAsync(admin, org.Id, ValidJobBody("Secret Title When Paused"));
        var (draftId, _) = await CreateJobAsync(admin, org.Id, ValidJobBody("Org Draft Job"));

        var candidateA = await CreateSessionAsync();
        var candidateB = await CreateSessionAsync();

        // 1. Non-public jobs (including own org's draft by org admin who is also a Candidate!) -> 404.
        using (var adminFavDraft = await FavoriteSendAsync(HttpMethod.Put, admin, $"/{draftId}"))
            AssertProblemJson(adminFavDraft, HttpStatusCode.NotFound, requireNoStore: true);
        using (var candFavDraft = await FavoriteSendAsync(HttpMethod.Put, candidateA, $"/{draftId}"))
            AssertProblemJson(candFavDraft, HttpStatusCode.NotFound, requireNoStore: true);
        using (var candFavMissing = await FavoriteSendAsync(HttpMethod.Put, candidateA, $"/{Guid.NewGuid()}"))
            AssertProblemJson(candFavMissing, HttpStatusCode.NotFound, requireNoStore: true);

        // 2. PUT idempotency -> 204 twice, strictly 1 DB row.
        using (var put1 = await FavoriteSendAsync(HttpMethod.Put, candidateA, $"/{pubId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, put1.StatusCode);
            AssertNoStore(put1);
        }
        using (var put2 = await FavoriteSendAsync(HttpMethod.Put, candidateA, $"/{pubId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, put2.StatusCode);
            AssertNoStore(put2);
        }
        Assert.Equal(1, await InDbAsync(db => db.JobFavorites.CountAsync(f => f.CandidateUserId == candidateA.UserId && f.JobId == pubId)));

        // 3. Horizontal IDOR: Candidate B cannot see or delete Candidate A's favorite.
        using (var listB = await FavoriteSendAsync(HttpMethod.Get, candidateB))
        {
            Assert.Equal(HttpStatusCode.OK, listB.StatusCode);
            AssertNoStore(listB);
            Assert.Equal("[]", (await listB.Content.ReadAsStringAsync()).Trim());
        }
        using (var delB = await FavoriteSendAsync(HttpMethod.Delete, candidateB, $"/{pubId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, delB.StatusCode);
            AssertNoStore(delB);
        }
        Assert.Equal(1, await InDbAsync(db => db.JobFavorites.CountAsync(f => f.CandidateUserId == candidateA.UserId && f.JobId == pubId)));

        // 4. Job pauses -> GET /favorites returns { jobId, available: false } with job: null and NO title!
        await TransitionJobAsync(admin, org.Id, pubId, "pause", pubTag);
        using (var listAfterPause = await FavoriteSendAsync(HttpMethod.Get, candidateA))
        {
            Assert.Equal(HttpStatusCode.OK, listAfterPause.StatusCode);
            AssertNoStore(listAfterPause);
            var raw = await listAfterPause.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Secret Title When Paused", raw, StringComparison.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(raw);
            var entry = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal(pubId, entry.GetProperty("jobId").GetGuid());
            Assert.False(entry.GetProperty("available").GetBoolean());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("job").ValueKind);
        }

        // Re-favoriting a now-paused job must return 404 (not re-confirm existence).
        using (var putPaused = await FavoriteSendAsync(HttpMethod.Put, candidateA, $"/{pubId}"))
            AssertProblemJson(putPaused, HttpStatusCode.NotFound, requireNoStore: true);

        // DELETE is idempotent and frees the favorite even after the job stopped being public.
        using (var del1 = await FavoriteSendAsync(HttpMethod.Delete, candidateA, $"/{pubId}"))
            Assert.Equal(HttpStatusCode.NoContent, del1.StatusCode);
        using (var del2 = await FavoriteSendAsync(HttpMethod.Delete, candidateA, $"/{pubId}"))
            Assert.Equal(HttpStatusCode.NoContent, del2.StatusCode);
        using (var delUnknown = await FavoriteSendAsync(HttpMethod.Delete, candidateA, $"/{Guid.NewGuid()}"))
            Assert.Equal(HttpStatusCode.NoContent, delUnknown.StatusCode);
    }

    [Fact]
    public async Task Favorites_200_limit_holds_under_concurrency_and_idempotent_put_at_cap_succeeds()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var candidate = await CreateSessionAsync();

        // Seed 202 Published jobs and 199 favorites for candidate directly in Postgres.
        var jobIds = new Guid[202];
        await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            for (var i = 0; i < 202; i++)
            {
                var id = Guid.NewGuid();
                jobIds[i] = id;
                await using var jobCmd = new NpgsqlCommand(
                    """
                    INSERT INTO "Jobs"
                        ("Id","OrganizationId","CreatedByUserId","Title","Description","Location","WorkMode","EmploymentType","Seniority","ShowSalary","Status","CreatedAt","UpdatedAt","PublishedAt")
                    VALUES
                        (@id,@org,@user,@title,'Public job','Remote','Remote','FullTime','Mid',FALSE,'Published',now(),now(),now())
                    """, conn, tx);
                jobCmd.Parameters.AddWithValue("id", id);
                jobCmd.Parameters.AddWithValue("org", org.Id);
                jobCmd.Parameters.AddWithValue("user", admin.UserId);
                jobCmd.Parameters.AddWithValue("title", $"FavSeed {i}");
                await jobCmd.ExecuteNonQueryAsync();

                if (i < 199)
                {
                    await using var favCmd = new NpgsqlCommand(
                        """
                        INSERT INTO "JobFavorites" ("Id","CandidateUserId","JobId","CreatedAt")
                        VALUES (@fid,@uid,@jid,now())
                        """, conn, tx);
                    favCmd.Parameters.AddWithValue("fid", Guid.NewGuid());
                    favCmd.Parameters.AddWithValue("uid", candidate.UserId);
                    favCmd.Parameters.AddWithValue("jid", id);
                    await favCmd.ExecuteNonQueryAsync();
                }
            }
            await tx.CommitAsync();
        }

        // Fire 3 concurrent PUTs for jobs 199, 200, 201 -> strictly 1 succeeds (204), 2 fail (409).
        var gate = new TaskCompletionSource();
        var tasks = new[] { jobIds[199], jobIds[200], jobIds[201] }.Select(jid => Task.Run(async () =>
        {
            await gate.Task;
            return await FavoriteSendAsync(HttpMethod.Put, candidate, $"/{jid}");
        })).ToArray();
        gate.SetResult();
        var responses = await Task.WhenAll(tasks);

        try
        {
            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.NoContent));
            Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
            foreach (var c in responses.Where(r => r.StatusCode == HttpStatusCode.Conflict))
                AssertProblemJson(c, HttpStatusCode.Conflict, requireNoStore: true);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }

        Assert.Equal(200, await InDbAsync(db => db.JobFavorites.CountAsync(f => f.CandidateUserId == candidate.UserId)));

        // Idempotent PUT for an ALREADY-favorited public job when at 200 -> 204 (NOT 409).
        using var idempotent = await FavoriteSendAsync(HttpMethod.Put, candidate, $"/{jobIds[0]}");
        Assert.Equal(HttpStatusCode.NoContent, idempotent.StatusCode);
        Assert.Equal(200, await InDbAsync(db => db.JobFavorites.CountAsync(f => f.CandidateUserId == candidate.UserId)));
    }

    private static void AssertExactProperties(JsonElement obj, string[] expected)
    {
        Assert.Equal(JsonValueKind.Object, obj.ValueKind);
        var actual = obj.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var sortedExpected = expected.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(sortedExpected, actual);
    }
}
