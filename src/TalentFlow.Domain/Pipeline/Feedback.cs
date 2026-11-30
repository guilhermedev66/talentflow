using System.Text.Json;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Domain.Pipeline;

public enum Recommendation { StrongNo = 1, No = 2, Yes = 3, StrongYes = 4 }
public enum NoteVisibility { Author = 1, Team = 2 }

public sealed record CriterionScore(string Criterion, int Score);

/// <summary>
/// Internal evaluation of a candidate in a stage by ONE evaluator. Never visible to the candidate. There is no aggregate score and
/// nothing here is used to order or decide anything. Create/edit only while the application is Active.
/// </summary>
public sealed class Evaluation : ITenantEntity
{
    public const int MaxCriteria = 10, MaxCriterionName = 60, MaxComment = 2000;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private Evaluation() { }

    public Evaluation(JobApplication application, Guid stageId, Guid evaluatorUserId, Recommendation recommendation,
        IReadOnlyList<CriterionScore>? scores, string? comment, DateTimeOffset now)
    {
        application.EnsureCanBeEvaluated();
        if (evaluatorUserId == Guid.Empty || stageId == Guid.Empty) throw new ArgumentException("Stage and evaluator are required.");
        Id = Guid.NewGuid(); ApplicationId = application.Id; JobId = application.JobId; OrganizationId = application.OrganizationId;
        StageId = stageId; EvaluatorUserId = evaluatorUserId; CreatedAt = now;
        Apply(recommendation, scores, comment, now);
    }

    public Guid Id { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid StageId { get; private set; }
    public Guid EvaluatorUserId { get; private set; }
    public Recommendation Recommendation { get; private set; }
    public string CriteriaScoresJson { get; private set; } = "[]";
    public string? Comment { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public uint RowVersion { get; private set; }

    public void Update(JobApplication application, Recommendation recommendation, IReadOnlyList<CriterionScore>? scores, string? comment, DateTimeOffset now)
    {
        application.EnsureCanBeEvaluated();
        Apply(recommendation, scores, comment, now);
    }

    public IReadOnlyList<CriterionScore> Scores() =>
        JsonSerializer.Deserialize<List<CriterionScore>>(CriteriaScoresJson, Json) ?? [];

    private void Apply(Recommendation recommendation, IReadOnlyList<CriterionScore>? scores, string? comment, DateTimeOffset now)
    {
        Recommendation = JobRules.DefinedEnum(recommendation, "recommendation");
        var list = scores ?? [];
        if (list.Count > MaxCriteria) throw new JobValidationException("criteriaScores", $"At most {MaxCriteria} criteria are allowed.");
        var clean = new List<CriterionScore>();
        foreach (var item in list)
        {
            if (item.Score is < 1 or > 5) throw new JobValidationException("criteriaScores", "Scores must be between 1 and 5.");
            clean.Add(new CriterionScore(JobRules.Required(item.Criterion, "criteriaScores", MaxCriterionName), item.Score));
        }
        if (clean.Select(c => c.Criterion).Distinct(StringComparer.OrdinalIgnoreCase).Count() != clean.Count)
            throw new JobValidationException("criteriaScores", "Criteria must be unique.");
        CriteriaScoresJson = JsonSerializer.Serialize(clean, Json);
        Comment = JobRules.Optional(comment, "comment", MaxComment, multiline: true);
        UpdatedAt = now;
    }
}

/// <summary>Internal note on an application. Author notes are readable only by their author. Never visible to the candidate.</summary>
public sealed class ApplicationNote : ITenantEntity
{
    public const int MaxText = 2000;

    private ApplicationNote() { }

    public ApplicationNote(JobApplication application, Guid authorUserId, string? text, NoteVisibility visibility, DateTimeOffset now)
    {
        application.EnsureCanBeAnnotated();
        if (authorUserId == Guid.Empty) throw new ArgumentException("Author is required.", nameof(authorUserId));
        Id = Guid.NewGuid(); ApplicationId = application.Id; JobId = application.JobId; OrganizationId = application.OrganizationId;
        AuthorUserId = authorUserId; CreatedAt = now; UpdatedAt = now;
        Text = JobRules.Required(text, "text", MaxText, multiline: true);
        Visibility = JobRules.DefinedEnum(visibility, "visibility");
    }

    public Guid Id { get; private set; }
    public Guid ApplicationId { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public Guid AuthorUserId { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public NoteVisibility Visibility { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public uint RowVersion { get; private set; }

    /// <summary>Author-only notes may be shared with the team, but a team note can never become private again.</summary>
    public void Update(JobApplication application, string? text, NoteVisibility visibility, DateTimeOffset now)
    {
        application.EnsureCanBeAnnotated();
        JobRules.DefinedEnum(visibility, "visibility");
        if (Visibility == NoteVisibility.Team && visibility == NoteVisibility.Author)
            throw new ApplicationStateException("A shared note cannot be made private again.");
        Text = JobRules.Required(text, "text", MaxText, multiline: true);
        Visibility = visibility;
        UpdatedAt = now > UpdatedAt ? now : UpdatedAt.AddTicks(10);
    }
}
