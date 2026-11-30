using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// A candidate's saved jobs. Ownership comes only from the token subject. Jobs that stopped being public are reported as
/// unavailable without any job data. Writes are idempotent and the 200-favorite cap is serialized under the user row lock.
/// </summary>
[Route("api/candidates/me/favorites")]
public sealed class FavoritesController(ApplicationDbContext db, TimeProvider time, PublicJobQueries queries) : CandidateControllerBase(db, time)
{
    public sealed record FavoriteDto(Guid JobId, bool Available, DateTimeOffset? FavoritedAt, PublicJobsController.PublicJobItem? Job);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var entries = await queries.FavoritesAsync(UserId(), Time.GetUtcNow(), ct);
        return Ok(entries.Select(e => e.Job is null
            ? new FavoriteDto(e.JobId, false, null, null)
            : new FavoriteDto(e.JobId, true, e.FavoritedAt, PublicJobsController.ToItem(e.Job))).ToList());
    }

    [HttpPut("{jobId:guid}"), EnableRateLimiting("favorites-write")]
    public async Task<IActionResult> Add(Guid jobId, CancellationToken ct)
    {
        var userId = UserId();
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        // Serialize the cap check per user with a transaction-scoped advisory lock (no row lock on AspNetUsers).
        await Db.LockUserAsync(AdvisoryLocks.FavoritesScope, userId, ct);

        if (!await queries.IsPublicAsync(jobId, Time.GetUtcNow(), ct)) return Missing();
        if (await Db.JobFavorites.AnyAsync(f => f.CandidateUserId == userId && f.JobId == jobId, ct))
        {
            await tx.CommitAsync(ct);
            return NoContent();
        }
        if (await Db.JobFavorites.CountAsync(f => f.CandidateUserId == userId, ct) >= JobFavorite.MaxPerCandidate)
            return LimitReached("Favorites");

        Db.JobFavorites.Add(new JobFavorite(userId, jobId, Time.GetUtcNow()));
        try
        {
            await Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Only a unique violation means a concurrent identical request won the index: the outcome is the same, so stay idempotent.
            // Any other database failure propagates as an error.
            await tx.RollbackAsync(ct);
            Db.ChangeTracker.Clear();
        }
        return NoContent();
    }

    [HttpDelete("{jobId:guid}"), EnableRateLimiting("favorites-write")]
    public async Task<IActionResult> Remove(Guid jobId, CancellationToken ct)
    {
        var userId = UserId();
        await Db.JobFavorites.Where(f => f.CandidateUserId == userId && f.JobId == jobId).ExecuteDeleteAsync(ct);
        return NoContent();
    }
}
