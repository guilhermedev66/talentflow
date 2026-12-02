using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Notifications;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Scanning;
using TalentFlow.Infrastructure.Services;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.IntegrationTests.Adversarial.M8Round2;

[Collection(AdversarialCollection.Name)]
public sealed class M8RetentionAndStorageTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    protected override bool UseFakeClock => true;
    protected override bool WrapStorage => true;

    [Fact]
    public async Task Retention_exact_boundary_RetainUntil_equals_now_is_purged_while_future_and_null_remain()
    {
        var job = await CreateJobAsync(title: "Retention Boundary Job");
        var entry = job.Stages["Application"].Id;
        var baseTime = Now.AddDays(-10);

        var appNull = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, baseTime);
        var appFuture = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, baseTime);
        var appExact = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, baseTime);
        var appPast = await SeedCandidateAndApplicationAsync(job.OrgId, job.JobId, entry, baseTime);

        await InDbAsync(async db =>
        {
            await db.Applications.IgnoreQueryFilters().Where(a => a.Id == appFuture)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, (DateTimeOffset?)Now.AddSeconds(1)));
            await db.Applications.IgnoreQueryFilters().Where(a => a.Id == appExact)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, (DateTimeOffset?)Now));
            await db.Applications.IgnoreQueryFilters().Where(a => a.Id == appPast)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, (DateTimeOffset?)Now.AddSeconds(-1)));
        });

        using (var scope = CreateScope())
        {
            var purged = await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
            Assert.True(purged >= 2);
        }

        Assert.True(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appNull)));
        Assert.True(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appFuture)));
        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appExact)));
        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appPast)));
        Assert.False(await InDbAsync(db => db.ApplicationEvents.IgnoreQueryFilters().AnyAsync(e => e.ApplicationId == appExact || e.ApplicationId == appPast)));
    }

    [Fact]
    public async Task Retention_Closed_to_Archived_after_60_days_does_not_overwrite_RetainUntil()
    {
        var job = await CreateJobAsync(title: "Close Then Archive Job");
        var cand = await CreateCandidateReadyAsync("Close Archive Candidate");
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = "hello", shareContactInfo = false, shareProfileDetails = false });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        var closedTag = await TransitionJobAsync(job, "close");
        var retainAtClose = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync());
        Assert.NotNull(retainAtClose);

        // Advance clock by 60 days and archive the closed job
        FakeClock!.Advance(TimeSpan.FromDays(60));
        var freshAdmin = await LoginAsync(job.Admin.Email) with { UserId = job.Admin.UserId, Email = job.Admin.Email };
        await TransitionJobAsync(job with { Admin = freshAdmin }, "archive", closedTag);

        var retainAfterArchive = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync());
        Assert.Equal(retainAtClose, retainAfterArchive);
    }

    [Fact]
    public async Task Retention_shared_resume_survives_first_app_expiry_and_is_purged_only_after_second_app_expires()
    {
        var job1 = await CreateJobAsync(title: "Shared Resume Job 1");
        var job2 = await CreateJobAsync(admin: job1.Admin, orgId: job1.OrgId, title: "Shared Resume Job 2");
        var cand = await CreateCandidateReadyAsync("Shared Resume Candidate");

        var resume = await InDbAsync(db => db.ResumeFiles.AsNoTracking().SingleAsync(r => r.CandidateProfileId == cand.ProfileId && r.IsCurrent));
        var diskPath = Path.Combine(StorageRoot, resume.StorageKey.ToString("N"));
        Assert.True(File.Exists(diskPath));

        // Apply to BOTH jobs with the SAME resume
        using var a1 = await SendAsync(HttpMethod.Post, $"/api/jobs/{job1.JobId}/applications", cand.Session,
            new { coverLetter = "job1", shareContactInfo = false, shareProfileDetails = false });
        Assert.Equal(HttpStatusCode.Created, a1.StatusCode);
        var app1Id = JsonDocument.Parse(await a1.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        using var a2 = await SendAsync(HttpMethod.Post, $"/api/jobs/{job2.JobId}/applications", cand.Session,
            new { coverLetter = "job2", shareContactInfo = false, shareProfileDetails = false });
        Assert.Equal(HttpStatusCode.Created, a2.StatusCode);
        var app2Id = JsonDocument.Parse(await a2.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        // Candidate soft-deletes the resume -> binary MUST remain because both apps reference it
        using (var del = await SendAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{resume.Id}", cand.Session))
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.True(File.Exists(diskPath));

        // Close Job 1 (RetainUntil = T0 + 12m), keep Job 2 OPEN (RetainUntil = null)
        await TransitionJobAsync(job1, "close");

        // Advance past Job 1 retention -> App 1 is purged, BUT resume row AND binary MUST survive for Job 2!
        FakeClock!.Advance(TimeSpan.FromDays(370));
        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);

        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == app1Id)));
        Assert.True(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == app2Id)));
        Assert.True(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == resume.Id)));
        Assert.True(File.Exists(diskPath));

        // Recruiter on Job 2 can still download the shared resume!
        var freshAdmin = await LoginAsync(job1.Admin.Email) with { UserId = job1.Admin.UserId, Email = job1.Admin.Email };
        using (var dl = await SendAsync(HttpMethod.Get, $"/api/organizations/{job2.OrgId}/jobs/{job2.JobId}/applications/{app2Id}/resume", freshAdmin, orgHeader: job2.OrgId))
            Assert.Equal(HttpStatusCode.OK, dl.StatusCode);

        // Now close Job 2, advance past Job 2 retention -> App 2 AND Resume row AND binary are ALL purged!
        await TransitionJobAsync(job2 with { Admin = freshAdmin }, "close");
        FakeClock!.Advance(TimeSpan.FromDays(370));
        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);

        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == app2Id)));
        Assert.False(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == resume.Id)));
        Assert.False(File.Exists(diskPath));
    }

    [Fact]
    [Trait("finding", "M8-ADV-008")]
    public async Task CandidateResumes_Delete_must_persist_PurgePending_and_must_not_delete_binary_when_unpurged_expired_app_references_it()
    {
        // Bug 1 in CandidateResumesController.cs:160-170:
        //   SaveChangesAsync() is called on line 160, BEFORE resume.MarkPurgePending() on line 163 -> PurgeStatus stays Active in DB!
        //   Then storage.DeleteAsync deletes the binary, and CompleteResumePurgeAsync (WHERE PurgeStatus == PurgePending) deletes 0 rows!
        // Bug 2 in CandidateResumesController.cs:162:
        //   Checks IsResumeRetainedAsync (RetainUntil == null || RetainUntil > now) instead of HasAnyApplicationReferenceAsync!
        //   So if an application has expired RetainUntil <= now (not yet purged), DELETE removes the binary from disk while FK Restrict keeps the row!
        var cand = await CreateCandidateReadyAsync("Delete Resume TwoPhase");
        var unreferencedId = await InDbAsync(db => db.ResumeFiles.Where(r => r.CandidateProfileId == cand.ProfileId).Select(r => r.Id).SingleAsync());

        // Case A: Delete unreferenced resume -> DB row should be completed/removed (not left dangling with PurgeStatus=Active after binary is deleted!)
        using (var del = await SendAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{unreferencedId}", cand.Session))
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var dangling = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters()
            .Where(r => r.Id == unreferencedId).Select(r => new { r.PurgeStatus, r.DeletedAt }).SingleOrDefaultAsync());
        Assert.Null(dangling);

        // Case B: Upload another resume, apply to a job whose RetainUntil already expired (not yet purged by RetentionPurger), then DELETE
        var (sharedId, sharedKey) = await UploadResumeAsync(cand.Session, "expired-app-ref");
        var job = await CreateJobAsync(title: "Expired Unpurged Ref Job");
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = "ref", shareContactInfo = false, shareProfileDetails = false });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, (DateTimeOffset?)Now.AddMinutes(-10))));

        using (var del2 = await SendAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{sharedId}", cand.Session))
            Assert.Equal(HttpStatusCode.NoContent, del2.StatusCode);

        // Binary must NOT be deleted while JobApplication still references ResumeFileId!
        var diskPath = Path.Combine(StorageRoot, sharedKey.ToString("N"));
        Assert.True(File.Exists(diskPath), "Binary was deleted from disk while an unpurged JobApplication still holds FK Restrict to ResumeFile.");
    }

    [Fact]
    public async Task Retention_IOException_on_storage_DeleteAsync_keeps_PurgePending_row_until_lease_retry_succeeds()
    {
        var cand = await CreateCandidateReadyAsync("IOException TwoPhase");
        var resume = await InDbAsync(db => db.ResumeFiles.SingleAsync(r => r.CandidateProfileId == cand.ProfileId));
        var diskPath = Path.Combine(StorageRoot, resume.StorageKey.ToString("N"));

        // Soft-delete in DB directly so RetentionPurger handles the 2-phase purge
        await InDbAsync(db => db.ResumeFiles.Where(r => r.Id == resume.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, (DateTimeOffset?)Now.AddMinutes(-5)).SetProperty(r => r.IsCurrent, false)));

        // Inject IOException (wrapped as StorageException by LocalFileStorage, or thrown directly)
        StorageInterceptor!.OnBeforeDelete = (_, _) => throw new StorageException("storage_io_error", new IOException("disk busy"));

        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);

        // DB row MUST remain in PurgePending, binary still on disk
        var mid = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().SingleAsync(r => r.Id == resume.Id));
        Assert.Equal(ResumePurgeStatus.PurgePending, mid.PurgeStatus);
        Assert.NotNull(mid.PurgeLeaseUntil);
        Assert.True(File.Exists(diskPath));

        // Before lease expires, another worker MUST NOT re-claim it
        var deleteCalls = 0;
        StorageInterceptor.OnBeforeDelete = (_, _) => { deleteCalls++; return Task.CompletedTask; };
        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
        Assert.Equal(0, deleteCalls);
        Assert.True(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == resume.Id)));

        // Advance past 5-minute lease -> retry deletes binary AND DB row!
        FakeClock!.Advance(TimeSpan.FromMinutes(6));
        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
        Assert.Equal(1, deleteCalls);
        Assert.False(File.Exists(diskPath));
        Assert.False(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == resume.Id)));
    }

    [Fact]
    public async Task Storage_AES_GCM_AAD_prevents_file_swap_header_tamper_truncation_and_legacy_plaintext_downgrade()
    {
        var cand = await CreateCandidateReadyAsync("Crypto AAD Candidate");
        var (resAId, keyA) = await UploadResumeAsync(cand.Session, "crypto-doc-A-secret");
        var (resBId, keyB) = await UploadResumeAsync(cand.Session, "crypto-doc-B-secret");

        var pathA = Path.Combine(StorageRoot, keyA.ToString("N"));
        var pathB = Path.Combine(StorageRoot, keyB.ToString("N"));
        var envA = await File.ReadAllBytesAsync(pathA);
        var envB = await File.ReadAllBytesAsync(pathB);
        var clearA = MakeValidPdf("crypto-doc-A-secret");
        var clearB = MakeValidPdf("crypto-doc-B-secret");

        Assert.Equal("TFEN", Encoding.ASCII.GetString(envA, 0, 4));
        Assert.False(ContainsBytes(envA, clearA));

        // 1. AAD file-swap attack: overwrite file A with valid encrypted envelope of file B
        await File.WriteAllBytesAsync(pathA, envB);
        using (var swapDl = await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{resAId}/download", cand.Session))
        {
            Assert.NotEqual(HttpStatusCode.OK, swapDl.StatusCode);
            var body = await swapDl.Content.ReadAsByteArrayAsync();
            Assert.False(ContainsBytes(body, clearA));
            Assert.False(ContainsBytes(body, clearB));
        }

        // Direct storage check: OpenReadAsync throws StorageException("storage_integrity_error")
        using (var scope = CreateScope())
        {
            var ex = await Assert.ThrowsAsync<StorageException>(() => scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(keyA, default));
            Assert.Equal("storage_integrity_error", ex.Code);
        }

        // 2. Flip 1 bit in version byte (header), nonce, tag, ciphertext -> all rejected
        foreach (var offset in new[] { 4, 20, envA.Length - 1 })
        {
            var mutated = envA.ToArray();
            mutated[offset] ^= 0x01;
            await File.WriteAllBytesAsync(pathA, mutated);
            using var scope = CreateScope();
            await Assert.ThrowsAsync<StorageException>(() => scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(keyA, default));
        }

        // 3. Truncation -> rejected
        await File.WriteAllBytesAsync(pathA, envA[..20]);
        using (var scope = CreateScope())
            await Assert.ThrowsAsync<StorageException>(() => scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(keyA, default));

        // 4. Legacy plaintext downgrade attack (raw PDF bytes without TFEN envelope) -> rejected (no silent fallback!)
        await File.WriteAllBytesAsync(pathA, clearA);
        using (var scope = CreateScope())
        {
            var ex = await Assert.ThrowsAsync<StorageException>(() => scope.ServiceProvider.GetRequiredService<IFileStorage>().OpenReadAsync(keyA, default));
            Assert.Equal("storage_format_error", ex.Code);
        }
        using (var dlPlain = await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{resAId}/download", cand.Session))
        {
            Assert.NotEqual(HttpStatusCode.OK, dlPlain.StatusCode);
            Assert.False(ContainsBytes(await dlPlain.Content.ReadAsByteArrayAsync(), clearA));
        }

        // Restore valid envelope A -> round-trip works again
        await File.WriteAllBytesAsync(pathA, envA);
        using (var dlOk = await SendAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{resAId}/download", cand.Session))
        {
            Assert.Equal(HttpStatusCode.OK, dlOk.StatusCode);
            Assert.Equal(clearA, await dlOk.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    [Trait("finding", "M8-ADV-009")]
    public async Task ResumeScanService_must_not_abort_entire_batch_when_one_resume_has_StorageException()
    {
        // ResumeScanService.cs:47 calls storage.OpenReadAsync WITHOUT catching StorageException!
        // One tampered/corrupt file at the head of the scan queue aborts ScanPendingAsync before scanning valid files behind it!
        var cand = await CreateCandidateReadyAsync("Scan Poison Queue");
        var (poisonId, poisonKey) = await UploadResumeAsync(cand.Session, "poison-file");
        var (cleanId, _) = await UploadResumeAsync(cand.Session, "clean-file-behind");

        // Mark both Pending (Testing default is Skipped), with poisonId uploaded earlier so it's first in queue
        await InDbAsync(async db =>
        {
            await db.ResumeFiles.Where(r => r.Id == poisonId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScanStatus, ScanStatus.Pending).SetProperty(r => r.UploadedAt, Now.AddMinutes(-10)));
            await db.ResumeFiles.Where(r => r.Id == cleanId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScanStatus, ScanStatus.Pending).SetProperty(r => r.UploadedAt, Now.AddMinutes(-5)));
        });

        // Corrupt the poison file on disk so OpenReadAsync throws StorageException
        await File.WriteAllBytesAsync(Path.Combine(StorageRoot, poisonKey.ToString("N")), Encoding.ASCII.GetBytes("corrupt-not-tfen"));

        var fakeScanner = new AlwaysCleanScanner();
        using var scope = CreateScope();
        var scanService = new ResumeScanService(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            fakeScanner,
            scope.ServiceProvider.GetRequiredService<IFileStorage>(),
            FakeClock!,
            scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ResumeScanService>>());

        // ScanPendingAsync must record failure for poisonId and STILL scan cleanId!
        await scanService.ScanPendingAsync(default);

        var cleanStatus = await InDbAsync(db => db.ResumeFiles.Where(r => r.Id == cleanId).Select(r => r.ScanStatus).SingleAsync());
        Assert.Equal(ScanStatus.Clean, cleanStatus);
    }

    [Fact]
    public async Task Storage_Production_startup_fails_closed_on_invalid_keys_and_LocalFileStorage_supports_PreviousKeys_empty_and_5MB()
    {
        // 1. Production fail-closed cases
        var badConfigs = new Dictionary<string, string?>[]
        {
            new() { ["Storage:Encryption:KeyId"] = null, ["Storage:Encryption:Key"] = null },
            new() { ["Storage:Encryption:KeyId"] = "k1", ["Storage:Encryption:Key"] = Convert.ToBase64String(new byte[16]) }, // short
            new() { ["Storage:Encryption:KeyId"] = "k1", ["Storage:Encryption:Key"] = Convert.ToBase64String(new byte[32]) }, // all zeros
            new() { ["Storage:Encryption:KeyId"] = "k1", ["Storage:Encryption:Key"] = "not-valid-base64!!!" },
            new() { ["Storage:Encryption:KeyId"] = "bad/key/id", ["Storage:Encryption:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }
        };

        foreach (var cfg in badConfigs)
        {
            var ex = Assert.ThrowsAny<Exception>(() =>
            {
                using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
                {
                    b.UseEnvironment("Production");
                    b.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
                    b.UseSetting("Jwt:SigningKey", TestSigningKey);
                    b.UseSetting("Jwt:Issuer", TestIssuer);
                    b.UseSetting("Jwt:Audience", TestAudience);
                    b.UseSetting("AllowedHosts", "api.talentflow.test");
                    b.UseSetting("Proxy:Mode", "Direct");
                    b.UseSetting("Storage:Root", StorageRoot);
                    b.UseSetting("Scanner:Mode", "ClamAv");
                    b.UseSetting("Scanner:ClamAv:Host", "127.0.0.1");
                    b.UseSetting("Scanner:ClamAv:Port", "3310");
                    b.UseSetting("Invitations:Enabled", "false");
                    foreach (var kv in cfg)
                        if (kv.Value is not null) b.UseSetting(kv.Key, kv.Value);
                });
                _ = factory.CreateClient();
            });
            Assert.IsType<InvalidOperationException>(ex);
        }

        // 2. PreviousKeys decryption + empty (0B) + max (5MB) + no .tmp left behind
        var isolatedRoot = Path.Combine(Path.GetTempPath(), "tf-m8r2-crypto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oldKey = RandomNumberGenerator.GetBytes(32);
            var newKey = RandomNumberGenerator.GetBytes(32);
            var v1Storage = new LocalFileStorage(isolatedRoot, "key-v1", oldKey);

            var kEmpty = Guid.NewGuid();
            var kMax = Guid.NewGuid();
            var maxBytes = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);

            await v1Storage.SaveAsync(kEmpty, ReadOnlyMemory<byte>.Empty, default);
            await v1Storage.SaveAsync(kMax, maxBytes, default);

            // Duplicate SaveAsync fails without leaving .tmp-*
            await Assert.ThrowsAsync<StorageException>(() => v1Storage.SaveAsync(kEmpty, new byte[] { 1 }, default));
            Assert.Empty(Directory.GetFiles(isolatedRoot, ".tmp-*"));

            // v2 storage with PreviousKeys reads v1 ciphertext and writes v2 ciphertext
            var v2Storage = new LocalFileStorage(isolatedRoot, "key-v2", newKey, new Dictionary<string, byte[]> { ["key-v1"] = oldKey });
            await using (var sEmpty = await v2Storage.OpenReadAsync(kEmpty, default))
            {
                Assert.NotNull(sEmpty);
                using var ms = new MemoryStream();
                await sEmpty!.CopyToAsync(ms);
                Assert.Empty(ms.ToArray());
            }
            await using (var sMax = await v2Storage.OpenReadAsync(kMax, default))
            {
                Assert.NotNull(sMax);
                using var ms = new MemoryStream();
                await sMax!.CopyToAsync(ms);
                Assert.Equal(maxBytes, ms.ToArray());
            }
        }
        finally
        {
            try { if (Directory.Exists(isolatedRoot)) Directory.Delete(isolatedRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AncillaryRetention_unlinks_chained_RefreshTokens_preserves_leased_Processing_Notification_and_clears_AuditEvent_IP_and_2y_rows()
    {
        var user = await CreateSessionAsync();
        var familyExpired = Guid.NewGuid();
        var familyActive = Guid.NewGuid();
        Guid oldActiveTokenId = Guid.Empty, recentActiveTokenId = Guid.Empty;
        Guid deadOldNotifId = Guid.Empty, sentRecentNotifId = Guid.Empty, leasedProcessingNotifId = Guid.Empty, stuckPendingNotifId = Guid.Empty;
        Guid audit90dId = Guid.Empty, audit89dId = Guid.Empty, audit2yId = Guid.Empty;

        await InDbAsync(async db =>
        {
            // 10 chained expired RefreshTokens (T0 -> T1 -> ... -> T9) expired 31 days ago
            var chain = Enumerable.Range(0, 10).Select(_ => new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = user.UserId, TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                SecurityStampSnapshot = "snap", FamilyId = familyExpired,
                CreatedAt = Now.AddDays(-60), ExpiresAt = Now.AddDays(-30), CreatedByIp = "198.51.100.1"
            }).ToArray();
            for (var i = 0; i < chain.Length - 1; i++) chain[i].ReplacedById = chain[i + 1].Id;
            db.RefreshTokens.AddRange(chain);

            // Active token created 30 days ago (IP cleared, row kept!) and active token created 10 days ago (IP kept!)
            var oldActive = new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = user.UserId, TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                SecurityStampSnapshot = "snap", FamilyId = familyActive,
                CreatedAt = Now.AddDays(-30), ExpiresAt = Now.AddDays(5), CreatedByIp = "198.51.100.2"
            };
            var recentActive = new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = user.UserId, TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                SecurityStampSnapshot = "snap", FamilyId = familyActive,
                CreatedAt = Now.AddDays(-10), ExpiresAt = Now.AddDays(5), CreatedByIp = "198.51.100.3"
            };
            oldActiveTokenId = oldActive.Id;
            recentActiveTokenId = recentActive.Id;
            db.RefreshTokens.AddRange(oldActive, recentActive);

            // Notifications
            var deadOld = new Notification(user.UserId, null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), $"dead-old:{Guid.NewGuid():N}", Now.AddDays(-100));
            var sentRecent = new Notification(user.UserId, null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), $"sent-rec:{Guid.NewGuid():N}", Now.AddDays(-89));
            var leased = new Notification(user.UserId, null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), $"leased:{Guid.NewGuid():N}", Now.AddDays(-10));
            var stuck = new Notification(user.UserId, null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), $"stuck:{Guid.NewGuid():N}", Now.AddDays(-8));
            deadOldNotifId = deadOld.Id; sentRecentNotifId = sentRecent.Id; leasedProcessingNotifId = leased.Id; stuckPendingNotifId = stuck.Id;
            db.Notifications.AddRange(deadOld, sentRecent, leased, stuck);

            // AuditEvents
            var a90 = new AuditEvent(Now.AddDays(-90), user.UserId, null, "auth.login.succeeded", null, null, "203.0.113.90");
            var a89 = new AuditEvent(Now.AddDays(-89), user.UserId, null, "auth.login.succeeded", null, null, "203.0.113.89");
            var a2y = new AuditEvent(Now.AddYears(-2), user.UserId, null, "auth.login.succeeded", null, null, "203.0.113.2");
            audit90dId = a90.Id; audit89dId = a89.Id; audit2yId = a2y.Id;
            db.AuditEvents.AddRange(a90, a89, a2y);
            await db.SaveChangesAsync();

            // Set Notification delivery statuses/terminals via SQL
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Notifications" SET "DeliveryStatus"='Dead', "TerminalAt"={Now.AddDays(-90)} WHERE "Id"={deadOldNotifId}""");
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Notifications" SET "DeliveryStatus"='Sent', "SentAt"={Now.AddDays(-89)}, "TerminalAt"={Now.AddDays(-89)} WHERE "Id"={sentRecentNotifId}""");
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Notifications" SET "DeliveryStatus"='Processing', "LockedUntil"={Now.AddMinutes(2)}, "Attempts"=5 WHERE "Id"={leasedProcessingNotifId}""");
        });

        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<AncillaryRetentionService>().RunOnceAsync(default);

        // RefreshToken assertions
        Assert.Equal(0, await InDbAsync(db => db.RefreshTokens.CountAsync(t => t.FamilyId == familyExpired)));
        Assert.Null(await InDbAsync(db => db.RefreshTokens.Where(t => t.Id == oldActiveTokenId).Select(t => t.CreatedByIp).SingleAsync()));
        Assert.Equal("198.51.100.3", await InDbAsync(db => db.RefreshTokens.Where(t => t.Id == recentActiveTokenId).Select(t => t.CreatedByIp).SingleAsync()));

        // Notification assertions
        Assert.False(await InDbAsync(db => db.Notifications.AnyAsync(n => n.Id == deadOldNotifId)));
        Assert.True(await InDbAsync(db => db.Notifications.AnyAsync(n => n.Id == sentRecentNotifId)));
        var leasedAfter = await InDbAsync(db => db.Notifications.SingleAsync(n => n.Id == leasedProcessingNotifId));
        Assert.Equal(DeliveryStatus.Processing, leasedAfter.DeliveryStatus); // valid lease preserved!
        var stuckAfter = await InDbAsync(db => db.Notifications.SingleAsync(n => n.Id == stuckPendingNotifId));
        Assert.Equal(DeliveryStatus.Dead, stuckAfter.DeliveryStatus);
        Assert.NotNull(stuckAfter.TerminalAt);

        // AuditEvent assertions
        Assert.Null(await InDbAsync(db => db.AuditEvents.Where(a => a.Id == audit90dId).Select(a => a.Ip).SingleAsync()));
        Assert.Equal("203.0.113.89", await InDbAsync(db => db.AuditEvents.Where(a => a.Id == audit89dId).Select(a => a.Ip).SingleAsync()));
        Assert.False(await InDbAsync(db => db.AuditEvents.AnyAsync(a => a.Id == audit2yId)));
    }

    [Fact]
    public async Task AuditEvents_endpoint_enforces_allowlist_no_IP_signed_cursor_org_binding_and_90d_window()
    {
        var jobA = await CreateJobAsync(title: "Audit Org A");
        var jobB = await CreateJobAsync(title: "Audit Org B");
        var recruiterA = await CreateRecruiterAsync(jobA.Admin, jobA.OrgId, "Audit Recruiter");

        // Seed a non-allowlisted event WITH orgA's id (must NEVER appear!) and allowlisted events with IPs (IP must NEVER appear!)
        await InDbAsync(async db =>
        {
            db.AuditEvents.Add(new AuditEvent(Now.AddMinutes(-10), jobA.Admin.UserId, jobA.OrgId, "candidate.deletion.execution_started", "DataRequest", Guid.NewGuid().ToString(), "198.51.100.99"));
            for (var i = 0; i < 4; i++)
                db.AuditEvents.Add(new AuditEvent(Now.AddMinutes(-5 - i), jobA.Admin.UserId, jobA.OrgId, "invitation.created", "OrganizationInvitation", Guid.NewGuid().ToString(), "198.51.100.55"));
            await db.SaveChangesAsync();
        });

        // Recruiter gets 404
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events", recruiterA, orgHeader: jobA.OrgId), HttpStatusCode.NotFound);

        // Window > 90 days or missing offset -> 400
        var fromTooOld = Uri.EscapeDataString(Now.AddDays(-91).ToString("O"));
        var toNow = Uri.EscapeDataString(Now.ToString("O"));
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events?from={fromTooOld}&to={toNow}", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.BadRequest);
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events?from=2026-11-01T00:00:00&to={toNow}", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.BadRequest);

        // Page 1 (pageSize=2)
        var from30 = Uri.EscapeDataString(Now.AddDays(-30).ToString("O"));
        using var page1Res = await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events?from={from30}&to={toNow}&pageSize=2", jobA.Admin, orgHeader: jobA.OrgId);
        Assert.Equal(HttpStatusCode.OK, page1Res.StatusCode);
        AssertNoStore(page1Res);
        var p1Raw = await page1Res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("198.51.100", p1Raw);
        Assert.DoesNotContain("\"ip\"", p1Raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("candidate.deletion", p1Raw);

        using var p1Doc = JsonDocument.Parse(p1Raw);
        var cursor = p1Doc.RootElement.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(cursor));

        // Reusing Org A's signed cursor on Org B -> 400!
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobB.OrgId}/audit-events?from={from30}&to={toNow}&pageSize=2&cursor={Uri.EscapeDataString(cursor!)}", jobB.Admin, orgHeader: jobB.OrgId), HttpStatusCode.BadRequest);

        // Reusing Org A's cursor with a DIFFERENT window -> 400!
        var from20 = Uri.EscapeDataString(Now.AddDays(-20).ToString("O"));
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events?from={from20}&to={toNow}&pageSize=2&cursor={Uri.EscapeDataString(cursor!)}", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.BadRequest);

        // Tampered cursor -> 400!
        var tampered = cursor![..^1] + (cursor[^1] == 'A' ? 'B' : 'A');
        AssertProblemJson(await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events?from={from30}&to={toNow}&pageSize=2&cursor={Uri.EscapeDataString(tampered)}", jobA.Admin, orgHeader: jobA.OrgId), HttpStatusCode.BadRequest);

        // Valid page 2 succeeds and admin.audit.read never stores raw cursor
        using var page2Res = await SendAsync(HttpMethod.Get, $"/api/organizations/{jobA.OrgId}/audit-events?from={from30}&to={toNow}&pageSize=2&cursor={Uri.EscapeDataString(cursor!)}", jobA.Admin, orgHeader: jobA.OrgId);
        Assert.Equal(HttpStatusCode.OK, page2Res.StatusCode);

        var readAudits = await InDbAsync(db => db.AuditEvents.AsNoTracking()
            .Where(a => a.OrganizationId == jobA.OrgId && a.Action == "admin.audit.read").ToListAsync());
        Assert.Equal(2, readAudits.Count);
        Assert.All(readAudits, a =>
        {
            Assert.Equal(jobA.OrgId.ToString(), a.TargetId);
            Assert.Null(a.Ip);
        });
    }

    [Fact]
    public async Task DbContext_guards_enforce_AuditEvent_immutability_and_RetentionPurger_never_crosses_into_unexpired_tenant_data()
    {
        var jobA = await CreateJobAsync(title: "Tenant A Isolation");
        var jobB = await CreateJobAsync(title: "Tenant B Isolation");
        var appA = await SeedCandidateAndApplicationAsync(jobA.OrgId, jobA.JobId, jobA.Stages["Application"].Id, Now.AddDays(-10));
        var appB = await SeedCandidateAndApplicationAsync(jobB.OrgId, jobB.JobId, jobB.Stages["Application"].Id, Now.AddDays(-10));

        // Only Org A's app expires; Org B's app has RetainUntil = null
        await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appA)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, (DateTimeOffset?)Now.AddMinutes(-1))));

        using (var scope = CreateScope())
            await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);

        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appA)));
        Assert.True(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appB)));

        // AuditEvent append-only guard in ChangeTracker (O4)
        var evtId = await InDbAsync(async db =>
        {
            var e = new AuditEvent(Now, jobA.Admin.UserId, jobA.OrgId, "organization.created", "Organization", jobA.OrgId.ToString(), null);
            db.AuditEvents.Add(e);
            await db.SaveChangesAsync();
            return e.Id;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => InDbAsync(async db =>
        {
            var e = await db.AuditEvents.SingleAsync(x => x.Id == evtId);
            db.AuditEvents.Remove(e);
            await db.SaveChangesAsync();
        }));
    }

    private sealed class AlwaysCleanScanner : IMalwareScanner
    {
        public ScannerMode Mode => ScannerMode.ClamAv;
        public Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct) => Task.FromResult(ScanOutcome.Clean);
    }
}
