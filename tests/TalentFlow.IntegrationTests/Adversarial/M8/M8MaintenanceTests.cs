using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;
using TalentFlow.IntegrationTests.Adversarial.M5;

namespace TalentFlow.IntegrationTests.Adversarial.M8;

[Collection(AdversarialCollection.Name)]
public sealed class M8MaintenanceTests(PostgresFixture postgres) : PipelineAdversarialTestBase(postgres)
{
    [Fact]
    public async Task B4_resume_storage_is_encrypted_and_tampering_never_returns_file_bytes()
    {
        var candidate = await CreateCandidateReadyAsync();
        var resume = await InDbAsync(db => db.ResumeFiles.AsNoTracking().Where(r => r.Id == candidate.ResumeId)
            .Select(r => new { r.StorageKey }).SingleAsync());
        var clear = MakeValidPdf(candidate.Session.Email);
        var path = Path.Combine(StorageRoot, resume.StorageKey.ToString("N"));
        var envelope = await File.ReadAllBytesAsync(path);
        Assert.Equal("TFEN", Encoding.ASCII.GetString(envelope, 0, 4));
        Assert.False(ContainsSubsequence(envelope, clear));

        using (var get = AuthorizedRequest(HttpMethod.Get, $"/api/candidates/me/resumes/{candidate.ResumeId}/download", candidate.Session))
        using (var response = await Client.SendAsync(get))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(clear, await response.Content.ReadAsByteArrayAsync());
        }

        envelope[^1] ^= 0x80;
        await File.WriteAllBytesAsync(path, envelope);
        using var tamperedRequest = AuthorizedRequest(HttpMethod.Get, $"/api/candidates/me/resumes/{candidate.ResumeId}/download", candidate.Session);
        using var tamperedResponse = await Client.SendAsync(tamperedRequest);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, tamperedResponse.StatusCode);
        Assert.False(ContainsSubsequence(await tamperedResponse.Content.ReadAsByteArrayAsync(), clear));
    }

    [Fact]
    public async Task B1_deletion_removes_application_tree_resume_profile_and_revokes_account()
    {
        var candidate = await CreateCandidateReadyAsync(fullName: "Deletion Canary Candidate");
        var job = await CreateJobAsync();
        var (appId, _) = await ApplySuccessAsync(candidate.Session, job.JobId);
        var requestId = await InDbAsync(async db =>
        {
            var request = DataRequest.NewDeletion(candidate.Session.UserId, DateTimeOffset.UtcNow.AddDays(-15));
            db.DataRequests.Add(request); await db.SaveChangesAsync(); return request.Id;
        });

        using (var scope = CreateScope())
        {
            var count = await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);
            Assert.Equal(1, count);
        }

        Assert.False(await InDbAsync(db => db.Users.Where(u => u.Id == candidate.Session.UserId).Select(u => u.IsActive).SingleAsync()));
        var execution = await InDbAsync(db => db.DataRequests.Where(r => r.Id == requestId)
            .Select(r => new { r.Status, r.LastErrorCode, r.Checkpoint }).SingleAsync());
        Assert.True(execution.Status == DataRequestStatus.Completed,
            $"Deletion ended as {execution.Status} at {execution.Checkpoint} with {execution.LastErrorCode}.");
        Assert.False(await InDbAsync(db => db.CandidateProfiles.AnyAsync(p => p.UserId == candidate.Session.UserId)),
            $"Deletion stopped at {execution.Checkpoint} with {execution.LastErrorCode}.");
        Assert.False(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.CandidateProfileId == candidate.ProfileId)));
        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appId)));
        Assert.Equal(DataRequestStatus.Completed, await InDbAsync(db => db.DataRequests.Where(r => r.Id == requestId).Select(r => r.Status).SingleAsync()));
        using var unauthorizedCreate = AuthorizedRequest(HttpMethod.Post, "/api/organizations", candidate.Session);
        unauthorizedCreate.Content = System.Net.Http.Json.JsonContent.Create(new { name = "No orphan", slug = "no-orphan-" + Guid.NewGuid().ToString("N") });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await Client.SendAsync(unauthorizedCreate)).StatusCode);
    }

    [Fact]
    public async Task B2_cancel_claim_race_never_cancels_an_executing_deletion()
    {
        var candidate = await CreateCandidateReadyAsync();
        using var create = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/deletion-request", candidate.Session);
        create.Content = System.Net.Http.Json.JsonContent.Create(new { password = "correct horse battery staple" });
        Assert.Equal(System.Net.HttpStatusCode.Created, (await Client.SendAsync(create)).StatusCode);
        await InDbAsync(async db =>
        {
            await db.DataRequests.Where(r => r.UserId == candidate.Session.UserId && r.Type == DataRequestType.Deletion)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ScheduledFor, DateTimeOffset.UtcNow.AddMinutes(-1)));
        });

        using var cancel = AuthorizedRequest(HttpMethod.Delete, "/api/candidates/me/deletion-request", candidate.Session);
        var cancelTask = Client.SendAsync(cancel);
        var executeTask = Task.Run(async () =>
        {
            using var scope = CreateScope();
            return await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);
        });
        await Task.WhenAll(cancelTask, executeTask);
        var status = await InDbAsync(db => db.DataRequests.Where(r => r.UserId == candidate.Session.UserId && r.Type == DataRequestType.Deletion)
            .Select(r => r.Status).SingleAsync());
        if (status == DataRequestStatus.Cancelled)
        {
            Assert.True(await InDbAsync(db => db.Users.Where(u => u.Id == candidate.Session.UserId).Select(u => u.IsActive).SingleAsync()));
            Assert.True(await InDbAsync(db => db.CandidateProfiles.AnyAsync(p => p.UserId == candidate.Session.UserId)));
        }
        else
        {
            Assert.Contains(status, new[] { DataRequestStatus.Executing, DataRequestStatus.Completed });
            Assert.False(await InDbAsync(db => db.Users.Where(u => u.Id == candidate.Session.UserId).Select(u => u.IsActive).SingleAsync()));
        }
        using var cancelResponse = await cancelTask;
        Assert.Contains(cancelResponse.StatusCode, new[] { System.Net.HttpStatusCode.NoContent, System.Net.HttpStatusCode.NotFound, System.Net.HttpStatusCode.Unauthorized });
    }

    [Fact]
    public async Task B3_purger_removes_unreferenced_soft_deleted_resume_but_keeps_active_noncurrent_resume()
    {
        var candidate = await CreateCandidateReadyAsync();
        Guid deletedId; Guid activeId;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var old = await db.ResumeFiles.SingleAsync(r => r.Id == candidate.ResumeId);
            old.Delete(DateTimeOffset.UtcNow);
            var profileId = candidate.ProfileId;
            var content = new byte[] { 1, 2, 3 };
            var active = new ResumeFile(profileId, "second.pdf", TalentFlow.Domain.Candidates.ResumeKind.Pdf, content.Length,
                Convert.ToHexString(SHA256.HashData(content)), DateTimeOffset.UtcNow, isCurrent: false);
            db.ResumeFiles.Add(active); await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IFileStorage>().SaveAsync(active.StorageKey, content, default);
            deletedId = old.Id; activeId = active.Id;
        }
        using (var scope = CreateScope())
        {
            var purged = await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
            Assert.True(purged >= 1);
        }
        Assert.False(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == deletedId)));
        Assert.True(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == activeId && r.DeletedAt == null && !r.IsCurrent)));
    }

    [Fact]
    public async Task B3_storage_failure_keeps_resume_row_for_a_later_purge_retry()
    {
        var candidate = await CreateCandidateReadyAsync();
        Guid resumeId; Guid storageKey;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var resume = await db.ResumeFiles.SingleAsync(r => r.Id == candidate.ResumeId);
            resume.Delete(DateTimeOffset.UtcNow); resumeId = resume.Id; storageKey = resume.StorageKey;
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IFileStorage>().DeleteAsync(storageKey, default);
        }
        Directory.CreateDirectory(Path.Combine(StorageRoot, storageKey.ToString("N")));
        using (var scope = CreateScope()) await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
        Assert.Equal(ResumePurgeStatus.PurgePending, await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters()
            .Where(r => r.Id == resumeId).Select(r => r.PurgeStatus).SingleAsync()));

        Directory.Delete(Path.Combine(StorageRoot, storageKey.ToString("N")));
        await InDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"ResumeFiles\" SET \"PurgeLeaseUntil\"={DateTimeOffset.UtcNow.AddMinutes(-1)} WHERE \"Id\"={resumeId}"));
        using (var scope = CreateScope()) await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
        Assert.False(await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().AnyAsync(r => r.Id == resumeId)));
    }

    [Fact]
    public async Task B5_last_admin_deletion_closes_org_and_sets_retention_once()
    {
        var job = await CreateJobAsync();
        var candidate = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplySuccessAsync(candidate.Session, job.JobId);
        var requestId = await InDbAsync(async db =>
        {
            var r = DataRequest.NewDeletion(job.Admin.UserId, DateTimeOffset.UtcNow.AddDays(-15));
            db.DataRequests.Add(r); await db.SaveChangesAsync(); return r.Id;
        });
        using (var scope = CreateScope()) await scope.ServiceProvider.GetRequiredService<DeletionExecutor>().RunOnceAsync(default);
        var values = await InDbAsync(async db => new
        {
            Active = await db.Organizations.Where(o => o.Id == job.OrgId).Select(o => o.IsActive).SingleAsync(),
            Status = await db.Jobs.IgnoreQueryFilters().Where(j => j.Id == job.JobId).Select(j => j.Status).SingleAsync(),
            RetainUntil = await db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync(),
            Request = await db.DataRequests.Where(r => r.Id == requestId).Select(r => r.Status).SingleAsync()
        });
        Assert.False(values.Active);
        Assert.Equal(TalentFlow.Domain.Jobs.JobStatus.Closed, values.Status);
        Assert.True(values.Request == DataRequestStatus.Completed,
            $"Deletion ended as {values.Request}.");
        Assert.NotNull(values.RetainUntil);
        Assert.InRange(values.RetainUntil!.Value, DateTimeOffset.UtcNow.AddMonths(12).AddMinutes(-2), DateTimeOffset.UtcNow.AddMonths(12).AddMinutes(2));
    }

    [Fact]
    public async Task B5_archiving_closed_job_does_not_extend_existing_retention()
    {
        var job = await CreateJobAsync();
        var candidate = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplySuccessAsync(candidate.Session, job.JobId);
        var tag = await TransitionJobAsync(job, "close");
        var before = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync());
        await TransitionJobAsync(job, "archive", tag);
        var after = await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId).Select(a => a.RetainUntil).SingleAsync());
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task B5_expired_application_tree_is_purged_under_retention_locks()
    {
        var job = await CreateJobAsync();
        var candidate = await CreateCandidateReadyAsync();
        var (appId, _) = await ApplySuccessAsync(candidate.Session, job.JobId);
        await InDbAsync(db => db.Applications.IgnoreQueryFilters().Where(a => a.Id == appId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, (DateTimeOffset?)DateTimeOffset.UtcNow.AddSeconds(-1))));

        using (var scope = CreateScope())
        {
            var count = await scope.ServiceProvider.GetRequiredService<RetentionPurger>().RunOnceAsync(default);
            Assert.True(count >= 1);
        }

        Assert.False(await InDbAsync(db => db.Applications.IgnoreQueryFilters().AnyAsync(a => a.Id == appId)));
        Assert.True(await InDbAsync(db => db.AuditEvents.AnyAsync(a => a.Action == "retention.application.purged"
            && a.TargetType == "Application" && a.TargetId == appId.ToString())));
    }

    [Fact]
    public async Task B5_ancillary_purge_unlinks_expired_refresh_chain_before_delete()
    {
        var user = await CreateSessionAsync();
        var now = DateTimeOffset.UtcNow;
        await InDbAsync(async db =>
        {
            var familyId = Guid.NewGuid();
            var tokens = Enumerable.Range(0, 5).Select(_ => new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = user.UserId, TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                SecurityStampSnapshot = "test", FamilyId = familyId, CreatedAt = now.AddDays(-60), ExpiresAt = now.AddDays(-31)
            }).ToArray();
            for (var i = 0; i < tokens.Length - 1; i++) tokens[i].ReplacedById = tokens[i + 1].Id;
            db.RefreshTokens.AddRange(tokens); await db.SaveChangesAsync();
        });
        using (var scope = CreateScope()) await scope.ServiceProvider.GetRequiredService<AncillaryRetentionService>().RunOnceAsync(default);
        Assert.Equal(1, await InDbAsync(db => db.RefreshTokens.CountAsync(t => t.UserId == user.UserId)));
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
        return false;
    }
}
