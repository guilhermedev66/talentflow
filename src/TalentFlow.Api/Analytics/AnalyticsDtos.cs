using System.Text.Json.Serialization;

namespace TalentFlow.Api.Analytics;

/// <summary>
/// A released-or-hidden number. When hidden, ONLY { "suppressed": true } is serialized (no count, no sampleSize), so 0 and 1..4 look identical.
/// There is deliberately no field for candidate/application ids, names, text or individual rows anywhere in these contracts.
/// </summary>
public sealed record MetricValue(bool Suppressed, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Count)
{
    public static MetricValue Hidden { get; } = new(true, null);
    public static MetricValue Of(int count, bool hidden) => hidden ? Hidden : new MetricValue(false, count);
}

public sealed record AnalyticsWindowInfo(string Period, DateTimeOffset From, DateTimeOffset To);

public sealed record OverviewResponse(AnalyticsWindowInfo Window, MetricValue Applications, MetricValue Hires, MetricValue Interviews);

public sealed record FunnelStageCell(Guid StageId, string Name, int Order, string Kind, MetricValue Reached);
public sealed record FunnelOutcomes(MetricValue Rejected, MetricValue Withdrawn, MetricValue Hired);
public sealed record FunnelResponse(AnalyticsWindowInfo Window, MetricValue Applied, IReadOnlyList<FunnelStageCell> Stages, FunnelOutcomes Outcomes);

/// <summary>Median in whole hours; the mean is never returned. sampleSize/medianHours are omitted when the stage is suppressed.</summary>
public sealed record StageTimeCell(Guid StageId, string Name, int Order, string Kind, bool Suppressed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SampleSize,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MedianHours);
public sealed record StageTimesResponse(AnalyticsWindowInfo Window, IReadOnlyList<StageTimeCell> Stages);

public sealed record InterviewStatusCell(string Status, MetricValue Candidates);
public sealed record InterviewsResponse(AnalyticsWindowInfo Window, MetricValue Total, IReadOnlyList<InterviewStatusCell> ByStatus);
