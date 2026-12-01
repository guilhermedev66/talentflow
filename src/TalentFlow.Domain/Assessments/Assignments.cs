using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.Domain.Assessments;

/// <summary>
/// An assessment given to ONE application (frozen version). Lifecycle: Pending -> InProgress -> Submitted; Pending|InProgress ->
/// Expired|Cancelled; everything else is terminal. All times come from the server clock. The candidate never receives a score.
/// </summary>
public sealed class AssessmentAssignment : ITenantEntity
{
    private AssessmentAssignment() { }

    /// <summary>Creates a Pending assignment. The caller already checked the stage, the job status and the limits.</summary>
    public static AssessmentAssignment Create(JobApplication application, Guid stageId, QuestionnaireVersion version, Guid assignedByUserId,
        int dueInDays, DateTimeOffset now)
    {
        if (application.Status != ApplicationStatus.Active) throw new AssessmentStateException("application_not_active", "The application is not active.");
        version.EnsureAssignable();
        if (dueInDays < AssessmentLimits.MinDueDays || dueInDays > AssessmentLimits.MaxDueDays)
            throw new AssessmentValidationException("dueInDays", $"dueInDays must be between {AssessmentLimits.MinDueDays} and {AssessmentLimits.MaxDueDays}.");
        if (assignedByUserId == Guid.Empty || stageId == Guid.Empty) throw new ArgumentException("Actor and stage are required.");
        return new AssessmentAssignment
        {
            Id = Guid.NewGuid(), OrganizationId = application.OrganizationId, JobId = application.JobId, ApplicationId = application.Id,
            StageId = stageId, VersionId = version.Id, AssignedByUserId = assignedByUserId, AssignedAt = now, DueAt = now.AddDays(dueInDays),
            Status = AssignmentStatus.Pending
        };
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid JobId { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid StageId { get; private set; }
    public Guid VersionId { get; private set; }
    public Guid AssignedByUserId { get; private set; }
    public DateTimeOffset AssignedAt { get; private set; }
    public DateTimeOffset DueAt { get; private set; }
    public AssignmentStatus Status { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    /// <summary>Nominal end shown to the candidate: min(DueAt, StartedAt + time limit). Set once at start.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }
    /// <summary>Hard server deadline: the nominal end plus the 30 s tolerance ONLY when the time limit (not DueAt) is what ends it.</summary>
    public DateTimeOffset? SubmitDeadline { get; private set; }
    public DateTimeOffset? DraftSavedAt { get; private set; }
    public DateTimeOffset? SubmittedAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? ExpiredAt { get; private set; }
    public string? NoticeVersion { get; private set; }
    public DateTimeOffset? NoticeAcceptedAt { get; private set; }
    public string? SubmitIdempotencyKey { get; private set; }
    public string? SubmitBodyHash { get; private set; }
    public uint RowVersion { get; private set; }

    public bool IsOpen => Status is AssignmentStatus.Pending or AssignmentStatus.InProgress;

    /// <summary>True when the clock passed the point after which nothing may be accepted.</summary>
    public bool IsPastDeadline(DateTimeOffset now) => Status switch
    {
        AssignmentStatus.Pending => now > DueAt,
        AssignmentStatus.InProgress => now > (SubmitDeadline ?? DueAt),
        _ => false
    };

    /// <summary>
    /// Starts the clock. Idempotent: a repeated start returns false and never moves StartedAt/ExpiresAt. The notice must be accepted.
    /// </summary>
    public bool Start(int? timeLimitMinutes, bool noticeAccepted, DateTimeOffset now)
    {
        if (Status == AssignmentStatus.InProgress && !IsPastDeadline(now)) return false;
        if (Status == AssignmentStatus.Pending && now > DueAt) throw new AssessmentStateException("assessment_expired", "The assessment has expired.");
        if (Status == AssignmentStatus.InProgress) throw new AssessmentStateException("assessment_expired", "The assessment has expired.");
        if (Status != AssignmentStatus.Pending) throw StateFor(Status);
        if (!noticeAccepted) throw new AssessmentValidationException("acceptNotice", "The notice must be accepted to start.");
        StartedAt = now;
        NoticeVersion = AssessmentLimits.NoticeVersion; NoticeAcceptedAt = now;
        var byLimit = timeLimitMinutes is { } m ? now.AddMinutes(m) : (DateTimeOffset?)null;
        if (byLimit is { } limit && limit < DueAt)
        {
            ExpiresAt = limit;
            SubmitDeadline = limit + AssessmentLimits.TimeLimitTolerance < DueAt ? limit + AssessmentLimits.TimeLimitTolerance : DueAt;
        }
        else { ExpiresAt = DueAt; SubmitDeadline = DueAt; }
        Status = AssignmentStatus.InProgress;
        return true;
    }

    /// <summary>Guard for saving a draft and for submitting: in progress and inside the hard deadline.</summary>
    public void EnsureAnswerable(DateTimeOffset now)
    {
        if (Status == AssignmentStatus.Pending) throw new AssessmentStateException("assessment_not_started", "The assessment was not started.");
        if (Status != AssignmentStatus.InProgress) throw StateFor(Status);
        if (IsPastDeadline(now)) throw new AssessmentStateException("assessment_expired", "The assessment has expired.");
    }

    public void SaveDraft(DateTimeOffset now)
    {
        EnsureAnswerable(now);
        DraftSavedAt = DraftSavedAt is { } last && now <= last ? last.AddTicks(10) : now;
    }

    public void Submit(DateTimeOffset now, string? idempotencyKey, string? bodyHash)
    {
        EnsureAnswerable(now);
        if (idempotencyKey is { Length: > AssessmentLimits.MaxIdempotencyKeyLength } || (idempotencyKey?.Any(char.IsControl) ?? false))
            throw new AssessmentValidationException("idempotencyKey", "Idempotency-Key is invalid.");
        Status = AssignmentStatus.Submitted; SubmittedAt = now;
        SubmitIdempotencyKey = idempotencyKey; SubmitBodyHash = idempotencyKey is null ? null : bodyHash;
    }

    /// <summary>True when this exact request was already processed (same key within the window).</summary>
    public bool IsReplay(string? idempotencyKey, DateTimeOffset now) =>
        Status == AssignmentStatus.Submitted && idempotencyKey is not null && SubmitIdempotencyKey == idempotencyKey
        && SubmittedAt is { } at && now - at <= AssessmentLimits.IdempotencyWindow;

    public bool SameBodyAs(string? bodyHash) => SubmitBodyHash is not null && SubmitBodyHash == bodyHash;

    public void Cancel(DateTimeOffset now)
    {
        if (!IsOpen) throw StateFor(Status);
        Status = AssignmentStatus.Cancelled; CancelledAt = now;
    }

    public void Expire(DateTimeOffset now)
    {
        if (!IsOpen) return;
        Status = AssignmentStatus.Expired; ExpiredAt = now;
    }

    private static AssessmentStateException StateFor(AssignmentStatus status) => status switch
    {
        AssignmentStatus.Submitted => new("assessment_already_submitted", "The assessment was already submitted."),
        AssignmentStatus.Expired => new("assessment_expired", "The assessment has expired."),
        _ => new("assessment_not_open", "The assessment is not open.")
    };
}

/// <summary>One answer of one assignment. Text is plain text; chosen options live in <see cref="AssessmentAnswerOption"/>.</summary>
public sealed class AssessmentAnswer : ITenantEntity
{
    private AssessmentAnswer() { }

    public AssessmentAnswer(AssessmentAssignment assignment, Guid questionId, string? text, DateTimeOffset now)
    {
        Id = Guid.NewGuid(); AssignmentId = assignment.Id; VersionId = assignment.VersionId; OrganizationId = assignment.OrganizationId;
        QuestionId = questionId; Text = text; CreatedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid AssignmentId { get; private set; }
    public Guid VersionId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid QuestionId { get; private set; }
    public string? Text { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

/// <summary>A chosen option. The composite foreign key (OptionId, QuestionId) guarantees the option belongs to the answered question.</summary>
public sealed class AssessmentAnswerOption : ITenantEntity
{
    private AssessmentAnswerOption() { }

    public AssessmentAnswerOption(AssessmentAnswer answer, Guid optionId)
    {
        AnswerId = answer.Id; QuestionId = answer.QuestionId; OptionId = optionId; OrganizationId = answer.OrganizationId;
    }

    public Guid AnswerId { get; private set; }
    public Guid OptionId { get; private set; }
    public Guid QuestionId { get; private set; }
    public Guid OrganizationId { get; private set; }
}

/// <summary>Objective result, computed ONCE inside the submit transaction from the frozen version. Informational only; immutable.</summary>
public sealed class AssessmentResult : ITenantEntity
{
    private AssessmentResult() { }

    public AssessmentResult(AssessmentAssignment assignment, int? objectiveScore, int? objectiveMax, DateTimeOffset now)
    {
        Id = Guid.NewGuid(); AssignmentId = assignment.Id; OrganizationId = assignment.OrganizationId;
        ObjectiveScore = objectiveScore; ObjectiveMax = objectiveMax; ComputedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid AssignmentId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public int? ObjectiveScore { get; private set; }
    public int? ObjectiveMax { get; private set; }
    public DateTimeOffset ComputedAt { get; private set; }
}

/// <summary>An answer as sent by the candidate.</summary>
public sealed record AnswerInput(Guid QuestionId, IReadOnlyList<Guid>? SelectedOptionIds, string? Text);

public sealed record FrozenOption(Guid Id, int Order, bool IsCorrect);
public sealed record FrozenQuestion(Guid Id, QuestionKind Kind, bool Required, int? Points, IReadOnlyList<FrozenOption> Options);

public sealed record ValidatedAnswer(Guid QuestionId, IReadOnlyList<Guid> OptionIds, string? Text);

public static class AnswerRules
{
    private const string Generic = "answers are invalid.";

    /// <summary>
    /// Validates answers against the FROZEN version. Every failure is the same generic error (no oracle about which question or option).
    /// <paramref name="complete"/> (submit) additionally requires every Required question to be answered.
    /// </summary>
    public static IReadOnlyList<ValidatedAnswer> Validate(IReadOnlyList<FrozenQuestion> questions, IReadOnlyList<AnswerInput>? input, bool complete)
    {
        var answers = input ?? [];
        var byId = questions.ToDictionary(q => q.Id);
        if (answers.Count > questions.Count) throw Invalid();
        var result = new List<ValidatedAnswer>();
        var seen = new HashSet<Guid>();
        foreach (var a in answers)
        {
            if (a is null || !byId.TryGetValue(a.QuestionId, out var q) || !seen.Add(a.QuestionId)) throw Invalid();
            var chosen = a.SelectedOptionIds ?? [];
            string? text;
            if (q.Kind is QuestionKind.SingleChoice or QuestionKind.MultiChoice)
            {
                if (!string.IsNullOrWhiteSpace(a.Text) || chosen.Count > AssessmentLimits.MaxOptions) throw Invalid();
                if (chosen.Distinct().Count() != chosen.Count) throw Invalid();
                if (chosen.Any(id => q.Options.All(o => o.Id != id))) throw Invalid();
                if (q.Kind == QuestionKind.SingleChoice && chosen.Count > 1) throw Invalid();
                text = null;
            }
            else
            {
                if (chosen.Count > 0) throw Invalid();
                var max = q.Kind == QuestionKind.ShortText ? AssessmentLimits.MaxShortText : AssessmentLimits.MaxLongText;
                try { text = TextRules.Optional(a.Text, "text", max, multiline: q.Kind == QuestionKind.LongText); }
                catch (CandidateValidationException) { throw Invalid(); }
            }
            var empty = chosen.Count == 0 && text is null;
            if (empty) continue;   // an empty answer is the same as no answer
            result.Add(new ValidatedAnswer(q.Id, chosen.ToList(), text));
        }
        if (complete && questions.Any(q => q.Required && result.All(r => r.QuestionId != q.Id))) throw Invalid();
        return result;
    }

    private static AssessmentValidationException Invalid() => new("answers", Generic);
}

/// <summary>Deterministic objective scoring over the frozen version. Text is never scored (no heuristics, no AI).</summary>
public static class AssessmentScoring
{
    public static (int? Score, int? Max) Compute(IReadOnlyList<FrozenQuestion> questions, IReadOnlyList<ValidatedAnswer> answers)
    {
        var scored = questions.Where(q => q.Points is not null && q.Kind is QuestionKind.SingleChoice or QuestionKind.MultiChoice).ToList();
        if (scored.Count == 0) return (null, null);
        var score = 0;
        foreach (var q in scored)
        {
            var answer = answers.FirstOrDefault(a => a.QuestionId == q.Id);
            if (answer is null) continue;
            var correct = q.Options.Where(o => o.IsCorrect).Select(o => o.Id).ToHashSet();
            if (answer.OptionIds.Count > 0 && correct.SetEquals(answer.OptionIds)) score += q.Points!.Value;
        }
        return (score, scored.Sum(q => q.Points!.Value));
    }
}
