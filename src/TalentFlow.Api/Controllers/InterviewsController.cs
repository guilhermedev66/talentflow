using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Api.Http;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;
using TalentFlow.Infrastructure.Services;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Recruiter side of the interviews of ONE application. Resolution is org -> job -> application -> interview with the composite predicate and the
/// tenant filter; the candidate's own application is a uniform 404. Times are UTC: a <c>startsAt</c> without an explicit offset (<c>Z</c> or
/// <c>+HH:MM</c>) is a 400, never interpreted in a server time zone. The link and the location are shown here and to the candidate only while the
/// interview can still happen, and they are never written to notifications, audit or logs. The server never calls the meeting URL.
/// </summary>
[Authorize(Policy = "OrganizationRouteMember")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[StrictQuery]   // these routes take no query string: any key is a 400, after the authorization (401/404 first)
[Route("api/organizations/{orgId:guid}/jobs/{jobId:guid}/applications/{applicationId:guid}/interviews")]
public sealed class InterviewsController(ApplicationDbContext db, TimeProvider clock, InterviewService service) : FeedbackControllerBase(db, clock)
{
    private static readonly Regex Offset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private const long MaxBodyBytes = 32 * 1024;

    public sealed record ParticipantDto(Guid? UserId, string? Role);
    public sealed record InterviewRequest(string? StartsAt, int? DurationMinutes, string? Mode, string? Location, string? MeetingUrl, List<ParticipantDto>? Participants);
    public sealed record ParticipantView(Guid UserId, string DisplayName, string Role);
    public sealed record InterviewView(Guid Id, Guid ApplicationId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int DurationMinutes, string Mode, string? Location,
        string? MeetingUrl, string Status, int Version, DateTimeOffset CreatedAt, IReadOnlyList<ParticipantView> Participants);

    [HttpPost, EnableRateLimiting("interviews-write"), RequestSizeLimit(MaxBodyBytes), BodyLimit(MaxBodyBytes)]
    public async Task<IActionResult> Create(Guid orgId, Guid jobId, Guid applicationId, [FromBody] InterviewRequest? request, CancellationToken ct)
    {
        try
        {
            var result = await service.CreateAsync(orgId, jobId, applicationId, this.UserId(), () => Parse(request, withParticipants: true), this.Ip(), ct);
            if (result.Outcome != InterviewOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Interview!.RowVersion);
            return StatusCode(StatusCodes.Status201Created, await ViewAsync(result.Interview, ct));
        }
        catch (InterviewValidationException e) { return this.Invalid(e.Field, e.Message); }
        catch (JobValidationException e) { return this.Invalid(e); }
    }

    [HttpGet, EnableRateLimiting("interviews-read")]
    public async Task<IActionResult> List(Guid orgId, Guid jobId, Guid applicationId, CancellationToken ct)
    {
        var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
        if (ctx is null) return error!;
        if (await CompetesForJobAsync(jobId, applicationId, ct)) return Missing();
        var rows = await new InterviewListQueries(Db).ListAsync(jobId, applicationId, ct);   // one statement: interviews + participants
        var views = rows.Select(r => ToView(r.Interview, r.Participants.Select(p => new ParticipantView(p.UserId, p.DisplayName, p.Role.ToString())).ToList())).ToList();
        return Ok(views);
    }

    [HttpGet("{interviewId:guid}"), EnableRateLimiting("interviews-read")]
    public async Task<IActionResult> Get(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, CancellationToken ct)
    {
        var (ctx, error) = await ResolveAsync(orgId, jobId, applicationId, lockShared: false, ct);
        if (ctx is null) return error!;
        if (await CompetesForJobAsync(jobId, applicationId, ct)) return Missing();
        var interview = await Db.Interviews.AsNoTracking().FirstOrDefaultAsync(i => i.Id == interviewId && i.ApplicationId == applicationId && i.JobId == jobId, ct);
        if (interview is null) return Missing();
        Response.Headers.ETag = AssessmentApiSupport.ETag(interview.RowVersion);
        return Ok(await ViewAsync(interview, ct));
    }

    [HttpPost("{interviewId:guid}/reschedule"), EnableRateLimiting("interviews-write"), RequestSizeLimit(MaxBodyBytes), BodyLimit(MaxBodyBytes)]
    public async Task<IActionResult> Reschedule(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, [FromBody] InterviewRequest? request, CancellationToken ct)
    {
        try
        {
            var result = await service.RescheduleAsync(orgId, jobId, applicationId, interviewId, this.IfMatch(), this.UserId(), () => Parse(request, withParticipants: false), this.Ip(), ct);
            if (result.Outcome != InterviewOutcome.Done) return Map(result);
            Response.Headers.ETag = AssessmentApiSupport.ETag(result.Interview!.RowVersion);
            return Ok(await ViewAsync(result.Interview, ct));
        }
        catch (InterviewValidationException e) { return this.Invalid(e.Field, e.Message); }
        catch (JobValidationException e) { return this.Invalid(e); }
    }

    [HttpPost("{interviewId:guid}/cancel"), EnableRateLimiting("interviews-write")]
    public async Task<IActionResult> Cancel(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, CancellationToken ct) =>
        await Finish(await service.CancelAsync(orgId, jobId, applicationId, interviewId, this.IfMatch(), this.UserId(), this.Ip(), ct), ct);

    [HttpPost("{interviewId:guid}/complete"), EnableRateLimiting("interviews-write")]
    public async Task<IActionResult> Complete(Guid orgId, Guid jobId, Guid applicationId, Guid interviewId, CancellationToken ct) =>
        await Finish(await service.CompleteAsync(orgId, jobId, applicationId, interviewId, this.IfMatch(), this.UserId(), this.Ip(), ct), ct);

    private async Task<IActionResult> Finish(InterviewResult result, CancellationToken ct)
    {
        if (result.Outcome != InterviewOutcome.Done) return Map(result);
        Response.Headers.ETag = AssessmentApiSupport.ETag(result.Interview!.RowVersion);
        return Ok(await ViewAsync(result.Interview, ct));
    }

    private IActionResult Map(InterviewResult result) => result.Outcome switch
    {
        InterviewOutcome.NotFound => Missing(),
        InterviewOutcome.PreconditionRequired => this.Precondition(required: true),
        InterviewOutcome.PreconditionFailed => this.Precondition(required: false),
        _ => this.ConflictCode(result.Code ?? "conflict")
    };

    /// <summary>A member who is also a candidate of the same job (another application) reads nothing about the rivals' interviews (uniform 404), as for writes.</summary>
    private Task<bool> CompetesForJobAsync(Guid jobId, Guid applicationId, CancellationToken ct)
    {
        var actor = this.UserId();
        return Db.Applications.AsNoTracking().AnyAsync(a => a.JobId == jobId && a.CandidateUserId == actor && a.Id != applicationId, ct);
    }

    private static InterviewView ToView(Interview i, IReadOnlyList<ParticipantView> participants) =>
        new(i.Id, i.ApplicationId, i.StartsAt, i.EndsAt, i.DurationMinutes, i.Mode.ToString(), i.ShowsLogistics ? i.Location : null,
            i.ShowsLogistics ? i.MeetingUrl : null, i.Status.ToString(), i.Version, i.CreatedAt, participants);

    private async Task<InterviewView> ViewAsync(Interview i, CancellationToken ct)
    {
        var participants = await (from p in Db.InterviewParticipants.AsNoTracking() join u in Db.Users.AsNoTracking() on p.UserId equals u.Id
                                  where p.InterviewId == i.Id orderby p.Role, u.DisplayName select new ParticipantView(u.Id, u.DisplayName, p.Role.ToString())).ToListAsync(ct);
        return new InterviewView(i.Id, i.ApplicationId, i.StartsAt, i.EndsAt, i.DurationMinutes, i.Mode.ToString(), i.ShowsLogistics ? i.Location : null,
            i.ShowsLogistics ? i.MeetingUrl : null, i.Status.ToString(), i.Version, i.CreatedAt, participants);
    }

    private static InterviewInput Parse(InterviewRequest? r, bool withParticipants)
    {
        if (r is null) throw new InterviewValidationException("startsAt", "startsAt is required.");
        if (string.IsNullOrWhiteSpace(r.StartsAt) || !Offset.IsMatch(r.StartsAt.Trim())
            || !DateTimeOffset.TryParse(r.StartsAt.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var startsAt))
            throw new InterviewValidationException("startsAt", "startsAt must be an ISO-8601 time with an explicit offset (Z or +HH:MM).");
        if (r.DurationMinutes is not { } duration) throw new InterviewValidationException("durationMinutes", "durationMinutes is required.");
        if (!JobApiSupport.TryParseNamedEnum<InterviewMode>(r.Mode, out var mode)) throw new InterviewValidationException("mode", "mode is invalid.");
        var participants = new List<ParticipantInput>();
        if (withParticipants)
            foreach (var p in r.Participants ?? [])
            {
                if (p?.UserId is not { } id || !JobApiSupport.TryParseNamedEnum<ParticipantRole>(p.Role, out var role)) throw new InterviewValidationException("participants", "participants are invalid.");
                participants.Add(new ParticipantInput(id, role));
            }
        return new InterviewInput(startsAt, duration, mode, r.Location, r.MeetingUrl, participants);
    }
}

/// <summary>Minimal directory of interviewers for Recruiters (who cannot list the members): only userId and display name of ACTIVE members, paginated.</summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/organizations/{orgId:guid}/interviewers")]
public sealed class InterviewersController(ApplicationDbContext db) : ControllerBase
{
    public sealed record Interviewer(Guid UserId, string DisplayName);
    public sealed record InterviewerPage(IReadOnlyList<Interviewer> Items, int Page, int PageSize, bool HasMore);

    [HttpGet, EnableRateLimiting("interviews-read")]
    public async Task<IActionResult> List(Guid orgId, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page < 1) return this.Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > 50) return this.Invalid("pageSize", "pageSize must be between 1 and 50.");
        if ((long)page * pageSize > 1000) return this.Invalid("page", "Requested page is too deep.");
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var rows = await (from m in db.Memberships.AsNoTracking() join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                          where m.OrganizationId == orgId && m.RemovedAt == null && u.IsActive
                          orderby u.DisplayName, u.Id select new Interviewer(u.Id, u.DisplayName)).Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        return Ok(new InterviewerPage(rows.Take(pageSize).ToList(), page, pageSize, rows.Count > pageSize));
    }
}

/// <summary>
/// The candidate's own interviews. The caller is resolved ONLY from the token (no organization, X-Organization-Id ignored); a foreign id is a uniform
/// 404. Where and how (location, link) and the lead's display name are present only while the interview is Proposed or Confirmed. No user ids, no
/// e-mails, no panel.
/// </summary>
[ApiController]
[Authorize(Roles = "Candidate")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/candidates/me/interviews")]
public sealed class CandidateInterviewsController(CandidateInterviewQueries queries, CandidateInterviewService service) : ControllerBase
{
    [HttpGet, EnableRateLimiting("interviews-read")]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (page < 1) return this.Invalid("page", "page must be at least 1.");
        if (pageSize is < 1 or > CandidateInterviewQueries.MaxPageSize) return this.Invalid("pageSize", $"pageSize must be between 1 and {CandidateInterviewQueries.MaxPageSize}.");
        if ((long)page * pageSize > CandidateInterviewQueries.MaxDepth) return this.Invalid("page", "Requested page is too deep.");
        return Ok(await queries.ListOwnAsync(this.UserId(), page, pageSize, ct));
    }

    [HttpGet("{interviewId:guid}"), EnableRateLimiting("interviews-read")]
    public async Task<IActionResult> Get(Guid interviewId, CancellationToken ct)
    {
        var view = await queries.GetOwnAsync(this.UserId(), interviewId, ct);
        if (view is null) return this.NotFoundProblem();
        Response.Headers.ETag = AssessmentApiSupport.ETag(view.RowVersion);
        return Ok(view);
    }

    [HttpPost("{interviewId:guid}/confirm"), EnableRateLimiting("candidate-interview-respond")]
    public Task<IActionResult> Confirm(Guid interviewId, CancellationToken ct) => RespondAsync(interviewId, confirm: true, ct);

    [HttpPost("{interviewId:guid}/decline"), EnableRateLimiting("candidate-interview-respond")]
    public Task<IActionResult> Decline(Guid interviewId, CancellationToken ct) => RespondAsync(interviewId, confirm: false, ct);

    private async Task<IActionResult> RespondAsync(Guid interviewId, bool confirm, CancellationToken ct)
    {
        var userId = this.UserId();
        var result = confirm ? await service.ConfirmAsync(userId, interviewId, this.IfMatch(), this.Ip(), ct) : await service.DeclineAsync(userId, interviewId, this.IfMatch(), this.Ip(), ct);
        switch (result.Outcome)
        {
            case CandidateInterviewOutcome.NotFound: return this.NotFoundProblem();
            case CandidateInterviewOutcome.PreconditionRequired: return this.Precondition(required: true);
            case CandidateInterviewOutcome.PreconditionFailed: return this.Precondition(required: false);
            case CandidateInterviewOutcome.Conflict: return this.ConflictCode(result.Code ?? "conflict");
        }
        var view = await queries.GetOwnAsync(userId, interviewId, ct);
        if (view is null) return this.NotFoundProblem();
        Response.Headers.ETag = AssessmentApiSupport.ETag(view.RowVersion);
        return Ok(view);
    }
}
