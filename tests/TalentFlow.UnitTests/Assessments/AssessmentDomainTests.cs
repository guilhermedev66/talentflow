using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Assessments;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;

namespace TalentFlow.UnitTests.Assessments;

public class QuestionnaireRulesTests
{
    private static readonly Guid Org = Guid.NewGuid(), Actor = Guid.NewGuid();

    private static QuestionnaireVersion Draft(int? limit = null) => new(new Questionnaire(Org, Actor, "Backend quiz", Now), 1, "Backend quiz", limit, Now);

    private static QuestionDraft Single(params (string Text, bool Correct)[] options) =>
        new(QuestionKind.SingleChoice, "Pick one", true, 10, options.Select(o => new OptionDraft(o.Text, o.Correct)).ToList());

    private static readonly QuestionDraft Good = Single(("A", true), ("B", false));

    private static void AssertInvalid(params QuestionDraft[] content) =>
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateForPublish(content));

    [Fact]
    public void A_complete_scorable_version_publishes_and_becomes_immutable_metadata()
    {
        var v = Draft(30);
        v.Publish([Good], Now);
        Assert.Equal(QuestionnaireVersionStatus.Published, v.Status);
        Assert.Equal(Now, v.PublishedAt);
        Assert.Equal("version_not_draft", Assert.Throws<AssessmentStateException>(() => v.SetMetadata("x", null, Now)).Code);
        Assert.Equal("version_not_draft", Assert.Throws<AssessmentStateException>(() => v.Publish([Good], Now)).Code);
    }

    [Fact]
    public void Publishing_rules_are_enforced()
    {
        AssertInvalid();                                                                                   // no question
        AssertInvalid(Single(("A", true)));                                                                // fewer than 2 options
        AssertInvalid(Single(("A", false), ("B", false)));                                                 // no correct option
        AssertInvalid(Single(("A", true), ("B", true)));                                                   // two correct on a single choice
        AssertInvalid(Single(("A", true), ("a", false)));                                                  // duplicated option text
        AssertInvalid(new QuestionDraft(QuestionKind.MultiChoice, "Pick", false, 5, [new("A", false), new("B", false)]));
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateForPublish(Enumerable.Range(0, 11)
            .Select(_ => new QuestionDraft(QuestionKind.SingleChoice, "Q", false, 100, [new("A", true), new("B", false)])).ToList()));   // 1100 points
        AssertInvalid(new QuestionDraft(QuestionKind.SingleChoice, "Qual a sua idade?", false, null, [new("A", true), new("B", false)]));    // sensitive term
    }

    [Fact]
    public void Multiple_choice_needs_at_least_one_correct_and_text_questions_need_none()
    {
        QuestionnaireRules.ValidateForPublish([
            new QuestionDraft(QuestionKind.MultiChoice, "Pick", true, 20, [new("A", true), new("B", true), new("C", false)]),
            new QuestionDraft(QuestionKind.LongText, "Explain", false, null, null)]);
    }

    [Fact]
    public void Structure_limits_apply_to_drafts()
    {
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateStructure(Enumerable.Range(0, 31).Select(_ => Good).ToList()));
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateStructure([new QuestionDraft(QuestionKind.ShortText, "Q", false, null, [new("A", false)])]));
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateStructure([new QuestionDraft(QuestionKind.LongText, "Q", false, 5, null)]));
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateStructure(
            [new QuestionDraft(QuestionKind.SingleChoice, "Q", false, 101, [new("A", true), new("B", false)])]));
        Assert.Throws<AssessmentValidationException>(() => QuestionnaireRules.ValidateStructure(
            [new QuestionDraft(QuestionKind.MultiChoice, "Q", false, 1, Enumerable.Range(0, 11).Select(i => new OptionDraft($"O{i}", true)).ToList())]));
    }

    [Fact]
    public void Time_limit_title_and_control_characters_are_validated_without_echo()
    {
        Assert.Throws<AssessmentValidationException>(() => Draft(4));
        Assert.Throws<AssessmentValidationException>(() => Draft(241));
        Assert.NotNull(Draft(5)); Assert.NotNull(Draft(240));
        var e = Assert.Throws<AssessmentValidationException>(() => new Questionnaire(Org, Actor, "bad‮title", Now));
        Assert.DoesNotContain("bad", e.Message);
        Assert.Throws<AssessmentValidationException>(() => new Questionnaire(Org, Actor, new string('x', 121), Now));
    }

    [Fact]
    public void Only_a_published_version_can_be_retired_and_a_retired_one_cannot_be_assigned()
    {
        var v = Draft();
        Assert.Equal("version_not_published", Assert.Throws<AssessmentStateException>(() => v.Retire(Now)).Code);
        v.Publish([Good], Now); v.Retire(Now.AddDays(1));
        Assert.Equal(QuestionnaireVersionStatus.Retired, v.Status);
        Assert.Equal("version_not_published", Assert.Throws<AssessmentStateException>(() => v.EnsureAssignable()).Code);
    }

    [Fact]
    public void Build_generates_ids_and_contiguous_orders_and_round_trips_to_drafts()
    {
        var v = Draft();
        var (questions, options) = QuestionnaireRules.Build(v, [Good, new QuestionDraft(QuestionKind.ShortText, "Name?", false, null, null)]);
        Assert.Equal([1, 2], questions.Select(q => q.Order));
        Assert.All(questions, q => { Assert.NotEqual(Guid.Empty, q.Id); Assert.Equal(v.Id, q.VersionId); Assert.Equal(Org, q.OrganizationId); });
        Assert.Equal([1, 2], options.Select(o => o.Order));
        Assert.Equal(2, QuestionnaireRules.ToDrafts(questions, options).Count);
    }
}

public class AssignmentLifecycleTests
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly DateTimeOffset T0 = Now;

    private static QuestionnaireVersion Published(int? limit)
    {
        var v = new QuestionnaireVersion(new Questionnaire(Guid.NewGuid(), Actor, "Quiz", T0), 1, "Quiz", limit, T0);
        v.Publish([new QuestionDraft(QuestionKind.SingleChoice, "Q", true, 10, [new("A", true), new("B", false)])], T0);
        return v;
    }

    private static AssessmentAssignment Assign(int? limit = null, int days = 3, JobApplication? app = null) =>
        AssessmentAssignment.Create(app ?? MakeApplication(), Guid.NewGuid(), Published(limit), Actor, days, T0);

    [Fact]
    public void Create_sets_server_side_values_and_checks_inputs()
    {
        var app = MakeApplication();
        var a = AssessmentAssignment.Create(app, Guid.NewGuid(), Published(null), Actor, 5, T0);
        Assert.Equal(AssignmentStatus.Pending, a.Status);
        Assert.Equal(T0.AddDays(5), a.DueAt);
        Assert.Equal(app.OrganizationId, a.OrganizationId);
        Assert.Equal(app.JobId, a.JobId);
        Assert.Throws<AssessmentValidationException>(() => Assign(days: 0));
        Assert.Throws<AssessmentValidationException>(() => Assign(days: 31));
        var draft = new QuestionnaireVersion(new Questionnaire(Guid.NewGuid(), Actor, "Q", T0), 1, "Q", null, T0);
        Assert.Equal("version_not_published", Assert.Throws<AssessmentStateException>(() => AssessmentAssignment.Create(app, Guid.NewGuid(), draft, Actor, 3, T0)).Code);
        var rejected = MakeApplication(); rejected.Reject(TalentFlow.Domain.Pipeline.ReasonCode.RequirementsNotMet, null, Actor, T0);
        Assert.Equal("application_not_active", Assert.Throws<AssessmentStateException>(() => Assign(app: rejected)).Code);
    }

    [Fact]
    public void Start_needs_the_notice_is_idempotent_and_fixes_the_deadline_once()
    {
        var a = Assign(limit: 30);
        Assert.Throws<AssessmentValidationException>(() => a.Start(30, noticeAccepted: false, T0.AddHours(1)));
        Assert.True(a.Start(30, true, T0.AddHours(1)));
        var (startedAt, expiresAt, deadline) = (a.StartedAt, a.ExpiresAt, a.SubmitDeadline);
        Assert.Equal(AssignmentStatus.InProgress, a.Status);
        Assert.Equal(T0.AddHours(1).AddMinutes(30), expiresAt);
        Assert.Equal(expiresAt!.Value.AddSeconds(30), deadline);
        Assert.Equal(AssessmentLimits.NoticeVersion, a.NoticeVersion);
        Assert.False(a.Start(30, true, T0.AddHours(1).AddMinutes(10)));   // a repeat never restarts the clock
        Assert.Equal(startedAt, a.StartedAt); Assert.Equal(expiresAt, a.ExpiresAt); Assert.Equal(deadline, a.SubmitDeadline);
    }

    [Fact]
    public void Tolerance_applies_to_the_time_limit_only_never_to_DueAt()
    {
        var limited = Assign(limit: 30);
        limited.Start(30, true, T0);
        limited.EnsureAnswerable(T0.AddMinutes(30).AddSeconds(29));
        Assert.Equal("assessment_expired", Assert.Throws<AssessmentStateException>(() => limited.EnsureAnswerable(T0.AddMinutes(30).AddSeconds(31))).Code);

        // the limit (240 min) is longer than what remains until DueAt: DueAt wins and has no tolerance
        var nearDue = Assign(limit: 240, days: 1);
        nearDue.Start(240, true, T0.AddHours(23));
        Assert.Equal(nearDue.DueAt, nearDue.ExpiresAt);
        Assert.Equal(nearDue.DueAt, nearDue.SubmitDeadline);
        nearDue.EnsureAnswerable(nearDue.DueAt);
        Assert.Equal("assessment_expired", Assert.Throws<AssessmentStateException>(() => nearDue.EnsureAnswerable(nearDue.DueAt.AddSeconds(1))).Code);

        // no limit at all: the end is DueAt
        var unlimited = Assign(limit: null);
        unlimited.Start(null, true, T0);
        Assert.Equal(unlimited.DueAt, unlimited.SubmitDeadline);
    }

    [Fact]
    public void Nothing_can_be_answered_before_the_start_or_after_a_terminal_state()
    {
        var a = Assign();
        Assert.Equal("assessment_not_started", Assert.Throws<AssessmentStateException>(() => a.EnsureAnswerable(T0)).Code);
        Assert.Equal("assessment_expired", Assert.Throws<AssessmentStateException>(() => a.Start(null, true, a.DueAt.AddSeconds(1))).Code);
        a.Start(null, true, T0);
        a.Submit(T0.AddMinutes(5), "k1", "hash");
        Assert.Equal("assessment_already_submitted", Assert.Throws<AssessmentStateException>(() => a.EnsureAnswerable(T0.AddMinutes(6))).Code);
        Assert.Equal("assessment_already_submitted", Assert.Throws<AssessmentStateException>(() => a.Cancel(T0.AddMinutes(6))).Code);
        a.Expire(T0.AddDays(10));   // Expired never overwrites Submitted
        Assert.Equal(AssignmentStatus.Submitted, a.Status);
    }

    [Fact]
    public void Submit_replay_is_decided_by_key_body_and_window()
    {
        var a = Assign();
        a.Start(null, true, T0);
        a.Submit(T0.AddMinutes(5), "key-1", "h1");
        Assert.True(a.IsReplay("key-1", T0.AddHours(23)));
        Assert.False(a.IsReplay("key-1", T0.AddHours(25)));
        Assert.False(a.IsReplay("other", T0.AddHours(1)));
        Assert.False(a.IsReplay(null, T0.AddHours(1)));
        Assert.True(a.SameBodyAs("h1")); Assert.False(a.SameBodyAs("h2"));
        Assert.Throws<AssessmentValidationException>(() => Assign().Also(x => x.Start(null, true, T0)).Submit(T0, new string('k', 65), "h"));
    }

    [Fact]
    public void Cancel_and_expire_only_apply_to_open_assignments()
    {
        var a = Assign();
        a.Cancel(T0);
        Assert.Equal(AssignmentStatus.Cancelled, a.Status);
        Assert.Equal("assessment_not_open", Assert.Throws<AssessmentStateException>(() => a.Cancel(T0)).Code);
        Assert.Equal("assessment_not_open", Assert.Throws<AssessmentStateException>(() => a.Start(null, true, T0)).Code);
        var b = Assign();
        b.Expire(T0.AddDays(5));
        Assert.Equal(AssignmentStatus.Expired, b.Status);
        Assert.True(Assign().IsPastDeadline(T0.AddDays(4)));
        Assert.False(Assign().IsPastDeadline(T0.AddDays(2)));
    }
}

internal static class Fluent
{
    public static T Also<T>(this T value, Action<T> action) { action(value); return value; }
}

public class AnswerRulesAndScoringTests
{
    private static readonly FrozenQuestion Single = new(Guid.NewGuid(), QuestionKind.SingleChoice, true, 10,
        [new(Guid.NewGuid(), 1, true), new(Guid.NewGuid(), 2, false)]);
    private static readonly FrozenQuestion Multi = new(Guid.NewGuid(), QuestionKind.MultiChoice, false, 20,
        [new(Guid.NewGuid(), 1, true), new(Guid.NewGuid(), 2, true), new(Guid.NewGuid(), 3, false)]);
    private static readonly FrozenQuestion Short = new(Guid.NewGuid(), QuestionKind.ShortText, false, null, []);
    private static readonly FrozenQuestion Long = new(Guid.NewGuid(), QuestionKind.LongText, false, null, []);
    private static readonly FrozenQuestion[] Quiz = [Single, Multi, Short, Long];

    private static AnswerInput Pick(FrozenQuestion q, params int[] orders) => new(q.Id, orders.Select(o => q.Options.Single(x => x.Order == o).Id).ToList(), null);

    private static void AssertGeneric(Action act) => Assert.Equal("answers are invalid.", Assert.Throws<AssessmentValidationException>(act).Message);

    [Fact]
    public void Valid_answers_pass_and_empty_answers_count_as_unanswered()
    {
        var ok = AnswerRules.Validate(Quiz, [Pick(Single, 1), Pick(Multi, 1, 2), new(Short.Id, null, " hi "), new(Long.Id, null, "line1\nline2")], complete: true);
        Assert.Equal(4, ok.Count);
        Assert.Equal("hi", ok.Single(a => a.QuestionId == Short.Id).Text);
        Assert.Empty(AnswerRules.Validate(Quiz, [new(Short.Id, null, "   ")], complete: false));
        Assert.Empty(AnswerRules.Validate(Quiz, null, complete: false));
    }

    [Fact]
    public void Every_invalid_shape_yields_the_same_generic_error()
    {
        var foreignOption = new AnswerInput(Single.Id, [Multi.Options[0].Id], null);
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Guid.NewGuid(), null, "x")], false));                        // unknown question
        AssertGeneric(() => AnswerRules.Validate(Quiz, [foreignOption], false));                                           // option of another question
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Single.Id, [Guid.NewGuid()], null)], false));                  // unknown option
        AssertGeneric(() => AnswerRules.Validate(Quiz, [Pick(Single, 1, 2)], false));                                      // two on a single choice
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Single.Id, [Single.Options[0].Id, Single.Options[0].Id], null)], false));   // duplicate id
        AssertGeneric(() => AnswerRules.Validate(Quiz, [Pick(Single, 1), Pick(Single, 2)], false));                        // two answers, same question
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Single.Id, [Single.Options[0].Id], "text on choice")], false));
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Short.Id, [Single.Options[0].Id], null)], false));             // options on text
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Short.Id, null, new string('x', 501))], false));               // short text limit
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Long.Id, null, new string('x', 4001))], false));              // long text limit
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Long.Id, null, "bidi‮")], false));
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Short.Id, null, "line1\nline2")], false));                     // newline only in long text
        AssertGeneric(() => AnswerRules.Validate(Quiz, [new(Long.Id, null, "nul\0")], false));
    }

    [Fact]
    public void Required_questions_are_enforced_only_on_submit()
    {
        AnswerRules.Validate(Quiz, [Pick(Multi, 1)], complete: false);
        AssertGeneric(() => AnswerRules.Validate(Quiz, [Pick(Multi, 1)], complete: true));
    }

    [Fact]
    public void Scoring_is_deterministic_all_or_nothing_and_never_scores_text()
    {
        var (score, max) = AssessmentScoring.Compute(Quiz, AnswerRules.Validate(Quiz, [Pick(Single, 1), Pick(Multi, 1, 2), new(Long.Id, null, "essay")], true));
        Assert.Equal((30, 30), (score, max));
        Assert.Equal((10, 30), AssessmentScoring.Compute(Quiz, AnswerRules.Validate(Quiz, [Pick(Single, 1), Pick(Multi, 1)], true)));    // multi: partial = 0
        Assert.Equal((0, 30), AssessmentScoring.Compute(Quiz, AnswerRules.Validate(Quiz, [Pick(Single, 2), Pick(Multi, 1, 2, 3)], true)));
        Assert.Equal((0, 30), AssessmentScoring.Compute(Quiz, AnswerRules.Validate(Quiz, [Pick(Multi, 3)], false)));   // unanswered single scores nothing
        Assert.Equal((null, null), AssessmentScoring.Compute([Short, Long], []));
        Assert.Equal((null, null), AssessmentScoring.Compute([new FrozenQuestion(Guid.NewGuid(), QuestionKind.SingleChoice, true, null, [new(Guid.NewGuid(), 1, true), new(Guid.NewGuid(), 2, false)])], []));
    }
}
