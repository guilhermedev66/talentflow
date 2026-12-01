using Microsoft.EntityFrameworkCore;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

/// <summary>
/// The conflict-of-interest rule of M6, in ONE place: whoever is the candidate of an application that was given ANY version of a questionnaire
/// (even only Pending) must not read, clone or edit the content, the answer key or the points of ANY version of that questionnaire, nor read
/// a peer's answers/score of it: versions are copies of each other, so guarding a single version id is not enough. The tenant filter scopes
/// the lookup to the caller's organization. Services call it INSIDE their transaction, after the questionnaire lock.
/// </summary>
public static class AssessmentAccessRules
{
    public static Task<bool> TakesQuestionnaireAsync(this ApplicationDbContext db, Guid actor, Guid questionnaireId, CancellationToken ct) =>
        db.AssessmentAssignments.AsNoTracking().AnyAsync(a =>
            db.QuestionnaireVersions.Any(v => v.Id == a.VersionId && v.QuestionnaireId == questionnaireId)
            && db.Applications.Any(x => x.Id == a.ApplicationId && x.CandidateUserId == actor), ct);

    /// <summary>Same rule, starting from a version id (null when the version does not exist in the tenant).</summary>
    public static async Task<bool> TakesQuestionnaireOfVersionAsync(this ApplicationDbContext db, Guid actor, Guid versionId, CancellationToken ct)
    {
        var questionnaireId = await db.QuestionnaireVersions.AsNoTracking().Where(v => v.Id == versionId).Select(v => (Guid?)v.QuestionnaireId).FirstOrDefaultAsync(ct);
        return questionnaireId is { } id && await db.TakesQuestionnaireAsync(actor, id, ct);
    }
}
