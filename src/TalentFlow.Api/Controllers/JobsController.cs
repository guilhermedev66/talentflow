using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Job management inside an organization. Authorization is declarative (OrganizationRouteMember / OrganizationRouteAdmin,
/// denied => uniform 404). There is deliberately no DELETE: the end of life of a job is Archived. Every mutation requires
/// If-Match (428/412), runs in a transaction that locks the job row and re-checks the actor inside the lock.
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/organizations/{orgId:guid}/jobs")]
public sealed class JobsController(ApplicationDbContext db, TimeProvider time, IConfiguration configuration) : ControllerBase
{
    public sealed record JobRequest(string? Title, string? Description, string? Location, string? WorkMode, string? EmploymentType,
        string? Seniority, decimal? SalaryMin, decimal? SalaryMax, string? Currency, bool ShowSalary, DateTimeOffset? ClosesAt);
    public sealed record TransitionRequest(string? Reason);
    public sealed record RequirementRequest(string? Kind, string? Text, bool IsRequired, int? MinYears);
    public sealed record RequirementResponse(Guid Id, string Kind, string Text, bool IsRequired, int? MinYears);
    public sealed record JobResponse(Guid Id, string Title, string Description, string Location, string WorkMode, string EmploymentType,
        string Seniority, decimal? SalaryMin, decimal? SalaryMax, string? Currency, bool ShowSalary, string Status, DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt, DateTimeOffset? PublishedAt, DateTimeOffset? ClosedAt, DateTimeOffset? ClosesAt);
    public sealed record JobDetailResponse(JobResponse Job, IReadOnlyList<RequirementResponse> Requirements);
    public sealed record HistoryResponse(Guid Id, string From, string To, Guid ByUserId, DateTimeOffset At, string? Reason);
    public sealed record PagedResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    private const int MaxPageSize = 50;

    // ---------- reads ----------

    [HttpGet]
    public async Task<IActionResult> List(Guid orgId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? status = null, CancellationToken ct = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > MaxPageSize || (long)page * pageSize > 100_000)
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["page"] = ["Invalid paging."] }));
        JobStatus? filter;
        try { filter = JobApiSupport.ParseOptionalEnum<JobStatus>(status, "status"); }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }

        var query = db.Jobs.AsNoTracking().Where(j => j.OrganizationId == orgId);
        if (filter is { } s) query = query.Where(j => j.Status == s);
        var total = await query.CountAsync(ct);
        var jobs = await query.OrderByDescending(j => j.CreatedAt).ThenBy(j => j.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Ok(new PagedResponse<JobResponse>(jobs.Select(ToResponse).ToList(), page, pageSize, total));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid orgId, Guid id, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.OrganizationId == orgId, ct);
        if (job is null) return Missing();
        var requirements = await RequirementsOf(id, ct);
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return Ok(new JobDetailResponse(ToResponse(job), requirements));
    }

    [HttpGet("{id:guid}/history")]
    public async Task<IActionResult> History(Guid orgId, Guid id, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > MaxPageSize || (long)page * pageSize > 100_000)
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { ["page"] = ["Invalid paging."] }));
        if (!await db.Jobs.AnyAsync(j => j.Id == id && j.OrganizationId == orgId, ct)) return Missing();
        var query = db.JobStatusHistories.AsNoTracking().Where(h => h.JobId == id && h.OrganizationId == orgId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(h => h.At).ThenBy(h => h.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Ok(new PagedResponse<HistoryResponse>(rows.Select(h => new HistoryResponse(h.Id, h.From.ToString(), h.To.ToString(), h.ByUserId, h.At, h.Reason)).ToList(),
            page, pageSize, total));
    }

    [HttpGet("{id:guid}/requirements")]
    public async Task<IActionResult> Requirements(Guid orgId, Guid id, CancellationToken ct)
    {
        if (!await db.Jobs.AnyAsync(j => j.Id == id && j.OrganizationId == orgId, ct)) return Missing();
        return Ok(await RequirementsOf(id, ct));
    }

    // ---------- create / update ----------

    [HttpPost, EnableRateLimiting("job-write")]
    public async Task<IActionResult> Create(Guid orgId, JobRequest request, CancellationToken ct)
    {
        var userId = UserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialize the per-organization cap: lock the organization row, then re-check the actor inside the lock.
        var organization = await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {orgId} AND \"IsActive\" = TRUE FOR UPDATE").SingleOrDefaultAsync(ct);
        if (organization is null || !await ActorAllowedAsync(orgId, userId, adminOnly: false, ct)) return Missing();
        var open = await db.Jobs.CountAsync(j => j.OrganizationId == orgId && j.Status != JobStatus.Archived, ct);
        if (open >= JobRules.MaxActiveJobsPerOrganization)
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Organization job limit reached.");

        var now = time.GetUtcNow();
        Job job;
        try
        {
            job = new Job(orgId, userId, now);
            ApplyStructure(job, request, now);
            job.UpdateContent(request.Description, request.ClosesAt, now);
        }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        catch (JobStateException) { return Conflict409(); }

        db.Jobs.Add(job);
        db.JobStages.AddRange(StageTemplate.Create(job));   // default 7-stage pipeline, same transaction
        Audit("job.created", orgId, userId, job.Id);
        if (await SaveAsync(tx, ct) is { } failure) return failure;
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return Created($"/api/organizations/{orgId}/jobs/{job.Id}", ToResponse(job));
    }

    [HttpPut("{id:guid}"), EnableRateLimiting("job-write")]
    public async Task<IActionResult> Update(Guid orgId, Guid id, JobRequest request, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        var userId = UserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(orgId, id, ct);
        if (job is null || !await ActorAllowedAsync(orgId, userId, adminOnly: false, ct)) return Missing();
        if (job.RowVersion != expected) return PreconditionFailed();

        var now = time.GetUtcNow();
        try
        {
            if (job.Status == JobStatus.Published)
            {
                // Published jobs only accept description and closing date; structural fields must be unchanged.
                if (StructureDiffers(job, request)) return Conflict409();
            }
            else ApplyStructure(job, request, now);
            job.UpdateContent(request.Description, request.ClosesAt, now);
        }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        catch (JobStateException) { return Conflict409(); }

        Audit("job.updated", orgId, userId, job.Id);
        if (await SaveAsync(tx, ct) is { } failure) return failure;
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return Ok(ToResponse(job));
    }

    // ---------- lifecycle ----------

    [HttpPost("{id:guid}/publish"), EnableRateLimiting("job-write")]
    public Task<IActionResult> Publish(Guid orgId, Guid id, [FromBody] TransitionRequest? request, CancellationToken ct) =>
        TransitionAsync(orgId, id, JobStatus.Published, "job.published", request?.Reason, adminOnly: false, ct);

    [HttpPost("{id:guid}/resume"), EnableRateLimiting("job-write")]
    public Task<IActionResult> Resume(Guid orgId, Guid id, [FromBody] TransitionRequest? request, CancellationToken ct) =>
        TransitionAsync(orgId, id, JobStatus.Published, "job.resumed", request?.Reason, adminOnly: false, ct, requireFrom: JobStatus.Paused);

    [HttpPost("{id:guid}/pause"), EnableRateLimiting("job-write")]
    public Task<IActionResult> Pause(Guid orgId, Guid id, [FromBody] TransitionRequest? request, CancellationToken ct) =>
        TransitionAsync(orgId, id, JobStatus.Paused, "job.paused", request?.Reason, adminOnly: false, ct);

    [HttpPost("{id:guid}/close"), EnableRateLimiting("job-write")]
    public Task<IActionResult> Close(Guid orgId, Guid id, [FromBody] TransitionRequest? request, CancellationToken ct) =>
        TransitionAsync(orgId, id, JobStatus.Closed, "job.closed", request?.Reason, adminOnly: false, ct);

    [HttpPost("{id:guid}/archive"), EnableRateLimiting("job-write")]
    [Authorize(Policy = "OrganizationRouteAdmin")]
    public Task<IActionResult> Archive(Guid orgId, Guid id, [FromBody] TransitionRequest? request, CancellationToken ct) =>
        TransitionAsync(orgId, id, JobStatus.Archived, "job.archived", request?.Reason, adminOnly: true, ct);

    private async Task<IActionResult> TransitionAsync(Guid orgId, Guid id, JobStatus to, string action, string? reason, bool adminOnly,
        CancellationToken ct, JobStatus? requireFrom = null)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        var userId = UserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(orgId, id, ct);
        if (job is null || !await ActorAllowedAsync(orgId, userId, adminOnly, ct)) return Missing();
        if (job.RowVersion != expected) return PreconditionFailed();
        if (requireFrom is { } from && job.Status != from) return Conflict409();

        var now = time.GetUtcNow();
        var requirementCount = await db.JobRequirements.CountAsync(r => r.JobId == id && r.OrganizationId == orgId, ct);
        try { db.JobStatusHistories.Add(job.TransitionTo(to, userId, now, requirementCount, reason)); }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        catch (JobStateException) { return Conflict409(); }

        Audit(action, orgId, userId, job.Id);
        if (to is JobStatus.Closed or JobStatus.Archived)
        {
            // Retention of the applications (and the resumes they reference) now runs from the end of the job. Same transaction.
            var retainUntil = now.AddMonths(TalentFlow.Infrastructure.Services.ApplicationService.RetentionMonths(configuration));
            await db.Applications.Where(a => a.JobId == job.Id && a.RetainUntil == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RetainUntil, retainUntil), ct);
        }
        if (await SaveAsync(tx, ct) is { } failure) return failure;
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return Ok(ToResponse(job));
    }

    // ---------- requirements ----------

    [HttpPost("{id:guid}/requirements"), EnableRateLimiting("job-write")]
    public async Task<IActionResult> AddRequirement(Guid orgId, Guid id, RequirementRequest request, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        var userId = UserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(orgId, id, ct);
        if (job is null || !await ActorAllowedAsync(orgId, userId, adminOnly: false, ct)) return Missing();
        if (job.RowVersion != expected) return PreconditionFailed();

        JobRequirement requirement;
        try
        {
            job.EnsureRequirementsEditable();
            if (await db.JobRequirements.CountAsync(r => r.JobId == id && r.OrganizationId == orgId, ct) >= JobRules.MaxRequirementsPerJob)
                return Problem(statusCode: StatusCodes.Status409Conflict, title: "Requirement limit reached.");
            requirement = new JobRequirement(job, JobApiSupport.ParseEnum<RequirementKind>(request.Kind, "kind"), request.Text, request.IsRequired, request.MinYears);
        }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        catch (JobStateException) { return Conflict409(); }

        db.JobRequirements.Add(requirement);
        job.Touch(time.GetUtcNow());
        Audit("job.requirement.created", orgId, userId, job.Id);
        if (await SaveAsync(tx, ct) is { } failure) return failure;
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return Created($"/api/organizations/{orgId}/jobs/{id}/requirements/{requirement.Id}", ToResponse(requirement));
    }

    [HttpPut("{id:guid}/requirements/{reqId:guid}"), EnableRateLimiting("job-write")]
    public async Task<IActionResult> UpdateRequirement(Guid orgId, Guid id, Guid reqId, RequirementRequest request, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        var userId = UserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(orgId, id, ct);
        if (job is null || !await ActorAllowedAsync(orgId, userId, adminOnly: false, ct)) return Missing();
        if (job.RowVersion != expected) return PreconditionFailed();
        var requirement = await db.JobRequirements.SingleOrDefaultAsync(r => r.Id == reqId && r.JobId == id && r.OrganizationId == orgId, ct);
        if (requirement is null) return Missing();

        try
        {
            job.EnsureRequirementsEditable();
            requirement.Update(JobApiSupport.ParseEnum<RequirementKind>(request.Kind, "kind"), request.Text, request.IsRequired, request.MinYears);
        }
        catch (JobValidationException e) { return ValidationProblem(JobApiSupport.Problem(e)); }
        catch (JobStateException) { return Conflict409(); }

        job.Touch(time.GetUtcNow());
        Audit("job.requirement.updated", orgId, userId, job.Id);
        if (await SaveAsync(tx, ct) is { } failure) return failure;
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return Ok(ToResponse(requirement));
    }

    [HttpDelete("{id:guid}/requirements/{reqId:guid}"), EnableRateLimiting("job-write")]
    public async Task<IActionResult> DeleteRequirement(Guid orgId, Guid id, Guid reqId, CancellationToken ct)
    {
        if (RequireIfMatch(out var expected) is { } precondition) return precondition;
        var userId = UserId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(orgId, id, ct);
        if (job is null || !await ActorAllowedAsync(orgId, userId, adminOnly: false, ct)) return Missing();
        if (job.RowVersion != expected) return PreconditionFailed();
        var requirement = await db.JobRequirements.SingleOrDefaultAsync(r => r.Id == reqId && r.JobId == id && r.OrganizationId == orgId, ct);
        if (requirement is null) return Missing();

        try { job.EnsureRequirementsEditable(); }
        catch (JobStateException) { return Conflict409(); }

        db.JobRequirements.Remove(requirement);
        job.Touch(time.GetUtcNow());
        Audit("job.requirement.deleted", orgId, userId, job.Id);
        if (await SaveAsync(tx, ct) is { } failure) return failure;
        Response.Headers.ETag = JobApiSupport.ETag(job.RowVersion);
        return NoContent();
    }

    // ---------- helpers ----------

    private Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private Task<Job?> LockJobAsync(Guid orgId, Guid id, CancellationToken ct) =>
        db.Jobs.FromSqlInterpolated($"SELECT *, xmin FROM \"Jobs\" WHERE \"Id\" = {id} AND \"OrganizationId\" = {orgId} FOR UPDATE").SingleOrDefaultAsync(ct);

    /// <summary>Re-check, inside the lock, that the organization is still active and the actor still has an active (admin) membership.</summary>
    private async Task<bool> ActorAllowedAsync(Guid orgId, Guid userId, bool adminOnly, CancellationToken ct)
    {
        if (!await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)) return false;
        return adminOnly
            ? await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == userId && m.RemovedAt == null && m.Role == OrganizationRole.OrganizationAdmin, ct)
            : await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == userId && m.RemovedAt == null, ct);
    }

    private IActionResult? RequireIfMatch(out uint expected)
    {
        expected = 0;
        if (!Request.Headers.TryGetValue("If-Match", out var header) || string.IsNullOrWhiteSpace(header.ToString()))
            return Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match header is required.");
        return JobApiSupport.TryParseIfMatch(header.ToString(), out expected) ? null : PreconditionFailed();
    }

    private IActionResult PreconditionFailed() => Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The job was modified by another request.");
    private IActionResult Conflict409() => Problem(statusCode: StatusCodes.Status409Conflict, title: "The operation is not allowed for the current job state.");
    private IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found", type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    private void Audit(string action, Guid orgId, Guid userId, Guid jobId) =>
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), userId, orgId, action, "Job", jobId.ToString(), HttpContext.Connection.RemoteIpAddress?.ToString()));

    /// <summary>Saves and commits; maps concurrency to 412 and any other persistence failure to a generic 409 (no internals).</summary>
    private async Task<IActionResult?> SaveAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return null; }
        catch (DbUpdateConcurrencyException) { await tx.RollbackAsync(ct); return PreconditionFailed(); }
        catch (DbUpdateException) { await tx.RollbackAsync(ct); return Problem(statusCode: StatusCodes.Status409Conflict, title: "The request conflicts with the current state."); }
    }

    private static void ApplyStructure(Job job, JobRequest r, DateTimeOffset now) => job.UpdateStructure(r.Title, r.Location,
        JobApiSupport.ParseEnum<WorkMode>(r.WorkMode, "workMode"), JobApiSupport.ParseEnum<EmploymentType>(r.EmploymentType, "employmentType"),
        JobApiSupport.ParseEnum<SeniorityLevel>(r.Seniority, "seniority"), r.SalaryMin, r.SalaryMax, r.Currency, r.ShowSalary, now);

    private static bool StructureDiffers(Job job, JobRequest r)
    {
        var currency = string.IsNullOrWhiteSpace(r.Currency) ? null : r.Currency.Trim().ToUpperInvariant();
        return !string.Equals(job.Title, r.Title?.Trim(), StringComparison.Ordinal)
            || !string.Equals(job.Location, r.Location?.Trim(), StringComparison.Ordinal)
            || job.WorkMode != JobApiSupport.ParseEnum<WorkMode>(r.WorkMode, "workMode")
            || job.EmploymentType != JobApiSupport.ParseEnum<EmploymentType>(r.EmploymentType, "employmentType")
            || job.Seniority != JobApiSupport.ParseEnum<SeniorityLevel>(r.Seniority, "seniority")
            || job.SalaryMin != r.SalaryMin || job.SalaryMax != r.SalaryMax
            || !string.Equals(job.Currency, job.SalaryMin is null && job.SalaryMax is null ? null : currency, StringComparison.Ordinal)
            || job.ShowSalary != r.ShowSalary;
    }

    private async Task<IReadOnlyList<RequirementResponse>> RequirementsOf(Guid jobId, CancellationToken ct) =>
        (await db.JobRequirements.AsNoTracking().Where(r => r.JobId == jobId).OrderBy(r => r.Kind).ThenBy(r => r.Text).ToListAsync(ct))
            .Select(ToResponse).ToList();

    private static RequirementResponse ToResponse(JobRequirement r) => new(r.Id, r.Kind.ToString(), r.Text, r.IsRequired, r.MinYears);

    private static JobResponse ToResponse(Job j) => new(j.Id, j.Title, j.Description, j.Location, j.WorkMode.ToString(), j.EmploymentType.ToString(),
        j.Seniority.ToString(), j.SalaryMin, j.SalaryMax, j.Currency, j.ShowSalary, j.Status.ToString(), j.CreatedAt, j.UpdatedAt, j.PublishedAt,
        j.ClosedAt, j.ClosesAt);
}
