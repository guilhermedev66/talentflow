using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Read-only recruiter access to the applications of ONE job of the caller's organization. Authorization is declarative
/// (OrganizationRouteMember, denied => uniform 404). The hierarchy org -> job -> application is always resolved with the normal
/// tenant filter and the composite predicate (application.Id, application.JobId). The candidate's global user id, e-mail and
/// phone are never returned without consent; what is shown is decided at read time, the stored snapshot is never rewritten.
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/applications")]
public sealed class RecruiterApplicationsController(ApplicationDbContext db, TimeProvider time, IFileStorage storage, IMalwareScanner scanner,
    IHostEnvironment environment, CandidateApplicationQueries queries) : ControllerBase
{
    private const int MaxPageSize = 50, MaxDepth = 1000;

    public sealed record ApplicationListItem(Guid Id, string Status, DateTimeOffset AppliedAt, DateTimeOffset? WithdrawnAt, string? FullName,
        string? Headline, bool ShareProfileDetails, Guid StageId, string? StageName, int? StageOrder);
    public sealed record StageInfo(Guid Id, string Name, int Order, string Kind);
    public sealed record ActorInfo(string DisplayName);
    public sealed record MovementInfo(DateTimeOffset At, string? FromStageName, string? ToStageName, string FromStatus, string ToStatus,
        string? ReasonCode, string? Note, ActorInfo? Actor);
    public sealed record ApplicationListResponse(IReadOnlyList<ApplicationListItem> Items, int Page, int PageSize, bool HasMore);
    public sealed record ResumeInfo(string ContentType, long SizeBytes, string Sha256, bool Downloadable);
    public sealed record ConsentInfo(bool ShareContactInfo, bool ShareProfileDetails, DateTimeOffset ConsentAt);
    public sealed record EventInfo(string Type, DateTimeOffset At);
    public sealed record ApplicationDetailResponse(Guid Id, string Status, DateTimeOffset AppliedAt, DateTimeOffset? WithdrawnAt, string JobTitle,
        string? CoverLetter, JsonElement Core, JsonElement? Details, JsonElement? Contact, ResumeInfo Resume, IReadOnlyList<EventInfo> Events, ConsentInfo Consent,
        StageInfo? CurrentStage, DateTimeOffset StageEnteredAt, int ReopenCount, IReadOnlyList<MovementInfo> Movements);

    [HttpGet, EnableRateLimiting("application-read-recruiter")]
    public async Task<IActionResult> List(Guid jobId, [FromQuery] string? status, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? sort = null, [FromQuery] string? minScore = null)
    {
        if (!await JobExistsAsync(jobId, ct)) return Missing();
        // The order is fixed (application date). Anything about scores or assessments (or any other sort key) is refused.
        if (sort is not null && !string.Equals(sort, "appliedAt", StringComparison.OrdinalIgnoreCase)) return Invalid("sort", "sort is invalid.");
        if (minScore is not null) return Invalid("minScore", "minScore is not supported.");
        if (page < 1) return Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > MaxPageSize) return Invalid("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");
        if ((long)page * pageSize > MaxDepth) return Invalid("page", "Requested page is too deep.");
        ApplicationStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!JobApiSupport.TryParseNamedEnum<ApplicationStatus>(status, out var parsed))
                return Invalid("status", "status is invalid.");
            statusFilter = parsed;
        }
        if (from is not null && to is not null && from > to) return Invalid("from", "from cannot be after to.");

        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var actor = UserId();
        var query = db.Applications.AsNoTracking().Where(a => a.JobId == jobId && a.CandidateUserId != actor);   // never the caller's own application
        if (statusFilter is { } s) query = query.Where(a => a.Status == s);
        if (from is { } f) query = query.Where(a => a.AppliedAt >= f);
        if (to is { } t) query = query.Where(a => a.AppliedAt <= t);
        var rows = await query.OrderByDescending(a => a.AppliedAt).ThenBy(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize + 1)
            .Select(a => new { a.Id, a.Status, a.AppliedAt, a.WithdrawnAt, a.CoreSnapshot, a.ShareProfileDetails, a.CurrentStageId }).ToListAsync(ct);
        var stages = await StagesOfJobAsync(jobId, ct);   // one query for the (at most 12) stages, no per-row lookups

        var items = rows.Take(pageSize).Select(a =>
        {
            var (fullName, headline) = CoreSummary(a.CoreSnapshot);
            stages.TryGetValue(a.CurrentStageId, out var stage);
            return new ApplicationListItem(a.Id, a.Status.ToString(), a.AppliedAt, a.WithdrawnAt, fullName, headline, a.ShareProfileDetails,
                a.CurrentStageId, stage?.Name, stage?.Order);
        }).ToList();
        return Ok(new ApplicationListResponse(items, page, pageSize, rows.Count > pageSize));
    }

    [HttpGet("{id:guid}"), EnableRateLimiting("application-read-recruiter")]
    public async Task<IActionResult> Get(Guid orgId, Guid jobId, Guid id, CancellationToken ct)
    {
        if (!await JobExistsAsync(jobId, ct)) return Missing();
        var found = await queries.GetRecruiterResumeAsync(jobId, id, ct);
        if (found is null || found.Application.IsOwnedBy(UserId())) return Missing();   // own application: uniform 404
        var app = found.Application;

        // Only the visibility flag of the profile is read, never its content (the snapshot is the single source of truth).
        var visibility = await db.CandidateProfiles.AsNoTracking().Where(p => p.UserId == app.CandidateUserId)
            .Select(p => (ProfileVisibility?)p.Visibility).FirstOrDefaultAsync(ct) ?? ProfileVisibility.Private;
        var reveal = app.RevealTo(visibility);   // single decision point for Details and contact
        var events = await db.ApplicationEvents.AsNoTracking().Where(e => e.ApplicationId == app.Id).OrderBy(e => e.At)
            .Select(e => new EventInfo(e.Type.ToString(), e.At)).ToListAsync(ct);
        var downloadable = found.Resume.IsDownloadableByRecruiter(AllowSkipped) && app.IsRetained(time.GetUtcNow());
        var stages = await StagesOfJobAsync(jobId, ct);
        stages.TryGetValue(app.CurrentStageId, out var currentStage);
        var movementRows = await db.ApplicationMovements.AsNoTracking().Where(m => m.ApplicationId == app.Id).OrderBy(m => m.At).ThenBy(m => m.Id).ToListAsync(ct);
        // The actor's display name is shown only for ACTIVE members of the SAME organization; user ids are never returned.
        var actorIds = movementRows.Select(m => m.ByUserId).Distinct().ToList();
        var actorNames = await (from m in db.Memberships.AsNoTracking()
                                join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                                where m.OrganizationId == orgId && m.RemovedAt == null && actorIds.Contains(m.UserId)
                                select new { u.Id, u.DisplayName }).Distinct().ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct);
        string? StageName(Guid? stageId) => stageId is { } sid && stages.TryGetValue(sid, out var st) ? st.Name : null;
        var movements = movementRows.Select(m => new MovementInfo(m.At, StageName(m.FromStageId), StageName(m.ToStageId), m.FromStatus.ToString(),
            m.ToStatus.ToString(), m.ReasonCode?.ToString(), m.Note, actorNames.TryGetValue(m.ByUserId, out var name) ? new ActorInfo(name) : null)).ToList();

        Response.Headers.ETag = JobApiSupport.ETag(app.RowVersion);   // the If-Match value for move/reject/hire/reopen
        return Ok(new ApplicationDetailResponse(app.Id, app.Status.ToString(), app.AppliedAt, app.WithdrawnAt, app.JobTitleSnapshot, app.CoverLetter,
            Parse(app.CoreSnapshot),
            reveal.Details ? Parse(app.DetailsSnapshot!) : null,
            reveal.Contact ? Parse(app.ContactSnapshot!) : null,
            new ResumeInfo(app.ResumeContentType, app.ResumeSizeBytes, app.ResumeSha256, downloadable), events,
            new ConsentInfo(app.ShareContactInfo, app.ShareProfileDetails, app.ConsentAt),
            currentStage is null ? null : new StageInfo(currentStage.Id, currentStage.Name, currentStage.Order, currentStage.Kind.ToString()),
            app.StageEnteredAt, app.ReopenCount, movements));
    }

    [HttpGet("{id:guid}/resume"), EnableRateLimiting("application-resume-download")]
    public async Task<IActionResult> DownloadResume(Guid orgId, Guid jobId, Guid id, CancellationToken ct)
    {
        if (!await JobExistsAsync(jobId, ct)) return Missing();
        var found = await queries.GetRecruiterResumeAsync(jobId, id, ct);
        if (found is null || found.Application.IsOwnedBy(UserId())) return Missing();   // own application: uniform 404
        var (app, resume) = (found.Application, found.Resume);

        // Retention, malware status (Clean only; Skipped only outside Production by explicit configuration): no detail about why.
        if (!app.IsRetained(time.GetUtcNow()) || !resume.IsDownloadableByRecruiter(AllowSkipped)) return NotAvailable();

        // A scanned hash is mandatory: Clean/Skipped without it is an inconsistent record and is refused.
        if (string.IsNullOrEmpty(resume.ScannedSha256)) return NotAvailable();
        var expectedLength = resume.SizeBytes;
        if (expectedLength is <= 0 or > ResumeFile.MaxSizeBytes) return NotAvailable();

        // Bounded streaming read into ONE buffer sized from the registered size (+1 to detect growth), hashing as we go.
        var bytes = new byte[expectedLength];
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = await storage.OpenReadAsync(resume.StorageKey, ct);
            if (stream is null) return Missing();
            var total = 0;
            while (total < bytes.Length)
            {
                var n = await stream.ReadAsync(bytes.AsMemory(total), ct);
                if (n == 0) break;
                hasher.AppendData(bytes, total, n);
                total += n;
            }
            if (total != expectedLength) return NotAvailable();                       // shorter than registered
            if (await stream.ReadAsync(new byte[1], ct) != 0) return NotAvailable();  // longer than registered: refuse, never read on
            var actual = Convert.ToHexString(hasher.GetHashAndReset());
            // The bytes served must be the bytes that were snapshotted AND scanned (TOCTOU mitigation).
            if (!string.Equals(actual, app.ResumeSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actual, resume.ScannedSha256, StringComparison.OrdinalIgnoreCase))
                return NotAvailable();
        }
        catch (StorageException)
        {
            db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), UserId(), null, "storage.key_or_format_error", "ResumeFile", resume.Id.ToString(), null));
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Problem(statusCode: StatusCodes.Status500InternalServerError, title: "The request could not be completed."); }
            return NotAvailable();
        }

        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), UserId(), orgId, "application.resume.downloaded", "Application", app.Id.ToString(),
            HttpContext.Connection.RemoteIpAddress?.ToString()));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Problem(statusCode: StatusCodes.Status500InternalServerError, title: "The request could not be completed."); }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        Response.Headers["X-Download-Options"] = "noopen";
        Response.Headers.CacheControl = "no-store";
        var disposition = new ContentDispositionHeaderValue("attachment") { FileName = resume.DownloadFileName };
        Response.Headers.ContentDisposition = disposition.ToString();
        return File(bytes, resume.ContentType);
    }

    private async Task<Dictionary<Guid, JobStage>> StagesOfJobAsync(Guid jobId, CancellationToken ct) =>
        await db.JobStages.AsNoTracking().Where(s => s.JobId == jobId).ToDictionaryAsync(s => s.Id, ct);

    private bool AllowSkipped => (environment.IsDevelopment() || environment.IsEnvironment("Testing")) && scanner.Mode == ScannerMode.Skipped;

    private Task<bool> JobExistsAsync(Guid jobId, CancellationToken ct) => db.Jobs.AsNoTracking().AnyAsync(j => j.Id == jobId, ct);

    private Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found",
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    private IActionResult NotAvailable() => Problem(statusCode: StatusCodes.Status409Conflict, title: "Resume is not available.",
        extensions: new Dictionary<string, object?> { ["code"] = "resume_not_available" });

    private IActionResult Invalid(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static (string? FullName, string? Headline) CoreSummary(string coreJson)
    {
        using var document = JsonDocument.Parse(coreJson);
        string? Text(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        return (Text("fullName"), Text("headline"));
    }
}
