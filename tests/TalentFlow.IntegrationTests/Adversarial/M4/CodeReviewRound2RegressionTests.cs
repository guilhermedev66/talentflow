using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Scanning;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.IntegrationTests.Adversarial.M4;

/// <summary>
/// TDD regression tests for M4 Code Review findings M4-CR-I1, M4-CR-I2, M4-CR-I3, and M4-CR-I5.
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class CodeReviewRound2RegressionTests(PostgresFixture postgres) : ApplicationAdversarialTestBase(postgres)
{
    // =========================================================================
    // M4-CR-I1: Apply x DELETE race destroying referenced binary & premature RetainUntil on open job
    // =========================================================================

    [Fact]
    [Trait("finding", "M4-CR-I1")]
    public async Task I1a_concurrent_apply_and_resume_delete_must_preserve_referenced_binary_for_recruiter_download()
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i1a-" + Guid.NewGuid().ToString("N"));
        var fakeScanner = new FixedScanner(ScanOutcome.Clean);
        var pauseInterceptor = new PauseOnAddEntityInterceptor<JobApplication>();

        try
        {
            await using var factory = BuildCustomFactory(
                storageRoot: tempStorage,
                scannerMode: "ClamAv",
                configureServices: services =>
                {
                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton<IMalwareScanner>(fakeScanner);
                    services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                    services.AddDbContext<ApplicationDbContext>(options =>
                        options.UseNpgsql(Postgres.ConnectionString,
                                npgsql => npgsql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName))
                            .AddInterceptors(pauseInterceptor));
                });
            using var client = factory.CreateClient();

            var job = await CreatePublishedJobAsync(title: "I1a Retention Concurrency Job");
            var cand = await CreateCandidateReadyAsync(withResume: false);
            var pdfBytes = MakeValidPdf("i1a-retained-binary");
            var uploaded = await UploadResumeAsync(cand.Session, pdfBytes, "i1a.pdf", client);
            Assert.Equal("Pending", uploaded.ScanStatus);

            // Scan to Clean so recruiter download will be authorized once applied.
            await RunScanPassAsync(factory, fakeScanner);
            var storageKey = uploaded.StorageKey;

            // 1. Arm interceptor so ApplyAsync pauses right before SaveChangesAsync (after reading ResumeFiles).
            pauseInterceptor.Armed = true;
            var applyTask = Task.Run(() =>
                SendWithClientAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { coverLetter = "race" }));

            // Wait deterministically until ApplyAsync has read ResumeFiles and reached SaveChangesAsync.
            await pauseInterceptor.ReachedSave.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 2. While ApplyAsync is paused before committing Applications, candidate deletes the resume.
            var deleteTask = Task.Run(() =>
                SendWithClientAsync(client, HttpMethod.Delete, $"/api/candidates/me/resumes/{uploaded.ResumeId}", cand.Session));

            // Give DELETE a window to run (today it commits & deletes the file immediately; after a lock fix it waits for Apply).
            await Task.WhenAny(deleteTask, Task.Delay(TimeSpan.FromMilliseconds(400)));

            // 3. Release ApplyAsync and await both operations.
            pauseInterceptor.ReleaseSave.TrySetResult();
            using var applyRes = await applyTask.WaitAsync(TimeSpan.FromSeconds(15));
            using var deleteRes = await deleteTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);
            Assert.True(applyRes.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict,
                $"Unexpected apply status {(int)applyRes.StatusCode}: {await applyRes.Content.ReadAsStringAsync()}");

            // Invariant (B2): if Apply succeeded (201), the physical binary MUST still exist and recruiter download MUST return 200 with intact bytes.
            if (applyRes.StatusCode == HttpStatusCode.Created)
            {
                var appId = JsonDocument.Parse(await applyRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
                var physicalPath = Path.Combine(tempStorage, storageKey.ToString("N"));
                Assert.True(File.Exists(physicalPath),
                    $"Physical resume binary '{physicalPath}' was deleted despite committed application {appId}!");

                using var dl = await SendWithClientAsync(client, HttpMethod.Get,
                    $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume", job.Admin, orgHeader: job.OrgId);
                Assert.True(dl.StatusCode == HttpStatusCode.OK,
                    $"Recruiter resume download failed with {(int)dl.StatusCode}: {await dl.Content.ReadAsStringAsync()}");
                Assert.Equal(pdfBytes, await dl.Content.ReadAsByteArrayAsync());
            }
        }
        finally
        {
            pauseInterceptor.ReleaseSave.TrySetResult();
            CleanupDirectory(tempStorage);
        }
    }

    [Fact]
    [Trait("finding", "M4-CR-I1")]
    public async Task I1b_open_job_after_13_months_keeps_download_200_and_binary_on_delete_and_close_sets_retain_until()
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i1b-" + Guid.NewGuid().ToString("N"));
        var fakeScanner = new FixedScanner(ScanOutcome.Clean);
        var startTime = new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(startTime);

        try
        {
            await using var factory = BuildCustomFactory(
                storageRoot: tempStorage,
                scannerMode: "ClamAv",
                configureServices: services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton<IMalwareScanner>(fakeScanner);
                    services.PostConfigureAll<JwtBearerOptions>(o =>
                    {
                        o.TimeProvider = clock;
                        o.TokenValidationParameters.LifetimeValidator = (nbf, exp, _, _) =>
                        {
                            var now = clock.GetUtcNow().UtcDateTime;
                            return (nbf is null || nbf <= now.AddSeconds(20)) && (exp is null || exp >= now.AddSeconds(-20));
                        };
                    });
                });
            using var client = factory.CreateClient();

            // Register admin and candidate against the virtual-clock host.
            var adminEmail = $"admin-i1b-{Guid.NewGuid():N}@example.com";
            var candEmail = $"cand-i1b-{Guid.NewGuid():N}@example.com";
            var admin = await RegisterAndLoginWithClientAsync(client, adminEmail);
            var cand = await RegisterAndLoginWithClientAsync(client, candEmail);

            // Create org + published job (ClosesAt = null, open indefinitely).
            var orgId = await CreateOrgWithClientAsync(client, admin);
            var (jobId, jobETag) = await CreateAndPublishJobWithClientAsync(client, admin, orgId, "Long Open Job I1b");

            // Create candidate profile + upload PDF + scan to Clean + apply at T0.
            using (var pRes = await SendWithClientAsync(client, HttpMethod.Put, "/api/candidates/me/profile", cand, ValidProfileBody()))
                Assert.Equal(HttpStatusCode.Created, pRes.StatusCode);
            var pdfBytes = MakeValidPdf("i1b-open-13-months");
            var uploaded = await UploadResumeAsync(cand, pdfBytes, "i1b.pdf", client);
            await RunScanPassAsync(factory, fakeScanner);
            var storageKey = uploaded.StorageKey;

            Guid appId;
            using (var applyRes = await SendWithClientAsync(client, HttpMethod.Post, $"/api/jobs/{jobId}/applications", cand, new { }))
            {
                Assert.Equal(HttpStatusCode.Created, applyRes.StatusCode);
                appId = JsonDocument.Parse(await applyRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            }

            // Advance clock by +13 months while job is STILL Published!
            var at13Months = startTime.AddMonths(13);
            clock.SetUtcNow(at13Months);
            admin = await LoginWithClientAsync(client, adminEmail);
            cand = await LoginWithClientAsync(client, candEmail);

            // 1. Download MUST still return 200 because the job has NOT closed/archived yet.
            using (var dlOpen = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{orgId}/jobs/{jobId}/applications/{appId}/resume", admin, orgHeader: orgId))
            {
                Assert.True(dlOpen.StatusCode == HttpStatusCode.OK,
                    $"Expected 200 on open job after 13 months, got {(int)dlOpen.StatusCode}: {await dlOpen.Content.ReadAsStringAsync()}");
                Assert.Equal(pdfBytes, await dlOpen.Content.ReadAsByteArrayAsync());
            }

            // 2. Candidate DELETE resume at +13 months (job still open) MUST retain the physical binary.
            using (var delRes = await SendWithClientAsync(client, HttpMethod.Delete, $"/api/candidates/me/resumes/{uploaded.ResumeId}", cand))
                Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);

            var physicalPath = Path.Combine(tempStorage, storageKey.ToString("N"));
            Assert.True(File.Exists(physicalPath), "Physical resume binary was deleted while the job was still open!");

            using (var dlAfterDel = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{orgId}/jobs/{jobId}/applications/{appId}/resume", admin, orgHeader: orgId))
            {
                Assert.Equal(HttpStatusCode.OK, dlAfterDel.StatusCode);
                Assert.Equal(pdfBytes, await dlAfterDel.Content.ReadAsByteArrayAsync());
            }

            // 3. Close the job at at13Months -> RetainUntil MUST become closeTime + 12 months.
            using (var closeRes = await SendWithClientAsync(client, HttpMethod.Post,
                $"/api/organizations/{orgId}/jobs/{jobId}/close", admin, new { reason = "filled" }, ifMatch: jobETag, orgHeader: orgId))
                Assert.Equal(HttpStatusCode.OK, closeRes.StatusCode);

            var retainUntil = await InDbAsync(db => db.Applications.IgnoreQueryFilters()
                .Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync());
            Assert.NotNull(retainUntil);
            Assert.InRange(retainUntil!.Value, at13Months.AddMonths(12).AddSeconds(-5), at13Months.AddMonths(12).AddSeconds(5));

            // 4. +11 months after close -> still downloadable (200); +13 months after close -> 409 resume_not_available.
            clock.SetUtcNow(at13Months.AddMonths(11));
            admin = await LoginWithClientAsync(client, adminEmail);
            using (var dlWithin = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{orgId}/jobs/{jobId}/applications/{appId}/resume", admin, orgHeader: orgId))
                Assert.Equal(HttpStatusCode.OK, dlWithin.StatusCode);

            clock.SetUtcNow(at13Months.AddMonths(13));
            admin = await LoginWithClientAsync(client, adminEmail);
            using (var dlExpired = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{orgId}/jobs/{jobId}/applications/{appId}/resume", admin, orgHeader: orgId))
                AssertProblemJson(dlExpired, HttpStatusCode.Conflict);
        }
        finally
        {
            CleanupDirectory(tempStorage);
        }
    }

    // =========================================================================
    // M4-CR-I2: Deadlock 40P01 (TransitionAsync x ApplyAsync by same actor) & logout starvation
    // =========================================================================

    [Fact]
    [Trait("finding", "M4-CR-I2")]
    public async Task I2a_concurrent_job_transition_and_apply_by_same_actor_must_not_deadlock()
    {
        var pauseInterceptor = new PauseOnAddEntityInterceptor<JobStatusHistory>();
        try
        {
            // Part 1: Deterministic lock-inversion proof.
            // TransitionAsync acquires Jobs(J) FOR UPDATE and pauses right before SaveChangesAsync (which inserts JobStatusHistory -> FK AspNetUsers(X) FOR KEY SHARE).
            // Same actor X invokes ApplyAsync -> acquires AspNetUsers(X) FOR UPDATE -> blocks on Jobs(J) FOR SHARE.
            // Releasing TransitionAsync triggers PostgreSQL 40P01 deadlock today!
            await using var factory = BuildCustomFactory(
                storageRoot: StorageRoot,
                scannerMode: "Skipped",
                configureServices: services =>
                {
                    services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                    services.AddDbContext<ApplicationDbContext>(options =>
                        options.UseNpgsql(Postgres.ConnectionString,
                                npgsql => npgsql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName))
                            .AddInterceptors(pauseInterceptor));
                });
            using var client = factory.CreateClient();

            var job = await CreatePublishedJobAsync(title: "I2a Deadlock Proof Job");

            pauseInterceptor.Armed = true;
            var closeTask = Task.Run(() => SendWithClientAsync(client, HttpMethod.Post,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/close", job.Admin, new { reason = "closing" },
                ifMatch: job.JobETag, orgHeader: job.OrgId));

            await pauseInterceptor.ReachedSave.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Now Jobs(J) FOR UPDATE is held by closeTask. Start ApplyAsync as the SAME actor (job.Admin).
            var applyTask = Task.Run(() => SendWithClientAsync(client, HttpMethod.Post,
                $"/api/jobs/{job.JobId}/applications", job.Admin, new { coverLetter = "self" }));

            // Wait until ApplyAsync is blocked on Jobs(J) FOR SHARE (holding AspNetUsers(Admin) FOR UPDATE).
            await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
            {
                await conn.OpenAsync();
                var blocked = false;
                for (var i = 0; i < 100 && !blocked && !applyTask.IsCompleted; i++)
                {
                    await using var probe = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", conn);
                    blocked = Convert.ToInt32(await probe.ExecuteScalarAsync()) > 0;
                    if (!blocked) await Task.Delay(40);
                }
                Assert.True(blocked, "ApplyAsync did not block on Jobs FOR SHARE while TransitionAsync held Jobs FOR UPDATE.");
            }

            // Release TransitionAsync so it executes INSERT JobStatusHistory (acquiring AspNetUsers(Admin) FOR KEY SHARE).
            pauseInterceptor.ReleaseSave.TrySetResult();

            using var closeRes = await closeTask.WaitAsync(TimeSpan.FromSeconds(15));
            using var applyRes = await applyTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(closeRes.StatusCode == HttpStatusCode.OK,
                $"TransitionAsync failed (likely 40P01 deadlock mapped to 409/500): {(int)closeRes.StatusCode} {await closeRes.Content.ReadAsStringAsync()}");
            Assert.True(applyRes.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict,
                $"ApplyAsync failed (likely unhandled 40P01 deadlock 500): {(int)applyRes.StatusCode} {await applyRes.Content.ReadAsStringAsync()}");

            // Part 2: 12 un-instrumented concurrent iterations alternating close/pause by Actor X vs Apply by Actor X.
            var admin = await CreateSessionAsync();
            var org = await CreateOrgAsync(admin);
            for (var iter = 1; iter <= 12; iter++)
            {
                var action = iter % 2 == 0 ? "close" : "pause";
                var j = await CreatePublishedJobAsync(admin, org.Id, $"I2a Stress Concurrency {iter}");
                var gate = new TaskCompletionSource();
                var t1 = Task.Run(async () =>
                {
                    await gate.Task;
                    return await SendAsync(HttpMethod.Post, $"/api/organizations/{j.OrgId}/jobs/{j.JobId}/{action}", admin,
                        new { reason = "stress" }, ifMatch: j.JobETag, orgHeader: j.OrgId);
                });
                var t2 = Task.Run(async () =>
                {
                    await gate.Task;
                    return await SendAsync(HttpMethod.Post, $"/api/jobs/{j.JobId}/applications", admin, new { });
                });
                gate.SetResult();

                using var r1 = await t1;
                using var r2 = await t2;
                Assert.True(r1.StatusCode == HttpStatusCode.OK, $"Iter {iter} ({action}) transition failed: {(int)r1.StatusCode}");
                Assert.True(r2.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict,
                    $"Iter {iter} ({action}) apply failed: {(int)r2.StatusCode}");
            }
        }
        finally
        {
            pauseInterceptor.ReleaseSave.TrySetResult();
        }
    }

    [Fact]
    [Trait("finding", "M4-CR-I2")]
    public async Task I2b_candidate_logout_must_complete_without_waiting_while_apply_is_blocked_on_job_for_update()
    {
        var job = await CreatePublishedJobAsync(title: "I2b Logout Starvation Job");
        var cand = await CreateCandidateReadyAsync();

        await using var conn = new NpgsqlConnection(Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        Task<HttpResponseMessage>? applyTask = null;
        Task<HttpResponseMessage>? logoutTask = null;
        var logoutCompletedWhileJobLocked = false;
        try
        {
            // Hold exclusive FOR UPDATE lock on the job row.
            await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM \"Jobs\" WHERE \"Id\" = @j FOR UPDATE", conn, tx))
            {
                lockCmd.Parameters.AddWithValue("j", job.JobId);
                await lockCmd.ExecuteScalarAsync();
            }

            // Start ApplyAsync; it will block waiting for Jobs FOR SHARE.
            applyTask = Task.Run(() => SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { }));

            var blocked = false;
            for (var i = 0; i < 100 && !blocked && !applyTask.IsCompleted; i++)
            {
                await using var probe = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted", conn, tx);
                blocked = Convert.ToInt32(await probe.ExecuteScalarAsync()) > 0;
                if (!blocked) await Task.Delay(40);
            }
            Assert.True(blocked && !applyTask.IsCompleted, "ApplyAsync never blocked on Jobs FOR SHARE.");

            // While Jobs FOR UPDATE is STILL held, candidate calls POST /api/auth/logout.
            // It must complete promptly without waiting for ApplyAsync or the job lock!
            logoutTask = Task.Run(() => SendAsync(HttpMethod.Post, "/api/auth/logout", cand.Session,
                new { refreshToken = cand.Session.RefreshToken }));
            var winner = await Task.WhenAny(logoutTask, Task.Delay(TimeSpan.FromSeconds(2)));
            logoutCompletedWhileJobLocked = winner == logoutTask;
        }
        finally
        {
            await tx.RollbackAsync();
        }

        using var applyRes = applyTask is null ? null : await applyTask.WaitAsync(TimeSpan.FromSeconds(15));
        using var logoutRes = logoutTask is null ? null : await logoutTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(logoutCompletedWhileJobLocked,
            "POST /api/auth/logout starved behind ApplyAsync's AspNetUsers FOR UPDATE lock while ApplyAsync waited on Jobs FOR SHARE!");
        Assert.NotNull(logoutRes);
        Assert.Equal(HttpStatusCode.NoContent, logoutRes!.StatusCode);
    }

    // =========================================================================
    // M4-CR-I3: Scanner:Mode=Skipped rejected outside Development/Testing
    // =========================================================================

    [Theory]
    [Trait("finding", "M4-CR-I3")]
    [InlineData("Staging")]
    [InlineData("Prod")]
    public async Task I3_non_dev_or_testing_environment_must_reject_scanner_mode_skipped_at_startup(string environmentName)
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i3-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var factory = BuildEnvironmentFactory(environmentName, tempStorage, "Skipped");
                using var _ = factory.CreateClient();
            });
            Assert.Contains("Skipped", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally { CleanupDirectory(tempStorage); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I3")]
    public async Task I3_production_rejects_scanner_mode_skipped_at_startup_control()
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i3-prod-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var factory = BuildEnvironmentFactory("Production", tempStorage, "Skipped");
                using var _ = factory.CreateClient();
            });
            Assert.Contains("Skipped", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally { CleanupDirectory(tempStorage); }
    }

    [Theory]
    [Trait("finding", "M4-CR-I3")]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task I3_development_and_testing_allow_scanner_mode_skipped_control(string environmentName)
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i3-ok-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = BuildEnvironmentFactory(environmentName, tempStorage, "Skipped");
            using var client = factory.CreateClient();
            var scanner = factory.Services.GetRequiredService<IMalwareScanner>();
            Assert.Equal(ScannerMode.Skipped, scanner.Mode);
        }
        finally { CleanupDirectory(tempStorage); }
    }

    // =========================================================================
    // M4-CR-I5: Recruiter download with null ScannedSha256 & unbounded oversized storage read
    // =========================================================================

    [Fact]
    [Trait("finding", "M4-CR-I5")]
    public async Task I5a_recruiter_download_must_reject_clean_resume_with_null_scanned_sha256()
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i5a-" + Guid.NewGuid().ToString("N"));
        var fakeScanner = new FixedScanner(ScanOutcome.Clean);
        try
        {
            await using var factory = BuildCustomFactory(
                storageRoot: tempStorage,
                scannerMode: "ClamAv",
                configureServices: services =>
                {
                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton<IMalwareScanner>(fakeScanner);
                });
            using var client = factory.CreateClient();

            var job = await CreatePublishedJobAsync(title: "I5a Null ScannedSha256 Job");
            var cand = await CreateCandidateReadyAsync(withResume: false);
            var pdfBytes = MakeValidPdf("i5a-null-scanned-sha");
            var uploaded = await UploadResumeAsync(cand.Session, pdfBytes, "i5a.pdf", client);
            await RunScanPassAsync(factory, fakeScanner);

            Guid appId;
            using (var applyRes = await SendWithClientAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { }))
            {
                Assert.Equal(HttpStatusCode.Created, applyRes.StatusCode);
                appId = JsonDocument.Parse(await applyRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            }

            // Simulate operational corruption / migration gap: ScanStatus='Clean' while ScannedSha256 is NULL.
            await using (var conn = new NpgsqlConnection(Postgres.ConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("UPDATE \"ResumeFiles\" SET \"ScannedSha256\" = NULL WHERE \"Id\" = @id", conn);
                cmd.Parameters.AddWithValue("id", uploaded.ResumeId);
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            }

            using var dl = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume", job.Admin, orgHeader: job.OrgId);
            AssertProblemJson(dl, HttpStatusCode.Conflict);
            var body = await dl.Content.ReadAsStringAsync();
            Assert.Contains("resume_not_available", body);
            Assert.DoesNotContain("%PDF", body);
        }
        finally { CleanupDirectory(tempStorage); }
    }

    [Fact]
    [Trait("finding", "M4-CR-I5")]
    public async Task I5b_recruiter_download_must_reject_oversized_storage_file_without_loading_it_all_into_memory()
    {
        // Measurement method: decorate IFileStorage so OpenReadAsync for the tampered StorageKey returns a virtual 20 MB
        // CountingReadStream that tracks exact TotalBytesRead. A bounded reader stops right after ResumeFile.MaxSizeBytes
        // (<= 5 MB + 64 KB); an unbounded CopyToAsync reads all 20,971,520 bytes into RAM before hashing!
        const long virtualFileSize = 20L * 1024 * 1024;
        const long maxAllowedBytesRead = ResumeFile.MaxSizeBytes + 64 * 1024;

        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-i5b-" + Guid.NewGuid().ToString("N"));
        var fakeScanner = new FixedScanner(ScanOutcome.Clean);
        var countingStorage = new CountingOverrideFileStorage(new LocalFileStorage(tempStorage, "test-key", Enumerable.Range(1, 32).Select(x => (byte)x).ToArray()));

        try
        {
            await using var factory = BuildCustomFactory(
                storageRoot: tempStorage,
                scannerMode: "ClamAv",
                configureServices: services =>
                {
                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton<IMalwareScanner>(fakeScanner);
                    services.RemoveAll<IFileStorage>();
                    services.AddSingleton<IFileStorage>(countingStorage);
                });
            using var client = factory.CreateClient();

            var job = await CreatePublishedJobAsync(title: "I5b Oversized Storage Job");
            var cand = await CreateCandidateReadyAsync(withResume: false);
            var pdfBytes = MakeValidPdf("i5b-oversized-test");
            var uploaded = await UploadResumeAsync(cand.Session, pdfBytes, "i5b.pdf", client);
            await RunScanPassAsync(factory, fakeScanner);

            Guid appId;
            using (var applyRes = await SendWithClientAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { }))
            {
                Assert.Equal(HttpStatusCode.Created, applyRes.StatusCode);
                appId = JsonDocument.Parse(await applyRes.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            }

            var storageKey = uploaded.StorageKey;

            // Inject a virtual 20 MB stream for this key to measure how many bytes DownloadResume pulls into memory.
            var probeStream = new CountingVirtualStream(virtualFileSize);
            countingStorage.OverrideKey = storageKey;
            countingStorage.OverrideStream = probeStream;

            using var dl = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume", job.Admin, orgHeader: job.OrgId);

            AssertProblemJson(dl, HttpStatusCode.Conflict);
            Assert.Contains("resume_not_available", await dl.Content.ReadAsStringAsync());
            Assert.True(probeStream.TotalBytesRead <= maxAllowedBytesRead,
                $"DownloadResume read {probeStream.TotalBytesRead:N0} bytes into memory from a {virtualFileSize:N0}-byte storage stream (limit: {maxAllowedBytesRead:N0} bytes).");
        }
        finally { CleanupDirectory(tempStorage); }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private const string VirtualUserPassword = "virtual-clock-passphrase-1234";

    private async Task<HttpResponseMessage> SendWithClientAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        Session? user,
        object? body = null,
        string? ifMatch = null,
        Guid? orgHeader = null)
    {
        using var request = user is null
            ? new HttpRequestMessage(method, path)
            : orgHeader is null
                ? AuthorizedRequest(method, path, user)
                : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await client.SendAsync(request);
    }

    private WebApplicationFactory<Program> BuildCustomFactory(
        string storageRoot,
        string scannerMode,
        Action<IServiceCollection> configureServices) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.UseSetting("Storage:Root", storageRoot);
            builder.UseSetting("Scanner:Mode", scannerMode);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience,
                ["Storage:Root"] = storageRoot,
                ["Scanner:Mode"] = scannerMode
            }));
            builder.ConfigureTestServices(configureServices);
        });

    private WebApplicationFactory<Program> BuildEnvironmentFactory(string environmentName, string storageRoot, string scannerMode) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environmentName);
            builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", TestSigningKey);
            builder.UseSetting("Jwt:Issuer", TestIssuer);
            builder.UseSetting("Jwt:Audience", TestAudience);
            builder.UseSetting("AllowedHosts", "localhost");
            builder.UseSetting("Storage:Root", storageRoot);
            builder.UseSetting("Scanner:Mode", scannerMode);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestAudience,
                ["AllowedHosts"] = "localhost",
                ["Storage:Root"] = storageRoot,
                ["Scanner:Mode"] = scannerMode
            }));
        });

    private static async Task RunScanPassAsync(WebApplicationFactory<Program> factory, IMalwareScanner scanner)
    {
        var service = new ResumeScanService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            scanner,
            factory.Services.GetRequiredService<IFileStorage>(),
            factory.Services.GetRequiredService<TimeProvider>(),
            NullLogger<ResumeScanService>.Instance);
        await service.ScanPendingAsync(CancellationToken.None);
    }

    private static async Task<Session> RegisterAndLoginWithClientAsync(HttpClient client, string email)
    {
        using (var reg = await client.PostAsJsonAsync("/api/auth/register", new { email, password = VirtualUserPassword, displayName = "Virtual User" }))
            Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        return await LoginWithClientAsync(client, email);
    }

    private static async Task<Session> LoginWithClientAsync(HttpClient client, string email)
    {
        using var res = await client.PostAsJsonAsync("/api/auth/login", new { email, password = VirtualUserPassword });
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"Login failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        var session = await ReadSessionAsync(res);
        return session with { Email = email };
    }

    private async Task<Guid> CreateOrgWithClientAsync(HttpClient client, Session admin)
    {
        var slug = "org-" + Guid.NewGuid().ToString("N")[..10];
        using var res = await SendWithClientAsync(client, HttpMethod.Post, "/api/organizations", admin, new { name = "Org " + slug, slug });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
    }

    private async Task<(Guid JobId, string ETag)> CreateAndPublishJobWithClientAsync(HttpClient client, Session admin, Guid orgId, string title)
    {
        using var created = await SendWithClientAsync(client, HttpMethod.Post, $"/api/organizations/{orgId}/jobs", admin, new
        {
            title,
            description = "Build resilient APIs.",
            location = "Remote",
            workMode = "Remote",
            employmentType = "FullTime",
            seniority = "Senior",
            showSalary = false
        }, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var jobId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var etag = created.Headers.ETag!.Tag;

        using var req = await SendWithClientAsync(client, HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/requirements", admin,
            new { kind = "Skill", text = "C# and PostgreSQL", isRequired = true, minYears = 3 }, ifMatch: etag, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.Created, req.StatusCode);
        etag = req.Headers.ETag!.Tag;

        using var pub = await SendWithClientAsync(client, HttpMethod.Post, $"/api/organizations/{orgId}/jobs/{jobId}/publish", admin,
            new { reason = "open" }, ifMatch: etag, orgHeader: orgId);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);
        return (jobId, pub.Headers.ETag!.Tag);
    }

    private static void CleanupDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* best effort */ }
    }

    private sealed class FixedScanner(ScanOutcome outcome) : IMalwareScanner
    {
        public ScannerMode Mode => ScannerMode.ClamAv;
        public Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct) => Task.FromResult(outcome);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _now = initialUtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetUtcNow(DateTimeOffset value) => _now = value;
    }

    private sealed class PauseOnAddEntityInterceptor<TEntity> : SaveChangesInterceptor where TEntity : class
    {
        public volatile bool Armed;
        public TaskCompletionSource ReachedSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context is not null &&
                eventData.Context.ChangeTracker.Entries<TEntity>().Any(e => e.State == EntityState.Added))
            {
                Armed = false;
                ReachedSave.TrySetResult();
                await ReleaseSave.Task.WaitAsync(cancellationToken);
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CountingOverrideFileStorage(IFileStorage inner) : IFileStorage
    {
        public Guid? OverrideKey { get; set; }
        public Stream? OverrideStream { get; set; }

        public Task SaveAsync(Guid key, ReadOnlyMemory<byte> content, CancellationToken ct) => inner.SaveAsync(key, content, ct);
        public Task DeleteAsync(Guid key, CancellationToken ct) => inner.DeleteAsync(key, ct);
        public Task<Stream?> OpenReadAsync(Guid key, CancellationToken ct) =>
            OverrideKey == key && OverrideStream is not null
                ? Task.FromResult<Stream?>(OverrideStream)
                : inner.OpenReadAsync(key, ct);
    }

    private sealed class CountingVirtualStream(long totalLength) : Stream
    {
        private long _position;
        public long TotalBytesRead => _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = totalLength - _position;
            if (remaining <= 0) return 0;
            var toRead = (int)Math.Min(buffer.Length, remaining);
            buffer[..toRead].Fill((byte)'A');
            _position += toRead;
            return toRead;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));
    }
}
