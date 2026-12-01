using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentFlow.Domain;
using TalentFlow.Domain.Assessments;
using TalentFlow.Domain.Jobs;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public enum QuestionnaireOutcome
{
    Done, NotFound, PreconditionRequired, PreconditionFailed, NotDraft, NotPublished, DraftExists, LimitReached, Archived, Conflict
}

public sealed record VersionContent(QuestionnaireVersion Version, IReadOnlyList<Question> Questions, IReadOnlyList<QuestionOption> Options);
public sealed record QuestionnaireResult(QuestionnaireOutcome Outcome, Questionnaire? Questionnaire = null, VersionContent? Content = null);

/// <summary>
/// Questionnaire and version management. Every mutation is one transaction. Lock order (docs/SECURITY.md): Questionnaire -> Version.
/// Answers: 404 (hierarchy) -> 428/412 (If-Match on the version) -> 409 (state) -> 400 (content). A Draft's content is replaced as a whole with
/// set-based statements under the version lock (the change tracker never updates content). Published content never changes.
/// </summary>
public sealed class QuestionnaireService(ApplicationDbContext db, TimeProvider time)
{
    public async Task<QuestionnaireResult> CreateAsync(Guid orgId, Guid actor, string? title, int? timeLimitMinutes,
        IReadOnlyList<QuestionDraft>? content, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Lock order: Organizations (first, like JobsController.Create) -> Questionnaire. It serializes the cap and re-validates the actor.
        if (await db.Organizations.FromSqlInterpolated($"SELECT * FROM \"Organizations\" WHERE \"Id\" = {orgId} AND \"IsActive\" = TRUE FOR UPDATE").SingleOrDefaultAsync(ct) is null
            || !await ActorAllowedAsync(orgId, actor, adminOnly: false, ct))
            return new(QuestionnaireOutcome.NotFound);
        if (await db.Questionnaires.CountAsync(q => q.OrganizationId == orgId && q.ArchivedAt == null, ct) >= AssessmentLimits.MaxQuestionnairesPerOrganization)
            return new(QuestionnaireOutcome.LimitReached);
        var questionnaire = new Questionnaire(orgId, actor, title, now);
        var version = new QuestionnaireVersion(questionnaire, 1, questionnaire.Title, timeLimitMinutes, now);
        var (questions, options) = QuestionnaireRules.Build(version, content ?? []);
        db.Questionnaires.Add(questionnaire); db.QuestionnaireVersions.Add(version);
        db.Questions.AddRange(questions); db.QuestionOptions.AddRange(options);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.questionnaire.created", "Questionnaire", questionnaire.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException e) when (IsUnique(e)) { return new(QuestionnaireOutcome.Conflict); }
        return new(QuestionnaireOutcome.Done, questionnaire, new VersionContent(version, questions, options));
    }

    /// <summary>A new Draft copied from the latest version (or empty when none exists). Only one Draft at a time, at most 20 versions.</summary>
    public async Task<QuestionnaireResult> CreateDraftAsync(Guid orgId, Guid questionnaireId, Guid actor, Guid? copyFromVersionId, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActorIsMemberAsync(orgId, actor, ct)) return new(QuestionnaireOutcome.NotFound);
        var questionnaire = await LockQuestionnaireAsync(orgId, questionnaireId, ct);
        if (questionnaire is null || !await ActorAllowedAsync(orgId, actor, adminOnly: false, ct)) return new(QuestionnaireOutcome.NotFound);
        // The Draft is a copy (with the key) of a sibling version: refuse it for anyone taking ANY version of this questionnaire. Decided here, under
        // the questionnaire lock, so an assignment that commits while this request waits is seen.
        if (await db.TakesQuestionnaireAsync(actor, questionnaireId, ct)) return new(QuestionnaireOutcome.NotFound);
        if (questionnaire.ArchivedAt is not null) return new(QuestionnaireOutcome.Archived);
        var versions = await db.QuestionnaireVersions.AsNoTracking().Where(v => v.QuestionnaireId == questionnaireId).OrderBy(v => v.Number).ToListAsync(ct);
        if (versions.Any(v => v.Status == QuestionnaireVersionStatus.Draft)) return new(QuestionnaireOutcome.DraftExists);
        if (versions.Count >= AssessmentLimits.MaxVersionsPerQuestionnaire) return new(QuestionnaireOutcome.LimitReached);

        var source = copyFromVersionId is { } id ? versions.FirstOrDefault(v => v.Id == id) : versions.LastOrDefault();
        if (copyFromVersionId is not null && source is null) return new(QuestionnaireOutcome.NotFound);
        var drafts = source is null ? [] : await DraftsOfAsync(source.Id, ct);
        var version = new QuestionnaireVersion(questionnaire, (versions.Count == 0 ? 0 : versions.Max(v => v.Number)) + 1, source?.Title ?? questionnaire.Title,
            source?.TimeLimitMinutes, now);
        var (questions, options) = QuestionnaireRules.Build(version, drafts);
        db.QuestionnaireVersions.Add(version); db.Questions.AddRange(questions); db.QuestionOptions.AddRange(options);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.version.created", "QuestionnaireVersion", version.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateException e) when (IsUnique(e)) { return new(QuestionnaireOutcome.DraftExists); }
        return new(QuestionnaireOutcome.Done, questionnaire, new VersionContent(version, questions, options));
    }

    /// <summary>Replaces title, time limit and the complete content of a Draft.</summary>
    public async Task<QuestionnaireResult> ReplaceDraftAsync(Guid orgId, Guid questionnaireId, Guid versionId, Guid actor, uint? ifMatch, string? title,
        int? timeLimitMinutes, Func<IReadOnlyList<QuestionDraft>?> contentFactory, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActorIsMemberAsync(orgId, actor, ct)) return new(QuestionnaireOutcome.NotFound);
        var (version, archived) = await LockVersionAsync(orgId, questionnaireId, versionId, ct);
        if (version is null || !await ActorAllowedAsync(orgId, actor, adminOnly: false, ct)
            || await db.TakesQuestionnaireAsync(actor, questionnaireId, ct)) return new(QuestionnaireOutcome.NotFound);
        if (ifMatch is null) return new(QuestionnaireOutcome.PreconditionRequired);
        if (version.RowVersion != ifMatch) return new(QuestionnaireOutcome.PreconditionFailed);
        if (archived) return new(QuestionnaireOutcome.Archived);
        if (version.Status != QuestionnaireVersionStatus.Draft) return new(QuestionnaireOutcome.NotDraft);

        var content = contentFactory();   // 400 only now
        version.SetMetadata(title, timeLimitMinutes, now);
        var (questions, options) = QuestionnaireRules.Build(version, content ?? []);
        await DeleteContentAsync(versionId, ct);
        db.Questions.AddRange(questions); db.QuestionOptions.AddRange(options);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.version.updated", "QuestionnaireVersion", version.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(QuestionnaireOutcome.PreconditionFailed); }
        return new(QuestionnaireOutcome.Done, null, new VersionContent(version, questions, options));
    }

    public async Task<QuestionnaireResult> DiscardDraftAsync(Guid orgId, Guid questionnaireId, Guid versionId, Guid actor, uint? ifMatch, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActorIsMemberAsync(orgId, actor, ct)) return new(QuestionnaireOutcome.NotFound);
        var (version, _) = await LockVersionAsync(orgId, questionnaireId, versionId, ct);
        if (version is null || !await ActorAllowedAsync(orgId, actor, adminOnly: false, ct)) return new(QuestionnaireOutcome.NotFound);
        if (ifMatch is null) return new(QuestionnaireOutcome.PreconditionRequired);
        if (version.RowVersion != ifMatch) return new(QuestionnaireOutcome.PreconditionFailed);
        if (version.Status != QuestionnaireVersionStatus.Draft) return new(QuestionnaireOutcome.NotDraft);
        await DeleteContentAsync(versionId, ct);
        db.QuestionnaireVersions.Remove(version);
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.version.discarded", "QuestionnaireVersion", version.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(QuestionnaireOutcome.PreconditionFailed); }
        return new(QuestionnaireOutcome.Done);
    }

    public Task<QuestionnaireResult> PublishAsync(Guid orgId, Guid questionnaireId, Guid versionId, Guid actor, uint? ifMatch, string? ip, CancellationToken ct) =>
        TransitionAsync(orgId, questionnaireId, versionId, actor, ifMatch, ip, "assessment.version.published", async (version, now) =>
        {
            var drafts = await DraftsOfAsync(version.Id, ct);
            version.Publish(drafts, now);
        }, rejectArchived: true, ct);

    public Task<QuestionnaireResult> RetireAsync(Guid orgId, Guid questionnaireId, Guid versionId, Guid actor, uint? ifMatch, string? ip, CancellationToken ct) =>
        TransitionAsync(orgId, questionnaireId, versionId, actor, ifMatch, ip, "assessment.version.retired", (version, now) =>
        {
            version.Retire(now);
            return Task.CompletedTask;
        }, rejectArchived: false, ct);

    public async Task<QuestionnaireResult> ArchiveAsync(Guid orgId, Guid questionnaireId, Guid actor, string? ip, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActorIsMemberAsync(orgId, actor, ct)) return new(QuestionnaireOutcome.NotFound);
        var questionnaire = await LockQuestionnaireAsync(orgId, questionnaireId, ct);
        if (questionnaire is null || !await ActorAllowedAsync(orgId, actor, adminOnly: true, ct)) return new(QuestionnaireOutcome.NotFound);
        if (questionnaire.ArchivedAt is null)
        {
            questionnaire.Archive(now);
            db.AuditEvents.Add(new AuditEvent(now, actor, orgId, "assessment.questionnaire.archived", "Questionnaire", questionnaire.Id.ToString(), ip));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(QuestionnaireOutcome.Done, questionnaire);
    }

    private async Task<QuestionnaireResult> TransitionAsync(Guid orgId, Guid questionnaireId, Guid versionId, Guid actor, uint? ifMatch, string? ip, string audit,
        Func<QuestionnaireVersion, DateTimeOffset, Task> change, bool rejectArchived, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActorIsMemberAsync(orgId, actor, ct)) return new(QuestionnaireOutcome.NotFound);
        var (version, archived) = await LockVersionAsync(orgId, questionnaireId, versionId, ct);
        if (version is null || !await ActorAllowedAsync(orgId, actor, adminOnly: true, ct)) return new(QuestionnaireOutcome.NotFound);   // role re-read AFTER the lock
        if (ifMatch is null) return new(QuestionnaireOutcome.PreconditionRequired);
        if (version.RowVersion != ifMatch) return new(QuestionnaireOutcome.PreconditionFailed);
        if (archived && rejectArchived) return new(QuestionnaireOutcome.Archived);
        try { await change(version, now); }
        catch (AssessmentStateException e) when (e.Code == "version_not_draft") { return new(QuestionnaireOutcome.NotDraft); }
        catch (AssessmentStateException e) when (e.Code == "version_not_published") { return new(QuestionnaireOutcome.NotPublished); }
        db.AuditEvents.Add(new AuditEvent(now, actor, orgId, audit, "QuestionnaireVersion", version.Id.ToString(), ip));
        try { await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(QuestionnaireOutcome.PreconditionFailed); }
        return new(QuestionnaireOutcome.Done, null, new VersionContent(version, [], []));
    }

    // ---------------------------------------------------------------------------------------------------------------------------

    private async Task<bool> ActorIsMemberAsync(Guid orgId, Guid actor, CancellationToken ct) =>
        await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)
        && await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null, ct);

    /// <summary>
    /// Authorization re-read AFTER the row lock (the request may have waited on it while the actor was demoted or removed). Under READ COMMITTED
    /// a statement issued once the lock is held sees the committed change. <paramref name="adminOnly"/> is the publish/retire/archive rule.
    /// </summary>
    private async Task<bool> ActorAllowedAsync(Guid orgId, Guid actor, bool adminOnly, CancellationToken ct) =>
        await db.Organizations.AnyAsync(o => o.Id == orgId && o.IsActive, ct)
        && await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == actor && m.RemovedAt == null
            && (!adminOnly || m.Role == OrganizationRole.OrganizationAdmin), ct);

    private Task<Questionnaire?> LockQuestionnaireAsync(Guid orgId, Guid questionnaireId, CancellationToken ct) =>
        db.Questionnaires.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Questionnaires" WHERE "Id" = {questionnaireId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).FirstOrDefaultAsync(ct);

    /// <summary>Questionnaire (FOR SHARE: it only has to stay un-archived/present) then Version FOR UPDATE, both by (child.Id, parent.Id, org).</summary>
    private async Task<(QuestionnaireVersion? Version, bool Archived)> LockVersionAsync(Guid orgId, Guid questionnaireId, Guid versionId, CancellationToken ct)
    {
        var parent = await db.Questionnaires.FromSqlInterpolated($"""
                SELECT *, xmin FROM "Questionnaires" WHERE "Id" = {questionnaireId} AND "OrganizationId" = {orgId} FOR SHARE
                """).AsNoTracking().FirstOrDefaultAsync(ct);
        if (parent is null) return (null, false);
        var version = await db.QuestionnaireVersions.FromSqlInterpolated($"""
                SELECT *, xmin FROM "QuestionnaireVersions" WHERE "Id" = {versionId} AND "QuestionnaireId" = {questionnaireId} AND "OrganizationId" = {orgId} FOR UPDATE
                """).FirstOrDefaultAsync(ct);
        return (version, parent.ArchivedAt is not null);
    }

    private async Task<IReadOnlyList<QuestionDraft>> DraftsOfAsync(Guid versionId, CancellationToken ct)
    {
        var questions = await db.Questions.AsNoTracking().Where(q => q.VersionId == versionId).ToListAsync(ct);
        var options = await db.QuestionOptions.AsNoTracking().Where(o => o.VersionId == versionId).ToListAsync(ct);
        return QuestionnaireRules.ToDrafts(questions, options);
    }

    /// <summary>Set-based removal of a Draft's content (the caller holds the version lock and verified it is a Draft).</summary>
    private async Task DeleteContentAsync(Guid versionId, CancellationToken ct)
    {
        await db.QuestionOptions.Where(o => o.VersionId == versionId).ExecuteDeleteAsync(ct);
        await db.Questions.Where(q => q.VersionId == versionId).ExecuteDeleteAsync(ct);
    }

    private static bool IsUnique(DbUpdateException e) => e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
