using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using TalentFlow.Domain.Pipeline;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;
using static TalentFlow.UnitTests.Pipeline.PipelineTestData;

namespace TalentFlow.UnitTests.Pipeline;

public class ApplicationPipelineStateMachineTests
{
    // ---------------- move ----------------

    [Fact]
    public void Moving_forward_one_stage_needs_no_reason_and_records_movement_and_event()
    {
        var app = At(1);
        var t = app.MoveTo(Stage(1), Stage(2), null, "looks good", Actor, Now.AddDays(1));
        Assert.NotNull(t);
        Assert.Equal(Stage(2).Id, app.CurrentStageId);
        Assert.Equal(Now.AddDays(1), app.StageEnteredAt);
        Assert.Equal(ApplicationStatus.Active, app.Status);
        Assert.Equal(Stage(1).Id, t!.Movement.FromStageId);
        Assert.Equal(Stage(2).Id, t.Movement.ToStageId);
        Assert.Equal(ApplicationStatus.Active, t.Movement.FromStatus);
        Assert.Equal(ApplicationStatus.Active, t.Movement.ToStatus);
        Assert.Null(t.Movement.ReasonCode);
        Assert.Equal("looks good", t.Movement.Note);
        Assert.Equal(Actor, t.Movement.ByUserId);
        Assert.Equal(app.OrganizationId, t.Movement.OrganizationId);
        Assert.Equal(ApplicationEventType.StageChanged, t.Event.Type);
        Assert.Equal(Stage(2).Id, t.Event.StageId);
    }

    [Fact]
    public void Skipping_stages_requires_a_move_reason()
    {
        var app = At(1);
        var ex = Assert.Throws<ApplicationValidationException>(() => app.MoveTo(Stage(1), Stage(3), null, null, Actor, Now));
        Assert.Equal("reasonCode", ex.Field);
        Assert.Equal(Stage(1).Id, app.CurrentStageId);   // unchanged on failure
    }

    [Fact]
    public void Skipping_stages_with_fast_track_is_allowed()
    {
        var app = At(1);
        var t = app.MoveTo(Stage(1), Stage(4), ReasonCode.FastTrack, null, Actor, Now);
        Assert.Equal(Stage(4).Id, app.CurrentStageId);
        Assert.Equal(ReasonCode.FastTrack, t!.Movement.ReasonCode);
    }

    [Fact]
    public void Going_back_one_stage_with_correction_is_allowed_and_without_reason_is_not()
    {
        var app = At(4);
        Assert.Throws<ApplicationValidationException>(() => app.MoveTo(Stage(4), Stage(3), null, null, Actor, Now));
        var t = app.MoveTo(Stage(4), Stage(3), ReasonCode.Correction, null, Actor, Now);
        Assert.Equal(Stage(3).Id, app.CurrentStageId);
        Assert.Equal(ReasonCode.Correction, t!.Movement.ReasonCode);
    }

    [Fact]
    public void Going_back_more_than_one_stage_is_a_state_error()
    {
        var app = At(5);
        Assert.Throws<ApplicationStateException>(() => app.MoveTo(Stage(5), Stage(3), ReasonCode.Correction, null, Actor, Now));
        Assert.Equal(Stage(5).Id, app.CurrentStageId);
    }

    [Fact]
    public void Moving_to_the_hired_stage_is_never_allowed_through_move()
    {
        var app = At(6);
        Assert.Throws<ApplicationStateException>(() => app.MoveTo(Stage(6), Stage(7), null, null, Actor, Now));
        var skipping = At(3);
        Assert.Throws<ApplicationStateException>(() => skipping.MoveTo(Stage(3), Stage(7), ReasonCode.FastTrack, null, Actor, Now));
    }

    [Fact]
    public void Moving_to_the_same_stage_is_idempotent_and_records_nothing()
    {
        var app = At(3);
        Assert.Null(app.MoveTo(Stage(3), Stage(3), null, null, Actor, Now.AddDays(1)));
        Assert.Equal(Now, app.StageEnteredAt);
    }

    [Theory]
    [InlineData(ReasonCode.RequirementsNotMet)]
    [InlineData(ReasonCode.Reconsidered)]
    public void A_move_with_a_rejection_or_reopen_reason_is_invalid(ReasonCode reason)
    {
        var app = At(1);
        Assert.Throws<ApplicationValidationException>(() => app.MoveTo(Stage(1), Stage(2), reason, null, Actor, Now));
        Assert.Throws<ApplicationValidationException>(() => app.MoveTo(Stage(1), Stage(4), reason, null, Actor, Now));
    }

    [Fact]
    public void Move_requires_the_expected_current_stage()
    {
        var app = At(2);
        Assert.Throws<ApplicationStateException>(() => app.MoveTo(Stage(3), Stage(4), null, null, Actor, Now));
    }

    [Fact]
    public void Move_note_longer_than_500_characters_is_rejected_and_nothing_changes()
    {
        var app = At(1);
        var ex = Assert.Throws<ApplicationValidationException>(() => app.MoveTo(Stage(1), Stage(2), null, new string('n', ApplicationMovement.MaxNote + 1), Actor, Now));
        Assert.Equal("note", ex.Field);
        Assert.Equal(Stage(1).Id, app.CurrentStageId);
        Assert.Equal(ApplicationStatus.Active, app.Status);
    }

    [Fact]
    public void Move_note_with_control_characters_is_rejected()
    {
        var app = At(1);
        Assert.Throws<ApplicationValidationException>(() => app.MoveTo(Stage(1), Stage(2), null, "bad\u0000note", Actor, Now));
    }

    public static TheoryData<string> TerminalApplications => new() { "Rejected", "Withdrawn", "Hired" };

    private static JobApplication Terminal(string kind) => kind switch { "Rejected" => Rejected(), "Withdrawn" => Withdrawn(), _ => HiredApp() };

    [Theory]
    [MemberData(nameof(TerminalApplications))]
    public void Terminal_applications_cannot_be_moved_rejected_or_hired(string kind)
    {
        var app = Terminal(kind);
        var current = new StageRef(app.CurrentStageId, kind == "Hired" ? 7 : 2, kind == "Hired" ? StageKind.Hired : StageKind.ResumeScreening);
        Assert.Throws<ApplicationStateException>(() => app.MoveTo(current, Stage(3), null, null, Actor, Now));
        Assert.Throws<ApplicationStateException>(() => app.Reject(ReasonCode.PositionFilled, null, Actor, Now));
        Assert.Throws<ApplicationStateException>(() => app.Hire(current, Stage(7), Actor, Now));
    }

    // ---------------- reject ----------------

    [Theory]
    [InlineData(ReasonCode.RequirementsNotMet)]
    [InlineData(ReasonCode.PositionFilled)]
    [InlineData(ReasonCode.CandidateDeclined)]
    [InlineData(ReasonCode.OtherJobRelated)]
    public void Reject_with_each_closed_list_reason(ReasonCode reason)
    {
        var app = At(4);
        var t = app.Reject(reason, "internal", Actor, Now.AddDays(1));
        Assert.Equal(ApplicationStatus.Rejected, app.Status);
        Assert.Equal(Stage(4).Id, app.CurrentStageId);   // stays where it was, so it can be reopened there
        Assert.Equal(ApplicationStatus.Active, t.Movement.FromStatus);
        Assert.Equal(ApplicationStatus.Rejected, t.Movement.ToStatus);
        Assert.Equal(reason, t.Movement.ReasonCode);
        Assert.Equal("internal", t.Movement.Note);
        Assert.Equal(ApplicationEventType.Rejected, t.Event.Type);
        Assert.Null(t.Event.StageId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ReasonCode.FastTrack)]
    [InlineData(ReasonCode.Correction)]
    [InlineData(ReasonCode.Reconsidered)]
    public void Reject_requires_a_rejection_reason(ReasonCode? reason)
    {
        var app = At(2);
        var ex = Assert.Throws<ApplicationValidationException>(() => app.Reject(reason, null, Actor, Now));
        Assert.Equal("reasonCode", ex.Field);
        Assert.Equal(ApplicationStatus.Active, app.Status);
    }

    // ---------------- hire ----------------

    [Fact]
    public void Hire_from_offer_moves_to_hired_and_is_terminal()
    {
        var app = At(6);
        var t = app.Hire(Stage(6), Stage(7), Actor, Now.AddDays(3));
        Assert.Equal(ApplicationStatus.Hired, app.Status);
        Assert.Equal(Stage(7).Id, app.CurrentStageId);
        Assert.Equal(Now.AddDays(3), app.StageEnteredAt);
        Assert.Equal(Stage(6).Id, t.Movement.FromStageId);
        Assert.Equal(Stage(7).Id, t.Movement.ToStageId);
        Assert.Equal(ApplicationStatus.Hired, t.Movement.ToStatus);
        Assert.Equal(ApplicationEventType.Hired, t.Event.Type);
        Assert.Equal(Stage(7).Id, t.Event.StageId);
        Assert.Throws<ApplicationStateException>(() => app.Reopen(ReasonCode.Reconsidered, null, Actor, Now));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void Hire_outside_the_offer_stage_is_a_state_error(int order)
    {
        var app = At(order);
        Assert.Throws<ApplicationStateException>(() => app.Hire(Stage(order), Stage(7), Actor, Now));
        Assert.Equal(ApplicationStatus.Active, app.Status);
    }

    [Fact]
    public void Hire_target_must_be_the_hired_stage()
    {
        var app = At(6);
        Assert.Throws<ApplicationStateException>(() => app.Hire(Stage(6), Stage(5), Actor, Now));
    }

    // ---------------- reopen ----------------

    [Fact]
    public void Reopen_returns_to_active_at_the_same_stage_and_counts()
    {
        var app = At(4);
        app.Reject(ReasonCode.PositionFilled, null, Actor, Now);
        var t = app.Reopen(ReasonCode.Reconsidered, "second look", Actor, Now.AddDays(5));
        Assert.Equal(ApplicationStatus.Active, app.Status);
        Assert.Equal(Stage(4).Id, app.CurrentStageId);
        Assert.Equal(1, app.ReopenCount);
        Assert.Equal(ApplicationStatus.Rejected, t.Movement.FromStatus);
        Assert.Equal(ApplicationStatus.Active, t.Movement.ToStatus);
        Assert.Equal(ReasonCode.Reconsidered, t.Movement.ReasonCode);
        Assert.Equal(ApplicationEventType.Reopened, t.Event.Type);
        Assert.Equal(Stage(4).Id, t.Event.StageId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ReasonCode.PositionFilled)]
    [InlineData(ReasonCode.FastTrack)]
    public void Reopen_requires_a_reopen_reason(ReasonCode? reason)
    {
        var app = Rejected();
        Assert.Throws<ApplicationValidationException>(() => app.Reopen(reason, null, Actor, Now));
        Assert.Equal(ApplicationStatus.Rejected, app.Status);
    }

    [Fact]
    public void Reopen_is_limited_to_two_times()
    {
        var app = At(3);
        for (var i = 0; i < JobApplication.MaxReopens; i++)
        {
            app.Reject(ReasonCode.RequirementsNotMet, null, Actor, Now);
            app.Reopen(i == 0 ? ReasonCode.Reconsidered : ReasonCode.ErrorCorrection, null, Actor, Now);
        }
        app.Reject(ReasonCode.RequirementsNotMet, null, Actor, Now);
        Assert.Throws<ApplicationStateException>(() => app.Reopen(ReasonCode.Reconsidered, null, Actor, Now));
        Assert.Equal(2, app.ReopenCount);
        Assert.Equal(ApplicationStatus.Rejected, app.Status);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Withdrawn")]
    [InlineData("Hired")]
    public void Only_rejected_applications_can_be_reopened(string kind)
    {
        var app = kind == "Active" ? At(2) : Terminal(kind);
        Assert.Throws<ApplicationStateException>(() => app.Reopen(ReasonCode.Reconsidered, null, Actor, Now));
    }

    // ---------------- event exposure ----------------

    [Fact]
    public void The_candidate_safe_event_exposes_no_note_or_reason()
    {
        var names = typeof(ApplicationEvent).GetProperties().Select(p => p.Name).ToHashSet();
        Assert.DoesNotContain("Note", names);
        Assert.DoesNotContain("ReasonCode", names);
        Assert.Contains("StageId", names);
    }

    [Fact]
    public void Every_transition_produces_both_a_movement_and_an_event_for_the_same_application()
    {
        var app = At(1);
        foreach (var t in new[]
        {
            app.MoveTo(Stage(1), Stage(2), null, null, Actor, Now)!,
            app.Reject(ReasonCode.PositionFilled, null, Actor, Now),
            app.Reopen(ReasonCode.Reconsidered, null, Actor, Now)
        })
        {
            Assert.Equal(app.Id, t.Movement.ApplicationId);
            Assert.Equal(app.Id, t.Event.ApplicationId);
            Assert.Equal(app.JobId, t.Movement.JobId);
        }
    }

    // ---------------- withdraw (M4 fix) ----------------

    [Fact]
    public void Withdraw_is_idempotent_for_withdrawn_and_forbidden_for_rejected_and_hired()
    {
        var withdrawn = At(2);
        Assert.NotNull(withdrawn.Withdraw(null, Now));
        Assert.Null(withdrawn.Withdraw(null, Now));
        Assert.Throws<ApplicationStateException>(() => Rejected().Withdraw(null, Now));
        Assert.Throws<ApplicationStateException>(() => HiredApp().Withdraw(null, Now));
    }

    [Fact]
    public void A_withdrawn_application_stays_withdrawn_for_the_organization()
    {
        var app = Withdrawn();
        Assert.Throws<ApplicationStateException>(() => app.Reopen(ReasonCode.Reconsidered, null, Actor, Now));
        Assert.Equal(ApplicationStatus.Withdrawn, app.Status);
    }

    // ---------------- external status ----------------

    [Fact]
    public void External_status_maps_rejected_to_closed_without_a_reason()
    {
        Assert.Equal("Active", At(1).ExternalStatus);
        Assert.Equal("Withdrawn", Withdrawn().ExternalStatus);
        Assert.Equal("Hired", HiredApp().ExternalStatus);
        Assert.Equal("Closed", Rejected().ExternalStatus);
    }

    // ---------------- RevealTo matrix ----------------

    [Theory]
    [InlineData("Active", true, true, ProfileVisibility.VisibleToApplied, true, true)]
    [InlineData("Active", true, true, ProfileVisibility.Private, false, false)]
    [InlineData("Active", false, false, ProfileVisibility.VisibleToApplied, false, false)]
    [InlineData("Active", true, false, ProfileVisibility.VisibleToApplied, true, false)]
    [InlineData("Active", false, true, ProfileVisibility.VisibleToApplied, false, true)]
    [InlineData("Hired", true, true, ProfileVisibility.VisibleToApplied, true, true)]
    [InlineData("Hired", true, true, ProfileVisibility.Private, false, false)]
    [InlineData("Rejected", true, true, ProfileVisibility.VisibleToApplied, false, false)]
    [InlineData("Withdrawn", true, true, ProfileVisibility.VisibleToApplied, false, false)]
    [InlineData("Rejected", true, true, ProfileVisibility.Private, false, false)]
    public void RevealTo_matrix(string status, bool shareDetails, bool shareContact, ProfileVisibility visibility, bool details, bool contact)
    {
        var app = status switch
        {
            "Hired" => HiredWith(shareDetails, shareContact),
            "Rejected" => WithShares(shareDetails, shareContact, a => a.Reject(ReasonCode.PositionFilled, null, Actor, Now)),
            "Withdrawn" => WithShares(shareDetails, shareContact, a => a.Withdraw(null, Now)),
            _ => At(2, shareDetails, shareContact)
        };
        var reveal = app.RevealTo(visibility);
        Assert.Equal(details, reveal.Details);
        Assert.Equal(contact, reveal.Contact);
    }

    private static JobApplication WithShares(bool details, bool contact, Action<JobApplication> act)
    {
        var app = At(2, details, contact);
        act(app);
        return app;
    }

    private static JobApplication HiredWith(bool details, bool contact)
    {
        var app = At(6, details, contact);
        app.Hire(Stage(6), Stage(7), Actor, Now);
        return app;
    }

    [Fact]
    public void Stage_transitions_never_rewrite_the_stored_snapshot()
    {
        var app = At(1);
        var core = app.CoreSnapshot; var details = app.DetailsSnapshot; var contact = app.ContactSnapshot;
        app.MoveTo(Stage(1), Stage(2), null, null, Actor, Now);
        app.Reject(ReasonCode.PositionFilled, null, Actor, Now);
        Assert.Equal(core, app.CoreSnapshot);
        Assert.Equal(details, app.DetailsSnapshot);
        Assert.Equal(contact, app.ContactSnapshot);
    }

    // ---------------- evaluate / annotate guards ----------------

    [Fact]
    public void Only_active_applications_can_be_evaluated()
    {
        At(2).EnsureCanBeEvaluated();
        Assert.Throws<ApplicationStateException>(() => Rejected().EnsureCanBeEvaluated());
        Assert.Throws<ApplicationStateException>(() => HiredApp().EnsureCanBeEvaluated());
        Assert.Throws<ApplicationStateException>(() => Withdrawn().EnsureCanBeEvaluated());
    }

    [Fact]
    public void Everything_but_withdrawn_applications_can_be_annotated()
    {
        At(2).EnsureCanBeAnnotated();
        Rejected().EnsureCanBeAnnotated();
        HiredApp().EnsureCanBeAnnotated();
        Assert.Throws<ApplicationStateException>(() => Withdrawn().EnsureCanBeAnnotated());
    }

    [Fact]
    public void Reason_code_groups_are_disjoint_and_closed()
    {
        foreach (var code in Enum.GetValues<ReasonCode>())
        {
            var groups = new[] { ReasonCodes.IsRejection(code), ReasonCodes.IsMove(code), ReasonCodes.IsReopen(code) }.Count(x => x);
            Assert.Equal(1, groups);
        }
        Assert.True(ReasonCodes.IsRejection(ReasonCode.RequirementsNotMet));
        Assert.True(ReasonCodes.IsMove(ReasonCode.FastTrack));
        Assert.True(ReasonCodes.IsReopen(ReasonCode.ErrorCorrection));
        Assert.False(ReasonCodes.IsRejection((ReasonCode)999));
        Assert.False(ReasonCodes.IsMove((ReasonCode)999));
        Assert.False(ReasonCodes.IsReopen((ReasonCode)999));
    }
}
