using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Infrastructure.Persistence;

public sealed record PublicOrganization(string Name, string Slug);
public sealed record PublicJobListItem(Guid Id, string Title, string Location, WorkMode WorkMode, EmploymentType EmploymentType,
    SeniorityLevel Seniority, DateTimeOffset? PublishedAt, DateTimeOffset? ClosesAt, bool SalaryVisible, decimal? SalaryMin, decimal? SalaryMax,
    string? Currency, PublicOrganization Organization);
public sealed record PublicRequirement(Guid Id, RequirementKind Kind, string Text, bool IsRequired, int? MinYears);
public sealed record PublicJobDetail(PublicJobListItem Job, string Description, IReadOnlyList<PublicRequirement> Requirements);
public sealed record FavoriteEntry(Guid JobId, DateTimeOffset FavoritedAt, PublicJobListItem? Job);

public sealed record JobSearchCriteria(string? Term, string? Location, WorkMode? WorkMode, EmploymentType? EmploymentType,
    SeniorityLevel? Seniority, decimal? SalaryMin, decimal? SalaryMax, string? OrganizationSlug, string Sort, bool Descending, int Page, int PageSize);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

/// <summary>
/// The ONLY entry point for reading jobs outside a tenant (anonymous public search/detail and candidate favorites).
/// It is the sole new member of the IgnoreQueryFilters allowlist. Every query is AsNoTracking and applies the public
/// predicate: Published, not expired, organization active. Salary only surfaces when ShowSalary is true.
/// </summary>
public sealed class PublicJobQueries(ApplicationDbContext db)
{
    public const int MaxTermLength = 100;

    public async Task<PagedResult<PublicJobListItem>> SearchAsync(JobSearchCriteria c, DateTimeOffset now, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var query = PublicJobs(now);

        if (!string.IsNullOrWhiteSpace(c.Term))
        {
            var pattern = $"%{EscapeLike(c.Term!)}%";
            query = query.Where(x => EF.Functions.ILike(x.Job.Title, pattern, "\\") || EF.Functions.ILike(x.Job.Description, pattern, "\\"));
        }
        if (!string.IsNullOrWhiteSpace(c.Location))
        {
            var pattern = $"%{EscapeLike(c.Location!)}%";
            query = query.Where(x => EF.Functions.ILike(x.Job.Location, pattern, "\\"));
        }
        if (c.WorkMode is { } mode) query = query.Where(x => x.Job.WorkMode == mode);
        if (c.EmploymentType is { } type) query = query.Where(x => x.Job.EmploymentType == type);
        if (c.Seniority is { } level) query = query.Where(x => x.Job.Seniority == level);
        if (!string.IsNullOrWhiteSpace(c.OrganizationSlug))
        {
            var slug = c.OrganizationSlug!.Trim().ToLowerInvariant();
            query = query.Where(x => x.Organization.Slug == slug);
        }
        // Salary filters never look at hidden salaries: only jobs with ShowSalary participate.
        if (c.SalaryMin is { } min) query = query.Where(x => x.Job.ShowSalary && (x.Job.SalaryMax ?? x.Job.SalaryMin) >= min);
        if (c.SalaryMax is { } max) query = query.Where(x => x.Job.ShowSalary && (x.Job.SalaryMin ?? x.Job.SalaryMax) <= max);

        var total = await query.CountAsync(ct);
        var ordered = (c.Sort, c.Descending) switch
        {
            ("title", false) => query.OrderBy(x => x.Job.Title).ThenBy(x => x.Job.Id),
            ("title", true) => query.OrderByDescending(x => x.Job.Title).ThenBy(x => x.Job.Id),
            (_, false) => query.OrderBy(x => x.Job.PublishedAt).ThenBy(x => x.Job.Id),
            _ => query.OrderByDescending(x => x.Job.PublishedAt).ThenBy(x => x.Job.Id)
        };
        var rows = await ordered.Skip((c.Page - 1) * c.PageSize).Take(c.PageSize)
            .Select(x => ToItem(x.Job, x.Organization)).ToListAsync(ct);
        return new PagedResult<PublicJobListItem>(rows, c.Page, c.PageSize, total);
    }

    private void ShortTimeout() => db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));

    public async Task<PublicJobDetail?> GetAsync(Guid jobId, DateTimeOffset now, CancellationToken ct)
    {
        ShortTimeout();
        var row = await PublicJobs(now).Where(x => x.Job.Id == jobId).Select(x => new { Item = ToItem(x.Job, x.Organization), x.Job.Description })
            .SingleOrDefaultAsync(ct);
        if (row is null) return null;
        var requirements = await db.JobRequirements.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.JobId == jobId)
            .OrderBy(r => r.Kind).ThenBy(r => r.Text)
            .Select(r => new PublicRequirement(r.Id, r.Kind, r.Text, r.IsRequired, r.MinYears)).ToListAsync(ct);
        return new PublicJobDetail(row.Item, row.Description, requirements);
    }

    public Task<bool> IsPublicAsync(Guid jobId, DateTimeOffset now, CancellationToken ct)
    {
        ShortTimeout();
        return PublicJobs(now).AnyAsync(x => x.Job.Id == jobId, ct);
    }

    /// <summary>The caller's favorites; jobs that are no longer public come back without any job data (Job == null).</summary>
    public async Task<IReadOnlyList<FavoriteEntry>> FavoritesAsync(Guid candidateUserId, DateTimeOffset now, CancellationToken ct)
    {
        ShortTimeout();
        var favorites = await db.JobFavorites.AsNoTracking().Where(f => f.CandidateUserId == candidateUserId)
            .OrderByDescending(f => f.CreatedAt).Select(f => new { f.JobId, f.CreatedAt }).Take(JobFavorite.MaxPerCandidate).ToListAsync(ct);
        var ids = favorites.Select(f => f.JobId).ToArray();
        var open = await PublicJobs(now).Where(x => ids.Contains(x.Job.Id)).Select(x => ToItem(x.Job, x.Organization)).ToListAsync(ct);
        var byId = open.ToDictionary(x => x.Id);
        return favorites.Select(f => new FavoriteEntry(f.JobId, f.CreatedAt, byId.GetValueOrDefault(f.JobId))).ToList();
    }

    private IQueryable<PublicRow> PublicJobs(DateTimeOffset now) =>
        from job in db.Jobs.IgnoreQueryFilters().AsNoTracking()
        join org in db.Organizations.AsNoTracking() on job.OrganizationId equals org.Id
        where org.IsActive && job.Status == JobStatus.Published && (job.ClosesAt == null || job.ClosesAt > now)
        select new PublicRow { Job = job, Organization = org };

    private sealed class PublicRow { public Job Job { get; init; } = null!; public Organization Organization { get; init; } = null!; }

    private static PublicJobListItem ToItem(Job job, Organization org) => new(job.Id, job.Title, job.Location, job.WorkMode, job.EmploymentType,
        job.Seniority, job.PublishedAt, job.ClosesAt, job.ShowSalary,
        job.ShowSalary ? job.SalaryMin : null, job.ShowSalary ? job.SalaryMax : null, job.ShowSalary ? job.Currency : null,
        new PublicOrganization(org.Name, org.Slug));

    public static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
