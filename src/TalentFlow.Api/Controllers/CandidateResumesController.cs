using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

[Route("api/candidates/me/resumes")]
public sealed class CandidateResumesController(ApplicationDbContext db, TimeProvider time, IFileStorage storage, IMalwareScanner scanner,
    TalentFlow.Infrastructure.Persistence.RetentionMaintenanceQueries retentionQueries)
    : CandidateControllerBase(db, time)
{
    // 5 MB payload + 64 KB of multipart overhead.
    private const long RequestLimit = 5L * 1024 * 1024 + 64 * 1024;

    public sealed record ResumeResponse(Guid Id, string OriginalFileName, string ContentType, long SizeBytes, string Sha256,
        DateTimeOffset UploadedAt, bool IsCurrent, string ScanStatus);

    private static ResumeResponse ToDto(ResumeFile r) =>
        new(r.Id, r.OriginalFileName, r.ContentType, r.SizeBytes, r.Sha256, r.UploadedAt, r.IsCurrent, r.ScanStatus.ToString());

    [HttpPost, EnableRateLimiting("candidate-upload")]
    [RequestSizeLimit(RequestLimit), RequestFormLimits(MultipartBodyLengthLimit = RequestLimit)]
    [Consumes("multipart/form-data"), NoFormModelBinding]
    public async Task<IActionResult> Upload(CancellationToken ct)
    {
        if (Request.ContentLength is { } declared && declared > RequestLimit) return TooLarge();
        if (!Request.HasFormContentType) return BadFile();

        byte[] buffer;
        string? originalName;
        try
        {
            var form = await Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return BadFile();
            if (file.Length > ResumeFile.MaxSizeBytes) return TooLarge();
            originalName = file.FileName;
            await using var input = file.OpenReadStream();
            var limit = ResumeFile.MaxSizeBytes + 1;
            var temp = new byte[limit];
            var total = 0;
            int n;
            while (total < limit && (n = await input.ReadAsync(temp.AsMemory(total, (int)(limit - total)), ct)) > 0) total += n;
            if (total > ResumeFile.MaxSizeBytes) return TooLarge();
            buffer = temp.AsSpan(0, total).ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { return TooLarge(); }
        catch (InvalidDataException e) when (e.Message.Contains("length limit", StringComparison.OrdinalIgnoreCase)) { return TooLarge(); }
        catch (Exception) { return BadFile(); }

        var validation = ResumeContentValidator.Validate(buffer);
        if (!validation.IsValid) return BadFile();
        var sha256 = Convert.ToHexString(SHA256.HashData(buffer));

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        if (profile is null) return Missing();
        var active = await Db.ResumeFiles.CountAsync(x => x.CandidateProfileId == profile.Id, ct);
        if (active >= ResumeFile.MaxActivePerCandidate) return LimitReached("Resume");
        var hasCurrent = await Db.ResumeFiles.AnyAsync(x => x.CandidateProfileId == profile.Id && x.IsCurrent, ct);

        ResumeFile resume;
        try { resume = new ResumeFile(profile.Id, originalName, validation.Kind!.Value, buffer.Length, sha256, Time.GetUtcNow(), isCurrent: !hasCurrent); }
        catch (CandidateValidationException) { return BadFile(); }
        // Explicit "no scanner" mode (Development/Testing only): the file is marked Skipped instead of waiting for a scan.
        if (scanner.Mode == ScannerMode.Skipped) resume.MarkSkipped(Time.GetUtcNow());

        var stored = false;
        try
        {
            Db.ResumeFiles.Add(resume);
            Audit("candidate.resume.uploaded", "ResumeFile", resume.Id.ToString());
            await Db.SaveChangesAsync(ct);
            await storage.SaveAsync(resume.StorageKey, buffer, ct);
            stored = true;
            await tx.CommitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            await CleanupAsync(resume.StorageKey, stored);
            throw;
        }
        catch (DbUpdateException)
        {
            await CleanupAsync(resume.StorageKey, stored);
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Resume could not be saved.");
        }
        catch (Exception)
        {
            await CleanupAsync(resume.StorageKey, stored);
            return Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Resume could not be saved.");
        }
        return Created($"/api/candidates/me/resumes/{resume.Id}", ToDto(resume));
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var profileId = await ProfileIdAsync(ct);
        if (profileId is null) return Missing();
        var items = await Db.ResumeFiles.AsNoTracking().Where(x => x.CandidateProfileId == profileId)
            .OrderByDescending(x => x.UploadedAt).ToListAsync(ct);
        return Ok(items.Select(ToDto));
    }

    [HttpGet("{id:guid}/download"), EnableRateLimiting("candidate-download")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        var profileId = await ProfileIdAsync(ct);
        if (profileId is null) return Missing();
        var resume = await Db.ResumeFiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == profileId, ct);
        if (resume is null || resume.ScanStatus == ScanStatus.Infected) return Missing();   // infected files are quarantined
        if (resume.SizeBytes is <= 0 or > ResumeFile.MaxSizeBytes) return Missing();
        var buffer = new byte[checked((int)resume.SizeBytes)];
        try
        {
            await using var stream = await storage.OpenReadAsync(resume.StorageKey, ct);
            if (stream is null) return Missing();
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
                if (read == 0) return Missing();
                offset += read;
            }
            if (await stream.ReadAsync(new byte[1], ct) != 0
                || !string.Equals(Convert.ToHexString(SHA256.HashData(buffer)), resume.Sha256, StringComparison.OrdinalIgnoreCase)) return Missing();
        }
        catch (TalentFlow.Infrastructure.Storage.StorageException)
        {
            Db.AuditEvents.Add(new AuditEvent(Time.GetUtcNow(), UserId(), null, "storage.key_or_format_error", "ResumeFile", resume.Id.ToString(), null));
            await Db.SaveChangesAsync(ct);
            return Missing();
        }

        var disposition = new ContentDispositionHeaderValue("attachment") { FileName = resume.DownloadFileName };
        Response.Headers[HeaderNames.ContentDisposition] = disposition.ToString();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        Response.Headers["X-Download-Options"] = "noopen";
        Response.Headers.CacheControl = "no-store";
        return File(buffer, resume.ContentType);
    }

    [HttpDelete("{id:guid}"), EnableRateLimiting("candidate-write")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        if (profile is null) return Missing();
        // Exclusive row lock on the resume: an application being created holds it FOR SHARE, so the retention check below is exact.
        var resume = await Db.ResumeFiles.FromSqlInterpolated($"""
                SELECT * FROM "ResumeFiles" WHERE "Id" = {id} AND "CandidateProfileId" = {profile.Id} FOR UPDATE
                """).SingleOrDefaultAsync(ct);
        if (resume is null) return Missing();
        var key = resume.StorageKey;
        resume.Delete(Time.GetUtcNow());
        Audit("candidate.resume.deleted", "ResumeFile", resume.Id.ToString());
        // Any application row, even past RetainUntil, holds the Restrict FK until RetentionPurger deletes it.
        var referenced = await retentionQueries.HasAnyApplicationReferenceAsync(resume.Id, ct);
        var purgeNow = Time.GetUtcNow();
        if (!referenced) resume.MarkPurgePending(purgeNow + TimeSpan.FromMinutes(5));
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (!referenced)
        {
            try
            {
                await storage.DeleteAsync(key, CancellationToken.None);
                await retentionQueries.CompleteResumePurgeAsync(resume.Id, CancellationToken.None);
            }
            catch (TalentFlow.Infrastructure.Storage.StorageException) { /* RetentionPurger retries after the lease. */ }
        }
        return NoContent();
    }

    [HttpPost("{id:guid}/set-current"), EnableRateLimiting("candidate-write")]
    public async Task<IActionResult> SetCurrent(Guid id, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        if (profile is null) return Missing();
        var target = await Db.ResumeFiles.SingleOrDefaultAsync(x => x.Id == id && x.CandidateProfileId == profile.Id, ct);
        if (target is null || target.ScanStatus == ScanStatus.Infected) return Missing();
        if (!target.IsCurrent)
        {
            var others = await Db.ResumeFiles.Where(x => x.CandidateProfileId == profile.Id && x.IsCurrent && x.Id != id).ToListAsync(ct);
            foreach (var other in others) other.SetCurrent(false);
            await Db.SaveChangesAsync(ct); // unset first: partial unique index allows one current per profile
            target.SetCurrent(true);
            Audit("candidate.resume.set_current", "ResumeFile", target.Id.ToString());
            await Db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(ToDto(target));
    }

    private async Task CleanupAsync(Guid key, bool stored)
    {
        // The row is rolled back with the transaction; remove a binary that may already have been written.
        _ = stored;
        try { await storage.DeleteAsync(key, CancellationToken.None); } catch (Exception) { /* best effort, never logged with details */ }
    }

    private IActionResult TooLarge() => Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Resume file is too large.");
    private IActionResult BadFile() => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid resume file.");
}

/// <summary>
/// Stops MVC from reading the multipart form during model binding. The action reads the form itself so that an
/// over-limit body surfaces as an exception it can map to 413 (MVC would otherwise turn it into a 400 validation error).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NoFormModelBindingAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IResourceFilter
{
    public void OnResourceExecuting(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext context)
    {
        var factories = context.ValueProviderFactories;
        for (var i = factories.Count - 1; i >= 0; i--)
            if (factories[i] is Microsoft.AspNetCore.Mvc.ModelBinding.FormValueProviderFactory
                or Microsoft.AspNetCore.Mvc.ModelBinding.JQueryFormValueProviderFactory
                or Microsoft.AspNetCore.Mvc.ModelBinding.FormFileValueProviderFactory)
                factories.RemoveAt(i);
    }

    public void OnResourceExecuted(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutedContext context) { }
}
