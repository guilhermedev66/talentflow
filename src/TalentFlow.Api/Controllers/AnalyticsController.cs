using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Api.Analytics;
using TalentFlow.Application.Analytics;
using TalentFlow.Domain.Interviews;
using TalentFlow.Infrastructure.Analytics;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Descriptive, read-only recruitment metrics of ONE organization (M8 I1/O1/O2). Authorization is declarative (OrganizationRouteMember: active
/// member of the active organization named in the route AND the tenant header; denied => uniform 404). Only <c>period</c> is accepted; any other
/// query key is a 400. Windows are closed UTC calendar windows, every value is COUNT(DISTINCT candidate) >= 5 or hidden, hidden cells trigger
/// complementary suppression, the caller's own candidacy is excluded (overview, interviews) or makes the job routes 404 (funnel, stage-times).
/// Responses are no-store; nothing here is logged (no filters, no aggregates).
/// </summary>
[ApiController]
[Authorize(Policy = "OrganizationRouteMember")]
[Route("api/organizations/{orgId:guid}/analytics")]
public sealed class AnalyticsController(ApplicationDbContext db, TimeProvider time) : ControllerBase
{
    private readonly AnalyticsQueries _queries = new(db);

    [HttpGet("overview"), EnableRateLimiting(AnalyticsRateLimiting.ReadPolicy)]
    public async Task<IActionResult> Overview(Guid orgId, CancellationToken ct)
    {
        if (!TryWindow(out var window, out var period, out var invalid)) return invalid!;
        return await GuardedAsync(async () =>
        {
            var counts = await _queries.OverviewAsync(orgId, UserId(), window, ct);
            // Three independent metrics (not a partition): each one is released or hidden on its own.
            MetricValue Cell(int count) => MetricValue.Of(count, count < AnalyticsPrivacy.MinDistinctCandidates);
            return Ok(new OverviewResponse(Info(period, window), Cell(counts.Applications), Cell(counts.Hires), Cell(counts.Interviews)));
        });
    }

    [HttpGet("jobs/{jobId:guid}/funnel"), EnableRateLimiting(AnalyticsRateLimiting.JobPolicy)]
    public async Task<IActionResult> Funnel(Guid orgId, Guid jobId, CancellationToken ct)
    {
        if (!TryWindow(out var window, out var period, out var invalid)) return invalid!;
        if (await JobUnavailableAsync(orgId, jobId, ct)) return Missing();
        return await GuardedAsync(async () =>
        {
            var raw = await _queries.FunnelAsync(orgId, jobId, window, ct);
            // Partition 1: stage cells with "applied" as the revealed total. Partition 2: outcomes with the same total.
            var stageCounts = raw.Stages.Select(s => raw.ReachedByStage.GetValueOrDefault(s.Id)).ToList();
            var stageSuppression = Suppression.Apply(stageCounts, raw.Applied);
            var outcomes = new[] { raw.Rejected, raw.Withdrawn, raw.Hired };
            var outcomeSuppression = Suppression.Apply(outcomes, raw.Applied);
            var applied = MetricValue.Of(raw.Applied, stageSuppression.TotalSuppressed || outcomeSuppression.TotalSuppressed);
            var stages = raw.Stages.Select((s, i) => new FunnelStageCell(s.Id, s.Name, s.Order, s.Kind.ToString(),
                MetricValue.Of(stageCounts[i], stageSuppression.CellSuppressed[i]))).ToList();
            var cells = new FunnelOutcomes(
                MetricValue.Of(outcomes[0], outcomeSuppression.CellSuppressed[0]),
                MetricValue.Of(outcomes[1], outcomeSuppression.CellSuppressed[1]),
                MetricValue.Of(outcomes[2], outcomeSuppression.CellSuppressed[2]));
            return Ok(new FunnelResponse(Info(period, window), applied, stages, cells));
        });
    }

    [HttpGet("jobs/{jobId:guid}/stage-times"), EnableRateLimiting(AnalyticsRateLimiting.JobPolicy)]
    public async Task<IActionResult> StageTimes(Guid orgId, Guid jobId, CancellationToken ct)
    {
        if (!TryWindow(out var window, out var period, out var invalid)) return invalid!;
        if (await JobUnavailableAsync(orgId, jobId, ct)) return Missing();
        return await GuardedAsync(async () =>
        {
            var raw = await _queries.StageTimesAsync(orgId, jobId, window, ct);
            var cells = raw.Stages.Select(s =>
            {
                var samples = raw.DurationsByStage.TryGetValue(s.Id, out var list) ? list : [];
                if (samples.Count < AnalyticsPrivacy.MinDistinctCandidates)
                    return new StageTimeCell(s.Id, s.Name, s.Order, s.Kind.ToString(), true, null, null);
                return new StageTimeCell(s.Id, s.Name, s.Order, s.Kind.ToString(), false, samples.Count, StageDurationCalculator.MedianHours(samples));
            }).ToList();
            return Ok(new StageTimesResponse(Info(period, window), cells));
        });
    }

    [HttpGet("interviews"), EnableRateLimiting(AnalyticsRateLimiting.ReadPolicy)]
    public async Task<IActionResult> Interviews(Guid orgId, CancellationToken ct)
    {
        if (!TryWindow(out var window, out var period, out var invalid)) return invalid!;
        return await GuardedAsync(async () =>
        {
            var raw = await _queries.InterviewsAsync(orgId, UserId(), window, ct);
            var statuses = Enum.GetValues<InterviewStatus>().OrderBy(s => (int)s).ToList();
            var counts = statuses.Select(s => raw.ByStatus.GetValueOrDefault(s)).ToList();
            var suppression = Suppression.Apply(counts, raw.Total);
            var byStatus = statuses.Select((s, i) => new InterviewStatusCell(s.ToString(), MetricValue.Of(counts[i], suppression.CellSuppressed[i]))).ToList();
            return Ok(new InterviewsResponse(Info(period, window), MetricValue.Of(raw.Total, suppression.TotalSuppressed), byStatus));
        });
    }

    // ---- helpers ----

    /// <summary>Only <c>period</c> (once) is accepted. candidateId/applicationId/userId/email/sort/minScore and any other key are refused with 400 (O2).</summary>
    private bool TryWindow(out AnalyticsWindow window, out AnalyticsPeriod period, out IActionResult? invalid)
    {
        Response.Headers.CacheControl = "no-store";
        window = default; period = AnalyticsPeriod.Days30; invalid = null;
        foreach (var key in Request.Query.Keys)
            if (!string.Equals(key, "period", StringComparison.OrdinalIgnoreCase)) { invalid = Invalid("query", "Unsupported query parameter."); return false; }
        var values = Request.Query["period"];
        if (values.Count > 1) { invalid = Invalid("period", "period must be provided once."); return false; }
        if (values.Count == 1 && !AnalyticsWindow.TryParsePeriod(values[0], out period)) { invalid = Invalid("period", "period must be 30d, 90d or 365d."); return false; }
        window = AnalyticsWindow.Closed(time.GetUtcNow(), period);
        return true;
    }

    /// <summary>The job must belong to the route organization, and a member who is also a candidate of it gets the same 404 (M7 conflict of interest).</summary>
    private async Task<bool> JobUnavailableAsync(Guid orgId, Guid jobId, CancellationToken ct) =>
        !await _queries.JobExistsAsync(orgId, jobId, ct) || await _queries.CompetesForJobAsync(orgId, jobId, UserId(), ct);

    /// <summary>Query timeout or oversized history => generic 503 (nothing partial, no detail). Cancellation propagates untouched.</summary>
    private async Task<IActionResult> GuardedAsync(Func<Task<IActionResult>> work)
    {
        try { return await work(); }
        catch (AnalyticsTooLargeException) { return Unavailable(); }
        catch (Exception e) when (e is TimeoutException || (e is DbException && e.InnerException is TimeoutException)) { return Unavailable(); }
    }

    private static AnalyticsWindowInfo Info(AnalyticsPeriod period, AnalyticsWindow window) => new(AnalyticsWindow.Label(period), window.Start, window.End);

    private Guid UserId() => Guid.Parse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private IActionResult Missing() => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not Found",
        type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    private IActionResult Unavailable() => Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Analytics are temporarily unavailable.");

    private IActionResult Invalid(string field, string message) =>
        ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]> { [field] = [message] }));
}
