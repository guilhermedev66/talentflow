using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.IntegrationTests.Adversarial.M3;

[Collection(AdversarialCollection.Name)]
public sealed class JobAccessIdorAndValidationTests(PostgresFixture postgres) : JobAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Cross_tenant_admin_outsider_platform_admin_and_inactive_org_receive_uniform_404_on_every_management_route()
    {
        var adminA = await CreateSessionAsync();
        var orgA = await CreateOrgAsync(adminA);
        var (jobA1, etagA1) = await CreateJobAsync(adminA, orgA.Id, ValidJobBody("Org A Job 1"));
        var (reqA1, etagA1After) = await AddRequirementAsync(adminA, orgA.Id, jobA1, etagA1);
        var (jobA2, etagA2) = await CreateJobAsync(adminA, orgA.Id, ValidJobBody("Org A Job 2"));
        var (reqA2, _) = await AddRequirementAsync(adminA, orgA.Id, jobA2, etagA2, ValidRequirementBody(text: "Org A Job 2 Req"));

        var adminB = await CreateSessionAsync();
        var orgB = await CreateOrgAsync(adminB);
        var (jobB, etagB) = await CreateJobAsync(adminB, orgB.Id, ValidJobBody("Org B Secret Job"));
        var (reqB, etagBAfter) = await AddRequirementAsync(adminB, orgB.Id, jobB, etagB, ValidRequirementBody(text: "Org B Secret Req"));

        var outsider = await CreateSessionAsync();

        var orgBRoutes = new (HttpMethod Method, string Path, object? Body, string? IfMatch)[]
        {
            (HttpMethod.Get, "", null, null),
            (HttpMethod.Post, "", ValidJobBody("Intrusion"), null),
            (HttpMethod.Get, $"/{jobB}", null, null),
            (HttpMethod.Put, $"/{jobB}", ValidJobBody("Tampered"), etagBAfter),
            (HttpMethod.Post, $"/{jobB}/publish", new { reason = "x" }, etagBAfter),
            (HttpMethod.Post, $"/{jobB}/resume", new { reason = "x" }, etagBAfter),
            (HttpMethod.Post, $"/{jobB}/pause", new { reason = "x" }, etagBAfter),
            (HttpMethod.Post, $"/{jobB}/close", new { reason = "x" }, etagBAfter),
            (HttpMethod.Post, $"/{jobB}/archive", new { reason = "x" }, etagBAfter),
            (HttpMethod.Get, $"/{jobB}/history", null, null),
            (HttpMethod.Get, $"/{jobB}/requirements", null, null),
            (HttpMethod.Post, $"/{jobB}/requirements", ValidRequirementBody(text: "Injected"), etagBAfter),
            (HttpMethod.Put, $"/{jobB}/requirements/{reqB}", ValidRequirementBody(text: "Tampered"), etagBAfter),
            (HttpMethod.Delete, $"/{jobB}/requirements/{reqB}", null, etagBAfter)
        };

        foreach (var (method, path, body, tag) in orgBRoutes)
        {
            // 1. Admin A targeting route orgB with header orgB (not a member of orgB) -> 404.
            using (var r1 = await OrgJobSendAsync(method, orgB.Id, path, adminA, headerOrgId: orgB.Id, body: body, ifMatch: tag))
                AssertProblemJson(r1, HttpStatusCode.NotFound, requireNoStore: true);

            // 2. Admin A targeting route orgB with header orgA (routeOrg != tenant) -> 404.
            using (var r2 = await OrgJobSendAsync(method, orgB.Id, path, adminA, headerOrgId: orgA.Id, body: body, ifMatch: tag))
                AssertProblemJson(r2, HttpStatusCode.NotFound, requireNoStore: true);

            // 3. Admin B targeting own route orgB WITHOUT X-Organization-Id header -> 404.
            using (var r3 = await OrgJobSendAsync(method, orgB.Id, path, adminB, body: body, ifMatch: tag, includeOrgHeader: false))
                AssertProblemJson(r3, HttpStatusCode.NotFound, requireNoStore: true);

            // 4. Candidate outsider without membership -> 404.
            using (var r4 = await OrgJobSendAsync(method, orgB.Id, path, outsider, headerOrgId: orgB.Id, body: body, ifMatch: tag))
                AssertProblemJson(r4, HttpStatusCode.NotFound, requireNoStore: true);
        }

        // 5. Cross-tenant & cross-job IDOR: Admin A accesses Org B's job/req under Org A's route & tenant header -> 404.
        using (var crossJobGet = await OrgJobSendAsync(HttpMethod.Get, orgA.Id, $"/{jobB}", adminA))
            AssertProblemJson(crossJobGet, HttpStatusCode.NotFound, requireNoStore: true);
        using (var crossJobHist = await OrgJobSendAsync(HttpMethod.Get, orgA.Id, $"/{jobB}/history", adminA))
            AssertProblemJson(crossJobHist, HttpStatusCode.NotFound, requireNoStore: true);
        using (var crossJobReqList = await OrgJobSendAsync(HttpMethod.Get, orgA.Id, $"/{jobB}/requirements", adminA))
            AssertProblemJson(crossJobReqList, HttpStatusCode.NotFound, requireNoStore: true);
        using (var crossTenantReqPut = await OrgJobSendAsync(HttpMethod.Put, orgA.Id, $"/{jobA1}/requirements/{reqB}", adminA,
            body: ValidRequirementBody(text: "CrossTenant"), ifMatch: etagA1After))
            AssertProblemJson(crossTenantReqPut, HttpStatusCode.NotFound, requireNoStore: true);
        using (var crossTenantReqDel = await OrgJobSendAsync(HttpMethod.Delete, orgA.Id, $"/{jobA1}/requirements/{reqB}", adminA, ifMatch: etagA1After))
            AssertProblemJson(crossTenantReqDel, HttpStatusCode.NotFound, requireNoStore: true);
        // Same-tenant cross-job requirement IDOR (reqA2 accessed through jobA1) -> 404.
        using (var crossJobReqPut = await OrgJobSendAsync(HttpMethod.Put, orgA.Id, $"/{jobA1}/requirements/{reqA2}", adminA,
            body: ValidRequirementBody(text: "CrossJob"), ifMatch: etagA1After))
            AssertProblemJson(crossJobReqPut, HttpStatusCode.NotFound, requireNoStore: true);
        using (var crossJobReqDel = await OrgJobSendAsync(HttpMethod.Delete, orgA.Id, $"/{jobA1}/requirements/{reqA2}", adminA, ifMatch: etagA1After))
            AssertProblemJson(crossJobReqDel, HttpStatusCode.NotFound, requireNoStore: true);

        // 6. PlatformAdmin has NO special access to org job routes (404) and receives 403 on favorites.
        var (platformFactory, platformClient, platformAdmin) = await CreatePlatformAdminHostAsync();
        using (platformClient)
        await using (platformFactory)
        {
            foreach (var (method, path, body, tag) in new[]
            {
                (HttpMethod.Get, $"/api/organizations/{orgB.Id}/jobs", (object?)null, (string?)null),
                (HttpMethod.Get, $"/api/organizations/{orgB.Id}/jobs/{jobB}", null, null),
                (HttpMethod.Post, $"/api/organizations/{orgB.Id}/jobs/{jobB}/archive", new { reason = "pa" }, etagBAfter)
            })
            {
                using var req = new HttpRequestMessage(method, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", platformAdmin.AccessToken);
                req.Headers.Add("X-Organization-Id", orgB.Id.ToString());
                if (body is not null) req.Content = JsonContent.Create(body);
                if (tag is not null) req.Headers.TryAddWithoutValidation("If-Match", tag);
                using var res = await platformClient.SendAsync(req);
                AssertProblemJson(res, HttpStatusCode.NotFound, requireNoStore: true);
            }

            foreach (var (method, path) in new[]
            {
                (HttpMethod.Get, "/api/candidates/me/favorites"),
                (HttpMethod.Put, $"/api/candidates/me/favorites/{jobB}"),
                (HttpMethod.Delete, $"/api/candidates/me/favorites/{jobB}")
            })
            {
                using var req = new HttpRequestMessage(method, path);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", platformAdmin.AccessToken);
                using var res = await platformClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                AssertNoStore(res);
            }
        }

        // 7. Deactivated organization -> 404 even for its own OrganizationAdmin.
        await InDbAsync(db => db.Organizations.Where(o => o.Id == orgB.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false)));
        foreach (var (method, path, body, tag) in new[]
        {
            (HttpMethod.Get, "", (object?)null, (string?)null),
            (HttpMethod.Post, "", ValidJobBody("Inactive Org"), null),
            (HttpMethod.Get, $"/{jobB}", null, null),
            (HttpMethod.Put, $"/{jobB}", ValidJobBody("Inactive Edit"), etagBAfter),
            (HttpMethod.Post, $"/{jobB}/publish", new { reason = "x" }, etagBAfter),
            (HttpMethod.Post, $"/{jobB}/archive", new { reason = "x" }, etagBAfter),
            (HttpMethod.Get, $"/{jobB}/history", null, null)
        })
        {
            using var res = await OrgJobSendAsync(method, orgB.Id, path, adminB, body: body, ifMatch: tag);
            AssertProblemJson(res, HttpStatusCode.NotFound, requireNoStore: true);
        }

        // Confirm Org B's job and requirements were untouched by all attempts.
        var intactReq = await InDbAsync(db => db.JobRequirements.IgnoreQueryFilters().SingleAsync(r => r.Id == reqB));
        Assert.Equal("Org B Secret Req", intactReq.Text);
        var intactReqA2 = await InDbAsync(db => db.JobRequirements.IgnoreQueryFilters().SingleAsync(r => r.Id == reqA2));
        Assert.Equal("Org A Job 2 Req", intactReqA2.Text);
        Assert.NotEqual(Guid.Empty, reqA1);
    }

    [Fact]
    public async Task Recruiter_can_manage_jobs_but_cannot_archive_getting_404_without_mutating_state_or_history()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var recruiter = await CreateRecruiterAsync(admin, org.Id);

        var (jobId, etag) = await CreateJobAsync(recruiter, org.Id, ValidJobBody("Recruiter Managed"));

        // Recruiter attempting to archive Draft (with and without If-Match) -> uniform 404, no mutation.
        using (var archWithTag = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/archive", recruiter, body: new { reason = "sneaky" }, ifMatch: etag))
            AssertProblemJson(archWithTag, HttpStatusCode.NotFound, requireNoStore: true);
        using (var archNoTag = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/archive", recruiter))
            AssertProblemJson(archNoTag, HttpStatusCode.NotFound, requireNoStore: true);

        Assert.Equal(JobStatus.Draft, (await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId))).Status);
        Assert.Equal(0, await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().CountAsync(h => h.JobId == jobId)));

        // Recruiter can add requirement, publish, pause, resume, close and read history.
        (_, etag) = await AddRequirementAsync(recruiter, org.Id, jobId, etag);
        etag = await TransitionJobAsync(recruiter, org.Id, jobId, "publish", etag);
        etag = await TransitionJobAsync(recruiter, org.Id, jobId, "pause", etag);
        etag = await TransitionJobAsync(recruiter, org.Id, jobId, "resume", etag);
        etag = await TransitionJobAsync(recruiter, org.Id, jobId, "close", etag);

        using (var hist = await OrgJobSendAsync(HttpMethod.Get, org.Id, $"/{jobId}/history", recruiter))
        {
            Assert.Equal(HttpStatusCode.OK, hist.StatusCode);
            AssertNoStore(hist);
        }

        // Recruiter attempting to archive Closed -> 404, still Closed, history count unchanged (4).
        using (var archClosed = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/archive", recruiter, body: new { reason = "try" }, ifMatch: etag))
            AssertProblemJson(archClosed, HttpStatusCode.NotFound, requireNoStore: true);

        Assert.Equal(JobStatus.Closed, (await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId))).Status);
        Assert.Equal(4, await InDbAsync(db => db.JobStatusHistories.IgnoreQueryFilters().CountAsync(h => h.JobId == jobId)));
        Assert.Equal(0, await InDbAsync(db => db.AuditEvents.CountAsync(a => a.Action == "job.archived" && a.TargetId == jobId.ToString())));

        // OrganizationAdmin CAN archive -> 200.
        await TransitionJobAsync(admin, org.Id, jobId, "archive", etag);
        Assert.Equal(JobStatus.Archived, (await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId))).Status);
    }

    [Fact]
    public async Task Mass_assignment_fields_in_job_and_requirement_bodies_are_ignored()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var foreignOrg = Guid.NewGuid();
        var foreignUser = Guid.NewGuid();
        var forgedJobId = Guid.NewGuid();
        var forgedDate = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var forgedCreate = new
        {
            id = forgedJobId,
            organizationId = foreignOrg,
            createdByUserId = foreignUser,
            status = "Published",
            createdAt = forgedDate,
            updatedAt = forgedDate,
            publishedAt = forgedDate,
            closedAt = forgedDate,
            rowVersion = 999999u,
            title = "Legit Draft",
            description = "Clean description.",
            location = "Remote",
            workMode = "Remote",
            employmentType = "FullTime",
            seniority = "Mid",
            salaryMin = 8000m,
            salaryMax = 12000m,
            currency = "BRL",
            showSalary = true
        };

        using var created = await OrgJobSendAsync(HttpMethod.Post, org.Id, "", admin, body: forgedCreate);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var jobId = createdJson.GetProperty("id").GetGuid();
        var etag = created.Headers.ETag!.Tag;

        Assert.NotEqual(forgedJobId, jobId);
        var dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
        Assert.Equal(org.Id, dbJob.OrganizationId);
        Assert.Equal(admin.UserId, dbJob.CreatedByUserId);
        Assert.Equal(JobStatus.Draft, dbJob.Status);
        Assert.Null(dbJob.PublishedAt);
        Assert.Null(dbJob.ClosedAt);
        Assert.True(dbJob.CreatedAt > forgedDate);

        // Also send forged fields on PUT update -> still Draft, same OrganizationId & CreatedByUserId.
        using var updated = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin, body: forgedCreate, ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        etag = updated.Headers.ETag!.Tag;

        dbJob = await InDbAsync(db => db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == jobId));
        Assert.Equal(org.Id, dbJob.OrganizationId);
        Assert.Equal(admin.UserId, dbJob.CreatedByUserId);
        Assert.Equal(JobStatus.Draft, dbJob.Status);
        Assert.Null(dbJob.PublishedAt);

        // Forged requirement fields (id, jobId, organizationId) are ignored.
        var forgedReqId = Guid.NewGuid();
        using var reqRes = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
            body: new { id = forgedReqId, jobId = Guid.NewGuid(), organizationId = foreignOrg, kind = "Skill", text = "SQL", isRequired = true, minYears = 2 },
            ifMatch: etag);
        Assert.Equal(HttpStatusCode.Created, reqRes.StatusCode);
        var reqId = JsonDocument.Parse(await reqRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(forgedReqId, reqId);
        var dbReq = await InDbAsync(db => db.JobRequirements.IgnoreQueryFilters().SingleAsync(r => r.Id == reqId));
        Assert.Equal(jobId, dbReq.JobId);
        Assert.Equal(org.Id, dbReq.OrganizationId);
    }

    [Fact]
    public async Task Input_validation_enforces_lengths_enums_salary_and_control_or_bidi_chars_without_echo()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        var invalidJobs = new (string Label, object Body, string SecretSentinel)[]
        {
            ("title too long", ValidJobBody(title: "SENTINEL_TITLE_" + new string('x', 110)), "SENTINEL_TITLE_"),
            ("description too long", ValidJobBody(description: "SENTINEL_DESC_" + new string('x', 10_000)), "SENTINEL_DESC_"),
            ("location too long", ValidJobBody(location: "SENTINEL_LOC_" + new string('x', 115)), "SENTINEL_LOC_"),
            ("numeric workMode", ValidJobBody(workMode: "1"), "workMode"),
            ("undefined workMode", ValidJobBody(workMode: "Teleport"), "Teleport"),
            ("numeric employmentType", ValidJobBody(employmentType: "999"), "999"),
            ("numeric seniority", ValidJobBody(seniority: "2"), "seniority"),
            ("title with RTLO", ValidJobBody(title: "Engineer\u202ESENTINEL_BIDI"), "SENTINEL_BIDI"),
            ("title with NUL", ValidJobBody(title: "Engineer\0SENTINEL_NUL"), "SENTINEL_NUL"),
            ("description with BEL", ValidJobBody(description: "Clean\x07SENTINEL_BEL"), "SENTINEL_BEL"),
            ("negative salaryMin", ValidJobBody(salaryMin: -1m, salaryMax: 5000m), "-1"),
            ("inverted salary", ValidJobBody(salaryMin: 20000m, salaryMax: 10000m), "20000"),
            ("excessive salary", ValidJobBody(salaryMin: 1m, salaryMax: 10_000_001m), "10000001"),
            ("missing currency with salary", ValidJobBody(salaryMin: 5000m, salaryMax: 8000m, currency: null), "5000"),
            ("unsupported currency", ValidJobBody(salaryMin: 5000m, salaryMax: 8000m, currency: "ZZZ"), "ZZZ"),
            ("showSalary true without range", ValidJobBody(salaryMin: null, salaryMax: null, currency: null, showSalary: true), "true")
        };

        foreach (var (label, body, sentinel) in invalidJobs)
        {
            using var res = await OrgJobSendAsync(HttpMethod.Post, org.Id, "", admin, body: body);
            Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"{label}: expected 400, got {(int)res.StatusCode}");
            AssertNoStore(res);
            var text = await res.Content.ReadAsStringAsync();
            if (sentinel.StartsWith("SENTINEL_", StringComparison.Ordinal) || sentinel is "Teleport" or "ZZZ")
                Assert.DoesNotContain(sentinel, text, StringComparison.OrdinalIgnoreCase);
        }

        var (jobId, etag) = await CreateJobAsync(admin, org.Id);
        foreach (var badReq in new object[]
        {
            ValidRequirementBody(kind: "1"),
            ValidRequirementBody(kind: "Age"),
            ValidRequirementBody(text: "SENTINEL_REQ_" + new string('a', 300)),
            ValidRequirementBody(text: "Skill\u202ESENTINEL_REQ_BIDI"),
            ValidRequirementBody(minYears: -1),
            ValidRequirementBody(minYears: 61)
        })
        {
            using var res = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin, body: badReq, ifMatch: etag);
            AssertProblemJson(res, HttpStatusCode.BadRequest, requireNoStore: true);
            var text = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain("SENTINEL_REQ_", text, StringComparison.OrdinalIgnoreCase);
        }

        // Reason > 300 chars rejected with 400.
        (_, etag) = await AddRequirementAsync(admin, org.Id, jobId, etag);
        using var longReason = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/publish", admin,
            body: new { reason = "SENTINEL_REASON_" + new string('r', 300) }, ifMatch: etag);
        AssertProblemJson(longReason, HttpStatusCode.BadRequest, requireNoStore: true);
        Assert.DoesNotContain("SENTINEL_REASON_", await longReason.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sensitive_attribute_terms_rejected_without_echo_and_plausible_false_positives_checked()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);
        var (jobId, etag) = await CreateJobAsync(admin, org.Id);

        // PT and EN terms with case, accent, and whitespace variations across all sensitive categories.
        var forbiddenSamples = new (string Sample, string TokenMustNotEcho)[]
        {
            ("IDADE máxima de 30 anos", "IDADE"),
            ("Candidatos com 25 anos   de   idade", "anos"),
            ("Must be OLDER   THAN 21 and AGE under 35", "OLDER"),
            ("Apenas SEXO masculino", "masculino"),
            ("Preferência por GÊNERO feminino", "feminino"),
            ("Gender: FEMALE candidates only", "FEMALE"),
            ("RAÇA branca obrigatória", "branca"),
            ("Cor   da   pele clara", "pele"),
            ("Specific RACE or ethnic background", "ethnic"),
            ("ESTADO   CIVIL: solteiro", "solteiro"),
            ("Marital status: MARRIED preferred", "MARRIED"),
            ("RELIGIÃO católica praticante", "católica"),
            ("Religion: church member", "church"),
            ("Enviar currículo com FOTO atualizada", "atualizada"),
            ("Attach a recent PHOTO", "Attach"),
            ("Sem DEFICIÊNCIA física", "física"),
            ("No DISABILITY allowed", "DISABILITY"),
            ("Não aceita PCD", "PCD"),
            ("Sem GRAVIDEZ planejada", "planejada"),
            ("ORIENTAÇÃO   SEXUAL declarada", "declarada"),
            ("NACIONALIDADE brasileira nata", "brasileira")
        };

        foreach (var (sample, token) in forbiddenSamples)
        {
            // Rejected in JobRequirement.Text without echo.
            using var reqRes = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
                body: ValidRequirementBody(kind: "Other", text: sample), ifMatch: etag);
            Assert.True(reqRes.StatusCode == HttpStatusCode.BadRequest,
                $"Requirement '{sample}' expected 400, got {(int)reqRes.StatusCode}");
            var reqBody = await reqRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain(token, reqBody, StringComparison.OrdinalIgnoreCase);

            // Also rejected in Job.Description without echo.
            using var jobRes = await OrgJobSendAsync(HttpMethod.Post, org.Id, "", admin,
                body: ValidJobBody(description: $"Responsabilidades: {sample}"));
            Assert.True(jobRes.StatusCode == HttpStatusCode.BadRequest,
                $"Description '{sample}' expected 400, got {(int)jobRes.StatusCode}");
            var jobBody = await jobRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain(token, jobBody, StringComparison.OrdinalIgnoreCase);
        }

        // Positive controls: legitimate professional skills that share substrings with sensitive terms.
        foreach (var legitimate in new[]
        {
            "Experiência de 5 anos em backend",
            "Fotografia e edição de imagens",
            "Qualidade de código e revisão por pares",
            "Senioridade técnica para mentoria"
        })
        {
            using var ok = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
                body: ValidRequirementBody(kind: "Skill", text: legitimate), ifMatch: etag);
            Assert.True(ok.StatusCode == HttpStatusCode.Created,
                $"Legitimate requirement '{legitimate}' was unexpectedly rejected with {(int)ok.StatusCode}: {await ok.Content.ReadAsStringAsync()}");
            etag = ok.Headers.ETag!.Tag;
        }

        // Documented heuristic trade-off probe: legitimate accessibility requirement containing the word "deficiência"
        // is currently rejected by the substring rule "deficiencia" (reported in docs/QA_REPORT.md).
        using var wcag = await OrgJobSendAsync(HttpMethod.Post, org.Id, $"/{jobId}/requirements", admin,
            body: ValidRequirementBody(kind: "Skill", text: "Acessibilidade digital para pessoas com deficiência (WCAG)"), ifMatch: etag);
        Assert.Equal(HttpStatusCode.BadRequest, wcag.StatusCode);
    }

    [Fact]
    public async Task Audit_events_record_all_job_actions_without_pii_or_job_text()
    {
        var admin = await CreateSessionAsync();
        var org = await CreateOrgAsync(admin);

        const string titleSentinel = "AUDIT_TITLE_SENTINEL_991";
        const string descSentinel = "AUDIT_DESC_SENTINEL_992";
        const string locSentinel = "AUDIT_LOC_SENTINEL_993";
        const string reqSentinel = "AUDIT_REQ_SENTINEL_994";
        const string reasonSentinel = "AUDIT_REASON_SENTINEL_995";

        var (jobId, etag) = await CreateJobAsync(admin, org.Id,
            ValidJobBody(title: titleSentinel, description: descSentinel, location: locSentinel));
        var (reqId, nextTag) = await AddRequirementAsync(admin, org.Id, jobId, etag, ValidRequirementBody(text: reqSentinel));
        etag = nextTag;

        using (var updReq = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}/requirements/{reqId}", admin,
            body: ValidRequirementBody(text: reqSentinel + "_V2"), ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, updReq.StatusCode);
            etag = updReq.Headers.ETag!.Tag;
        }
        var (req2Id, tag2) = await AddRequirementAsync(admin, org.Id, jobId, etag, ValidRequirementBody(text: "Temp Req"));
        etag = tag2;
        using (var delReq = await OrgJobSendAsync(HttpMethod.Delete, org.Id, $"/{jobId}/requirements/{req2Id}", admin, ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.NoContent, delReq.StatusCode);
            etag = delReq.Headers.ETag!.Tag;
        }

        etag = await TransitionJobAsync(admin, org.Id, jobId, "publish", etag, reason: reasonSentinel);
        using (var updPub = await OrgJobSendAsync(HttpMethod.Put, org.Id, $"/{jobId}", admin,
            body: ValidJobBody(title: titleSentinel, description: descSentinel + " edited", location: locSentinel), ifMatch: etag))
        {
            Assert.Equal(HttpStatusCode.OK, updPub.StatusCode);
            etag = updPub.Headers.ETag!.Tag;
        }
        etag = await TransitionJobAsync(admin, org.Id, jobId, "pause", etag, reason: reasonSentinel);
        etag = await TransitionJobAsync(admin, org.Id, jobId, "resume", etag, reason: reasonSentinel);
        etag = await TransitionJobAsync(admin, org.Id, jobId, "close", etag, reason: reasonSentinel);
        await TransitionJobAsync(admin, org.Id, jobId, "archive", etag, reason: reasonSentinel);

        var audits = await InDbAsync(db => db.AuditEvents
            .Where(a => a.OrganizationId == org.Id && a.TargetId == jobId.ToString())
            .ToListAsync());

        string[] expectedActions =
        [
            "job.created", "job.requirement.created", "job.requirement.updated", "job.requirement.deleted",
            "job.published", "job.updated", "job.paused", "job.resumed", "job.closed", "job.archived"
        ];
        foreach (var action in expectedActions)
            Assert.Contains(audits, a => a.Action == action);

        string[] forbidden = [titleSentinel, descSentinel, locSentinel, reqSentinel, reasonSentinel, admin.Email];
        Assert.All(audits, a =>
        {
            var combined = $"{a.Action}|{a.TargetType}|{a.TargetId}|{a.Ip}";
            foreach (var f in forbidden)
                Assert.DoesNotContain(f, combined, StringComparison.OrdinalIgnoreCase);
        });
    }
}
