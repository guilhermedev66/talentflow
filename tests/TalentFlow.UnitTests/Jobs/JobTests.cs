using TalentFlow.Domain.Jobs;

namespace TalentFlow.UnitTests.Jobs;

public class JobTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();

    private static Job Draft()
    {
        var job = new Job(Org, User, Now);
        job.UpdateStructure("Backend Developer", "Sao Paulo", WorkMode.Hybrid, EmploymentType.FullTime, SeniorityLevel.Senior, null, null, null, false, Now);
        job.UpdateContent("Builds services.", null, Now);
        return job;
    }

    private static Job InStatus(JobStatus status)
    {
        var job = Draft();
        switch (status)
        {
            case JobStatus.Published: job.TransitionTo(JobStatus.Published, User, Now, 1, null); break;
            case JobStatus.Paused: job.TransitionTo(JobStatus.Published, User, Now, 1, null); job.TransitionTo(JobStatus.Paused, User, Now, 1, null); break;
            case JobStatus.Closed: job.TransitionTo(JobStatus.Published, User, Now, 1, null); job.TransitionTo(JobStatus.Closed, User, Now, 1, null); break;
            case JobStatus.Archived: job.TransitionTo(JobStatus.Archived, User, Now, 0, null); break;
        }
        return job;
    }

    [Fact]
    public void New_job_starts_as_draft_in_its_organization()
    {
        var job = new Job(Org, User, Now);
        Assert.Equal(JobStatus.Draft, job.Status);
        Assert.Equal(Org, job.OrganizationId);
        Assert.Equal(User, job.CreatedByUserId);
        Assert.NotEqual(Guid.Empty, job.Id);
        Assert.Null(job.PublishedAt);
        Assert.Null(job.ClosedAt);
    }

    [Fact]
    public void Empty_organization_or_creator_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new Job(Guid.Empty, User, Now));
        Assert.Throws<ArgumentException>(() => new Job(Org, Guid.Empty, Now));
    }

    [Theory]
    [InlineData(JobStatus.Draft, true)]
    [InlineData(JobStatus.Paused, true)]
    [InlineData(JobStatus.Published, false)]
    [InlineData(JobStatus.Closed, false)]
    [InlineData(JobStatus.Archived, false)]
    public void UpdateStructure_is_only_allowed_in_draft_or_paused(JobStatus status, bool allowed)
    {
        var job = InStatus(status);
        void Edit() => job.UpdateStructure("New title", "Remote", WorkMode.Remote, EmploymentType.Contract, SeniorityLevel.Mid, null, null, null, false, Now);
        if (allowed) { Edit(); Assert.Equal("New title", job.Title); }
        else { Assert.Throws<JobStateException>(Edit); Assert.Equal("Backend Developer", job.Title); }
    }

    [Theory]
    [InlineData(JobStatus.Draft, true)]
    [InlineData(JobStatus.Published, true)]
    [InlineData(JobStatus.Paused, true)]
    [InlineData(JobStatus.Closed, false)]
    [InlineData(JobStatus.Archived, false)]
    public void UpdateContent_is_blocked_once_closed_or_archived(JobStatus status, bool allowed)
    {
        var job = InStatus(status);
        void Edit() => job.UpdateContent("Updated description", Now.AddDays(10), Now);
        if (allowed) { Edit(); Assert.Equal("Updated description", job.Description); Assert.Equal(Now.AddDays(10), job.ClosesAt); }
        else Assert.Throws<JobStateException>(Edit);
    }

    [Fact]
    public void Past_closesAt_is_rejected_outside_draft_but_tolerated_in_draft()
    {
        var draft = Draft();
        draft.UpdateContent("Desc", Now.AddDays(-1), Now); // allowed while drafting
        Assert.Equal(Now.AddDays(-1), draft.ClosesAt);

        var published = InStatus(JobStatus.Published);
        var ex = Assert.Throws<JobValidationException>(() => published.UpdateContent("Desc", Now.AddMinutes(-1), Now));
        Assert.Equal("closesAt", ex.Field);
    }

    [Fact]
    public void Description_limits_and_required()
    {
        var job = Draft();
        job.UpdateContent(new string('a', JobRules.MaxDescription), null, Now);
        Assert.Equal("description", Assert.Throws<JobValidationException>(() => job.UpdateContent(new string('a', JobRules.MaxDescription + 1), null, Now)).Field);
        Assert.Throws<JobValidationException>(() => job.UpdateContent("  ", null, Now));
    }

    [Fact]
    public void Description_with_sensitive_criteria_is_rejected()
    {
        var job = Draft();
        Assert.Throws<JobValidationException>(() => job.UpdateContent("Candidatos com idade ate 30 anos", null, Now));
    }

    [Fact]
    public void Publish_returns_history_and_sets_PublishedAt()
    {
        var job = Draft();
        var at = Now.AddHours(1);
        var history = job.TransitionTo(JobStatus.Published, User, at, 1, "ready");
        Assert.Equal(JobStatus.Published, job.Status);
        Assert.Equal(at, job.PublishedAt);
        Assert.Equal(JobStatus.Draft, history.From);
        Assert.Equal(JobStatus.Published, history.To);
        Assert.Equal(User, history.ByUserId);
        Assert.Equal(at, history.At);
        Assert.Equal("ready", history.Reason);
        Assert.Equal(job.Id, history.JobId);
        Assert.Equal(job.OrganizationId, history.OrganizationId);
    }

    [Fact]
    public void Publish_requires_at_least_one_requirement()
    {
        var job = Draft();
        var ex = Assert.Throws<JobValidationException>(() => job.TransitionTo(JobStatus.Published, User, Now, 0, null));
        Assert.Equal("requirements", ex.Field);
        Assert.Equal(JobStatus.Draft, job.Status);
    }

    [Fact]
    public void Publish_requires_title_description_and_location()
    {
        var blank = new Job(Org, User, Now);
        Assert.Throws<JobValidationException>(() => blank.TransitionTo(JobStatus.Published, User, Now, 1, null));
        Assert.Equal(JobStatus.Draft, blank.Status);
    }

    [Fact]
    public void Publish_requires_future_closesAt()
    {
        var job = Draft();
        job.UpdateContent("Desc", Now.AddDays(-1), Now);
        Assert.Throws<JobValidationException>(() => job.TransitionTo(JobStatus.Published, User, Now, 1, null));
        Assert.Equal(JobStatus.Draft, job.Status);
        job.UpdateContent("Desc", Now.AddDays(1), Now);
        job.TransitionTo(JobStatus.Published, User, Now, 1, null);
        Assert.Equal(JobStatus.Published, job.Status);
    }

    [Fact]
    public void Resume_does_not_overwrite_PublishedAt_and_requires_a_requirement()
    {
        var job = Draft();
        var first = Now.AddHours(1);
        job.TransitionTo(JobStatus.Published, User, first, 1, null);
        job.TransitionTo(JobStatus.Paused, User, first.AddDays(1), 1, null);
        Assert.Throws<JobValidationException>(() => job.TransitionTo(JobStatus.Published, User, first.AddDays(2), 0, null));
        Assert.Equal(JobStatus.Paused, job.Status);
        job.TransitionTo(JobStatus.Published, User, first.AddDays(2), 1, null);
        Assert.Equal(first, job.PublishedAt);
    }

    [Fact]
    public void Closing_sets_ClosedAt()
    {
        var job = InStatus(JobStatus.Published);
        var at = Now.AddDays(3);
        var history = job.TransitionTo(JobStatus.Closed, User, at, 1, "filled");
        Assert.Equal(at, job.ClosedAt);
        Assert.Equal(JobStatus.Published, history.From);
        Assert.Equal(JobStatus.Closed, history.To);
    }

    [Theory]
    [InlineData(JobStatus.Draft, JobStatus.Paused)]
    [InlineData(JobStatus.Draft, JobStatus.Closed)]
    [InlineData(JobStatus.Published, JobStatus.Draft)]
    [InlineData(JobStatus.Published, JobStatus.Archived)]
    [InlineData(JobStatus.Closed, JobStatus.Published)]
    [InlineData(JobStatus.Archived, JobStatus.Published)]
    [InlineData(JobStatus.Archived, JobStatus.Draft)]
    public void Invalid_transition_throws_and_leaves_state_unchanged(JobStatus from, JobStatus to)
    {
        var job = InStatus(from);
        var updated = job.UpdatedAt;
        var published = job.PublishedAt;
        var closed = job.ClosedAt;
        Assert.Throws<JobStateException>(() => job.TransitionTo(to, User, Now.AddDays(9), 1, null));
        Assert.Equal(from, job.Status);
        Assert.Equal(updated, job.UpdatedAt);
        Assert.Equal(published, job.PublishedAt);
        Assert.Equal(closed, job.ClosedAt);
    }

    [Fact]
    public void Archive_is_possible_from_draft_and_closed()
    {
        var draft = InStatus(JobStatus.Draft);
        Assert.Equal(JobStatus.Archived, draft.TransitionTo(JobStatus.Archived, User, Now, 0, "obsolete").To);
        var closed = InStatus(JobStatus.Closed);
        closed.TransitionTo(JobStatus.Archived, User, Now, 1, null);
        Assert.Equal(JobStatus.Archived, closed.Status);
    }

    [Fact]
    public void Reason_is_length_limited()
    {
        var job = Draft();
        Assert.Throws<JobValidationException>(() => job.TransitionTo(JobStatus.Published, User, Now, 1, new string('r', JobRules.MaxReason + 1)));
        Assert.Equal(JobStatus.Draft, job.Status);
    }

    [Fact]
    public void IsOpen_depends_on_status_and_expiry()
    {
        var open = InStatus(JobStatus.Published);
        Assert.True(open.IsOpen(Now));

        open.UpdateContent("Desc", Now.AddDays(1), Now);
        Assert.True(open.IsOpen(Now));
        Assert.False(open.IsOpen(Now.AddDays(1)));       // exactly at ClosesAt is expired
        Assert.False(open.IsOpen(Now.AddDays(2)));

        Assert.False(InStatus(JobStatus.Draft).IsOpen(Now));
        Assert.False(InStatus(JobStatus.Paused).IsOpen(Now));
        Assert.False(InStatus(JobStatus.Closed).IsOpen(Now));
        Assert.False(InStatus(JobStatus.Archived).IsOpen(Now));
    }

    [Theory]
    [InlineData(JobStatus.Draft, true)]
    [InlineData(JobStatus.Paused, true)]
    [InlineData(JobStatus.Published, false)]
    [InlineData(JobStatus.Closed, false)]
    [InlineData(JobStatus.Archived, false)]
    public void EnsureRequirementsEditable_only_in_draft_or_paused(JobStatus status, bool allowed)
    {
        var job = InStatus(status);
        if (allowed) job.EnsureRequirementsEditable();
        else Assert.Throws<JobStateException>(job.EnsureRequirementsEditable);
    }

    [Fact]
    public void Touch_advances_UpdatedAt_only()
    {
        var job = Draft();
        job.Touch(Now.AddMinutes(5));
        Assert.Equal(Now.AddMinutes(5), job.UpdatedAt);
        Assert.Equal(JobStatus.Draft, job.Status);
    }

    [Fact]
    public void Structure_validation_reports_the_field_without_echoing_the_value()
    {
        var job = Draft();
        var secret = new string('x', JobRules.MaxTitle + 1);
        var ex = Assert.Throws<JobValidationException>(() =>
            job.UpdateStructure(secret, "Loc", WorkMode.Remote, EmploymentType.FullTime, SeniorityLevel.Mid, null, null, null, false, Now));
        Assert.Equal("title", ex.Field);
        Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        Assert.Equal("Backend Developer", job.Title);
    }
}
