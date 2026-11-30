using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;

namespace TalentFlow.UnitTests.Applications;

public class JobApplicationTests
{
    [Fact]
    public void Construction_copies_server_side_data_and_starts_active()
    {
        var resume = Resume();
        var snapshot = Snapshot(details: true, contact: true);
        var orgId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var retainUntil = Now.AddMonths(12);
        var stageId = Guid.NewGuid();   // M5 adjustment: new required constructor argument
        var app = new JobApplication(jobId, orgId, UserId, "Backend Engineer", "Acme", "Hello", snapshot, true, true, resume, "key-1", "hash", retainUntil, stageId, Now);

        Assert.NotEqual(Guid.Empty, app.Id);
        Assert.Equal(jobId, app.JobId);
        Assert.Equal(orgId, app.OrganizationId);
        Assert.Equal(UserId, app.CandidateUserId);
        Assert.Equal(ApplicationStatus.Active, app.Status);
        Assert.Equal(Now, app.AppliedAt);
        Assert.Equal(Now, app.ConsentAt);
        Assert.Equal(ApplicationSnapshotBuilder.ConsentVersion, app.ConsentVersion);
        Assert.Equal("Backend Engineer", app.JobTitleSnapshot);
        Assert.Equal("Acme", app.OrganizationNameSnapshot);
        Assert.Equal("Hello", app.CoverLetter);
        Assert.Equal(snapshot.CoreJson, app.CoreSnapshot);
        Assert.Equal(snapshot.DetailsJson, app.DetailsSnapshot);
        Assert.Equal(snapshot.ContactJson, app.ContactSnapshot);
        Assert.True(app.ShareProfileDetails);
        Assert.True(app.ShareContactInfo);
        Assert.Equal(resume.Id, app.ResumeFileId);
        Assert.Equal(resume.Sha256, app.ResumeSha256);
        Assert.Equal(resume.ContentType, app.ResumeContentType);
        Assert.Equal(resume.SizeBytes, app.ResumeSizeBytes);
        Assert.Equal(retainUntil, app.RetainUntil);
        Assert.Equal("key-1", app.IdempotencyKey);
        Assert.Null(app.WithdrawnAt);
        Assert.Equal(stageId, app.CurrentStageId);
        Assert.Equal(Now, app.StageEnteredAt);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Empty_ids_are_rejected(bool emptyJob, bool emptyOrg, bool emptyUser)
    {
        Assert.Throws<ArgumentException>(() => new JobApplication(emptyJob ? Guid.Empty : Guid.NewGuid(), emptyOrg ? Guid.Empty : Guid.NewGuid(),
            emptyUser ? Guid.Empty : UserId, "T", "O", null, Snapshot(), true, true, Resume(), null, null, Now.AddMonths(12), Guid.NewGuid(), Now));
    }

    [Fact]
    public void An_infected_resume_cannot_be_used()
    {
        var resume = Resume();
        resume.ApplyScanResult(infected: true, new string('B', 64), Now);
        var ex = Assert.Throws<ApplicationValidationException>(() => MakeApplication(resume: resume));
        Assert.Equal("resume", ex.Field);
    }

    [Fact]
    public void Pending_and_clean_resumes_are_accepted()
    {
        Assert.NotNull(MakeApplication(resume: Resume()));
        var clean = Resume();
        clean.ApplyScanResult(infected: false, new string('C', 64), Now);
        Assert.NotNull(MakeApplication(resume: clean));
    }

    [Fact]
    public void Idempotency_key_longer_than_64_characters_is_rejected()
    {
        Assert.NotNull(MakeApplication(key: new string('k', 64)));
        var ex = Assert.Throws<ApplicationValidationException>(() => MakeApplication(key: new string('k', 65)));
        Assert.Equal("idempotencyKey", ex.Field);
    }

    [Fact]
    public void Replay_requires_the_same_key_within_24_hours()
    {
        var app = MakeApplication(key: "abc", bodyHash: "h1");
        Assert.True(app.IsReplayOf("abc", "h1", Now));
        Assert.True(app.IsReplayOf("abc", "h1", Now.AddHours(24)));
        Assert.False(app.IsReplayOf("abc", "h1", Now.AddHours(24).AddSeconds(1)));
        Assert.False(app.IsReplayOf("other", "h1", Now));
        Assert.False(app.IsReplayOf(null, "h1", Now));
    }

    [Fact]
    public void Application_without_a_key_is_never_a_replay()
    {
        var app = MakeApplication(key: null);
        Assert.False(app.IsReplayOf("abc", "h1", Now));
        Assert.False(app.IsReplayOf(null, null, Now));
    }

    [Fact]
    public void SameBodyAs_compares_the_stored_body_hash()
    {
        var app = MakeApplication(key: "abc", bodyHash: "h1");
        Assert.True(app.SameBodyAs("h1"));
        Assert.False(app.SameBodyAs("h2"));
        Assert.False(app.SameBodyAs(null));
        Assert.True(MakeApplication(key: null, bodyHash: null).SameBodyAs(null));
    }

    [Fact]
    public void NewAppliedEvent_records_the_candidate_and_copies_the_organization()
    {
        var orgId = Guid.NewGuid();
        var app = MakeApplication(orgId: orgId);
        var evt = app.NewAppliedEvent();
        Assert.Equal(ApplicationEventType.Applied, evt.Type);
        Assert.Equal(app.Id, evt.ApplicationId);
        Assert.Equal(orgId, evt.OrganizationId);
        Assert.Equal(UserId, evt.ByUserId);
        Assert.Equal(app.AppliedAt, evt.At);
    }

    // ----- withdraw -----

    [Fact]
    public void Withdraw_moves_to_withdrawn_and_returns_a_withdrawn_event()
    {
        var app = MakeApplication();
        var later = Now.AddDays(2);
        var evt = app.Withdraw("changed my mind", later);
        Assert.NotNull(evt);
        Assert.Equal(ApplicationEventType.Withdrawn, evt!.Type);
        Assert.Equal(later, evt.At);
        Assert.Equal(UserId, evt.ByUserId);
        Assert.Equal(app.OrganizationId, evt.OrganizationId);
        Assert.Equal(ApplicationStatus.Withdrawn, app.Status);
        Assert.Equal(later, app.WithdrawnAt);
        Assert.Equal("changed my mind", app.WithdrawReason);
    }

    [Fact]
    public void Withdraw_is_idempotent_and_creates_no_second_event()
    {
        var app = MakeApplication();
        Assert.NotNull(app.Withdraw("first", Now.AddDays(1)));
        var second = app.Withdraw("second", Now.AddDays(2));
        Assert.Null(second);
        Assert.Equal(Now.AddDays(1), app.WithdrawnAt);
        Assert.Equal("first", app.WithdrawReason);
    }

    [Fact]
    public void Withdraw_reason_is_optional_and_trimmed()
    {
        var app = MakeApplication();
        app.Withdraw("   ", Now.AddDays(1));
        Assert.Null(app.WithdrawReason);
    }

    [Fact]
    public void Withdraw_rejects_a_long_reason_without_changing_state()
    {
        var app = MakeApplication();
        var ex = Assert.Throws<ApplicationValidationException>(() => app.Withdraw(new string('x', JobApplication.MaxWithdrawReason + 1), Now));
        Assert.Equal("reason", ex.Field);
        Assert.Equal(ApplicationStatus.Active, app.Status);
    }

    [Theory]
    [InlineData("bad\u0000reason")]
    [InlineData("line\nbreak")]
    [InlineData("rtl‮text")]
    public void Withdraw_rejects_control_characters_in_the_reason(string reason)
    {
        var app = MakeApplication();
        Assert.Throws<ApplicationValidationException>(() => app.Withdraw(reason, Now));
        Assert.Equal(ApplicationStatus.Active, app.Status);
    }

    // ----- visibility -----
    // M5 adjustment: CanShowDetails/CanShowContact are no longer public; RevealTo is the single rule. Active and Hired show
    // (with consent and a VisibleToApplied profile); Rejected and Withdrawn hide both.

    [Fact]
    public void Details_are_shown_only_when_active_consented_and_profile_is_visible()
    {
        var app = MakeApplication(shareDetails: true);
        Assert.True(app.RevealTo(ProfileVisibility.VisibleToApplied).Details);
        Assert.False(app.RevealTo(ProfileVisibility.Private).Details);
    }

    [Fact]
    public void Details_are_hidden_after_withdrawal()
    {
        var app = MakeApplication(shareDetails: true);
        app.Withdraw(null, Now.AddDays(1));
        Assert.False(app.RevealTo(ProfileVisibility.VisibleToApplied).Details);
    }

    [Fact]
    public void Details_are_hidden_without_consent_or_without_a_details_snapshot()
    {
        var noConsent = MakeApplication(shareDetails: false);
        Assert.False(noConsent.RevealTo(ProfileVisibility.VisibleToApplied).Details);
        Assert.Null(noConsent.DetailsSnapshot);
    }

    [Fact]
    public void Contact_is_shown_only_when_active_consented_and_profile_visible()
    {
        Assert.True(MakeApplication(shareContact: true).RevealTo(ProfileVisibility.VisibleToApplied).Contact);
        Assert.False(MakeApplication(shareContact: false).RevealTo(ProfileVisibility.VisibleToApplied).Contact);
        Assert.False(MakeApplication(shareContact: true).RevealTo(ProfileVisibility.Private).Contact);
        var withdrawn = MakeApplication(shareContact: true);
        withdrawn.Withdraw(null, Now.AddDays(1));
        Assert.False(withdrawn.RevealTo(ProfileVisibility.VisibleToApplied).Contact);
    }

    [Fact]
    public void Withdraw_only_applies_to_active_applications()
    {
        // M5 adjustment: Withdraw is Active-only (already Withdrawn -> null; Rejected/Hired -> ApplicationStateException).
        var app = MakeApplication();
        Assert.NotNull(app.Withdraw(null, Now.AddDays(1)));
        Assert.Null(app.Withdraw(null, Now.AddDays(2)));
    }

    [Fact]
    public void Hiding_never_rewrites_the_stored_snapshot()
    {
        var app = MakeApplication(shareDetails: true, shareContact: true);
        var core = app.CoreSnapshot;
        var details = app.DetailsSnapshot;
        var contact = app.ContactSnapshot;
        app.Withdraw(null, Now.AddDays(1));
        Assert.Equal(core, app.CoreSnapshot);
        Assert.Equal(details, app.DetailsSnapshot);
        Assert.Equal(contact, app.ContactSnapshot);
    }

    // ----- retention -----

    [Fact]
    public void Retention_window_can_be_extended_and_expires()
    {
        var app = MakeApplication(retainUntil: Now.AddMonths(12));
        Assert.True(app.IsRetained(Now.AddMonths(11)));
        Assert.False(app.IsRetained(Now.AddMonths(12)));
        app.SetRetainUntil(Now.AddMonths(24));
        Assert.True(app.IsRetained(Now.AddMonths(13)));
        Assert.False(app.IsRetained(Now.AddMonths(25)));
    }

    [Fact]
    public void Constants_match_the_decided_limits()
    {
        Assert.Equal(2000, JobApplication.MaxCoverLetter);
        Assert.Equal(300, JobApplication.MaxWithdrawReason);
        Assert.Equal(64, JobApplication.MaxIdempotencyKeyLength);
        Assert.Equal(TimeSpan.FromHours(24), JobApplication.IdempotencyWindow);
        Assert.Equal(30, JobApplication.MaxPerCandidatePerDay);
    }
}
