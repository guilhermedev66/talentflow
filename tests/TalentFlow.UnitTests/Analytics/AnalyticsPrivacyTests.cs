using TalentFlow.Application.Analytics;

namespace TalentFlow.UnitTests.Analytics;

public class SuppressionTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    public void A_cell_is_released_only_with_five_or_more_distinct_candidates(int count, bool hidden)
    {
        // Companion cells are large so the complementary rule does not interfere with the boundary being tested.
        var result = Suppression.Apply([count, 50, 60], null);
        Assert.Equal(hidden, result.CellSuppressed[0]);
    }

    [Fact]
    public void One_hidden_cell_with_a_visible_total_also_hides_the_smallest_visible_cell()
    {
        // [2, 7, 9] total 18: hiding only the first would reveal it as 18-7-9 = 2. The 7 is hidden too (sum 9 >= 5, two hidden).
        var result = Suppression.Apply([2, 7, 9], 18);
        Assert.Equal([true, true, false], result.CellSuppressed);
        Assert.False(result.TotalSuppressed);
    }

    [Fact]
    public void Hidden_cells_that_add_up_to_one_to_four_force_a_secondary_suppression()
    {
        // 1 + 2 = 3 (< 5) with two hidden cells: still derivable as total - visible, so the smallest visible cell (6) goes too.
        var result = Suppression.Apply([1, 2, 6, 9], 18);
        Assert.Equal([true, true, true, false], result.CellSuppressed);
    }

    [Fact]
    public void Hidden_cells_that_are_all_zero_still_force_a_secondary_suppression()
    {
        // M8-ADV-001: [0,0,12,15] total 27 would let total - visible prove the hidden cells are exactly 0 (distinguishing 0 from 1..4).
        var result = Suppression.Apply([0, 0, 12, 15], 27);
        Assert.Equal([true, true, true, false], result.CellSuppressed);
        Assert.False(result.TotalSuppressed);
    }

    [Fact]
    public void Four_empty_statuses_with_five_in_one_do_not_reveal_that_the_rest_are_zero()
    {
        // M8-ADV-001 scenario: Proposed=5, four statuses 0, total 5. The 5 is hidden too, so the total no longer lets a reader prove the other four are 0.
        var result = Suppression.Apply([5, 0, 0, 0, 0], 5);
        Assert.Equal([true, true, true, true, true], result.CellSuppressed);
    }

    [Fact]
    public void A_single_hidden_cell_with_nothing_else_visible_hides_the_total_when_it_would_leak()
    {
        var result = Suppression.Apply([3], 9);
        Assert.Equal([true], result.CellSuppressed);
        Assert.True(result.TotalSuppressed);
    }

    [Fact]
    public void The_total_is_hidden_on_its_own_below_k()
    {
        Assert.True(Suppression.Apply([10, 12], 4).TotalSuppressed);
        Assert.False(Suppression.Apply([10, 12], 5).TotalSuppressed);
    }

    [Fact]
    public void Without_a_total_a_single_hidden_cell_still_gets_a_partner()
    {
        var result = Suppression.Apply([1, 20, 30], null);
        Assert.Equal([true, true, false], result.CellSuppressed);
    }
}

public class AnalyticsWindowTests
{
    [Fact]
    public void The_window_ends_at_the_start_of_the_current_utc_day_and_excludes_the_day_in_progress()
    {
        var now = new DateTimeOffset(2026, 12, 2, 17, 45, 12, TimeSpan.Zero);
        var window = AnalyticsWindow.Closed(now, AnalyticsPeriod.Days30);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), window.End);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero), window.Start);
    }

    [Fact]
    public void Polling_within_the_same_utc_day_returns_the_same_window()
    {
        var a = AnalyticsWindow.Closed(new DateTimeOffset(2026, 12, 2, 0, 0, 1, TimeSpan.Zero), AnalyticsPeriod.Days90);
        var b = AnalyticsWindow.Closed(new DateTimeOffset(2026, 12, 2, 23, 59, 59, TimeSpan.Zero), AnalyticsPeriod.Days90);
        Assert.Equal(a, b);
    }

    [Fact]
    public void A_non_utc_offset_is_normalized_to_the_utc_day()
    {
        var local = new DateTimeOffset(2026, 12, 2, 22, 0, 0, TimeSpan.FromHours(-5));   // 03:00Z on the 3rd
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero), AnalyticsWindow.Closed(local, AnalyticsPeriod.Days30).End);
    }

    [Theory]
    [InlineData("30d", true)]
    [InlineData("90d", true)]
    [InlineData("365d", true)]
    [InlineData("7d", false)]
    [InlineData("30D", false)]
    [InlineData("", false)]
    [InlineData("30", false)]
    public void Only_the_three_predefined_periods_parse(string text, bool ok) =>
        Assert.Equal(ok, AnalyticsWindow.TryParsePeriod(text, out _));
}

public class StageDurationCalculatorTests
{
    private static readonly Guid Entry = Guid.NewGuid(), Screening = Guid.NewGuid(), Interview = Guid.NewGuid();
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WindowStart = T0, WindowEnd = T0.AddDays(30);

    private static IReadOnlyList<long> For(Guid stage, IReadOnlyDictionary<Guid, IReadOnlyList<long>> map) =>
        map.TryGetValue(stage, out var list) ? list : [];

    [Fact]
    public void A_complete_stage_interval_is_exit_minus_entry_and_the_current_stage_is_not_imputed()
    {
        var app = Guid.NewGuid();
        var result = StageDurationCalculator.Compute(Entry, [(app, T0)],
            [new StageMovementRow(app, Entry, Screening, T0.AddHours(10))], WindowStart, WindowEnd);
        Assert.Equal([36000L], For(Entry, result));
        Assert.Empty(For(Screening, result));   // still in Screening: no exit, excluded
    }

    [Fact]
    public void Reject_and_reopen_rows_with_the_same_stage_are_not_stage_completions()
    {
        var app = Guid.NewGuid();
        var result = StageDurationCalculator.Compute(Entry, [(app, T0)],
        [
            new StageMovementRow(app, Entry, Entry, T0.AddHours(2)),     // Reject (From == To)
            new StageMovementRow(app, Entry, Entry, T0.AddHours(3))      // Reopen (From == To)
        ], WindowStart, WindowEnd);
        Assert.Empty(result);
    }

    [Fact]
    public void A_candidate_going_back_and_forth_is_a_single_observation_summing_the_complete_intervals()
    {
        var app = Guid.NewGuid();
        var result = StageDurationCalculator.Compute(Entry, [(app, T0)],
        [
            new StageMovementRow(app, Entry, Screening, T0.AddHours(1)),
            new StageMovementRow(app, Screening, Entry, T0.AddHours(3)),        // Correction back to Entry
            new StageMovementRow(app, Entry, Screening, T0.AddHours(6))
        ], WindowStart, WindowEnd);
        Assert.Equal([(1 + 3) * 3600L], For(Entry, result));      // 0->1h and 3h->6h: one sample of 4h
        Assert.Equal([2 * 3600L], For(Screening, result));        // 1h->3h
    }

    [Fact]
    public void Only_intervals_that_exit_inside_the_closed_window_count()
    {
        var early = Guid.NewGuid();
        var late = Guid.NewGuid();
        var result = StageDurationCalculator.Compute(Entry, [(early, T0.AddDays(-5)), (late, T0.AddDays(29))],
        [
            new StageMovementRow(early, Entry, Screening, T0.AddDays(-1)),     // exits before the window
            new StageMovementRow(late, Entry, Screening, WindowEnd)            // exits exactly at the (exclusive) end
        ], WindowStart, WindowEnd);
        Assert.Empty(result);
    }

    [Fact]
    public void Movements_of_unknown_applications_and_non_increasing_times_are_ignored()
    {
        var app = Guid.NewGuid();
        var result = StageDurationCalculator.Compute(Entry, [(app, T0.AddHours(5))],
        [
            new StageMovementRow(Guid.NewGuid(), Entry, Screening, T0.AddHours(6)),   // unknown application
            new StageMovementRow(app, Entry, Screening, T0.AddHours(5))               // exit == entry: not a valid interval
        ], WindowStart, WindowEnd);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(new long[] { 3600, 7200, 10800 }, 2)]
    [InlineData(new long[] { 3600, 7200 }, 2)]            // median 1.5h rounds half away from zero
    [InlineData(new long[] { 1800, 1800, 1800 }, 1)]      // 0.5h rounds to 1h
    [InlineData(new long[] { 100, 100, 100 }, 0)]
    public void The_median_is_rounded_to_whole_hours_and_order_independent(long[] seconds, int expected)
    {
        Assert.Equal(expected, StageDurationCalculator.MedianHours(seconds));
        Assert.Equal(expected, StageDurationCalculator.MedianHours(seconds.Reverse().ToArray()));
    }
}
