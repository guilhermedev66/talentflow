using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.IntegrationTests.Adversarial.M4;

[Collection(AdversarialCollection.Name)]
public sealed class ApplicationSnapshotPrivacyAndIdorTests(PostgresFixture postgres) : ApplicationAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Snapshot_core_vs_details_consent_immutability_and_withdrawal_hiding()
    {
        var job = await CreatePublishedJobAsync(title: "Snapshot Role");

        // 1. Private profile with shareProfileDetails=true -> 400!
        var privateCand = await CreateCandidateReadyAsync(visibility: "Private", fullName: "Private Person", phone: "+55 11 11111-1111");
        using (var rejected = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", privateCand.Session,
            new { coverLetter = "Private apply", shareContactInfo = false, shareProfileDetails = true }))
        {
            AssertProblemJson(rejected, HttpStatusCode.BadRequest);
        }

        // Private profile with shareProfileDetails=false, shareContactInfo=false -> 201; recruiter sees Core only, no Details, no Contact.
        var (privAppId, _) = await ApplySuccessAsync(privateCand.Session, job.JobId,
            coverLetter: "Core only cover", shareContactInfo: false, shareProfileDetails: false);
        using (var recPriv = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{privAppId}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recPriv.StatusCode);
            AssertNoStore(recPriv);
            var raw = await recPriv.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("Private Person", doc.RootElement.GetProperty("core").GetProperty("fullName").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("details").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("contact").ValueKind);
            Assert.DoesNotContain(privateCand.Session.Email, raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("11111-1111", raw, StringComparison.Ordinal);
            Assert.DoesNotContain(privateCand.Session.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        }

        // 2. VisibleToApplied profile with shareProfileDetails=true and shareContactInfo=true -> 201; recruiter sees Core + Details + Contact.
        var fullCand = await CreateCandidateReadyAsync(visibility: "VisibleToApplied", fullName: "Original Ada", phone: "+55 11 22222-2222");
        var (fullAppId, fullAppTag) = await ApplySuccessAsync(fullCand.Session, job.JobId,
            coverLetter: "Full consent cover", shareContactInfo: true, shareProfileDetails: true);

        // Mutate candidate profile & add new skill AFTER applying -> recruiter MUST STILL see ORIGINAL snapshot (never live profile!).
        using (var editProf = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", fullCand.Session,
            ValidProfileBody(fullName: "LIVE_EDITED_NAME", headline: "LIVE_HEADLINE", summary: "LIVE_SUMMARY", phone: "+55 11 99999-9999", visibility: "VisibleToApplied"),
            ifMatch: fullCand.ProfileETag))
        {
            Assert.Equal(HttpStatusCode.OK, editProf.StatusCode);
            fullCand = fullCand with { ProfileETag = editProf.Headers.ETag!.Tag };
        }
        using (var newSkill = await SendAsync(HttpMethod.Post, "/api/candidates/me/skills", fullCand.Session, new { name = "LIVE_NEW_SKILL" }))
            Assert.Equal(HttpStatusCode.Created, newSkill.StatusCode);

        using (var recFull = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{fullAppId}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recFull.StatusCode);
            var raw = await recFull.Content.ReadAsStringAsync();
            Assert.Contains("Original Ada", raw);
            Assert.Contains("22222-2222", raw);
            Assert.Contains(fullCand.Session.Email, raw);
            Assert.DoesNotContain("LIVE_EDITED_NAME", raw);
            Assert.DoesNotContain("LIVE_HEADLINE", raw);
            Assert.DoesNotContain("LIVE_SUMMARY", raw);
            Assert.DoesNotContain("99999-9999", raw);
            Assert.DoesNotContain("LIVE_NEW_SKILL", raw);
            Assert.DoesNotContain(fullCand.Session.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("details").ValueKind);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("contact").ValueKind);
        }

        // 3. Switch profile to Private -> recruiter MUST NOT see Details anymore (Core + status remain).
        using (var toPrivate = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", fullCand.Session,
            ValidProfileBody(fullName: "LIVE_EDITED_NAME", visibility: "Private"), ifMatch: fullCand.ProfileETag))
        {
            Assert.Equal(HttpStatusCode.OK, toPrivate.StatusCode);
            fullCand = fullCand with { ProfileETag = toPrivate.Headers.ETag!.Tag };
        }
        using (var recAfterPrivate = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{fullAppId}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recAfterPrivate.StatusCode);
            using var doc = JsonDocument.Parse(await recAfterPrivate.Content.ReadAsStringAsync());
            Assert.Equal("Original Ada", doc.RootElement.GetProperty("core").GetProperty("fullName").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("details").ValueKind);
        }

        // Switch back to VisibleToApplied, then Withdraw -> recruiter MUST NOT see Details NOR Contact!
        using (var toVisible = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", fullCand.Session,
            ValidProfileBody(fullName: "LIVE_EDITED_NAME", visibility: "VisibleToApplied"), ifMatch: fullCand.ProfileETag))
            Assert.Equal(HttpStatusCode.OK, toVisible.StatusCode);

        using (var withdraw = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{fullAppId}/withdraw", fullCand.Session, new { reason = "Withdrawn" }, ifMatch: fullAppTag))
            Assert.Equal(HttpStatusCode.OK, withdraw.StatusCode);

        using (var recAfterWithdraw = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{fullAppId}", job.Admin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recAfterWithdraw.StatusCode);
            var raw = await recAfterWithdraw.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal("Withdrawn", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Original Ada", doc.RootElement.GetProperty("core").GetProperty("fullName").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("details").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("contact").ValueKind);
            Assert.DoesNotContain("22222-2222", raw);
            Assert.DoesNotContain(fullCand.Session.Email, raw, StringComparison.OrdinalIgnoreCase);
        }

        // Candidate owner still sees immutable stored snapshot in their own history.
        using (var ownDetail = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{fullAppId}", fullCand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, ownDetail.StatusCode);
            AssertNoStore(ownDetail);
            using var doc = JsonDocument.Parse(await ownDetail.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("snapshot").GetProperty("details").ValueKind);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("snapshot").GetProperty("contact").ValueKind);
        }
    }

    [Fact]
    [Trait("finding", "M4-ADV-001")]
    public async Task Switching_profile_to_Private_must_hide_both_details_and_contact_from_recruiter()
    {
        // Binding decision B1 (docs/M4_SPEC.md:50) & docs/API_CONTRACTS.md:216:
        // "Mudança posterior do perfil para Private ou desistência (Withdrawn) PASSA a ocultar Details (e contato) em leituras novas do recrutador, mantendo Core e status"
        // "For a Withdrawn application or a Private profile the Details and contact are omitted."
        var job = await CreatePublishedJobAsync(title: "Private Contact Hiding");
        var cand = await CreateCandidateReadyAsync(visibility: "VisibleToApplied", fullName: "Privacy Ada", phone: "+55 11 44444-4444");
        var (appId, _) = await ApplySuccessAsync(cand.Session, job.JobId, shareContactInfo: true, shareProfileDetails: true);

        // Switch profile to Private while application remains Active.
        using (var toPrivate = await SendAsync(HttpMethod.Put, "/api/candidates/me/profile", cand.Session,
            ValidProfileBody(fullName: "Privacy Ada", phone: "+55 11 44444-4444", visibility: "Private"), ifMatch: cand.ProfileETag))
            Assert.Equal(HttpStatusCode.OK, toPrivate.StatusCode);

        using var recRes = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}", job.Admin, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, recRes.StatusCode);
        var raw = await recRes.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("details").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("contact").ValueKind);
        Assert.DoesNotContain("44444-4444", raw);
        Assert.DoesNotContain(cand.Session.Email, raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Mass_assignment_on_apply_cannot_inject_snapshot_org_status_candidate_or_ids()
    {
        var job = await CreatePublishedJobAsync(title: "Mass Assignment Job");
        var cand = await CreateCandidateReadyAsync(fullName: "Real Candidate");
        var forgedId = Guid.NewGuid();
        var forgedOrg = Guid.NewGuid();
        var forgedUser = Guid.NewGuid();
        var forgedResume = Guid.NewGuid();

        using var res = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new
        {
            id = forgedId,
            jobId = Guid.NewGuid(),
            organizationId = forgedOrg,
            candidateUserId = forgedUser,
            status = "Withdrawn",
            coreSnapshot = "{\"fullName\":\"INJECTED_CORE\"}",
            detailsSnapshot = "{\"summary\":\"INJECTED_DETAILS\"}",
            contactSnapshot = "{\"email\":\"injected@evil.test\"}",
            resumeFileId = forgedResume,
            resumeSha256 = new string('F', 64),
            retainUntil = DateTimeOffset.UtcNow.AddDays(-10),
            coverLetter = "Honest letter",
            shareContactInfo = false,
            shareProfileDetails = false
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var appId = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(forgedId, appId);

        var dbApp = await InDbAsync(db => db.Applications.IgnoreQueryFilters().SingleAsync(a => a.Id == appId));
        Assert.Equal(job.JobId, dbApp.JobId);
        Assert.Equal(job.OrgId, dbApp.OrganizationId);
        Assert.Equal(cand.Session.UserId, dbApp.CandidateUserId);
        Assert.Equal(ApplicationStatus.Active, dbApp.Status);
        Assert.Equal(cand.ResumeId!.Value, dbApp.ResumeFileId);
        Assert.DoesNotContain("INJECTED_CORE", dbApp.CoreSnapshot);
        Assert.Contains("Real Candidate", dbApp.CoreSnapshot);
        Assert.Null(dbApp.DetailsSnapshot);
        Assert.Null(dbApp.ContactSnapshot);
        // M4-CR-I1: RetainUntil is NULL (retained) while the job is open (forged past retainUntil in request body was ignored).
        Assert.Null(dbApp.RetainUntil);
        Assert.True(dbApp.IsRetained(DateTimeOffset.UtcNow));

        // Closing and archiving the job must set RetainUntil to close/archive timestamp + 12 months.
        var beforeClose = DateTimeOffset.UtcNow;
        using var closeRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/close", job.Admin,
            new { reason = "filled" }, ifMatch: job.JobETag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, closeRes.StatusCode);
        var closedETag = closeRes.Headers.ETag!.Tag;
        var afterClose = DateTimeOffset.UtcNow;

        var afterCloseApp = await InDbAsync(db => db.Applications.IgnoreQueryFilters().SingleAsync(a => a.Id == appId));
        Assert.NotNull(afterCloseApp.RetainUntil);
        Assert.InRange(afterCloseApp.RetainUntil!.Value, beforeClose.AddMonths(12).AddSeconds(-2), afterClose.AddMonths(12).AddSeconds(2));

        var beforeArchive = DateTimeOffset.UtcNow;
        using var archiveRes = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/archive", job.Admin,
            new { reason = "archived" }, ifMatch: closedETag, orgHeader: job.OrgId);
        Assert.Equal(HttpStatusCode.OK, archiveRes.StatusCode);
        var afterArchive = DateTimeOffset.UtcNow;

        var afterArchiveApp = await InDbAsync(db => db.Applications.IgnoreQueryFilters().SingleAsync(a => a.Id == appId));
        Assert.NotNull(afterArchiveApp.RetainUntil);
        Assert.InRange(afterArchiveApp.RetainUntil!.Value, beforeArchive.AddMonths(12).AddSeconds(-2), afterArchive.AddMonths(12).AddSeconds(2));
    }

    [Fact]
    public async Task Resume_eligibility_requires_profile_and_non_infected_current_resume_and_allows_pending()
    {
        var job = await CreatePublishedJobAsync();

        // 1. User with NO profile -> 409 profile_required.
        var noProfile = await CreateSessionAsync();
        using (var r1 = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", noProfile, new { }))
        {
            AssertProblemJson(r1, HttpStatusCode.Conflict);
            Assert.Contains("profile_required", await r1.Content.ReadAsStringAsync());
        }

        // 2. Profile with NO resume -> 409 resume_required.
        var noResume = await CreateCandidateReadyAsync(withResume: false);
        using (var r2 = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", noResume.Session, new { }))
        {
            AssertProblemJson(r2, HttpStatusCode.Conflict);
            Assert.Contains("resume_required", await r2.Content.ReadAsStringAsync());
        }

        // 3. Infected resume -> cannot apply (409 resume_required), cannot download (404), cannot set-current (404).
        var infectedCand = await CreateCandidateReadyAsync();
        await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == infectedCand.ResumeId!.Value)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScanStatus, ScanStatus.Infected).SetProperty(r => r.IsCurrent, false)));
        using (var r3 = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", infectedCand.Session, new { }))
        {
            AssertProblemJson(r3, HttpStatusCode.Conflict);
            Assert.Contains("resume_required", await r3.Content.ReadAsStringAsync());
        }
        using (var dlInf = await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{infectedCand.ResumeId}/download", infectedCand.Session))
            AssertProblemJson(dlInf, HttpStatusCode.NotFound);
        using (var scInf = await SendAsync(HttpMethod.Post, $"/api/candidates/me/resumes/{infectedCand.ResumeId}/set-current", infectedCand.Session))
            AssertProblemJson(scInf, HttpStatusCode.NotFound);

        // 4. Pending resume -> apply IS allowed (201), recruiter download is blocked (409 resume_not_available).
        var pendingCand = await CreateCandidateReadyAsync();
        await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == pendingCand.ResumeId!.Value)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScanStatus, ScanStatus.Pending)));
        var (pendingAppId, _) = await ApplySuccessAsync(pendingCand.Session, job.JobId);
        using (var dlPending = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{pendingAppId}/resume", job.Admin, orgHeader: job.OrgId))
        {
            AssertProblemJson(dlPending, HttpStatusCode.Conflict);
            Assert.Contains("resume_not_available", await dlPending.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Cross_user_cross_tenant_cross_job_idor_and_role_boundaries_return_uniform_404_or_403()
    {
        var orgAJob1 = await CreatePublishedJobAsync(title: "Org A Job 1");
        var orgAJob2 = await CreatePublishedJobAsync(orgAJob1.Admin, orgAJob1.OrgId, "Org A Job 2");
        var recruiterA = await CreateRecruiterAsync(orgAJob1.Admin, orgAJob1.OrgId);

        var orgBAdmin = await CreateSessionAsync();
        var orgB = await CreateOrgAsync(orgBAdmin);
        var orgBJob = await CreatePublishedJobAsync(orgBAdmin, orgB.Id, "Org B Job");

        var candA = await CreateCandidateReadyAsync(fullName: "Candidate A");
        var candB = await CreateCandidateReadyAsync(fullName: "Candidate B");
        var (appAJob1, _) = await ApplySuccessAsync(candA.Session, orgAJob1.JobId);
        var (appAJob2, _) = await ApplySuccessAsync(candA.Session, orgAJob2.JobId);
        var (appBOrgB, _) = await ApplySuccessAsync(candA.Session, orgBJob.JobId);

        // 1. Candidate B gets 404 on Candidate A's detail & withdraw; list does not include A's apps.
        using (var bDetail = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appAJob1}", candB.Session))
            AssertProblemJson(bDetail, HttpStatusCode.NotFound);
        using (var bWithdraw = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appAJob1}/withdraw", candB.Session, new { }))
            AssertProblemJson(bWithdraw, HttpStatusCode.NotFound);
        using (var bList = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications", candB.Session))
        {
            Assert.Equal(HttpStatusCode.OK, bList.StatusCode);
            Assert.DoesNotContain(appAJob1.ToString(), await bList.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // 2. Cross-tenant: Admin A gets 404 on Org B's list, detail, resume (with orgB header, orgA header, or no header).
        string[] orgBRoutes =
        [
            $"/api/organizations/{orgB.Id}/jobs/{orgBJob.JobId}/applications",
            $"/api/organizations/{orgB.Id}/jobs/{orgBJob.JobId}/applications/{appBOrgB}",
            $"/api/organizations/{orgB.Id}/jobs/{orgBJob.JobId}/applications/{appBOrgB}/resume"
        ];
        foreach (var route in orgBRoutes)
        {
            using (var r1 = await SendAsync(HttpMethod.Get, route, orgAJob1.Admin, orgHeader: orgB.Id))
                AssertProblemJson(r1, HttpStatusCode.NotFound);
            using (var r2 = await SendAsync(HttpMethod.Get, route, orgAJob1.Admin, orgHeader: orgAJob1.OrgId))
                AssertProblemJson(r2, HttpStatusCode.NotFound);
            using (var r3 = await SendAsync(HttpMethod.Get, route, orgBAdmin, orgHeader: null))
                AssertProblemJson(r3, HttpStatusCode.NotFound);
            using (var r4 = await SendAsync(HttpMethod.Get, route, candB.Session, orgHeader: orgB.Id))
                AssertProblemJson(r4, HttpStatusCode.NotFound);
        }

        // 3. Cross-job child check inside SAME org: accessing appAJob2 under job1 (detail & resume) -> 404!
        using (var wrongJobDetail = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgAJob1.OrgId}/jobs/{orgAJob1.JobId}/applications/{appAJob2}", recruiterA, orgHeader: orgAJob1.OrgId))
            AssertProblemJson(wrongJobDetail, HttpStatusCode.NotFound);
        using (var wrongJobResume = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgAJob1.OrgId}/jobs/{orgAJob1.JobId}/applications/{appAJob2}/resume", recruiterA, orgHeader: orgAJob1.OrgId))
            AssertProblemJson(wrongJobResume, HttpStatusCode.NotFound);
        // Cross-org application id under orgA's job1 -> 404!
        using (var crossOrgApp = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgAJob1.OrgId}/jobs/{orgAJob1.JobId}/applications/{appBOrgB}", recruiterA, orgHeader: orgAJob1.OrgId))
            AssertProblemJson(crossOrgApp, HttpStatusCode.NotFound);

        // 4. Recruiter of Org A CAN read Org A's applications (list + detail), and NEVER sees Org B's.
        using (var recList = await SendAsync(HttpMethod.Get, $"/api/organizations/{orgAJob1.OrgId}/jobs/{orgAJob1.JobId}/applications", recruiterA, orgHeader: orgAJob1.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, recList.StatusCode);
            var body = await recList.Content.ReadAsStringAsync();
            Assert.Contains(appAJob1.ToString(), body);
            Assert.DoesNotContain(appAJob2.ToString(), body);
            Assert.DoesNotContain(appBOrgB.ToString(), body);
            Assert.DoesNotContain(candA.Session.UserId.ToString(), body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("candidateUserId", body, StringComparison.OrdinalIgnoreCase);
        }

        // 5. PlatformAdmin gets 403 on candidate routes and 404 on recruiter routes.
        var (pFactory, pClient, pAdmin) = await CreatePlatformAdminHostAsync();
        using (pClient)
        await using (pFactory)
        {
            foreach (var (method, uri) in new[]
            {
                (HttpMethod.Post, $"/api/jobs/{orgAJob1.JobId}/applications"),
                (HttpMethod.Get, "/api/candidates/me/applications"),
                (HttpMethod.Get, $"/api/candidates/me/applications/{appAJob1}"),
                (HttpMethod.Post, $"/api/candidates/me/applications/{appAJob1}/withdraw")
            })
            {
                using var req = new HttpRequestMessage(method, uri);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pAdmin.AccessToken);
                if (method == HttpMethod.Post) req.Content = JsonContent.Create(new { });
                using var res = await pClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                AssertNoStore(res);
            }
            using var recReq = new HttpRequestMessage(HttpMethod.Get, $"/api/organizations/{orgAJob1.OrgId}/jobs/{orgAJob1.JobId}/applications");
            recReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pAdmin.AccessToken);
            recReq.Headers.Add("X-Organization-Id", orgAJob1.OrgId.ToString());
            using var recRes = await pClient.SendAsync(recReq);
            AssertProblemJson(recRes, HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task ApplicationEvent_is_immutable_hides_ByUserId_and_job_snapshots_survive_edit_and_archive()
    {
        var job = await CreatePublishedJobAsync(title: "Original Snapshot Title");
        var cand = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplySuccessAsync(cand.Session, job.JobId);

        // 1. Direct DbContext update AND delete of ApplicationEvent must throw InvalidOperationException!
        using (var scope = CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ICurrentTenant>().OrganizationId = job.OrgId;
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var ev = await db.ApplicationEvents.SingleAsync(e => e.ApplicationId == appId);

            db.Entry(ev).Property(nameof(ApplicationEvent.At)).CurrentValue = DateTimeOffset.UtcNow.AddDays(-1);
            var updateEx = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("immutable", updateEx.Message, StringComparison.OrdinalIgnoreCase);

            db.Entry(ev).State = EntityState.Deleted;
            var deleteEx = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("immutable", deleteEx.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Both candidate and recruiter event DTOs never expose byUserId.
        using (var candDet = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", cand.Session))
        {
            var raw = await candDet.Content.ReadAsStringAsync();
            Assert.DoesNotContain("byUserId", raw, StringComparison.OrdinalIgnoreCase);
        }
        using (var recDet = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}", job.Admin, orgHeader: job.OrgId))
        {
            var raw = await recDet.Content.ReadAsStringAsync();
            Assert.DoesNotContain("byUserId", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(cand.Session.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Pause -> edit job title -> close -> archive -> candidate list & detail STILL show ORIGINAL JobTitleSnapshot & OrganizationNameSnapshot!
        string tag;
        using (var pause = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/pause", job.Admin, new { }, job.JobETag, job.OrgId))
            tag = pause.Headers.ETag!.Tag;
        using (var edit = await SendAsync(HttpMethod.Put, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}", job.Admin, new
        {
            title = "Renamed After Apply", description = "Build resilient APIs.", location = "Remote",
            workMode = "Remote", employmentType = "FullTime", seniority = "Senior", showSalary = false
        }, tag, job.OrgId))
            tag = edit.Headers.ETag!.Tag;
        using (var close = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/close", job.Admin, new { }, tag, job.OrgId))
            tag = close.Headers.ETag!.Tag;
        using (var archive = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/archive", job.Admin, new { }, tag, job.OrgId))
            Assert.Equal(HttpStatusCode.OK, archive.StatusCode);

        using (var list = await SendAsync(HttpMethod.Get, "/api/candidates/me/applications", cand.Session))
        {
            var raw = await list.Content.ReadAsStringAsync();
            Assert.Contains("Original Snapshot Title", raw);
            Assert.Contains(job.OrgName, raw);
            Assert.DoesNotContain("Renamed After Apply", raw);
        }
        using (var det = await SendAsync(HttpMethod.Get, $"/api/candidates/me/applications/{appId}", cand.Session))
        {
            var raw = await det.Content.ReadAsStringAsync();
            Assert.Contains("Original Snapshot Title", raw);
            Assert.Contains(job.OrgName, raw);
            Assert.DoesNotContain("Renamed After Apply", raw);
        }
    }

    [Fact]
    public async Task Pii_and_application_content_never_appear_in_audit_events_or_validation_errors()
    {
        var job = await CreatePublishedJobAsync();
        var cand = await CreateCandidateReadyAsync(
            fullName: "SENTINEL_NAME_77",
            phone: "+55 11 77777-8888",
            resumeFileName: "SENTINEL_FILENAME_77.pdf");

        const string coverSentinel = "SENTINEL_COVER_LETTER_77";
        const string reasonSentinel = "SENTINEL_WITHDRAW_REASON_77";

        // Cover letter > 2000 chars -> 400 without echo.
        using (var tooLong = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = coverSentinel + new string('x', 2000) }))
        {
            AssertProblemJson(tooLong, HttpStatusCode.BadRequest);
            Assert.DoesNotContain(coverSentinel, await tooLong.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        var (appId, etag) = await ApplySuccessAsync(cand.Session, job.JobId, coverLetter: coverSentinel, shareContactInfo: true, shareProfileDetails: true);
        using (var dl = await SendAsync(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume", job.Admin, orgHeader: job.OrgId))
            Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        using (var w = await SendAsync(HttpMethod.Post, $"/api/candidates/me/applications/{appId}/withdraw", cand.Session,
            new { reason = reasonSentinel }, ifMatch: etag))
            Assert.Equal(HttpStatusCode.OK, w.StatusCode);

        var audits = await InDbAsync(db => db.AuditEvents.Where(a => a.TargetId == appId.ToString()).ToListAsync());
        Assert.Contains(audits, a => a.Action == "application.created");
        Assert.Contains(audits, a => a.Action == "application.resume.downloaded");
        Assert.Contains(audits, a => a.Action == "application.withdrawn");

        string[] forbidden = [coverSentinel, reasonSentinel, "SENTINEL_NAME_77", "77777-8888", "SENTINEL_FILENAME_77", cand.Session.Email];
        Assert.All(audits, a =>
        {
            var fields = $"{a.Action}|{a.TargetType}|{a.TargetId}|{a.Ip}";
            foreach (var f in forbidden)
                Assert.DoesNotContain(f, fields, StringComparison.OrdinalIgnoreCase);
        });
    }
}
