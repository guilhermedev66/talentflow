using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Anonymous public job search and detail. Anonymous on purpose (allow-listed in docs/SECURITY.md and in the architecture test).
/// Reads go exclusively through <see cref="PublicJobQueries"/>; responses are explicit allowlist DTOs.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/jobs")]
public sealed class PublicJobsController(PublicJobQueries queries, TimeProvider time) : ControllerBase
{
    private const int MaxPageSize = 50, MaxDepth = 1000, MaxFilterLength = 100, MaxSlugLength = 80;

    public sealed record PublicSalary(decimal? Min, decimal? Max, string? Currency);
    public sealed record PublicOrganizationDto(string Name, string Slug);
    public sealed record PublicJobItem(Guid Id, string Title, string Location, string WorkMode, string EmploymentType, string Seniority,
        DateTimeOffset? PublishedAt, DateTimeOffset? ClosesAt, PublicSalary? Salary, PublicOrganizationDto Organization);
    public sealed record PublicJobPage(IReadOnlyList<PublicJobItem> Items, int Page, int PageSize, int Total);
    public const string PublicCacheKey = "talentflow.public-cacheable";

    public sealed record PublicRequirementDto(Guid Id, string Kind, string Text, bool IsRequired, int? MinYears);
    public sealed record PublicJobDetailDto(Guid Id, string Title, string Description, string Location, string WorkMode, string EmploymentType,
        string Seniority, DateTimeOffset? PublishedAt, DateTimeOffset? ClosesAt, PublicSalary? Salary, PublicOrganizationDto Organization,
        IReadOnlyList<PublicRequirementDto> Requirements);

    [HttpGet, EnableRateLimiting("job-public-search")]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] string? location, [FromQuery] string? workMode,
        [FromQuery] string? employmentType, [FromQuery] string? seniority, [FromQuery] decimal? salaryMin, [FromQuery] decimal? salaryMax,
        [FromQuery] string? organizationSlug, [FromQuery] string? sort, [FromQuery] string? dir,
        CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        try
        {
            if (page < 1) throw new JobValidationException("page", "page must be at least 1.");
            if (pageSize is < 1 or > MaxPageSize) throw new JobValidationException("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");
            if ((long)page * pageSize > MaxDepth) throw new JobValidationException("page", "Requested page is too deep.");
            Text(q, "q", MaxFilterLength);
            Text(location, "location", MaxFilterLength);
            Text(organizationSlug, "organizationSlug", MaxSlugLength);
            if (salaryMin is < 0) throw new JobValidationException("salaryMin", "salaryMin cannot be negative.");
            if (salaryMax is < 0) throw new JobValidationException("salaryMax", "salaryMax cannot be negative.");
            if (salaryMin > JobRules.MaxSalary) throw new JobValidationException("salaryMin", "salaryMin is out of range.");
            if (salaryMax > JobRules.MaxSalary) throw new JobValidationException("salaryMax", "salaryMax is out of range.");
            if (salaryMin is not null && salaryMax is not null && salaryMin > salaryMax)
                throw new JobValidationException("salaryMin", "salaryMin cannot exceed salaryMax.");
            var sortKey = string.IsNullOrWhiteSpace(sort) ? "publishedAt" : sort.Trim();
            if (sortKey is not ("publishedAt" or "title")) throw new JobValidationException("sort", "sort is invalid.");
            var direction = string.IsNullOrWhiteSpace(dir) ? "desc" : dir.Trim().ToLowerInvariant();
            if (direction is not ("asc" or "desc")) throw new JobValidationException("dir", "dir is invalid.");

            var criteria = new JobSearchCriteria(
                string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
                string.IsNullOrWhiteSpace(location) ? null : location.Trim(),
                JobApiSupport.ParseOptionalEnum<WorkMode>(workMode, "workMode"),
                JobApiSupport.ParseOptionalEnum<EmploymentType>(employmentType, "employmentType"),
                JobApiSupport.ParseOptionalEnum<SeniorityLevel>(seniority, "seniority"),
                salaryMin, salaryMax,
                string.IsNullOrWhiteSpace(organizationSlug) ? null : organizationSlug.Trim(),
                sortKey, direction == "desc", page, pageSize);

            var result = await queries.SearchAsync(criteria, time.GetUtcNow(), ct);
            ApplyPublicCache();
            return Ok(new PublicJobPage(result.Items.Select(ToItem).ToList(), result.Page, result.PageSize, result.Total));
        }
        catch (JobValidationException e)
        {
            Response.Headers.CacheControl = "no-store";
            return ValidationProblem(JobApiSupport.Problem(e));
        }
    }

    // The id is parsed inside the (rate limited) endpoint so a malformed id gets the same uniform 404 as an unknown job.
    // Unknown sub-routes and methods are NOT handled here: they fall under the authenticated fallback policy (401).
    [HttpGet("{id}"), EnableRateLimiting("job-public-detail")]
    public async Task<IActionResult> Detail(string id, CancellationToken ct)
    {
        var detail = Guid.TryParse(id, out var jobId) ? await queries.GetAsync(jobId, time.GetUtcNow(), ct) : null;
        if (detail is null)
        {
            Response.Headers.CacheControl = "no-store";
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found", type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");
        }
        ApplyPublicCache();
        var item = ToItem(detail.Job);
        return Ok(new PublicJobDetailDto(item.Id, item.Title, detail.Description, item.Location, item.WorkMode, item.EmploymentType, item.Seniority,
            item.PublishedAt, item.ClosesAt, item.Salary, item.Organization,
            detail.Requirements.Select(r => new PublicRequirementDto(r.Id, r.Kind.ToString(), r.Text, r.IsRequired, r.MinYears)).ToList()));
    }

    /// <summary>Public caching is allowed only for anonymous requests; authenticated ones are never cached.</summary>
    private void ApplyPublicCache()
    {
        // Marker read by the OnStarting middleware in Program.cs, which enforces no-store for everything else under /api/jobs.
        HttpContext.Items[PublicCacheKey] = true;
        // Append (never overwrite): the CORS middleware may already have added Vary: Origin.
        Response.Headers.Append("Vary", "Authorization");
        Response.Headers.CacheControl = Request.Headers.ContainsKey("Authorization") ? "no-store" : "public, max-age=30";
    }

    private static void Text(string? value, string field, int max)
    {
        if (value is null) return;
        if (value.Length > max) throw new JobValidationException(field, $"{field} is too long.");
        if (value.Any(char.IsControl)) throw new JobValidationException(field, $"{field} contains invalid characters.");
    }

    internal static PublicJobItem ToItem(PublicJobListItem x) => new(x.Id, x.Title, x.Location, x.WorkMode.ToString(), x.EmploymentType.ToString(),
        x.Seniority.ToString(), x.PublishedAt, x.ClosesAt,
        x.SalaryVisible ? new PublicSalary(x.SalaryMin, x.SalaryMax, x.Currency) : null,
        new PublicOrganizationDto(x.Organization.Name, x.Organization.Slug));
}
