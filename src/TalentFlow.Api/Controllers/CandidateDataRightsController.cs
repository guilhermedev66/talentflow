using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Candidates;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Api.Controllers;

/// <summary>
/// Data export and deletion request. Deletion in M2 only records a pending request with a 14 day grace period; nothing is
/// deleted, anonymized or revoked here (destructive execution is M8). CandidateProfile/ResumeFile are distinct from the account.
/// </summary>
[Route("api/candidates/me")]
public sealed class CandidateDataRightsController(ApplicationDbContext db, TimeProvider time,
    UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn, CandidateAssessmentQueries assessments, CandidateInterviewQueries interviews) : CandidateControllerBase(db, time)
{
    public sealed record PasswordRequest([Required, StringLength(128)] string Password);
    public sealed record DeletionRequestResponse(Guid Id, string Status, DateTimeOffset RequestedAt, DateTimeOffset? ScheduledFor);

    public sealed record ExportProfile(string FullName, string Headline, string Summary, string? Phone, string? City, string? State,
        string? Country, string Visibility, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
    public sealed record ExportEducation(Guid Id, string Institution, string Degree, string? FieldOfStudy, DateOnly StartDate, DateOnly? EndDate, string? Description);
    public sealed record ExportExperience(Guid Id, string Company, string Title, string? Location, DateOnly StartDate, DateOnly? EndDate, string? Description);
    public sealed record ExportCertification(Guid Id, string Name, string Issuer, DateOnly IssuedOn, DateOnly? ExpiresOn, string? CredentialUrl);
    public sealed record ExportSkill(Guid Id, string Name);
    public sealed record ExportLanguage(Guid Id, string Language, string Level);
    public sealed record ExportLink(Guid Id, string Type, string Url);
    public sealed record ExportResume(Guid Id, string OriginalFileName, string ContentType, long SizeBytes, string Sha256, DateTimeOffset UploadedAt, bool IsCurrent);
    public sealed record ExportResponse(DateTimeOffset GeneratedAt, ExportProfile? Profile, List<ExportEducation> Education,
        List<ExportExperience> Experiences, List<ExportCertification> Certifications, List<ExportSkill> Skills,
        List<ExportLanguage> Languages, List<ExportLink> Links, List<ExportResume> Resumes, List<ExportedAssessment> Assessments, List<ExportedInterview> Interviews);

    [HttpPost("data-export"), EnableRateLimiting("candidate-export")]
    public async Task<IActionResult> Export(PasswordRequest request, CancellationToken ct)
    {
        if (!await ConfirmPasswordAsync(request.Password, "candidate.reauth.failed", ct)) return Reauthenticate();

        var userId = UserId();
        var profile = await Db.CandidateProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, ct);
        ExportResponse result;
        if (profile is null)
        {
            result = new ExportResponse(Time.GetUtcNow(), null, [], [], [], [], [], [], [], await assessments.ExportOwnAsync(userId, ct), await interviews.ExportOwnAsync(userId, ct));
        }
        else
        {
            var id = profile.Id;
            result = new ExportResponse(Time.GetUtcNow(),
                new ExportProfile(profile.FullName, profile.Headline, profile.Summary, profile.Phone, profile.City, profile.State,
                    profile.Country, profile.Visibility.ToString(), profile.CreatedAt, profile.UpdatedAt),
                await Db.Educations.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.StartDate)
                    .Select(x => new ExportEducation(x.Id, x.Institution, x.Degree, x.FieldOfStudy, x.StartDate, x.EndDate, x.Description)).ToListAsync(ct),
                await Db.WorkExperiences.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.StartDate)
                    .Select(x => new ExportExperience(x.Id, x.Company, x.Title, x.Location, x.StartDate, x.EndDate, x.Description)).ToListAsync(ct),
                await Db.Certifications.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.IssuedOn)
                    .Select(x => new ExportCertification(x.Id, x.Name, x.Issuer, x.IssuedOn, x.ExpiresOn, x.CredentialUrl)).ToListAsync(ct),
                await Db.Skills.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.Name)
                    .Select(x => new ExportSkill(x.Id, x.Name)).ToListAsync(ct),
                (await Db.LanguageProficiencies.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.Language).ToListAsync(ct))
                    .Select(x => new ExportLanguage(x.Id, x.Language, x.Level.ToString())).ToList(),
                (await Db.ProfessionalLinks.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.Url).ToListAsync(ct))
                    .Select(x => new ExportLink(x.Id, x.Type.ToString(), x.Url)).ToList(),
                // The global query filter already excludes soft-deleted resumes; StorageKey is never exported.
                (await Db.ResumeFiles.AsNoTracking().Where(x => x.CandidateProfileId == id).OrderBy(x => x.UploadedAt).ToListAsync(ct))
                    .Select(x => new ExportResume(x.Id, x.OriginalFileName, x.ContentType, x.SizeBytes, x.Sha256, x.UploadedAt, x.IsCurrent)).ToList(),
                // M6: the candidate's own submitted answers (never the answer key or a score).
                await assessments.ExportOwnAsync(userId, ct),
                // M7: the candidate's own interviews (when, how long, mode, status), never participants, links or locations.
                await interviews.ExportOwnAsync(userId, ct));
        }

        var now = Time.GetUtcNow();
        var dataRequest = DataRequest.NewCompletedExport(userId, now);
        Db.DataRequests.Add(dataRequest);
        Audit("candidate.data_export", "DataRequest", dataRequest.Id.ToString());
        await Db.SaveChangesAsync(ct);
        return Ok(result);
    }

    [HttpPost("deletion-request"), EnableRateLimiting("candidate-deletion")]
    public async Task<IActionResult> RequestDeletion(PasswordRequest request, CancellationToken ct)
    {
        if (!await ConfirmPasswordAsync(request.Password, "candidate.deletion_request.failed", ct)) return Reauthenticate();

        var userId = UserId();
        var existing = await FindPendingAsync(userId, ct);
        if (existing is not null) return Ok(ToResponse(existing));

        var dataRequest = DataRequest.NewDeletion(userId, Time.GetUtcNow());
        Db.DataRequests.Add(dataRequest);
        Audit("candidate.deletion_request.created", "DataRequest", dataRequest.Id.ToString());
        try
        {
            await Db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Concurrent creation hit the one-pending-deletion-per-user unique index: return the winner (idempotent).
            Db.ChangeTracker.Clear();
            var winner = await FindPendingAsync(userId, ct);
            if (winner is null) return Problem(statusCode: StatusCodes.Status409Conflict, title: "Deletion request could not be recorded.");
            return Ok(ToResponse(winner));
        }
        return Created("/api/candidates/me/deletion-request", ToResponse(dataRequest));
    }

    [HttpDelete("deletion-request"), EnableRateLimiting("candidate-deletion-cancel")]
    public async Task<IActionResult> CancelDeletion(CancellationToken ct)
    {
        var userId = UserId();
        var now = Time.GetUtcNow();
        var pending = await Db.DataRequests.AsNoTracking().SingleOrDefaultAsync(
            r => r.UserId == userId && r.Type == DataRequestType.Deletion && r.Status == DataRequestStatus.Pending, ct);
        if (pending is null) return Missing();
        var changed = await Db.DataRequests.Where(r => r.Id == pending.Id && r.Status == DataRequestStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DataRequestStatus.Cancelled).SetProperty(r => r.CancelledAt, now), ct);
        if (changed != 1) return Missing();
        Audit("candidate.deletion_request.cancelled", "DataRequest", pending.Id.ToString());
        await Db.SaveChangesAsync(ct);
        return NoContent();
    }

    private Task<DataRequest?> FindPendingAsync(Guid userId, CancellationToken ct) =>
        Db.DataRequests.AsNoTracking().SingleOrDefaultAsync(
            r => r.UserId == userId && r.Type == DataRequestType.Deletion
                && (r.Status == DataRequestStatus.Pending || r.Status == DataRequestStatus.Executing || r.Status == DataRequestStatus.Failed), ct);

    /// <summary>Password confirmation with lockout accounting. Failures are audited without the password and create nothing else.</summary>
    private async Task<bool> ConfirmPasswordAsync(string password, string failureAction, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(UserId().ToString());
        var ok = user is not null && user.IsActive
            && (await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true)).Succeeded;
        if (ok) return true;
        Db.ChangeTracker.Clear();
        Audit(failureAction, null, null);
        await Db.SaveChangesAsync(ct);
        return false;
    }

    private IActionResult Reauthenticate() => Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Password confirmation failed.");

    private static DeletionRequestResponse ToResponse(DataRequest r) => new(r.Id, r.Status.ToString(), r.RequestedAt, r.ScheduledFor);
}
