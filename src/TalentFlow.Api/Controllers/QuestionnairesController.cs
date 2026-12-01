using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Questionnaires and their versions for ONE organization (organization-wide scope, not per job). Authorization is declarative:
/// OrganizationRouteMember (Recruiter and Admin) for reading and drafting, OrganizationRouteAdmin for publish, retire and archive (a
/// Recruiter gets the uniform 404). These routes return the answer key, so a member who is taking the very version themselves gets 404.
/// Mutations need the version's If-Match (428/412). Content is plain text and never echoed in errors, audit or logs.
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/organizations/{orgId:guid}/questionnaires")]
public sealed class QuestionnairesController(ApplicationDbContext db, QuestionnaireService service) : ControllerBase
{
    private const int MaxPageSize = 50, MaxDepth = 1000;

    public sealed record OptionDto(string? Text, bool IsCorrect);
    public sealed record QuestionDto(string? Kind, string? Prompt, bool Required, int? Points, List<OptionDto>? Options);
    public sealed record CreateQuestionnaireRequest(string? Title, int? TimeLimitMinutes, List<QuestionDto>? Questions);
    public sealed record ReplaceVersionRequest(string? Title, int? TimeLimitMinutes, List<QuestionDto>? Questions);
    public sealed record CreateDraftRequest(Guid? CopyFromVersionId);

    public sealed record OptionResponse(Guid Id, int Order, string Text, bool IsCorrect);
    public sealed record QuestionResponse(Guid Id, int Order, string Kind, string Prompt, bool Required, int? Points, IReadOnlyList<OptionResponse> Options);
    public sealed record VersionSummary(Guid Id, int Number, string Status, string Title, int? TimeLimitMinutes, DateTimeOffset? PublishedAt, DateTimeOffset? RetiredAt);
    public sealed record VersionResponse(Guid Id, Guid QuestionnaireId, int Number, string Status, string Title, int? TimeLimitMinutes,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? PublishedAt, DateTimeOffset? RetiredAt, IReadOnlyList<QuestionResponse> Questions);
    public sealed record QuestionnaireItem(Guid Id, string Title, DateTimeOffset CreatedAt, DateTimeOffset? ArchivedAt, int VersionCount, int? LatestVersion, string? LatestStatus);
    public sealed record QuestionnairePage(IReadOnlyList<QuestionnaireItem> Items, int Page, int PageSize, bool HasMore);
    public sealed record QuestionnaireDetail(Guid Id, string Title, DateTimeOffset CreatedAt, DateTimeOffset? ArchivedAt, IReadOnlyList<VersionSummary> Versions);

    [HttpPost, EnableRateLimiting("assessment-manage")]
    public async Task<IActionResult> Create(Guid orgId, [FromBody] CreateQuestionnaireRequest? request, CancellationToken ct)
    {
        if (request is null) return this.Invalid("title", "title is required.");
        try
        {
            var result = await service.CreateAsync(orgId, this.UserId(), request.Title, request.TimeLimitMinutes, ToDrafts(request.Questions), this.Ip(), ct);
            if (result.Outcome != QuestionnaireOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Content!.Version.RowVersion);
            return StatusCode(StatusCodes.Status201Created, new { id = result.Questionnaire!.Id, title = result.Questionnaire.Title, version = ToResponse(result.Content) });
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
        catch (JobValidationException e) { return this.Invalid(e); }
    }

    [HttpGet, EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> List(Guid orgId, CancellationToken ct, [FromQuery] bool includeArchived = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page < 1) return this.Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > MaxPageSize) return this.Invalid("pageSize", $"pageSize must be between 1 and {MaxPageSize}.");
        if ((long)page * pageSize > MaxDepth) return this.Invalid("page", "Requested page is too deep.");
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var query = db.Questionnaires.AsNoTracking().Where(q => q.OrganizationId == orgId);
        if (!includeArchived) query = query.Where(q => q.ArchivedAt == null);
        var rows = await query.OrderByDescending(q => q.CreatedAt).ThenBy(q => q.Id).Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        var pageRows = rows.Take(pageSize).ToList();
        var ids = pageRows.Select(r => r.Id).ToList();
        var versions = await db.QuestionnaireVersions.AsNoTracking().Where(v => ids.Contains(v.QuestionnaireId))
            .Select(v => new { v.QuestionnaireId, v.Number, v.Status }).ToListAsync(ct);   // one query for the whole page
        var items = pageRows.Select(q =>
        {
            var own = versions.Where(v => v.QuestionnaireId == q.Id).OrderBy(v => v.Number).ToList();
            return new QuestionnaireItem(q.Id, q.Title, q.CreatedAt, q.ArchivedAt, own.Count, own.LastOrDefault()?.Number, own.LastOrDefault()?.Status.ToString());
        }).ToList();
        return Ok(new QuestionnairePage(items, page, pageSize, rows.Count > pageSize));
    }

    [HttpGet("{questionnaireId:guid}"), EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> Get(Guid orgId, Guid questionnaireId, CancellationToken ct)
    {
        var q = await db.Questionnaires.AsNoTracking().FirstOrDefaultAsync(x => x.Id == questionnaireId && x.OrganizationId == orgId, ct);
        if (q is null) return this.NotFoundProblem();
        var versions = await db.QuestionnaireVersions.AsNoTracking().Where(v => v.QuestionnaireId == questionnaireId).OrderBy(v => v.Number)
            .Select(v => new VersionSummary(v.Id, v.Number, v.Status.ToString(), v.Title, v.TimeLimitMinutes, v.PublishedAt, v.RetiredAt)).ToListAsync(ct);
        return Ok(new QuestionnaireDetail(q.Id, q.Title, q.CreatedAt, q.ArchivedAt, versions));
    }

    [HttpPost("{questionnaireId:guid}/archive"), Authorize(Policy = "OrganizationRouteAdmin"), EnableRateLimiting("assessment-manage")]
    public async Task<IActionResult> Archive(Guid orgId, Guid questionnaireId, CancellationToken ct)
    {
        var result = await service.ArchiveAsync(orgId, questionnaireId, this.UserId(), this.Ip(), ct);
        return result.Outcome == QuestionnaireOutcome.Done ? Ok(new { id = questionnaireId, archivedAt = result.Questionnaire!.ArchivedAt }) : Map(result);
    }

    [HttpPost("{questionnaireId:guid}/versions"), EnableRateLimiting("assessment-manage")]
    public async Task<IActionResult> CreateDraft(Guid orgId, Guid questionnaireId, CancellationToken ct, [FromBody] CreateDraftRequest? request = null)
    {
        // The new Draft is a COPY of an existing version (with its key): refuse it for a member who is taking that version.
        var sourceId = request?.CopyFromVersionId ?? await db.QuestionnaireVersions.AsNoTracking().Where(v => v.QuestionnaireId == questionnaireId)
            .OrderByDescending(v => v.Number).Select(v => (Guid?)v.Id).FirstOrDefaultAsync(ct);
        if (sourceId is { } source && await TakesVersionAsync(source, ct)) return this.NotFoundProblem();
        try
        {
            var result = await service.CreateDraftAsync(orgId, questionnaireId, this.UserId(), request?.CopyFromVersionId, this.Ip(), ct);
            if (result.Outcome != QuestionnaireOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Content!.Version.RowVersion);
            return StatusCode(StatusCodes.Status201Created, ToResponse(result.Content));
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
        catch (JobValidationException e) { return this.Invalid(e); }
    }

    [HttpGet("{questionnaireId:guid}/versions/{versionId:guid}"), EnableRateLimiting("assessment-read")]
    public async Task<IActionResult> GetVersion(Guid orgId, Guid questionnaireId, Guid versionId, CancellationToken ct)
    {
        var version = await db.QuestionnaireVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId && v.QuestionnaireId == questionnaireId && v.OrganizationId == orgId, ct);
        if (version is null || await TakesVersionAsync(versionId, ct)) return this.NotFoundProblem();   // key and points: never for someone taking this very test
        var questions = await db.Questions.AsNoTracking().Where(q => q.VersionId == versionId).ToListAsync(ct);
        var options = await db.QuestionOptions.AsNoTracking().Where(o => o.VersionId == versionId).ToListAsync(ct);
        Response.Headers.ETag = AssessmentApiSupport.ETag(version.RowVersion);
        return Ok(ToResponse(new VersionContent(version, questions, options)));
    }

    [HttpPut("{questionnaireId:guid}/versions/{versionId:guid}"), EnableRateLimiting("assessment-manage"), RequestSizeLimit(AssessmentLimits.MaxRequestBytes)]
    public async Task<IActionResult> Replace(Guid orgId, Guid questionnaireId, Guid versionId, [FromBody] ReplaceVersionRequest? request, CancellationToken ct)
    {
        if (request is null) return this.Invalid("title", "title is required.");
        try
        {
            // The content is parsed lazily, AFTER 404 / 428 / 412 / 409 (a bad kind must not hide those answers).
            var result = await service.ReplaceDraftAsync(orgId, questionnaireId, versionId, this.UserId(), this.IfMatch(), request.Title, request.TimeLimitMinutes,
                () => ToDrafts(request.Questions), this.Ip(), ct);
            if (result.Outcome != QuestionnaireOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Content!.Version.RowVersion);
            return Ok(ToResponse(result.Content));
        }
        catch (AssessmentValidationException e) { return this.Invalid(e); }
        catch (JobValidationException e) { return this.Invalid(e); }
    }

    [HttpDelete("{questionnaireId:guid}/versions/{versionId:guid}"), EnableRateLimiting("assessment-manage")]
    public async Task<IActionResult> Discard(Guid orgId, Guid questionnaireId, Guid versionId, CancellationToken ct)
    {
        var result = await service.DiscardDraftAsync(orgId, questionnaireId, versionId, this.UserId(), this.IfMatch(), this.Ip(), ct);
        return result.Outcome == QuestionnaireOutcome.Done ? NoContent() : Map(result);
    }

    [HttpPost("{questionnaireId:guid}/versions/{versionId:guid}/publish"), Authorize(Policy = "OrganizationRouteAdmin"), EnableRateLimiting("assessment-manage")]
    public async Task<IActionResult> Publish(Guid orgId, Guid questionnaireId, Guid versionId, CancellationToken ct)
    {
        try
        {
            var result = await service.PublishAsync(orgId, questionnaireId, versionId, this.UserId(), this.IfMatch(), this.Ip(), ct);
            return Transition(result);
        }
        catch (AssessmentValidationException e) { return this.Coded(StatusCodes.Status400BadRequest, "version_invalid", $"The version cannot be published ({e.Field})."); }
        catch (JobValidationException e) { return this.Coded(StatusCodes.Status400BadRequest, "version_invalid", $"The version cannot be published ({e.Field})."); }
    }

    [HttpPost("{questionnaireId:guid}/versions/{versionId:guid}/retire"), Authorize(Policy = "OrganizationRouteAdmin"), EnableRateLimiting("assessment-manage")]
    public async Task<IActionResult> Retire(Guid orgId, Guid questionnaireId, Guid versionId, CancellationToken ct) =>
        Transition(await service.RetireAsync(orgId, questionnaireId, versionId, this.UserId(), this.IfMatch(), this.Ip(), ct));

    // ---------------------------------------------------------------------------------------------------------------------------

    private IActionResult Transition(QuestionnaireResult result)
    {
        if (result.Outcome != QuestionnaireOutcome.Done) return Map(result);
        Response.Headers.ETag = AssessmentApiSupport.ETag(result.Content!.Version.RowVersion);
        var v = result.Content.Version;
        return Ok(new VersionSummary(v.Id, v.Number, v.Status.ToString(), v.Title, v.TimeLimitMinutes, v.PublishedAt, v.RetiredAt));
    }

    private IActionResult Map(QuestionnaireResult result) => result.Outcome switch
    {
        QuestionnaireOutcome.NotFound => this.NotFoundProblem(),
        QuestionnaireOutcome.PreconditionRequired => this.Precondition(required: true),
        QuestionnaireOutcome.PreconditionFailed => this.Precondition(required: false),
        QuestionnaireOutcome.NotDraft => this.ConflictCode("version_not_draft"),
        QuestionnaireOutcome.NotPublished => this.ConflictCode("version_not_published"),
        QuestionnaireOutcome.DraftExists => this.ConflictCode("draft_exists"),
        QuestionnaireOutcome.LimitReached => this.ConflictCode("limit_reached"),
        QuestionnaireOutcome.Archived => this.ConflictCode("questionnaire_archived"),
        _ => this.ConflictCode("conflict")
    };

    /// <summary>True when the caller is the candidate of an application that was given this version (they must not read its key).</summary>
    private async Task<bool> TakesVersionAsync(Guid versionId, CancellationToken ct)
    {
        var actor = this.UserId();
        return await db.AssessmentAssignments.AsNoTracking().AnyAsync(a => a.VersionId == versionId
            && db.Applications.Any(x => x.Id == a.ApplicationId && x.CandidateUserId == actor), ct);
    }

    private static IReadOnlyList<QuestionDraft>? ToDrafts(List<QuestionDto>? questions) =>
        questions?.Select(q => new QuestionDraft(JobApiSupport.ParseEnum<QuestionKind>(q?.Kind, "kind"), q?.Prompt, q?.Required ?? false, q?.Points,
            (q?.Options ?? []).Select(o => new OptionDraft(o?.Text, o?.IsCorrect ?? false)).ToList())).ToList();

    private static VersionResponse ToResponse(VersionContent c)
    {
        var options = c.Options.GroupBy(o => o.QuestionId).ToDictionary(g => g.Key, g => g.OrderBy(o => o.Order).ToList());
        var questions = c.Questions.OrderBy(q => q.Order).Select(q => new QuestionResponse(q.Id, q.Order, q.Kind.ToString(), q.Prompt, q.Required, q.Points,
            (options.GetValueOrDefault(q.Id) ?? []).Select(o => new OptionResponse(o.Id, o.Order, o.Text, o.IsCorrect)).ToList())).ToList();
        var v = c.Version;
        return new VersionResponse(v.Id, v.QuestionnaireId, v.Number, v.Status.ToString(), v.Title, v.TimeLimitMinutes, v.CreatedAt, v.UpdatedAt, v.PublishedAt, v.RetiredAt, questions);
    }
}
