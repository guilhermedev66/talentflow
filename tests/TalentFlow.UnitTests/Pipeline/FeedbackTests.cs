using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;
using static TalentFlow.UnitTests.Pipeline.PipelineTestData;

namespace TalentFlow.UnitTests.Pipeline;

public class FeedbackTests
{
    private static readonly Guid EvaluatorId = Guid.NewGuid();
    private static readonly Guid StageId = Guid.NewGuid();

    private static Evaluation NewEvaluation(JobApplication? app = null, IReadOnlyList<CriterionScore>? scores = null, string? comment = "Solid.",
        Recommendation rec = Recommendation.Yes) => new(app ?? At(3), StageId, EvaluatorId, rec, scores, comment, Now);

    // ---------------- Evaluation ----------------

    [Fact]
    public void An_evaluation_copies_the_hierarchy_and_stores_scores()
    {
        var app = At(3);
        var e = new Evaluation(app, StageId, EvaluatorId, Recommendation.StrongYes,
            [new CriterionScore("Communication", 5), new CriterionScore("Coding", 4)], "Great.", Now);
        Assert.Equal(app.Id, e.ApplicationId);
        Assert.Equal(app.JobId, e.JobId);
        Assert.Equal(app.OrganizationId, e.OrganizationId);
        Assert.Equal(StageId, e.StageId);
        Assert.Equal(EvaluatorId, e.EvaluatorUserId);
        Assert.Equal(Recommendation.StrongYes, e.Recommendation);
        Assert.Equal(2, e.Scores().Count);
        Assert.Equal("Great.", e.Comment);
        Assert.Equal(Now, e.CreatedAt);
    }

    [Fact]
    public void Evaluation_has_no_aggregate_score_member()
    {
        var names = typeof(Evaluation).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(names, n => n.Contains("Average", StringComparison.OrdinalIgnoreCase) || n.Contains("Total", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Score", StringComparison.OrdinalIgnoreCase) || n.Contains("Rank", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Undefined_recommendation_is_rejected()
    {
        var ex = Assert.Throws<JobValidationException>(() => NewEvaluation(rec: (Recommendation)99));
        Assert.Equal("recommendation", ex.Field);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(-1)]
    public void Scores_outside_one_to_five_are_rejected(int score) =>
        Assert.Throws<JobValidationException>(() => NewEvaluation(scores: [new CriterionScore("Coding", score)]));

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void Scores_at_the_boundaries_are_accepted(int score) =>
        Assert.Equal(score, NewEvaluation(scores: [new CriterionScore("Coding", score)]).Scores()[0].Score);

    [Fact]
    public void More_than_ten_criteria_are_rejected_and_ten_are_accepted()
    {
        var ten = Enumerable.Range(1, 10).Select(i => new CriterionScore($"C{i}", 3)).ToList();
        Assert.Equal(10, NewEvaluation(scores: ten).Scores().Count);
        ten.Add(new CriterionScore("C11", 3));
        Assert.Throws<JobValidationException>(() => NewEvaluation(scores: ten));
    }

    [Fact]
    public void Duplicate_empty_and_long_criteria_are_rejected()
    {
        Assert.Throws<JobValidationException>(() => NewEvaluation(scores: [new CriterionScore("Coding", 3), new CriterionScore("CODING", 4)]));
        Assert.Throws<JobValidationException>(() => NewEvaluation(scores: [new CriterionScore("", 3)]));
        Assert.Throws<JobValidationException>(() => NewEvaluation(scores: [new CriterionScore(new string('x', Evaluation.MaxCriterionName + 1), 3)]));
        Assert.Equal(new string('x', 60), NewEvaluation(scores: [new CriterionScore(new string('x', 60), 3)]).Scores()[0].Criterion);
    }

    [Fact]
    public void Comment_over_2000_or_with_control_characters_is_rejected_and_optional_otherwise()
    {
        Assert.Throws<JobValidationException>(() => NewEvaluation(comment: new string('c', Evaluation.MaxComment + 1)));
        Assert.Throws<JobValidationException>(() => NewEvaluation(comment: "bad\u0000comment"));
        Assert.Throws<JobValidationException>(() => NewEvaluation(comment: "rtl‮text"));
        Assert.Null(NewEvaluation(comment: "   ").Comment);
        Assert.Equal("line1\nline2", NewEvaluation(comment: "line1\nline2").Comment);   // multi-line allowed
    }

    [Fact]
    public void Evaluations_can_only_be_created_for_active_applications()
    {
        Assert.Throws<ApplicationStateException>(() => NewEvaluation(Rejected()));
        Assert.Throws<ApplicationStateException>(() => NewEvaluation(HiredApp()));
        Assert.Throws<ApplicationStateException>(() => NewEvaluation(Withdrawn()));
    }

    [Fact]
    public void Evaluation_update_changes_values_and_requires_an_active_application()
    {
        var app = At(3);
        var e = NewEvaluation(app);
        e.Update(app, Recommendation.No, [new CriterionScore("Coding", 2)], "Changed my mind.", Now.AddHours(1));
        Assert.Equal(Recommendation.No, e.Recommendation);
        Assert.Equal("Changed my mind.", e.Comment);
        Assert.Equal(Now.AddHours(1), e.UpdatedAt);
        Assert.Equal(Now, e.CreatedAt);
        app.Reject(ReasonCode.PositionFilled, null, Actor, Now);
        Assert.Throws<ApplicationStateException>(() => e.Update(app, Recommendation.Yes, null, null, Now));
    }

    [Fact]
    public void Evaluation_requires_a_stage_and_an_evaluator()
    {
        Assert.Throws<ArgumentException>(() => new Evaluation(At(3), Guid.Empty, EvaluatorId, Recommendation.Yes, null, null, Now));
        Assert.Throws<ArgumentException>(() => new Evaluation(At(3), StageId, Guid.Empty, Recommendation.Yes, null, null, Now));
    }

    // ---------------- ApplicationNote ----------------

    private static ApplicationNote NewNote(JobApplication? app = null, string? text = "Called the referee.", NoteVisibility vis = NoteVisibility.Author) =>
        new(app ?? At(3), Actor, text, vis, Now);

    [Fact]
    public void A_note_copies_the_hierarchy_and_trims_the_text()
    {
        var app = At(3);
        var n = new ApplicationNote(app, Actor, "  hello  ", NoteVisibility.Team, Now);
        Assert.Equal(app.Id, n.ApplicationId);
        Assert.Equal(app.JobId, n.JobId);
        Assert.Equal(app.OrganizationId, n.OrganizationId);
        Assert.Equal(Actor, n.AuthorUserId);
        Assert.Equal("hello", n.Text);
        Assert.Equal(NoteVisibility.Team, n.Visibility);
    }

    [Fact]
    public void Note_text_must_be_present_short_and_clean()
    {
        Assert.Throws<JobValidationException>(() => NewNote(text: ""));
        Assert.Throws<JobValidationException>(() => NewNote(text: "   "));
        Assert.Throws<JobValidationException>(() => NewNote(text: new string('t', ApplicationNote.MaxText + 1)));
        Assert.Throws<JobValidationException>(() => NewNote(text: "bad\u0000text"));
        Assert.Equal(ApplicationNote.MaxText, NewNote(text: new string('t', ApplicationNote.MaxText)).Text.Length);
    }

    [Fact]
    public void Undefined_note_visibility_is_rejected()
    {
        Assert.Throws<JobValidationException>(() => NewNote(vis: (NoteVisibility)99));
        var n = NewNote();
        Assert.Throws<JobValidationException>(() => n.Update(At(3), "x", (NoteVisibility)99, Now));
    }

    [Fact]
    public void Author_note_can_be_shared_but_a_team_note_cannot_become_private_again()
    {
        var app = At(3);
        var n = new ApplicationNote(app, Actor, "private thought", NoteVisibility.Author, Now);
        n.Update(app, "private thought, edited", NoteVisibility.Author, Now.AddMinutes(1));
        Assert.Equal(NoteVisibility.Author, n.Visibility);
        n.Update(app, "now shared", NoteVisibility.Team, Now.AddMinutes(2));
        Assert.Equal(NoteVisibility.Team, n.Visibility);
        Assert.Throws<ApplicationStateException>(() => n.Update(app, "back to private?", NoteVisibility.Author, Now.AddMinutes(3)));
        Assert.Equal(NoteVisibility.Team, n.Visibility);
        Assert.Equal("now shared", n.Text);
    }

    [Fact]
    public void Note_update_advances_updated_at_monotonically()
    {
        var app = At(3);
        var n = NewNote(app);
        var before = n.UpdatedAt;
        n.Update(app, "same instant", NoteVisibility.Author, Now);   // same clock tick must still move forward
        Assert.True(n.UpdatedAt > before);
    }

    [Fact]
    public void Notes_are_blocked_for_withdrawn_but_allowed_for_rejected_and_hired()
    {
        Assert.Throws<ApplicationStateException>(() => NewNote(Withdrawn()));
        Assert.NotNull(NewNote(Rejected()));
        Assert.NotNull(NewNote(HiredApp()));
        var app = At(3);
        var n = NewNote(app);
        app.Withdraw(null, Now);
        Assert.Throws<ApplicationStateException>(() => n.Update(app, "late", NoteVisibility.Author, Now));
    }

    [Fact]
    public void A_note_requires_an_author()
    {
        Assert.Throws<ArgumentException>(() => new ApplicationNote(At(3), Guid.Empty, "x", NoteVisibility.Team, Now));
    }
}
