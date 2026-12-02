using Microsoft.EntityFrameworkCore;
using TalentFlow.Domain.Assessments;

namespace TalentFlow.Infrastructure.Persistence;

// ---- candidate-facing projections (M6): explicit fields only; never IsCorrect, Points, score, ids of the organization or of the version ----
public sealed record CandidateOption(Guid Id, int Order, string Text);
public sealed record CandidateQuestion(Guid Id, int Order, string Kind, string Prompt, bool Required, IReadOnlyList<CandidateOption> Options);
public sealed record CandidateAnswer(Guid QuestionId, IReadOnlyList<Guid> SelectedOptionIds, string? Text);
public sealed record CandidateAssessmentSummary(Guid Id, Guid ApplicationId, string JobTitle, string OrganizationName, string Title, string Status,
    DateTimeOffset AssignedAt, DateTimeOffset DueAt, DateTimeOffset? StartedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? SubmittedAt,
    int? TimeLimitMinutes, int QuestionCount);
public sealed record CandidateAssessmentPage(IReadOnlyList<CandidateAssessmentSummary> Items, int Page, int PageSize, bool HasMore);
public sealed record CandidateAssessmentDetail(CandidateAssessmentSummary Summary, string NoticeVersion, uint RowVersion,
    IReadOnlyList<CandidateQuestion>? Questions, IReadOnlyList<CandidateAnswer>? Answers);
public sealed record AssignmentRef(Guid Id, Guid ApplicationId, Guid JobId);
public sealed record ExportedAnswer(string Prompt, string Kind, IReadOnlyList<string> SelectedOptions, string? Text);
public sealed record ExportedAssessment(Guid AssignmentId, string Title, string JobTitle, string OrganizationName, DateTimeOffset SubmittedAt,
    IReadOnlyList<ExportedAnswer> Answers);

/// <summary>
/// The 4th (and last new) entry of the IgnoreQueryFilters allowlist, introduced in M6. A candidate has NO tenant (the same person applies
/// to many organizations), so every candidate read, lock and write of assessment data lives here and is tied to the caller's own user
/// id through Assignment -> Application.CandidateUserId. Nothing here accepts an organization id from the client, and nothing returns an
/// entity. The background expiry is a set-based UPDATE whose WHERE clause carries the state, so it can never overwrite a submission.
/// </summary>
public sealed class CandidateAssessmentQueries(ApplicationDbContext db)
{
    public const int MaxPageSize = 50, MaxDepth = 1000;

    private IQueryable<AssessmentAssignment> OwnAssignments(Guid userId) =>
        from a in db.AssessmentAssignments.IgnoreQueryFilters()
        join app in db.Applications.IgnoreQueryFilters() on a.ApplicationId equals app.Id
        where app.CandidateUserId == userId
        select a;

    /// <summary>The caller's own assignment (null for anyone else's, whatever the organization), resolved only through the application owner.</summary>
    public Task<AssignmentRef?> FindOwnRefAsync(Guid userId, Guid assignmentId, CancellationToken ct) =>
        OwnAssignments(userId).AsNoTracking().Where(a => a.Id == assignmentId)
            .Select(a => new AssignmentRef(a.Id, a.ApplicationId, a.JobId)).FirstOrDefaultAsync(ct);

    /// <summary>Tracked and row-locked (FOR UPDATE) assignment of the given application. The caller already holds Job and Application locks.</summary>
    public Task<AssessmentAssignment?> LockAssignmentAsync(Guid assignmentId, Guid applicationId, CancellationToken ct) =>
        db.AssessmentAssignments.FromSqlInterpolated($"""
                SELECT *, xmin FROM "AssessmentAssignments" WHERE "Id" = {assignmentId} AND "ApplicationId" = {applicationId} FOR UPDATE
                """).IgnoreQueryFilters().FirstOrDefaultAsync(ct);

    public Task<QuestionnaireVersion?> GetVersionAsync(Guid versionId, CancellationToken ct) =>
        db.QuestionnaireVersions.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, ct);

    /// <summary>The frozen content (with the answer key) used ONLY for validation and scoring inside the submit transaction.</summary>
    public async Task<IReadOnlyList<FrozenQuestion>> LoadFrozenAsync(Guid versionId, CancellationToken ct)
    {
        var questions = await db.Questions.IgnoreQueryFilters().AsNoTracking().Where(q => q.VersionId == versionId).OrderBy(q => q.Order).ToListAsync(ct);
        var options = await db.QuestionOptions.IgnoreQueryFilters().AsNoTracking().Where(o => o.VersionId == versionId).ToListAsync(ct);
        var byQuestion = options.GroupBy(o => o.QuestionId).ToDictionary(g => g.Key, g => (IReadOnlyList<FrozenOption>)g.OrderBy(o => o.Order)
            .Select(o => new FrozenOption(o.Id, o.Order, o.IsCorrect)).ToList());
        return questions.Select(q => new FrozenQuestion(q.Id, q.Kind, q.Required, q.Points, byQuestion.GetValueOrDefault(q.Id) ?? [])).ToList();
    }

    /// <summary>Set-based removal of the candidate's saved answers. Only the service calls it, under the assignment lock and in progress.</summary>
    public async Task DeleteAnswersAsync(Guid assignmentId, CancellationToken ct)
    {
        await db.AssessmentAnswerOptions.IgnoreQueryFilters().Where(o => db.AssessmentAnswers.IgnoreQueryFilters().Any(a => a.Id == o.AnswerId && a.AssignmentId == assignmentId))
            .ExecuteDeleteAsync(ct);
        await db.AssessmentAnswers.IgnoreQueryFilters().Where(a => a.AssignmentId == assignmentId).ExecuteDeleteAsync(ct);
    }

    // ===================== background / lazy expiry =====================

    /// <summary>
    /// Expires (in batches) Pending assignments past DueAt and InProgress ones past their hard deadline, and deletes their saved answers.
    /// The state is part of the UPDATE's WHERE clause and locked rows are skipped, so a concurrent submit always wins and Expired never
    /// overwrites Submitted. Returns the number of assignments expired.
    /// </summary>
    public Task<int> ExpireDueAsync(DateTimeOffset now, int take, CancellationToken ct) => ExpireAsync(now, take, null, null, ct);

    /// <summary>Same, restricted to one assignment (the lazy check done on reads).</summary>
    public Task<int> ExpireIfDueAsync(Guid assignmentId, DateTimeOffset now, CancellationToken ct) => ExpireAsync(now, 1, assignmentId, null, ct);

    /// <summary>Lazy expiry done on a candidate's list read: ONLY that candidate's own assignments (never other candidates or organizations; the global batch is the background service's).</summary>
    public Task<int> ExpireOwnDueAsync(Guid candidateUserId, DateTimeOffset now, int take, CancellationToken ct) => ExpireAsync(now, take, null, candidateUserId, ct);

    private async Task<int> ExpireAsync(DateTimeOffset now, int take, Guid? only, Guid? candidate, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        // Two statements (not "param IS NULL OR ...") so PostgreSQL never has to infer the type of a NULL parameter.
        var ids = only is { } one
            ? await db.Database.SqlQuery<Guid>($"""
                UPDATE "AssessmentAssignments" SET "Status" = 'Expired', "ExpiredAt" = {now}
                WHERE "Id" IN (
                    SELECT "Id" FROM "AssessmentAssignments"
                    WHERE "Id" = {one}
                      AND (("Status" = 'Pending' AND "DueAt" < {now}) OR ("Status" = 'InProgress' AND COALESCE("SubmitDeadline", "DueAt") < {now}))
                    FOR UPDATE SKIP LOCKED)
                RETURNING "Id" AS "Value"
                """).ToListAsync(ct)
            : candidate is { } owner
            ? await db.Database.SqlQuery<Guid>($"""
                UPDATE "AssessmentAssignments" SET "Status" = 'Expired', "ExpiredAt" = {now}
                WHERE "Id" IN (
                    SELECT a."Id" FROM "AssessmentAssignments" a
                    JOIN "Applications" ap ON ap."Id" = a."ApplicationId"
                    WHERE ap."CandidateUserId" = {owner}
                      AND ((a."Status" = 'Pending' AND a."DueAt" < {now}) OR (a."Status" = 'InProgress' AND COALESCE(a."SubmitDeadline", a."DueAt") < {now}))
                    ORDER BY a."DueAt" LIMIT {take} FOR UPDATE OF a SKIP LOCKED)
                RETURNING "Id" AS "Value"
                """).ToListAsync(ct)
            : await db.Database.SqlQuery<Guid>($"""
                UPDATE "AssessmentAssignments" SET "Status" = 'Expired', "ExpiredAt" = {now}
                WHERE "Id" IN (
                    SELECT "Id" FROM "AssessmentAssignments"
                    WHERE (("Status" = 'Pending' AND "DueAt" < {now}) OR ("Status" = 'InProgress' AND COALESCE("SubmitDeadline", "DueAt") < {now}))
                    ORDER BY "DueAt" LIMIT {take} FOR UPDATE SKIP LOCKED)
                RETURNING "Id" AS "Value"
                """).ToListAsync(ct);
        if (ids.Count > 0)
        {
            await db.AssessmentAnswerOptions.IgnoreQueryFilters().Where(o => db.AssessmentAnswers.IgnoreQueryFilters().Any(a => a.Id == o.AnswerId && ids.Contains(a.AssignmentId)))
                .ExecuteDeleteAsync(ct);
            await db.AssessmentAnswers.IgnoreQueryFilters().Where(a => ids.Contains(a.AssignmentId)).ExecuteDeleteAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return ids.Count;
    }

    // ===================== candidate views =====================

    // A class with initializers (not a positional record) so EF can keep composing Where/OrderBy after the projection.
    private sealed class Row
    {
        public Guid Id { get; init; }
        public Guid ApplicationId { get; init; }
        public string JobTitle { get; init; } = string.Empty;
        public string OrganizationName { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public AssignmentStatus Status { get; init; }
        public DateTimeOffset AssignedAt { get; init; }
        public DateTimeOffset DueAt { get; init; }
        public DateTimeOffset? StartedAt { get; init; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public DateTimeOffset? SubmittedAt { get; init; }
        public int? TimeLimit { get; init; }
        public Guid VersionId { get; init; }
    }

    private IQueryable<Row> Rows(Guid userId) =>
        from a in db.AssessmentAssignments.IgnoreQueryFilters().AsNoTracking()
        join app in db.Applications.IgnoreQueryFilters().AsNoTracking() on a.ApplicationId equals app.Id
        join v in db.QuestionnaireVersions.IgnoreQueryFilters().AsNoTracking() on a.VersionId equals v.Id
        where app.CandidateUserId == userId
        select new Row
        {
            Id = a.Id, ApplicationId = a.ApplicationId, JobTitle = app.JobTitleSnapshot, OrganizationName = app.OrganizationNameSnapshot, Title = v.Title,
            Status = a.Status, AssignedAt = a.AssignedAt, DueAt = a.DueAt, StartedAt = a.StartedAt, ExpiresAt = a.ExpiresAt, SubmittedAt = a.SubmittedAt,
            TimeLimit = v.TimeLimitMinutes, VersionId = a.VersionId
        };

    private async Task<Dictionary<Guid, int>> QuestionCountsAsync(IReadOnlyCollection<Guid> versionIds, CancellationToken ct) =>
        await db.Questions.IgnoreQueryFilters().AsNoTracking().Where(q => versionIds.Contains(q.VersionId)).GroupBy(q => q.VersionId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);

    private static CandidateAssessmentSummary ToSummary(Row r, int questions) =>
        new(r.Id, r.ApplicationId, r.JobTitle, r.OrganizationName, r.Title, r.Status.ToString(), r.AssignedAt, r.DueAt, r.StartedAt, r.ExpiresAt, r.SubmittedAt,
            r.TimeLimit, questions);

    public async Task<CandidateAssessmentPage> ListOwnAsync(Guid userId, int page, int pageSize, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var rows = await Rows(userId).OrderByDescending(r => r.AssignedAt).ThenBy(r => r.Id).Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        var pageRows = rows.Take(pageSize).ToList();
        var counts = await QuestionCountsAsync(pageRows.Select(r => r.VersionId).Distinct().ToList(), ct);
        return new CandidateAssessmentPage(pageRows.Select(r => ToSummary(r, counts.GetValueOrDefault(r.VersionId))).ToList(), page, pageSize, rows.Count > pageSize);
    }

    /// <summary>
    /// One of the caller's own assignments. Pending/Expired/Cancelled: metadata only. InProgress: the questions (no key, no points) and the
    /// saved draft. Submitted: only the caller's own answers. Never a score.
    /// </summary>
    public async Task<CandidateAssessmentDetail?> GetOwnAsync(Guid userId, Guid assignmentId, CancellationToken ct)
    {
        var row = await Rows(userId).Where(r => r.Id == assignmentId).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        var meta = await db.AssessmentAssignments.IgnoreQueryFilters().AsNoTracking().Where(a => a.Id == assignmentId)
            .Select(a => new { a.RowVersion, a.NoticeVersion }).FirstAsync(ct);
        var count = (await QuestionCountsAsync([row.VersionId], ct)).GetValueOrDefault(row.VersionId);

        IReadOnlyList<CandidateQuestion>? questions = null;
        IReadOnlyList<CandidateAnswer>? answers = null;
        if (row.Status is AssignmentStatus.InProgress)
        {
            var qs = await db.Questions.IgnoreQueryFilters().AsNoTracking().Where(q => q.VersionId == row.VersionId).OrderBy(q => q.Order).ToListAsync(ct);
            var opts = await db.QuestionOptions.IgnoreQueryFilters().AsNoTracking().Where(o => o.VersionId == row.VersionId).ToListAsync(ct);
            var byQuestion = opts.GroupBy(o => o.QuestionId).ToDictionary(g => g.Key, g => (IReadOnlyList<CandidateOption>)g.OrderBy(o => o.Order)
                .Select(o => new CandidateOption(o.Id, o.Order, o.Text)).ToList());
            questions = qs.Select(q => new CandidateQuestion(q.Id, q.Order, q.Kind.ToString(), q.Prompt, q.Required, byQuestion.GetValueOrDefault(q.Id) ?? [])).ToList();
        }
        if (row.Status is AssignmentStatus.InProgress or AssignmentStatus.Submitted) answers = await LoadAnswersAsync(assignmentId, ct);
        return new CandidateAssessmentDetail(ToSummary(row, count), meta.NoticeVersion ?? AssessmentLimits.NoticeVersion, meta.RowVersion, questions, answers);
    }

    private async Task<IReadOnlyList<CandidateAnswer>> LoadAnswersAsync(Guid assignmentId, CancellationToken ct)
    {
        var answers = await db.AssessmentAnswers.IgnoreQueryFilters().AsNoTracking().Where(a => a.AssignmentId == assignmentId).ToListAsync(ct);
        var ids = answers.Select(a => a.Id).ToList();
        var chosen = await db.AssessmentAnswerOptions.IgnoreQueryFilters().AsNoTracking().Where(o => ids.Contains(o.AnswerId)).ToListAsync(ct);
        return answers.Select(a => new CandidateAnswer(a.QuestionId, chosen.Where(o => o.AnswerId == a.Id).Select(o => o.OptionId).ToList(), a.Text)).ToList();
    }

    /// <summary>The caller's own submitted answers for the data-subject export (no key, no score).</summary>
    public async Task<List<ExportedAssessment>> ExportOwnAsync(Guid userId, CancellationToken ct)
    {
        var rows = await Rows(userId).Where(r => r.Status == AssignmentStatus.Submitted).OrderBy(r => r.SubmittedAt).ToListAsync(ct);
        var result = new List<ExportedAssessment>();
        foreach (var r in rows)
        {
            var questions = await db.Questions.IgnoreQueryFilters().AsNoTracking().Where(q => q.VersionId == r.VersionId).ToDictionaryAsync(q => q.Id, ct);
            var options = await db.QuestionOptions.IgnoreQueryFilters().AsNoTracking().Where(o => o.VersionId == r.VersionId).ToDictionaryAsync(o => o.Id, ct);
            var answers = await LoadAnswersAsync(r.Id, ct);
            result.Add(new ExportedAssessment(r.Id, r.Title, r.JobTitle, r.OrganizationName, r.SubmittedAt!.Value,
                answers.Where(a => questions.ContainsKey(a.QuestionId)).Select(a => new ExportedAnswer(questions[a.QuestionId].Prompt, questions[a.QuestionId].Kind.ToString(),
                    a.SelectedOptionIds.Where(options.ContainsKey).Select(id => options[id].Text).ToList(), a.Text)).ToList()));
        }
        return result;
    }
}
