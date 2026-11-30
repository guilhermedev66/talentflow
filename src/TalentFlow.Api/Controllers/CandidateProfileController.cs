using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

[Route("api/candidates/me/profile")]
public sealed class CandidateProfileController(ApplicationDbContext db, TimeProvider time) : CandidateControllerBase(db, time)
{
    /// <summary>Explicit allowlist DTO: no ids of other entities, no user id.</summary>
    public sealed record ProfileRequest(string? FullName, string? Headline, string? Summary, string? Phone, string? City,
        string? State, string? Country, string? Visibility);
    public sealed record ProfileResponse(Guid Id, string FullName, string Headline, string Summary, string? Phone, string? City,
        string? State, string? Country, string Visibility, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var userId = UserId();
        var profile = await Db.CandidateProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile is null) return Missing();
        SetETag(profile);
        return Ok(ToResponse(profile));
    }

    [HttpPut, EnableRateLimiting("candidate-write")]
    public async Task<IActionResult> Put(ProfileRequest request, CancellationToken ct)
    {
        if (!TryVisibility(request.Visibility, out var visibility))
            return Invalid(new CandidateValidationException("visibility", "visibility is invalid."));

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var profile = await LockProfileAsync(ct);
        var created = profile is null;
        try
        {
            if (profile is null)
            {
                profile = new CandidateProfile(UserId(), Time.GetUtcNow());
                profile.Update(request.FullName, request.Headline, request.Summary, request.Phone, request.City, request.State,
                    request.Country, visibility, Time.GetUtcNow());
                Db.CandidateProfiles.Add(profile);
            }
            else
            {
                var header = Request.Headers.IfMatch.ToString();
                if (string.IsNullOrWhiteSpace(header))
                    return Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "If-Match header is required.");
                if (!TryParseETag(header, out var expected) || expected != profile.RowVersion)
                    return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The profile was modified by another request.");
                profile.Update(request.FullName, request.Headline, request.Summary, request.Phone, request.City, request.State,
                    request.Country, visibility, Time.GetUtcNow());
            }
        }
        catch (CandidateValidationException e) { return Invalid(e); }

        Audit(created ? "candidate.profile.created" : "candidate.profile.updated", "CandidateProfile", profile.Id.ToString());
        try
        {
            await Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "The profile was modified by another request.");
        }
        catch (DbUpdateException) when (created)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Profile already exists.");
        }

        SetETag(profile);
        return created
            ? Created("/api/candidates/me/profile", ToResponse(profile))
            : Ok(ToResponse(profile));
    }

    private void SetETag(CandidateProfile profile) =>
        Response.Headers.ETag = $"\"{profile.RowVersion.ToString(CultureInfo.InvariantCulture)}\"";

    private static bool TryParseETag(string header, out uint value)
    {
        var text = header.Trim();
        if (text.StartsWith("W/", StringComparison.Ordinal)) text = text[2..];
        text = text.Trim('"');
        return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryVisibility(string? text, out ProfileVisibility visibility)
    {
        visibility = ProfileVisibility.Private;
        if (string.IsNullOrWhiteSpace(text)) return true;
        return Enum.TryParse(text, true, out visibility) && Enum.IsDefined(visibility) && !int.TryParse(text, out _);
    }

    private static ProfileResponse ToResponse(CandidateProfile p) => new(p.Id, p.FullName, p.Headline, p.Summary, p.Phone, p.City,
        p.State, p.Country, p.Visibility.ToString(), p.CreatedAt, p.UpdatedAt);
}
