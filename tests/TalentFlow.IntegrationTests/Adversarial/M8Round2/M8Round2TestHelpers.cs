using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Storage;
using TalentFlow.IntegrationTests.Adversarial.M7;

namespace TalentFlow.IntegrationTests.Adversarial.M8Round2;

/// <summary>Controllable wrapper around the real encrypted <see cref="LocalFileStorage"/> for fault injection and pause/race hooks.</summary>
public sealed class InterceptingFileStorage(IFileStorage inner) : IFileStorage
{
    public Func<Guid, CancellationToken, Task>? OnBeforeDelete { get; set; }
    public Func<Guid, CancellationToken, Task>? OnBeforeOpenRead { get; set; }

    public Task SaveAsync(Guid key, ReadOnlyMemory<byte> content, CancellationToken ct) => inner.SaveAsync(key, content, ct);

    public async Task<Stream?> OpenReadAsync(Guid key, CancellationToken ct)
    {
        if (OnBeforeOpenRead is not null) await OnBeforeOpenRead(key, ct);
        return await inner.OpenReadAsync(key, ct);
    }

    public async Task DeleteAsync(Guid key, CancellationToken ct)
    {
        if (OnBeforeDelete is not null) await OnBeforeDelete(key, ct);
        await inner.DeleteAsync(key, ct);
    }
}

public abstract class M8Round2TestBase(PostgresFixture postgres) : InterviewAdversarialTestBase(postgres)
{
    protected InterceptingFileStorage? StorageInterceptor { get; private set; }
    protected virtual bool WrapStorage => false;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        base.ConfigureHost(builder);
        if (WrapStorage)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IFileStorage>();
                services.AddSingleton<IFileStorage>(sp =>
                {
                    var env = sp.GetRequiredService<IHostEnvironment>();
                    var cfg = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                    var enc = StorageEncryptionOptions.Load(cfg, env);
                    var real = new LocalFileStorage(StorageRoot, enc.KeyId, enc.Key, enc.PreviousKeys);
                    StorageInterceptor = new InterceptingFileStorage(real);
                    return StorageInterceptor;
                });
            });
        }
    }

    protected async Task<Guid> SeedCandidateAndApplicationAsync(
        Guid orgId,
        Guid jobId,
        Guid entryStageId,
        DateTimeOffset appliedAt,
        string jobTitle = "Seeded Engineer",
        string orgName = "Seeded Org",
        Guid? existingUserId = null)
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ICurrentTenant>();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        tenant.OrganizationId = orgId;

        Guid userId;
        Guid profileId;
        ResumeFile resume;

        if (existingUserId is { } uid)
        {
            userId = uid;
            var profile = await db.CandidateProfiles.SingleAsync(p => p.UserId == uid);
            profileId = profile.Id;
            resume = await db.ResumeFiles.FirstAsync(r => r.CandidateProfileId == profileId && r.IsCurrent);
        }
        else
        {
            userId = Guid.NewGuid();
            var email = $"m8r2-seed-{userId:N}@example.test";
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = $"Seed Candidate {userId.ToString("N")[..6]}",
                CreatedAt = appliedAt.AddDays(-1),
                IsActive = true,
                SecurityStamp = Guid.NewGuid().ToString("N")
            };
            user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, "correct horse battery staple");
            db.Users.Add(user);

            var profile = new CandidateProfile(userId, appliedAt.AddDays(-1));
            profile.Update($"Candidate {userId.ToString("N")[..6]}", "Engineer", "Summary", "+5511999990000", "SP", "SP", "BR", ProfileVisibility.VisibleToApplied, appliedAt.AddDays(-1));
            db.CandidateProfiles.Add(profile);
            profileId = profile.Id;

            var pdf = MakeValidPdf(email);
            var sha = Convert.ToHexString(SHA256.HashData(pdf));
            resume = new ResumeFile(profileId, "seed.pdf", ResumeKind.Pdf, pdf.Length, sha, appliedAt.AddDays(-1), isCurrent: true);
            resume.MarkSkipped(appliedAt.AddDays(-1));
            db.ResumeFiles.Add(resume);
            await storage.SaveAsync(resume.StorageKey, pdf, default);
            await db.SaveChangesAsync();
        }

        var snapshot = new SnapshotParts("{\"fullName\":\"Seeded\",\"headline\":\"Eng\"}", null, null);
        var app = new JobApplication(jobId, orgId, userId, jobTitle, orgName, "Cover", snapshot, false, false, resume,
            null, null, null, entryStageId, appliedAt);
        db.Applications.Add(app);
        db.ApplicationEvents.Add(app.NewAppliedEvent());
        await db.SaveChangesAsync();
        return app.Id;
    }

    protected async Task SeedMovementAsync(
        Guid orgId,
        Guid jobId,
        Guid appId,
        Guid fromStageId,
        Guid toStageId,
        ApplicationStatus fromStatus,
        ApplicationStatus toStatus,
        Guid actorId,
        DateTimeOffset at,
        ReasonCode? reason = null)
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ICurrentTenant>();
        tenant.OrganizationId = orgId;
        var app = await db.Applications.SingleAsync(a => a.Id == appId);
        var stages = await db.JobStages.AsNoTracking().Where(s => s.JobId == jobId).ToDictionaryAsync(s => s.Id);
        var current = stages[fromStageId];
        var target = stages[toStageId];

        Transition transition;
        if (toStatus == ApplicationStatus.Hired)
        {
            transition = app.Hire(new StageRef(current.Id, current.Order, current.Kind), new StageRef(target.Id, target.Order, target.Kind), actorId, at);
        }
        else if (toStatus == ApplicationStatus.Rejected)
        {
            transition = app.Reject(reason ?? ReasonCode.RequirementsNotMet, "note", actorId, at);
        }
        else if (fromStatus == ApplicationStatus.Rejected && toStatus == ApplicationStatus.Active)
        {
            transition = app.Reopen(reason ?? ReasonCode.Reconsidered, "reopened", actorId, at);
        }
        else
        {
            transition = app.MoveTo(new StageRef(current.Id, current.Order, current.Kind), new StageRef(target.Id, target.Order, target.Kind), reason, null, actorId, at)!;
        }
        db.ApplicationMovements.Add(transition.Movement);
        db.ApplicationEvents.Add(transition.Event);
        await db.SaveChangesAsync();
    }

    protected async Task SeedInterviewRowAsync(
        Guid orgId,
        Guid jobId,
        Guid appId,
        Guid stageId,
        Guid candidateUserId,
        Guid actorId,
        DateTimeOffset createdAt,
        DateTimeOffset startsAt,
        InterviewStatus status)
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = Guid.NewGuid();
        var endsAt = startsAt.AddMinutes(45);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Interviews" ("Id","OrganizationId","JobId","ApplicationId","StageId","CandidateUserId","StartsAt","DurationMinutes","EndsAt","Mode","Location","MeetingUrl","Status","Version","CreatedByUserId","CreatedAt","UpdatedAt")
            VALUES ({id},{orgId},{jobId},{appId},{stageId},{candidateUserId},{startsAt},45,{endsAt},'Online',NULL,'https://meet.example.com/seeded',{status.ToString()},0,{actorId},{createdAt},{createdAt})
            """);
    }

    protected async Task<(Guid ResumeId, Guid StorageKey)> UploadResumeAsync(Session candidate, string marker = "cv-extra")
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/candidates/me/resumes", candidate);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(MakeValidPdf(marker));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(file, "file", $"{marker}.pdf");
        request.Content = content;
        using var res = await Client.SendAsync(request);
        Assert.True(res.StatusCode == HttpStatusCode.Created, $"Upload failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        var resumeId = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var storageKey = await InDbAsync(db => db.ResumeFiles.IgnoreQueryFilters().Where(r => r.Id == resumeId).Select(r => r.StorageKey).SingleAsync());
        return (resumeId, storageKey);
    }

    protected async Task<string> TransitionJobAsync(JobFixture job, string action, string? etag = null)
    {
        using var res = await SendAsync(HttpMethod.Post, $"/api/organizations/{job.OrgId}/jobs/{job.JobId}/{action}",
            job.Admin, new { reason = action }, ifMatch: etag ?? job.JobETag, orgHeader: job.OrgId);
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"Job {action} failed: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return res.Headers.ETag!.Tag;
    }

    protected static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return false;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
        return false;
    }
}
