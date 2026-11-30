using TalentFlow.Domain.Jobs;

namespace TalentFlow.UnitTests.Jobs;

public class JobStateMachineTests
{
    private static readonly HashSet<(JobStatus, JobStatus)> Valid =
    [
        (JobStatus.Draft, JobStatus.Published), (JobStatus.Draft, JobStatus.Archived),
        (JobStatus.Published, JobStatus.Paused), (JobStatus.Published, JobStatus.Closed),
        (JobStatus.Paused, JobStatus.Published), (JobStatus.Paused, JobStatus.Closed),
        (JobStatus.Closed, JobStatus.Archived)
    ];

    public static IEnumerable<object[]> Matrix() =>
        from source in Enum.GetValues<JobStatus>()
        from target in Enum.GetValues<JobStatus>()
        select new object[] { source, target, Valid.Contains((source, target)) };

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Full_5x5_transition_matrix(JobStatus from, JobStatus to, bool expected) =>
        Assert.Equal(expected, JobStateMachine.CanTransition(from, to));

    [Fact]
    public void Matrix_covers_all_25_pairs_and_seven_valid_transitions()
    {
        Assert.Equal(25, Matrix().Count());
        Assert.Equal(7, Matrix().Count(r => (bool)r[2]));
    }

    [Fact]
    public void Archived_is_terminal() => Assert.Empty(JobStateMachine.NextStates(JobStatus.Archived));

    [Theory]
    [InlineData(JobStatus.Draft, new[] { JobStatus.Published, JobStatus.Archived })]
    [InlineData(JobStatus.Published, new[] { JobStatus.Paused, JobStatus.Closed })]
    [InlineData(JobStatus.Paused, new[] { JobStatus.Published, JobStatus.Closed })]
    [InlineData(JobStatus.Closed, new[] { JobStatus.Archived })]
    public void NextStates_lists_exactly_the_allowed_targets(JobStatus from, JobStatus[] expected) =>
        Assert.Equal(expected.OrderBy(x => x), JobStateMachine.NextStates(from).OrderBy(x => x));

    [Fact]
    public void Undefined_status_has_no_transitions()
    {
        Assert.False(JobStateMachine.CanTransition((JobStatus)99, JobStatus.Published));
        Assert.Empty(JobStateMachine.NextStates((JobStatus)99));
    }
}
