using TalentFlow.Domain.Jobs;

namespace TalentFlow.Domain.Pipeline;

public enum StageKind { Application = 1, ResumeScreening = 2, Assessment = 3, Interview = 4, Offer = 5, Hired = 6, Custom = 7 }

/// <summary>A pipeline stage of one job (tenant scoped). The Kind never changes after creation.</summary>
public sealed class JobStage : ITenantEntity
{
    public const int MaxName = 60;

    private JobStage() { }

    public JobStage(Job job, string? name, int order, StageKind kind, bool visibleToCandidate)
    {
        Id = Guid.NewGuid(); JobId = job.Id; OrganizationId = job.OrganizationId;
        Name = JobRules.Required(name, "name", MaxName);
        Order = order; Kind = JobRules.DefinedEnum(kind, "kind"); VisibleToCandidate = visibleToCandidate;
    }

    public Guid Id { get; private set; }
    public Guid JobId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public int Order { get; private set; }
    public StageKind Kind { get; private set; }
    public bool VisibleToCandidate { get; private set; }

    public void Rename(string? name) => Name = JobRules.Required(name, "name", MaxName);
    public void SetVisibleToCandidate(bool value) => VisibleToCandidate = value;
    public void SetOrder(int order) => Order = order;

    /// <summary>Kinds that can never be removed (the pipeline needs exactly one of each).</summary>
    public bool IsFixed => Kind is StageKind.Application or StageKind.Offer or StageKind.Hired;
}

public readonly record struct StageSpec(string Name, int Order, StageKind Kind);

public static class StageTemplate
{
    /// <summary>The default 7-stage pipeline every job starts with.</summary>
    public static IReadOnlyList<JobStage> Create(Job job) =>
    [
        new(job, "Application", 1, StageKind.Application, true),
        new(job, "Resume Screening", 2, StageKind.ResumeScreening, false),
        new(job, "Assessment", 3, StageKind.Assessment, true),
        new(job, "HR Interview", 4, StageKind.Interview, true),
        new(job, "Technical Interview", 5, StageKind.Interview, true),
        new(job, "Offer", 6, StageKind.Offer, true),
        new(job, "Hired", 7, StageKind.Hired, true)
    ];
}

/// <summary>Pipeline invariants, validated on every configuration change.</summary>
public static class StageConfiguration
{
    public const int MinStages = 3, MaxStages = 12;

    public static void Validate(IReadOnlyList<StageSpec> stages)
    {
        if (stages.Count is < MinStages or > MaxStages) throw new JobValidationException("stages", $"A pipeline needs between {MinStages} and {MaxStages} stages.");
        var ordered = stages.OrderBy(s => s.Order).ToList();
        for (var i = 0; i < ordered.Count; i++)
            if (ordered[i].Order != i + 1) throw new JobValidationException("stages", "Stage order must be contiguous starting at 1.");
        if (ordered[0].Kind != StageKind.Application) throw new JobValidationException("stages", "The first stage must be the Application stage.");
        if (ordered[^1].Kind != StageKind.Hired) throw new JobValidationException("stages", "The last stage must be the Hired stage.");
        foreach (var kind in new[] { StageKind.Application, StageKind.Offer, StageKind.Hired })
            if (ordered.Count(s => s.Kind == kind) != 1) throw new JobValidationException("stages", $"Exactly one {kind} stage is required.");
        if (ordered.First(s => s.Kind == StageKind.Offer).Order > ordered.First(s => s.Kind == StageKind.Hired).Order)
            throw new JobValidationException("stages", "The Offer stage must come before the Hired stage.");
        if (ordered.Select(s => s.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ordered.Count)
            throw new JobValidationException("name", "Stage names must be unique within the job.");
    }
}
