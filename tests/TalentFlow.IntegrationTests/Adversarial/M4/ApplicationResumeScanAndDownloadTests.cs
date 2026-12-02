using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Scanning;

namespace TalentFlow.IntegrationTests.Adversarial.M4;

[Collection(AdversarialCollection.Name)]
public sealed class ApplicationResumeScanAndDownloadTests(PostgresFixture postgres) : ApplicationAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Scan_lifecycle_quarantine_retention_sha256_tamper_headers_and_audit_on_recruiter_download()
    {
        var fakeScanner = new ControllableScanner { NextOutcome = ScanOutcome.Error };
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
                builder.UseSetting("Jwt:SigningKey", TestSigningKey);
                builder.UseSetting("Jwt:Issuer", TestIssuer);
                builder.UseSetting("Jwt:Audience", TestAudience);
                builder.UseSetting("Storage:Root", tempStorage);
                builder.UseSetting("Scanner:Mode", "ClamAv");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["Jwt:Issuer"] = TestIssuer,
                    ["Jwt:Audience"] = TestAudience,
                    ["Storage:Root"] = tempStorage,
                    ["Scanner:Mode"] = "ClamAv"
                }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton<IMalwareScanner>(fakeScanner);
                });
            });
            using var client = factory.CreateClient();

            // Helper to run one scan pass deterministically.
            async Task<ResumeScanService> RunScanPassAsync()
            {
                var service = new ResumeScanService(
                    factory.Services.GetRequiredService<IServiceScopeFactory>(),
                    fakeScanner,
                    factory.Services.GetRequiredService<IFileStorage>(),
                    factory.Services.GetRequiredService<TimeProvider>(),
                    NullLogger<ResumeScanService>.Instance);
                await service.ScanPendingAsync(CancellationToken.None);
                return service;
            }

            // Create org + published job + candidate profile using main Client (shared Postgres).
            var job1 = await CreatePublishedJobAsync(title: "Scan Job 1");
            var job2 = await CreatePublishedJobAsync(job1.Admin, job1.OrgId, "Scan Job 2");
            var cand = await CreateCandidateReadyAsync(withResume: false);

            // 1. Upload #1 under ClamAv mode -> ScanStatus MUST be Pending!
            var pdf1 = MakeValidPdf("scan-error-1");
            var up1 = await UploadResumeAsync(cand.Session, pdf1, "err.pdf", client);
            Assert.Equal("Pending", up1.ScanStatus);

            // Apply with Pending resume succeeds (201), but recruiter download returns 409 resume_not_available with NO PDF bytes!
            Guid app1Id;
            using (var apply1 = await SendWithClientAsync(client, HttpMethod.Post, $"/api/jobs/{job1.JobId}/applications", cand.Session, new { }))
            {
                Assert.Equal(HttpStatusCode.Created, apply1.StatusCode);
                app1Id = JsonDocument.Parse(await apply1.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            }
            using (var dlPending = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job1.OrgId}/jobs/{job1.JobId}/applications/{app1Id}/resume", job1.Admin, orgHeader: job1.OrgId))
            {
                AssertProblemJson(dlPending, HttpStatusCode.Conflict);
                var body = await dlPending.Content.ReadAsStringAsync();
                Assert.Contains("resume_not_available", body);
                Assert.DoesNotContain("%PDF-", body);
            }

            // Scanner unavailability is retryable and must not consume a resume's bounded verdict attempts.
            fakeScanner.NextOutcome = ScanOutcome.Unavailable;
            var unavailableScan = await RunScanPassAsync();
            var unavailable = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().SingleAsync(r => r.Id == up1.ResumeId));
            Assert.Equal(ScanStatus.Pending, unavailable.ScanStatus);
            Assert.Equal(0, unavailable.ScanAttempts);
            Assert.True(HasRetryAfter(unavailableScan, up1.ResumeId));

            // 2. Three Error scan passes -> ScanAttempts == 3, ScanStatus == Error, STILL 409 resume_not_available!
            fakeScanner.NextOutcome = ScanOutcome.Error;
            ResumeScanService? finalErrorScan = null;
            for (var i = 0; i < 3; i++) finalErrorScan = await RunScanPassAsync();
            var r1Db = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().SingleAsync(r => r.Id == up1.ResumeId));
            Assert.Equal(ScanStatus.Error, r1Db.ScanStatus);
            Assert.Equal(3, r1Db.ScanAttempts);
            Assert.False(HasRetryAfter(finalErrorScan!, up1.ResumeId));

            using (var dlErr = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job1.OrgId}/jobs/{job1.JobId}/applications/{app1Id}/resume", job1.Admin, orgHeader: job1.OrgId))
            {
                AssertProblemJson(dlErr, HttpStatusCode.Conflict);
                Assert.DoesNotContain("%PDF-", await dlErr.Content.ReadAsStringAsync());
            }

            // 3. Upload #2 -> scan Infected -> quarantined (IsCurrent=false, candidate download 404, set-current 404, cannot apply).
            var pdf2 = MakeValidPdf("scan-infected-2");
            var up2 = await UploadResumeAsync(cand.Session, pdf2, "infected.pdf", client);
            fakeScanner.NextOutcome = ScanOutcome.Infected;
            var infectedScan = await RunScanPassAsync();
            var r2Db = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().SingleAsync(r => r.Id == up2.ResumeId));
            Assert.Equal(ScanStatus.Infected, r2Db.ScanStatus);
            Assert.False(r2Db.IsCurrent);
            Assert.False(HasRetryAfter(infectedScan, up2.ResumeId));

            using (var candDlInf = await SendWithClientAsync(client, HttpMethod.Get, $"/api/candidates/me/resumes/{up2.ResumeId}/download", cand.Session))
                AssertProblemJson(candDlInf, HttpStatusCode.NotFound);

            // 4. Upload #3 -> set current -> scan Clean -> apply to job2!
            var pdf3 = MakeValidPdf("scan-clean-3");
            var up3 = await UploadResumeAsync(cand.Session, pdf3, "secret-original-name.pdf", client);
            using (var setCur = await SendWithClientAsync(client, HttpMethod.Post, $"/api/candidates/me/resumes/{up3.ResumeId}/set-current", cand.Session))
                Assert.Equal(HttpStatusCode.OK, setCur.StatusCode);

            fakeScanner.NextOutcome = ScanOutcome.Clean;
            var cleanScan = await RunScanPassAsync();
            var r3Db = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().SingleAsync(r => r.Id == up3.ResumeId));
            Assert.Equal(ScanStatus.Clean, r3Db.ScanStatus);
            Assert.Equal(r3Db.Sha256, r3Db.ScannedSha256);
            Assert.False(HasRetryAfter(cleanScan, up3.ResumeId));

            Guid app2Id;
            using (var apply2 = await SendWithClientAsync(client, HttpMethod.Post, $"/api/jobs/{job2.JobId}/applications", cand.Session, new { }))
            {
                Assert.Equal(HttpStatusCode.Created, apply2.StatusCode);
                app2Id = JsonDocument.Parse(await apply2.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            }

            // 5. Candidate deletes resume #3 -> 204, hidden from candidate list, BUT binary retained on disk and recruiter download STILL works!
            using (var delRes = await SendWithClientAsync(client, HttpMethod.Delete, $"/api/candidates/me/resumes/{up3.ResumeId}", cand.Session))
                Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
            using (var candList = await SendWithClientAsync(client, HttpMethod.Get, "/api/candidates/me/resumes", cand.Session))
                Assert.DoesNotContain(up3.ResumeId.ToString(), await candList.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

            // Recruiter download succeeds with exact bytes, strict security headers, fixed filename, and AuditEvent!
            using (var dlOk = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job2.OrgId}/jobs/{job2.JobId}/applications/{app2Id}/resume", job2.Admin, orgHeader: job2.OrgId))
            {
                Assert.Equal(HttpStatusCode.OK, dlOk.StatusCode);
                Assert.Equal("application/pdf", dlOk.Content.Headers.ContentType?.MediaType);
                AssertNoStore(dlOk);
                Assert.Equal("nosniff", dlOk.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.Equal("default-src 'none'; sandbox", dlOk.Headers.GetValues("Content-Security-Policy").Single());
                var cd = dlOk.Content.Headers.ContentDisposition?.ToString() ?? string.Empty;
                Assert.Contains("attachment", cd, StringComparison.OrdinalIgnoreCase);
                Assert.Contains($"resume-{up3.ResumeId:N}.pdf", cd, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("secret-original-name", cd, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(pdf3, await dlOk.Content.ReadAsByteArrayAsync());
            }

            Assert.True(await InDbAsync(db => db.AuditEvents.AnyAsync(a =>
                a.Action == "application.resume.downloaded" && a.ActorUserId == job2.Admin.UserId &&
                a.OrganizationId == job2.OrgId && a.TargetId == app2Id.ToString())));

            // 6. Tamper binary on disk -> Sha256 mismatch MUST reject with 409 resume_not_available and ZERO PDF bytes!
            var storedPath = Path.Combine(tempStorage, up3.StorageKey.ToString("N"));
            Assert.True(File.Exists(storedPath), $"Expected binary at {storedPath}");
            var tampered = MakeValidPdf("TAMPERED_PAYLOAD_AFTER_SCAN");
            var storage = factory.Services.GetRequiredService<IFileStorage>();
            await storage.DeleteAsync(up3.StorageKey, CancellationToken.None);
            await storage.SaveAsync(up3.StorageKey, tampered, CancellationToken.None);

            using (var dlTampered = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job2.OrgId}/jobs/{job2.JobId}/applications/{app2Id}/resume", job2.Admin, orgHeader: job2.OrgId))
            {
                AssertProblemJson(dlTampered, HttpStatusCode.Conflict);
                var text = await dlTampered.Content.ReadAsStringAsync();
                Assert.Contains("resume_not_available", text);
                Assert.DoesNotContain("TAMPERED_PAYLOAD", text);
            }

            // 7. Restore clean bytes, then expire RetainUntil -> 409 resume_not_available!
            await storage.DeleteAsync(up3.StorageKey, CancellationToken.None);
            await storage.SaveAsync(up3.StorageKey, pdf3, CancellationToken.None);
            await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == app2Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, DateTimeOffset.UtcNow.AddMinutes(-1))));

            using (var dlExpired = await SendWithClientAsync(client, HttpMethod.Get,
                $"/api/organizations/{job2.OrgId}/jobs/{job2.JobId}/applications/{app2Id}/resume", job2.Admin, orgHeader: job2.OrgId))
            {
                AssertProblemJson(dlExpired, HttpStatusCode.Conflict);
                Assert.DoesNotContain("%PDF-", await dlExpired.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            try { if (Directory.Exists(tempStorage)) Directory.Delete(tempStorage, recursive: true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Production_rejects_skipped_mode_and_fails_closed_when_scanner_unconfigured()
    {
        var tempStorage = Path.Combine(Path.GetTempPath(), "tf-m4-prod-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 1. Production with Scanner:Mode=Skipped MUST fail at startup!
            var skippedEx = Record.Exception(() =>
            {
                using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                {
                    builder.UseEnvironment("Production");
                    builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
                    builder.UseSetting("Jwt:SigningKey", TestSigningKey);
                    builder.UseSetting("Jwt:Issuer", TestIssuer);
                    builder.UseSetting("Jwt:Audience", TestAudience);
                    builder.UseSetting("AllowedHosts", "localhost");
                    builder.UseSetting("Proxy:Mode", "Direct");
                    // M9 Onda 2: e-mail provider is mandatory outside Development/Testing (placeholders, never contacted).
                    builder.UseSetting("Email:Provider", "Smtp");
                    builder.UseSetting("Email:Smtp:Host", "smtp.example.test");
                    builder.UseSetting("Email:Smtp:Port", "587");
                    builder.UseSetting("Email:Smtp:Username", "svc-test");
                    builder.UseSetting("Email:Smtp:Password", "placeholder-not-a-secret");
                    builder.UseSetting("Email:From", "no-reply@example.test");
                    builder.UseSetting("Email:PublicBaseUrl", "https://app.example.test");
                    builder.UseSetting("Storage:Root", tempStorage);
                    builder.UseSetting("Scanner:Mode", "Skipped");
                    ConfigureStorageEncryption(builder);
                });
                _ = factory.CreateClient();
            });
            Assert.NotNull(skippedEx);
            Assert.Contains("Skipped", skippedEx.ToString(), StringComparison.OrdinalIgnoreCase);

            // 2. Production without Scanner:Mode (or ClamAv without Host/Port) MUST refuse to start (fail closed at startup, M4-CR-I3).
            foreach (var (mode, host, port) in new (string Mode, string? Host, string? Port)[]
            {
                ("", null, null),
                ("ClamAv", null, null),
                ("ClamAv", "127.0.0.1", "0")
            })
            {
                var unconfEx = Record.Exception(() =>
                {
                    using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                    {
                        builder.UseEnvironment("Production");
                        builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
                        builder.UseSetting("Jwt:SigningKey", TestSigningKey);
                        builder.UseSetting("Jwt:Issuer", TestIssuer);
                        builder.UseSetting("Jwt:Audience", TestAudience);
                        builder.UseSetting("AllowedHosts", "localhost");
                        builder.UseSetting("Proxy:Mode", "Direct");
                        // M9 Onda 2: e-mail provider is mandatory outside Development/Testing (placeholders, never contacted).
                        builder.UseSetting("Email:Provider", "Smtp");
                        builder.UseSetting("Email:Smtp:Host", "smtp.example.test");
                        builder.UseSetting("Email:Smtp:Port", "587");
                        builder.UseSetting("Email:Smtp:Username", "svc-test");
                        builder.UseSetting("Email:Smtp:Password", "placeholder-not-a-secret");
                        builder.UseSetting("Email:From", "no-reply@example.test");
                        builder.UseSetting("Email:PublicBaseUrl", "https://app.example.test");
                        builder.UseSetting("Storage:Root", tempStorage);
                        builder.UseSetting("Scanner:Mode", mode);
                    ConfigureStorageEncryption(builder);
                        if (host is not null) builder.UseSetting("Scanner:ClamAv:Host", host);
                        if (port is not null) builder.UseSetting("Scanner:ClamAv:Port", port);
                    });
                    _ = factory.CreateClient();
                });
                Assert.NotNull(unconfEx);
            }

            // 3. Production WITH valid ClamAv config starts, marks uploads Pending, and blocks recruiter download (409) until Clean.
            await using var prodFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:DefaultConnection", Postgres.ConnectionString);
                builder.UseSetting("Jwt:SigningKey", TestSigningKey);
                builder.UseSetting("Jwt:Issuer", TestIssuer);
                builder.UseSetting("Jwt:Audience", TestAudience);
                builder.UseSetting("AllowedHosts", "localhost");
                builder.UseSetting("Proxy:Mode", "Direct");
                // M9 Onda 2: e-mail provider is mandatory outside Development/Testing (placeholders, never contacted).
                builder.UseSetting("Email:Provider", "Smtp");
                builder.UseSetting("Email:Smtp:Host", "smtp.example.test");
                builder.UseSetting("Email:Smtp:Port", "587");
                builder.UseSetting("Email:Smtp:Username", "svc-test");
                builder.UseSetting("Email:Smtp:Password", "placeholder-not-a-secret");
                builder.UseSetting("Email:From", "no-reply@example.test");
                builder.UseSetting("Email:PublicBaseUrl", "https://app.example.test");
                builder.UseSetting("Storage:Root", tempStorage);
                builder.UseSetting("Scanner:Mode", "ClamAv");
                builder.UseSetting("Scanner:ClamAv:Host", "127.0.0.1");
                builder.UseSetting("Scanner:ClamAv:Port", "3310");
                ConfigureStorageEncryption(builder);
                builder.ConfigureTestServices(services =>
                {
                    // Prevent background scanning against a real port during this test; upload must stay Pending and fail closed.
                    services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>();
                });
            });
            using var prodClient = prodFactory.CreateClient();

            var job = await CreatePublishedJobAsync(title: "Prod Unconfigured Job");
            var cand = await CreateCandidateReadyAsync(withResume: false);
            var up = await UploadResumeAsync(cand.Session, MakeValidPdf("prod-pending"), "prod.pdf", prodClient);
            Assert.Equal("Pending", up.ScanStatus);

            Guid appId;
            using (var apply = await SendWithClientAsync(prodClient, HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session, new { }))
            {
                Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
                appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            }

            using var dl = await SendWithClientAsync(prodClient, HttpMethod.Get,
                $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume", job.Admin, orgHeader: job.OrgId);
            AssertProblemJson(dl, HttpStatusCode.Conflict);
            Assert.Contains("resume_not_available", await dl.Content.ReadAsStringAsync());
        }
        finally
        {
            try { if (Directory.Exists(tempStorage)) Directory.Delete(tempStorage, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private static void ConfigureStorageEncryption(IWebHostBuilder builder)
    {
        builder.UseSetting("Storage:Encryption:KeyId", "m4-test-key");
        builder.UseSetting("Storage:Encryption:Key", Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
    }

    [Fact]
    public async Task ClamAv_adapter_validates_config_and_handles_clean_infected_malformed_and_oversized_responses()
    {
        Assert.Throws<ArgumentException>(() => new ClamAvScanner("", 3310));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamAvScanner("127.0.0.1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClamAvScanner("127.0.0.1", 70000));

        // Oversized and empty inputs fail closed without connecting.
        var closedScanner = new ClamAvScanner("127.0.0.1", 1, TimeSpan.FromMilliseconds(200));
        Assert.Equal(ScanOutcome.Error, await closedScanner.ScanAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None));
        Assert.Equal(ScanOutcome.Error, await closedScanner.ScanAsync(new byte[ClamAvScanner.MaxContentBytes + 1], CancellationToken.None));

        // Real TCP INSTREAM mock server for OK, FOUND, and garbage responses.
        foreach (var (reply, expected) in new[]
        {
            ("stream: OK\0", ScanOutcome.Clean),
            ("stream: Win.Test.EICAR_HDB-1 FOUND\0", ScanOutcome.Infected),
            ("stream: UNKNOWN GARBAGE\0", ScanOutcome.Error)
        })
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                var s = tcp.GetStream();
                var buf = new byte[4096];
                // Read until zero-length terminator (0x00 0x00 0x00 0x00).
                var total = new MemoryStream();
                while (true)
                {
                    var n = await s.ReadAsync(buf);
                    if (n == 0) break;
                    total.Write(buf, 0, n);
                    var arr = total.ToArray();
                    if (arr.Length >= 14 && arr[^4] == 0 && arr[^3] == 0 && arr[^2] == 0 && arr[^1] == 0) break;
                }
                await s.WriteAsync(Encoding.ASCII.GetBytes(reply));
            });

            var scanner = new ClamAvScanner("127.0.0.1", port, TimeSpan.FromSeconds(5));
            var outcome = await scanner.ScanAsync("hello pdf"u8.ToArray(), CancellationToken.None);
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, outcome);
        }
    }

    private async Task<HttpResponseMessage> SendWithClientAsync(
        HttpClient client, HttpMethod method, string path, Session user, object? body = null, Guid? orgHeader = null)
    {
        using var req = orgHeader is null ? AuthorizedRequest(method, path, user) : OrgRequest(method, path, user, orgHeader.Value);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await client.SendAsync(req);
    }

    private sealed class ControllableScanner : IMalwareScanner
    {
        public ScannerMode Mode => ScannerMode.ClamAv;
        public ScanOutcome NextOutcome { get; set; } = ScanOutcome.Clean;
        public Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct) => Task.FromResult(NextOutcome);
    }

    private static bool HasRetryAfter(ResumeScanService service, Guid resumeId)
    {
        var field = typeof(ResumeScanService).GetField("_retryAfter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        var retries = Assert.IsType<Dictionary<Guid, DateTimeOffset>>(field!.GetValue(service));
        return retries.ContainsKey(resumeId);
    }
}
