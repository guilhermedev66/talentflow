using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Domain.Assessments;

/// <summary>Raised when assessment content or an answer breaks a domain rule. Messages never include the offending value.</summary>
public sealed class AssessmentValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>Illegal state transition or edit (mapped to 409). <see cref="Code"/> is a stable machine-readable code.</summary>
public sealed class AssessmentStateException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public enum QuestionKind { SingleChoice = 1, MultiChoice = 2, ShortText = 3, LongText = 4 }
public enum QuestionnaireVersionStatus { Draft = 1, Published = 2, Retired = 3 }
public enum AssignmentStatus { Pending = 1, InProgress = 2, Submitted = 3, Expired = 4, Cancelled = 5 }

public static class AssessmentLimits
{
    public const int MaxTitle = 120, MaxQuestions = 30, MaxOptions = 10, MinOptions = 2, MaxPrompt = 1000, MaxOptionText = 200;
    public const int MaxShortText = 500, MaxLongText = 4000, MaxPoints = 100, MaxTotalPoints = 1000;
    public const int MinTimeLimitMinutes = 5, MaxTimeLimitMinutes = 240, MinDueDays = 1, MaxDueDays = 30;
    public const int MaxQuestionnairesPerOrganization = 100, MaxVersionsPerQuestionnaire = 20;
    public const int MaxOpenAssignmentsPerOrganization = 200, MaxAssignmentsPerApplication = 5;
    public const int MaxIdempotencyKeyLength = 64;
    public const int MaxRequestBytes = 256 * 1024;
    public const string NoticeVersion = "m6-notice-v1";
    public static readonly TimeSpan TimeLimitTolerance = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan IdempotencyWindow = TimeSpan.FromHours(24);
}

/// <summary>An option as sent by a recruiter (the server generates every id).</summary>
public sealed record OptionDraft(string? Text, bool IsCorrect);

/// <summary>A question as sent by a recruiter. Points only make sense for choice questions.</summary>
public sealed record QuestionDraft(QuestionKind Kind, string? Prompt, bool Required, int? Points, IReadOnlyList<OptionDraft>? Options);

/// <summary>Stable container of the versions of one questionnaire. Content lives in the versions.</summary>
public sealed class Questionnaire : ITenantEntity
{
    private Questionnaire() { }

    public Questionnaire(Guid organizationId, Guid createdByUserId, string? title, DateTimeOffset now)
    {
        if (organizationId == Guid.Empty || createdByUserId == Guid.Empty) throw new ArgumentException("Organization and creator are required.");
        Id = Guid.NewGuid(); OrganizationId = organizationId; CreatedByUserId = createdByUserId; CreatedAt = now;
        Title = Text(title, "title", AssessmentLimits.MaxTitle);
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    public uint RowVersion { get; private set; }

    /// <summary>Archiving is idempotent: no new versions and no new assignments; existing assignments stay readable.</summary>
    public void Archive(DateTimeOffset now) => ArchivedAt ??= now;

    public void EnsureOpen()
    {
        if (ArchivedAt is not null) throw new AssessmentStateException("questionnaire_archived", "The questionnaire is archived.");
    }

    internal static string Text(string? value, string field, int max, bool multiline = false)
    {
        try { return TextRules.Required(value, field, max, multiline); }
        catch (CandidateValidationException e) { throw new AssessmentValidationException(e.Field, e.Message); }
    }
}

/// <summary>
/// One version of a questionnaire. Draft is editable (replaced as a whole); Published is immutable (content AND metadata) and
/// Retired is Published that can no longer be assigned. Contiguous numbers and one Draft per questionnaire are backed by indexes.
/// </summary>
public sealed class QuestionnaireVersion : ITenantEntity
{
    private QuestionnaireVersion() { }

    public QuestionnaireVersion(Questionnaire questionnaire, int number, string? title, int? timeLimitMinutes, DateTimeOffset now)
    {
        if (number < 1) throw new ArgumentOutOfRangeException(nameof(number));
        Id = Guid.NewGuid(); QuestionnaireId = questionnaire.Id; OrganizationId = questionnaire.OrganizationId; Number = number;
        Status = QuestionnaireVersionStatus.Draft; CreatedAt = now; UpdatedAt = now;
        Apply(title, timeLimitMinutes);
    }

    public Guid Id { get; private set; }
    public Guid QuestionnaireId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public int Number { get; private set; }
    public QuestionnaireVersionStatus Status { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public int? TimeLimitMinutes { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public DateTimeOffset? RetiredAt { get; private set; }
    public uint RowVersion { get; private set; }

    public void EnsureDraft()
    {
        if (Status != QuestionnaireVersionStatus.Draft) throw new AssessmentStateException("version_not_draft", "Only a draft version can be changed.");
    }

    /// <summary>Replaces title and time limit of a Draft.</summary>
    public void SetMetadata(string? title, int? timeLimitMinutes, DateTimeOffset now)
    {
        EnsureDraft();
        Apply(title, timeLimitMinutes);
        Touch(now);
    }

    /// <summary>Moves the row version forward after the (set-based) content replacement.</summary>
    public void Touch(DateTimeOffset now) => UpdatedAt = now > UpdatedAt ? now : UpdatedAt.AddTicks(10);

    /// <summary>Publishes after validating the complete content (see <see cref="QuestionnaireRules.ValidateForPublish"/>).</summary>
    public void Publish(IReadOnlyList<QuestionDraft> content, DateTimeOffset now)
    {
        EnsureDraft();
        QuestionnaireRules.ValidateForPublish(content);
        Status = QuestionnaireVersionStatus.Published; PublishedAt = now; Touch(now);
    }

    public void Retire(DateTimeOffset now)
    {
        if (Status != QuestionnaireVersionStatus.Published) throw new AssessmentStateException("version_not_published", "Only a published version can be retired.");
        Status = QuestionnaireVersionStatus.Retired; RetiredAt = now; Touch(now);
    }

    public void EnsureAssignable()
    {
        if (Status != QuestionnaireVersionStatus.Published) throw new AssessmentStateException("version_not_published", "Only a published version can be assigned.");
    }

    private void Apply(string? title, int? timeLimitMinutes)
    {
        Title = Questionnaire.Text(title, "title", AssessmentLimits.MaxTitle);
        if (timeLimitMinutes is { } m && (m < AssessmentLimits.MinTimeLimitMinutes || m > AssessmentLimits.MaxTimeLimitMinutes))
            throw new AssessmentValidationException("timeLimitMinutes",
                $"timeLimitMinutes must be between {AssessmentLimits.MinTimeLimitMinutes} and {AssessmentLimits.MaxTimeLimitMinutes}.");
        TimeLimitMinutes = timeLimitMinutes;
    }
}

public sealed class Question : ITenantEntity
{
    private Question() { }

    internal Question(QuestionnaireVersion version, int order, QuestionDraft draft)
    {
        Id = Guid.NewGuid(); VersionId = version.Id; OrganizationId = version.OrganizationId; Order = order;
        Kind = QuestionnaireRules.DefinedKind(draft.Kind);
        Prompt = Questionnaire.Text(draft.Prompt, "prompt", AssessmentLimits.MaxPrompt, multiline: true);
        Required = draft.Required;
        Points = draft.Points;
    }

    public Guid Id { get; private set; }
    public Guid VersionId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public int Order { get; private set; }
    public QuestionKind Kind { get; private set; }
    public string Prompt { get; private set; } = string.Empty;
    public bool Required { get; private set; }
    public int? Points { get; private set; }
    public bool IsChoice => Kind is QuestionKind.SingleChoice or QuestionKind.MultiChoice;
}

public sealed class QuestionOption : ITenantEntity
{
    private QuestionOption() { }

    internal QuestionOption(Question question, int order, OptionDraft draft)
    {
        Id = Guid.NewGuid(); QuestionId = question.Id; VersionId = question.VersionId; OrganizationId = question.OrganizationId; Order = order;
        Text = Questionnaire.Text(draft.Text, "options", AssessmentLimits.MaxOptionText);
        IsCorrect = draft.IsCorrect;
    }

    public Guid Id { get; private set; }
    public Guid QuestionId { get; private set; }
    public Guid VersionId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public int Order { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public bool IsCorrect { get; private set; }
}

public static class QuestionnaireRules
{
    /// <summary>
    /// Structural validation of a Draft's content (what can be stored): at most 30 questions, at most 10 options, text questions without
    /// options or points, points only on choice questions. Completeness is checked on publication only.
    /// </summary>
    public static void ValidateStructure(IReadOnlyList<QuestionDraft> content)
    {
        if (content.Count > AssessmentLimits.MaxQuestions)
            throw new AssessmentValidationException("questions", $"At most {AssessmentLimits.MaxQuestions} questions are allowed.");
        foreach (var q in content)
        {
            QuestionnaireRules.DefinedKind(q.Kind);
            var options = q.Options ?? [];
            var choice = q.Kind is QuestionKind.SingleChoice or QuestionKind.MultiChoice;
            if (!choice && (options.Count > 0 || q.Points is not null))
                throw new AssessmentValidationException("questions", "Text questions cannot have options or points.");
            if (options.Count > AssessmentLimits.MaxOptions)
                throw new AssessmentValidationException("questions", $"At most {AssessmentLimits.MaxOptions} options are allowed.");
            if (q.Points is < 0 or > AssessmentLimits.MaxPoints)
                throw new AssessmentValidationException("questions", $"Points must be between 0 and {AssessmentLimits.MaxPoints}.");
        }
    }

    /// <summary>Publication rules (<c>version_invalid</c>): complete, scorable and free of sensitive-attribute terms. Never echoes text.</summary>
    public static void ValidateForPublish(IReadOnlyList<QuestionDraft> content)
    {
        ValidateStructure(content);
        if (content.Count == 0) throw new AssessmentValidationException("questions", "A version needs at least one question.");
        var total = 0;
        foreach (var q in content)
        {
            var options = q.Options ?? [];
            if (q.Kind is QuestionKind.SingleChoice or QuestionKind.MultiChoice)
            {
                if (options.Count < AssessmentLimits.MinOptions)
                    throw new AssessmentValidationException("questions", $"Choice questions need between {AssessmentLimits.MinOptions} and {AssessmentLimits.MaxOptions} options.");
                var correct = options.Count(o => o.IsCorrect);
                if (q.Kind == QuestionKind.SingleChoice && correct != 1)
                    throw new AssessmentValidationException("questions", "Single choice questions need exactly one correct option.");
                if (q.Kind == QuestionKind.MultiChoice && correct < 1)
                    throw new AssessmentValidationException("questions", "Multiple choice questions need at least one correct option.");
                if (options.Select(o => o.Text?.Trim().ToUpperInvariant()).Distinct().Count() != options.Count)
                    throw new AssessmentValidationException("questions", "Options must be unique within a question.");
                total += q.Points ?? 0;
            }
            NoSensitiveTerms(q.Prompt);
            foreach (var o in options) NoSensitiveTerms(o.Text);
        }
        if (total > AssessmentLimits.MaxTotalPoints)
            throw new AssessmentValidationException("questions", $"The total of points cannot exceed {AssessmentLimits.MaxTotalPoints}.");
    }

    internal static QuestionKind DefinedKind(QuestionKind kind) =>
        Enum.IsDefined(kind) ? kind : throw new AssessmentValidationException("kind", "kind is invalid.");

    /// <summary>The M3 heuristic list of sensitive-attribute terms, applied to what a candidate is asked (best effort, never echoes the text).</summary>
    private static void NoSensitiveTerms(string? text)
    {
        try { SensitiveAttributeRules.EnsureNone(text, "questions"); }
        catch (JobValidationException) { throw new AssessmentValidationException("questions", "questions contain criteria that are not allowed."); }
    }

    /// <summary>Builds the validated entities of a Draft. Every id is generated here; nothing from the client is trusted.</summary>
    public static (List<Question> Questions, List<QuestionOption> Options) Build(QuestionnaireVersion version, IReadOnlyList<QuestionDraft> content)
    {
        version.EnsureDraft();
        ValidateStructure(content);
        var questions = new List<Question>(); var options = new List<QuestionOption>();
        for (var i = 0; i < content.Count; i++)
        {
            var q = new Question(version, i + 1, content[i]);
            questions.Add(q);
            var list = content[i].Options ?? [];
            for (var j = 0; j < list.Count; j++) options.Add(new QuestionOption(q, j + 1, list[j]));
        }
        return (questions, options);
    }

    public static IReadOnlyList<QuestionDraft> ToDrafts(IEnumerable<Question> questions, IEnumerable<QuestionOption> options)
    {
        var byQuestion = options.GroupBy(o => o.QuestionId).ToDictionary(g => g.Key, g => g.OrderBy(o => o.Order).Select(o => new OptionDraft(o.Text, o.IsCorrect)).ToList());
        return questions.OrderBy(q => q.Order)
            .Select(q => new QuestionDraft(q.Kind, q.Prompt, q.Required, q.Points, byQuestion.GetValueOrDefault(q.Id) ?? []))
            .ToList();
    }
}
