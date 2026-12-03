using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Scanning;
using TalentFlow.Infrastructure.Storage;
using TalentFlow.IntegrationTests.Adversarial.M8Round2;

namespace TalentFlow.IntegrationTests.Adversarial.M9;

/// <summary>
/// Independent adversarial tests for M9 Faixa B scanner semantics:
/// ClamAvScanner Unavailable (connection/timeout) vs Error (malformed/truncated protocol verdict),
/// shutdown CancellationToken propagation, ResumeScanService retry/backoff without burning attempts on Unavailable,
/// and RecruiterApplicationsController AllowSkipped allowlist (Staging refuses Skipped downloads, M4 N2).
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class M9ClamAvSemanticsTests(PostgresFixture postgres) : M8Round2TestBase(postgres)
{
    protected override bool UseFakeClock => true;

    private static async Task<ScanOutcome> RunAgainstMockServerAsync(
        Func<NetworkStream, CancellationToken, Task> serverHandler,
        TimeSpan? timeout = null,
        CancellationToken callerCt = default)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(serverCts.Token);
                using var stream = client.GetStream();
                await serverHandler(stream, serverCts.Token);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
        });

        try
        {
            var scanner = new ClamAvScanner("127.0.0.1", port, timeout ?? TimeSpan.FromSeconds(2));
            return await scanner.ScanAsync(MakeValidPdf("clamav-test"), callerCt);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    private static async Task DrainInstreamAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        // Read until client sends the zero-length chunk terminator or closes write side
        var total = 0;
        while (total < 64 * 1024)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n == 0) break;
            total += n;
            // After header + payload + 4-byte zero chunk, stop once we see trailing 4 zero bytes
            if (n >= 4 && buf[n - 4] == 0 && buf[n - 3] == 0 && buf[n - 2] == 0 && buf[n - 1] == 0) break;
        }
    }

    [Fact]
    public async Task ClamAvScanner_distinguishes_Unavailable_from_Error_and_rethrows_caller_cancellation()
    {
        // 1. Closed port (connection refused) -> Unavailable (NOT Error)
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }
        var refusedScanner = new ClamAvScanner("127.0.0.1", closedPort, TimeSpan.FromSeconds(1));
        Assert.Equal(ScanOutcome.Unavailable, await refusedScanner.ScanAsync(MakeValidPdf("refused"), CancellationToken.None));

        // 2. Server stalls past scanner timeout -> Unavailable (NOT Error)
        var timedOut = await RunAgainstMockServerAsync(async (stream, ct) =>
        {
            await DrainInstreamAsync(stream, ct);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }, timeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal(ScanOutcome.Unavailable, timedOut);

        // 3. External shutdown CancellationToken cancelled -> MUST rethrow OperationCanceledException (not swallow!)
        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAgainstMockServerAsync(async (stream, ct) =>
        {
            await DrainInstreamAsync(stream, ct);
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }, timeout: TimeSpan.FromSeconds(5), callerCt: callerCts.Token));

        // 4. Truncated reply (missing NUL terminator) -> Error (protocol verdict failure)
        var truncated = await RunAgainstMockServerAsync(async (stream, ct) =>
        {
            await DrainInstreamAsync(stream, ct);
            await stream.WriteAsync("stream: OK"u8.ToArray(), ct); // missing '\0'!
        });
        Assert.Equal(ScanOutcome.Error, truncated);

        // 5. Unexpected reply -> Error
        var malformed = await RunAgainstMockServerAsync(async (stream, ct) =>
        {
            await DrainInstreamAsync(stream, ct);
            await stream.WriteAsync("stream: UNKNOWN_STATUS\0"u8.ToArray(), ct);
        });
        Assert.Equal(ScanOutcome.Error, malformed);

        // 6. Exact Clean and Infected verdicts
        var clean = await RunAgainstMockServerAsync(async (stream, ct) =>
        {
            await DrainInstreamAsync(stream, ct);
            await stream.WriteAsync("stream: OK\0"u8.ToArray(), ct);
        });
        Assert.Equal(ScanOutcome.Clean, clean);

        var infected = await RunAgainstMockServerAsync(async (stream, ct) =>
        {
            await DrainInstreamAsync(stream, ct);
            await stream.WriteAsync("stream: Eicar-Test-Signature FOUND\0"u8.ToArray(), ct);
        });
        Assert.Equal(ScanOutcome.Infected, infected);
    }

    [Fact]
    public async Task ResumeScanService_keeps_Pending_with_zero_attempts_on_Unavailable_recovers_to_Clean_and_marks_Error_after_3_protocol_errors()
    {
        var job = await CreateJobAsync(title: "Scanner Semantics Job");
        var cand = await CreateCandidateReadyAsync("Scanner Candidate");

        // Upload a second resume so we have one for Unavailable->Clean and one for Error->Error
        var resUnavailId = await InDbAsync(db => db.ResumeFiles.Where(r => r.CandidateProfileId == cand.ProfileId && r.IsCurrent).Select(r => r.Id).SingleAsync());
        var (resErrId, _) = await UploadResumeAsync(cand.Session, "protocol-error-resume");

        // Candidate applies using resUnavailId
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = "scan test", shareContactInfo = false, shareProfileDetails = false });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        // Reset both resumes to Pending (0 attempts, no ScannedSha256)
        await InDbAsync(db => db.ResumeFiles.Where(r => r.Id == resUnavailId || r.Id == resErrId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.ScanStatus, ScanStatus.Pending)
                .SetProperty(r => r.ScanAttempts, 0)
                .SetProperty(r => r.ScannedSha256, (string?)null)));

        var unavailBytesMarker = Encoding.ASCII.GetBytes(cand.Session.Email);
        var mode = ScanOutcome.Unavailable;
        var controllableScanner = new ControllableScanner(bytes =>
            ContainsBytes(bytes.ToArray(), unavailBytesMarker) ? mode : ScanOutcome.Error);

        using var scope = CreateScope();
        var scanService = new ResumeScanService(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            controllableScanner,
            scope.ServiceProvider.GetRequiredService<IFileStorage>(),
            FakeClock!,
            scope.ServiceProvider.GetRequiredService<ILogger<ResumeScanService>>());

        // Run 3 scan cycles (advancing past backoff each time) while resUnavail returns Unavailable and resErr returns Error
        for (var i = 0; i < ResumeFile.MaxScanAttempts; i++)
        {
            await scanService.ScanPendingAsync(CancellationToken.None);
            FakeClock!.Advance(TimeSpan.FromMinutes(6));
        }

        // resErr burned all 3 attempts -> permanently Error!
        var errRow = await InDbAsync(db => db.ResumeFiles.SingleAsync(r => r.Id == resErrId));
        Assert.Equal(ScanStatus.Error, errRow.ScanStatus);
        Assert.Equal(ResumeFile.MaxScanAttempts, errRow.ScanAttempts);

        // resUnavail stayed Pending with 0 attempts consumed!
        var unavailRow = await InDbAsync(db => db.ResumeFiles.SingleAsync(r => r.Id == resUnavailId));
        Assert.Equal(ScanStatus.Pending, unavailRow.ScanStatus);
        Assert.Equal(0, unavailRow.ScanAttempts);

        // Recruiter download MUST remain blocked (409 resume_not_available) while Pending/Unavailable!
        var freshAdmin = await LoginAsync(job.Admin.Email) with { UserId = job.Admin.UserId, Email = job.Admin.Email };
        using (var blockedDl = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume",
            freshAdmin, orgHeader: job.OrgId))
        {
            await AssertProblemCodeAsync(blockedDl, HttpStatusCode.Conflict, "resume_not_available");
        }

        // Daemon recovers -> returns Clean -> resume becomes Clean and recruiter download succeeds!
        mode = ScanOutcome.Clean;
        await scanService.ScanPendingAsync(CancellationToken.None);

        var cleanRow = await InDbAsync(db => db.ResumeFiles.SingleAsync(r => r.Id == resUnavailId));
        Assert.Equal(ScanStatus.Clean, cleanRow.ScanStatus);
        Assert.False(string.IsNullOrEmpty(cleanRow.ScannedSha256));

        using (var okDl = await SendAsync(HttpMethod.Get,
            $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume",
            freshAdmin, orgHeader: job.OrgId))
        {
            Assert.Equal(HttpStatusCode.OK, okDl.StatusCode);
        }
    }

    [Fact]
    public async Task Staging_environment_never_enables_AllowSkipped_for_recruiter_resume_download_M4_N2()
    {
        // Seed an org, job, candidate, and application with a Skipped resume using the Testing host
        var job = await CreateJobAsync(title: "Staging AllowSkipped Job");
        var cand = await CreateCandidateReadyAsync("Staging Skipped Candidate");
        using var apply = await SendAsync(HttpMethod.Post, $"/api/jobs/{job.JobId}/applications", cand.Session,
            new { coverLetter = "staging check", shareContactInfo = false, shareProfileDetails = false });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);
        var appId = JsonDocument.Parse(await apply.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        // Verify the resume is Skipped (default in Testing)
        var resumeStatus = await InDbAsync(db => db.Applications.IgnoreQueryFilters()
            .Where(a => a.Id == appId)
            .Join(db.ResumeFiles.IgnoreQueryFilters(), a => a.ResumeFileId, r => r.Id, (_, r) => r.ScanStatus)
            .SingleAsync());
        Assert.Equal(ScanStatus.Skipped, resumeStatus);

        // Start a Staging host pointing to the same DB & StorageRoot, overriding IMalwareScanner to SkippedScanner
        // to prove RecruiterApplicationsController.AllowSkipped checks (IsDevelopment() || IsEnvironment("Testing")), NOT !IsProduction()!
        var stagingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var stagingEncKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var localOnlyKey = Convert.ToBase64String(SHA256.HashData("TalentFlow explicit local-only development storage key"u8));
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = Postgres.ConnectionString,
            ["Jwt:SigningKey"] = stagingKey,
            ["Jwt:Issuer"] = "https://auth.staging.talentflow.test",
            ["Jwt:Audience"] = "https://api.staging.talentflow.test",
            ["AllowedHosts"] = "localhost",
            ["Storage:Root"] = StorageRoot,
            ["Storage:Encryption:KeyId"] = "m9-staging-k1",
            ["Storage:Encryption:Key"] = stagingEncKey,
            // Allow decrypting the Testing-uploaded object so a buggy AllowSkipped=true would return 200 OK instead of masking behind StorageException!
            ["Storage:Encryption:PreviousKeys:local-only"] = localOnlyKey,
            ["Scanner:Mode"] = "ClamAv",
            ["Scanner:ClamAv:Host"] = "127.0.0.1",
            ["Scanner:ClamAv:Port"] = "3310",
            ["Proxy:Mode"] = "Direct",
            // M9 Onda 2: Staging/Production refuse to start without a real e-mail provider (placeholder values, never contacted here).
            ["Email:Provider"] = "Smtp", ["Email:Smtp:Host"] = "smtp.example.test", ["Email:Smtp:Port"] = "587",
            ["Email:Smtp:Username"] = "svc-test", ["Email:Smtp:Password"] = "placeholder-not-a-secret",
            ["Email:From"] = "no-reply@example.test", ["Email:PublicBaseUrl"] = "https://app.example.test",
            ["Invitations:Enabled"] = "false"
        };

        await using var stagingFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Staging");
            foreach (var kv in settings) b.UseSetting(kv.Key, kv.Value);
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IMalwareScanner>();
                services.AddSingleton<IMalwareScanner, SkippedScanner>();
            });
        });

        using var stagingClient = stagingFactory.CreateClient();
        using var loginRes = await stagingClient.PostAsJsonAsync("/api/auth/login", new { email = job.Admin.Email, password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        var stagingToken = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync()).RootElement.GetProperty("tokens").GetProperty("accessToken").GetString()!;

        using var dlReq = new HttpRequestMessage(HttpMethod.Get, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/applications/{appId}/resume");
        dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stagingToken);
        dlReq.Headers.Add("X-Organization-Id", job.OrgId.ToString());
        using var dlRes = await stagingClient.SendAsync(dlReq);

        await AssertProblemCodeAsync(dlRes, HttpStatusCode.Conflict, "resume_not_available");
    }

    [Fact]
    public async Task ResumeScanService_purges_expired_backoff_entries_for_resumes_that_left_the_pending_queue_M9_CR_O4()
    {
        var cand = await CreateCandidateReadyAsync("Backoff Purge Candidate");
        var resumeId = await InDbAsync(db => db.ResumeFiles.Where(r => r.CandidateProfileId == cand.ProfileId && r.IsCurrent).Select(r => r.Id).SingleAsync());
        await InDbAsync(db => db.ResumeFiles.Where(r => r.Id == resumeId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScanStatus, ScanStatus.Pending).SetProperty(r => r.ScanAttempts, 0).SetProperty(r => r.ScannedSha256, (string?)null)));

        var marker = Encoding.ASCII.GetBytes(cand.Session.Email);
        var scanner = new ControllableScanner(bytes => ContainsBytes(bytes.ToArray(), marker) ? ScanOutcome.Unavailable : ScanOutcome.Clean);
        using var scope = CreateScope();
        var service = new ResumeScanService(scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(), scanner,
            scope.ServiceProvider.GetRequiredService<IFileStorage>(), FakeClock!, scope.ServiceProvider.GetRequiredService<ILogger<ResumeScanService>>());

        await service.ScanPendingAsync(CancellationToken.None);
        Assert.Equal(1, service.RetryEntryCount);   // Unavailable -> backing off

        // The resume leaves the Pending queue by another path (e.g. another instance scanned it) while the backoff is still running.
        await InDbAsync(db => db.ResumeFiles.Where(r => r.Id == resumeId).ExecuteUpdateAsync(s => s.SetProperty(r => r.ScanStatus, ScanStatus.Clean)));

        await service.ScanPendingAsync(CancellationToken.None);
        Assert.Equal(1, service.RetryEntryCount);   // backoff not yet expired: kept

        FakeClock!.Advance(TimeSpan.FromMinutes(10));
        await service.ScanPendingAsync(CancellationToken.None);
        Assert.Equal(0, service.RetryEntryCount);   // expired and no longer pending: purged
    }

    private sealed class ControllableScanner(Func<ReadOnlyMemory<byte>, ScanOutcome> decide) : IMalwareScanner
    {
        public ScannerMode Mode => ScannerMode.ClamAv;
        public Task<ScanOutcome> ScanAsync(ReadOnlyMemory<byte> content, CancellationToken ct) => Task.FromResult(decide(content));
    }
}
