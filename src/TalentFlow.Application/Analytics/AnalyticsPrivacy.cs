namespace TalentFlow.Application.Analytics;

/// <summary>Privacy constants shared by every analytics metric (M8 I1).</summary>
public static class AnalyticsPrivacy
{
    /// <summary>A value is released only when it covers at least this many DISTINCT candidates (never events/interviews/movements).</summary>
    public const int MinDistinctCandidates = 5;
}

public enum AnalyticsPeriod { Days30 = 30, Days90 = 90, Days365 = 365 }

/// <summary>
/// Closed UTC calendar window [Start, End): End is 00:00:00Z of the CURRENT UTC day (the day in progress is excluded), so polling during the
/// day returns the same aggregate until the next UTC midnight. Start = End - N days.
/// </summary>
public readonly record struct AnalyticsWindow(DateTimeOffset Start, DateTimeOffset End)
{
    public static AnalyticsWindow Closed(DateTimeOffset now, AnalyticsPeriod period)
    {
        var utc = now.ToUniversalTime();
        var end = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        return new AnalyticsWindow(end.AddDays(-(int)period), end);
    }

    public static bool TryParsePeriod(string? text, out AnalyticsPeriod period)
    {
        switch (text)
        {
            case "30d": period = AnalyticsPeriod.Days30; return true;
            case "90d": period = AnalyticsPeriod.Days90; return true;
            case "365d": period = AnalyticsPeriod.Days365; return true;
            default: period = default; return false;
        }
    }

    public static string Label(AnalyticsPeriod period) => $"{(int)period}d";
}

/// <summary>The outcome of k-anonymity suppression for one partition: which cells (and the optional total) must be hidden.</summary>
public sealed record SuppressionResult(IReadOnlyList<bool> CellSuppressed, bool TotalSuppressed);

public static class Suppression
{
    /// <summary>
    /// Primary rule: a cell with fewer than k distinct candidates (0 included) is hidden, so 0 and 1..k-1 look the same.
    /// Complementary rule (a revealed total would let the reader subtract): when exactly one cell is hidden, or the hidden cells add up to
    /// 0..k-1 (a zero sum would prove every hidden cell is 0, so 0 must not be told apart from 1..k-1), the smallest still-visible cell is hidden too, repeating until neither condition holds or nothing visible is left; if the
    /// condition still holds with a visible total, the total is hidden as well. <paramref name="counts"/> are distinct-candidate counts.
    /// </summary>
    public static SuppressionResult Apply(IReadOnlyList<int> counts, int? total, int k = AnalyticsPrivacy.MinDistinctCandidates)
    {
        var hidden = counts.Select(c => c < k).ToArray();
        var totalHidden = total is { } t && t < k;

        bool Leaks(out long sum, out int hiddenCount)
        {
            hiddenCount = 0; sum = 0;
            for (var i = 0; i < hidden.Length; i++)
                if (hidden[i]) { hiddenCount++; sum += counts[i]; }
            return hiddenCount >= 1 && (hiddenCount == 1 || sum < k);
        }

        while (Leaks(out _, out _))
        {
            var smallest = -1;
            for (var i = 0; i < hidden.Length; i++)
                if (!hidden[i] && (smallest < 0 || counts[i] < counts[smallest])) smallest = i;
            if (smallest < 0) break;
            hidden[smallest] = true;
        }

        if (total is not null && !totalHidden && Leaks(out _, out _)) totalHidden = true;
        return new SuppressionResult(hidden, totalHidden);
    }
}

/// <summary>One stage entry of an application's timeline (the initial entry or a persisted movement INTO a stage).</summary>
public readonly record struct StageMovementRow(Guid ApplicationId, Guid? FromStageId, Guid? ToStageId, DateTimeOffset At);

/// <summary>
/// Stage durations derived ONLY from the ordered timeline of each application: the initial entry (entry stage, AppliedAt) plus the persisted
/// movements where the stage actually changes (From != To; reject/reopen/withdraw rows keep the same stage and are NOT a completed stage).
/// A stage interval is complete only when a later movement leaves it; an application still in the stage has no interval and is not imputed.
/// An interval counts when its EXIT instant lies in the closed window. An application contributes ONE observation per stage (the sum of
/// its complete intervals there), so a candidate who went back and forth is still a single sample. Never exposes per-application values.
/// </summary>
public static class StageDurationCalculator
{
    public static IReadOnlyDictionary<Guid, IReadOnlyList<long>> Compute(
        Guid entryStageId, IEnumerable<(Guid ApplicationId, DateTimeOffset AppliedAt)> applications,
        IEnumerable<StageMovementRow> movements, DateTimeOffset windowStart, DateTimeOffset windowEnd)
    {
        var byApplication = new Dictionary<Guid, List<(Guid StageId, DateTimeOffset At)>>();
        foreach (var (applicationId, appliedAt) in applications)
            byApplication[applicationId] = [(entryStageId, appliedAt)];
        foreach (var m in movements.Where(m => m.ToStageId is not null && m.FromStageId != m.ToStageId).OrderBy(m => m.At))
            if (byApplication.TryGetValue(m.ApplicationId, out var timeline)) timeline.Add((m.ToStageId!.Value, m.At));

        var perStage = new Dictionary<Guid, List<long>>();
        foreach (var timeline in byApplication.Values)
        {
            var seconds = new Dictionary<Guid, long>();
            for (var i = 0; i + 1 < timeline.Count; i++)
            {
                var (stage, entered) = timeline[i];
                var exited = timeline[i + 1].At;
                if (exited <= entered || exited < windowStart || exited >= windowEnd) continue;
                seconds[stage] = seconds.GetValueOrDefault(stage) + (long)(exited - entered).TotalSeconds;
            }
            foreach (var (stage, total) in seconds)
            {
                if (!perStage.TryGetValue(stage, out var list)) perStage[stage] = list = [];
                list.Add(total);
            }
        }
        return perStage.ToDictionary(p => p.Key, p => (IReadOnlyList<long>)p.Value);
    }

    /// <summary>Median of the samples, rounded to whole hours (half away from zero). The mean is deliberately never produced.</summary>
    public static int MedianHours(IReadOnlyList<long> seconds)
    {
        var sorted = seconds.OrderBy(s => s).ToArray();
        var mid = sorted.Length / 2;
        var median = sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
        return (int)Math.Round(median / 3600.0, MidpointRounding.AwayFromZero);
    }
}
