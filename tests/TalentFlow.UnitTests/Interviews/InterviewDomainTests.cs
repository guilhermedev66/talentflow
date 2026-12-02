using TalentFlow.Domain;
using TalentFlow.Domain.Interviews;
using TalentFlow.Domain.Invitations;
using TalentFlow.Domain.Notifications;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;

namespace TalentFlow.UnitTests.Interviews;

public class MeetingUrlRulesTests
{
    [Theory]
    [InlineData("https://meet.example.com/room/abc123")]
    [InlineData("HTTPS://Meet.Example.com/room?x=1")]
    [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting")]
    public void Real_https_links_are_accepted(string url) => Assert.Equal(url.Trim(), MeetingUrlRules.Validate(url));

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>")]
    [InlineData("http://meet.example.com/a")]
    [InlineData("https://user:pass@meet.example.com/a")]
    [InlineData("https://127.0.0.1/a")]
    [InlineData("https://127.1/a")]
    [InlineData("https://2130706433/a")]
    [InlineData("https://0x7f000001/a")]
    [InlineData("https://0177.0.0.1/a")]
    [InlineData("https://[::1]/a")]
    [InlineData("https://[::ffff:127.0.0.1]/a")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://localhost/a")]
    [InlineData("https://foo.localhost/a")]
    [InlineData("https://foo.internal/a")]
    [InlineData("https://host.local/a")]
    [InlineData("https://intranet/meet")]
    [InlineData("https://@meet.example.com/room")]
    [InlineData("https://:@meet.example.com/room")]
    [InlineData("https://meet.example.com:8443/a")]
    [InlineData("https://xn--e1afmkfd.example.com/a")]
    [InlineData("https://meet.example.com/a‮b")]
    [InlineData("https://meet.example.com/a b")]
    [InlineData("https://meet.example.com/é")]
    [InlineData("https://meet.example.123/a")]
    [InlineData("")]
    public void Dangerous_or_malformed_links_are_rejected_without_echo(string url)
    {
        var e = Assert.Throws<InterviewValidationException>(() => MeetingUrlRules.Validate(url));
        Assert.DoesNotContain("javascript", e.Message);
        Assert.Equal("meetingUrl", e.Field);
    }

    [Theory]
    [InlineData(@"https://evil.com\@meet.example.com/room")]
    [InlineData(@"https://meet.example.com\room")]
    [InlineData(@"https://meet.example.com/room\x")]
    [InlineData("https://meet.example.com/room?x=a\\b")]
    public void A_backslash_anywhere_is_rejected_because_browsers_read_it_as_a_slash(string url)
    {
        var e = Assert.Throws<InterviewValidationException>(() => MeetingUrlRules.Validate(url));
        Assert.Equal("meetingUrl", e.Field);
    }

    [Fact]
    public void A_link_longer_than_500_characters_is_rejected() =>
        Assert.Throws<InterviewValidationException>(() => MeetingUrlRules.Validate("https://meet.example.com/" + new string('a', 500)));
}

public class InterviewStateMachineTests
{
    private static readonly DateTimeOffset T0 = Now;

    private static Interview Make(InterviewMode mode = InterviewMode.Online, DateTimeOffset? startsAt = null) =>
        Interview.Create(MakeApplication(), Guid.NewGuid(), Guid.NewGuid(), startsAt ?? T0.AddDays(2), 60, mode,
            mode == InterviewMode.OnSite ? "Room 4" : null, mode == InterviewMode.Online ? "https://meet.example.com/x" : null, T0);

    [Fact]
    public void Create_normalizes_to_utc_and_computes_the_end()
    {
        var i = Make(startsAt: new DateTimeOffset(2026, 6, 17, 9, 0, 0, TimeSpan.FromHours(-3)));
        Assert.Equal(TimeSpan.Zero, i.StartsAt.Offset);
        Assert.Equal(new DateTimeOffset(2026, 6, 17, 12, 0, 0, TimeSpan.Zero), i.StartsAt);
        Assert.Equal(i.StartsAt.AddMinutes(60), i.EndsAt);
        Assert.Equal(InterviewStatus.Proposed, i.Status);
    }

    [Fact]
    public void Lead_time_duration_and_mode_coherence_are_enforced()
    {
        var app = MakeApplication();
        InterviewValidationException Bad(Func<Interview> f) => Assert.Throws<InterviewValidationException>(f);
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddMinutes(30), 60, InterviewMode.OnSite, "x", null, T0));      // under 1 h
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(91), 60, InterviewMode.OnSite, "x", null, T0));          // over 90 d
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 14, InterviewMode.OnSite, "x", null, T0));
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 241, InterviewMode.OnSite, "x", null, T0));
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 60, InterviewMode.Online, "room", "https://meet.example.com/x", T0));   // location on online
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 60, InterviewMode.Online, null, null, T0));                        // link required
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 60, InterviewMode.OnSite, null, null, T0));                        // location required
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 60, InterviewMode.OnSite, "x", "https://meet.example.com/x", T0)); // link on on-site
        Bad(() => Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 60, InterviewMode.OnSite, "bidi‮", null, T0));
        Assert.NotNull(Interview.Create(app, Guid.NewGuid(), Guid.NewGuid(), T0.AddHours(1), 15, InterviewMode.OnSite, "x", null, T0));   // exact lower bounds
    }

    [Fact]
    public void Only_an_active_application_gets_an_interview()
    {
        var rejected = MakeApplication(); rejected.Reject(TalentFlow.Domain.Pipeline.ReasonCode.RequirementsNotMet, null, Guid.NewGuid(), T0);
        Assert.Equal("application_not_active", Assert.Throws<InterviewStateException>(() =>
            Interview.Create(rejected, Guid.NewGuid(), Guid.NewGuid(), T0.AddDays(2), 60, InterviewMode.OnSite, "x", null, T0)).Code);
    }

    [Fact]
    public void Confirm_is_idempotent_and_not_after_the_start()
    {
        var i = Make();
        Assert.True(i.Confirm(T0.AddHours(1)));
        Assert.False(i.Confirm(T0.AddHours(2)));
        Assert.Equal(InterviewStatus.Confirmed, i.Status);
        var late = Make();
        Assert.Equal("interview_past", Assert.Throws<InterviewStateException>(() => late.Confirm(late.StartsAt)).Code);
    }

    [Fact]
    public void Decline_works_from_proposed_and_confirmed_before_the_start_and_is_idempotent()
    {
        var a = Make(); Assert.True(a.Decline(T0.AddHours(1))); Assert.False(a.Decline(T0.AddHours(2)));
        var b = Make(); b.Confirm(T0.AddHours(1)); Assert.True(b.Decline(T0.AddHours(2)));
        var c = Make();
        Assert.Equal("interview_past", Assert.Throws<InterviewStateException>(() => c.Decline(c.StartsAt.AddMinutes(1))).Code);
    }

    [Fact]
    public void Complete_needs_a_confirmed_interview_that_already_started()
    {
        var i = Make();
        Assert.Equal("invalid_transition", Assert.Throws<InterviewStateException>(() => i.Complete(i.StartsAt)).Code);   // Proposed
        i.Confirm(T0.AddHours(1));
        Assert.Equal("interview_not_started", Assert.Throws<InterviewStateException>(() => i.Complete(i.StartsAt.AddMinutes(-1))).Code);
        i.Complete(i.StartsAt.AddMinutes(1));
        Assert.Equal(InterviewStatus.Completed, i.Status);
        Assert.Throws<InterviewStateException>(() => i.Cancel(i.StartsAt.AddHours(3)));
        Assert.Throws<InterviewStateException>(() => i.Reschedule(T0.AddDays(5), 30, InterviewMode.OnSite, "x", null, T0));
    }

    [Fact]
    public void Cancelled_is_terminal_and_a_declined_one_can_still_be_rescheduled_or_cancelled()
    {
        var i = Make(); i.Cancel(T0.AddHours(1));
        Assert.Throws<InterviewStateException>(() => i.Confirm(T0.AddHours(2)));
        Assert.Throws<InterviewStateException>(() => i.Cancel(T0.AddHours(2)));
        var d = Make(); d.Decline(T0.AddHours(1));
        d.Reschedule(T0.AddDays(5), 30, InterviewMode.OnSite, "Room 9", null, T0.AddHours(2));
        Assert.Equal((InterviewStatus.Proposed, 1), (d.Status, d.Version));
        Assert.Null(d.MeetingUrl);
        var e = Make(); e.Decline(T0.AddHours(1)); e.Cancel(T0.AddHours(2));
        Assert.Equal(InterviewStatus.Cancelled, e.Status);
    }

    [Fact]
    public void Reschedule_returns_to_proposed_increments_the_version_and_is_capped()
    {
        var i = Make(); i.Confirm(T0.AddHours(1));
        i.Reschedule(T0.AddDays(3), 45, InterviewMode.Online, null, "https://meet.example.com/y", T0.AddHours(2));
        Assert.Equal((InterviewStatus.Proposed, 1, 45), (i.Status, i.Version, i.DurationMinutes));
        Assert.Null(i.RespondedAt);
        for (var n = 1; n < InterviewLimits.MaxReschedules; n++) i.Reschedule(T0.AddDays(3), 45, InterviewMode.Online, null, "https://meet.example.com/y", T0.AddHours(2));
        Assert.Equal("limit_reached", Assert.Throws<InterviewStateException>(() => i.Reschedule(T0.AddDays(3), 45, InterviewMode.Online, null, "https://meet.example.com/y", T0.AddHours(2))).Code);
    }

    [Fact]
    public void EnsureReschedulable_is_the_state_part_and_runs_before_any_field_validation()
    {
        var cancelled = Make(); cancelled.Cancel(T0.AddHours(1));
        Assert.Equal("invalid_transition", Assert.Throws<InterviewStateException>(() => cancelled.EnsureReschedulable()).Code);
        var i = Make();
        for (var n = 0; n < InterviewLimits.MaxReschedules; n++) i.Reschedule(T0.AddDays(3), 45, InterviewMode.Online, null, "https://meet.example.com/y", T0.AddHours(2));
        Assert.Equal("limit_reached", Assert.Throws<InterviewStateException>(() => i.EnsureReschedulable()).Code);
        Make().EnsureReschedulable();
    }

    [Fact]
    public void A_closed_interview_shows_no_logistics()
    {
        var i = Make(); Assert.True(i.ShowsLogistics);
        i.Cancel(T0.AddHours(1)); Assert.False(i.ShowsLogistics);
    }

    [Fact]
    public void A_failed_reschedule_changes_nothing()
    {
        var i = Make();
        var (starts, url) = (i.StartsAt, i.MeetingUrl);
        Assert.Throws<InterviewValidationException>(() => i.Reschedule(T0.AddDays(3), 45, InterviewMode.Online, null, "http://meet.example.com/y", T0));
        Assert.Equal((starts, url, 0), (i.StartsAt, i.MeetingUrl, i.Version));
    }
}

public class InvitationAndNotificationDomainTests
{
    private static readonly Guid Org = Guid.NewGuid(), Admin = Guid.NewGuid();

    [Fact]
    public void Invitation_stores_only_the_hash_of_a_256_bit_token_and_normalizes_the_email_like_identity()
    {
        var (inv, raw) = OrganizationInvitation.Create(Org, Admin, "  Ana.Lima@Example.com ", OrganizationRole.Recruiter, Now);
        Assert.Equal("ANA.LIMA@EXAMPLE.COM", inv.NormalizedEmail);
        Assert.DoesNotContain(raw, inv.TokenHash, StringComparison.Ordinal);
        Assert.Equal(OrganizationInvitation.HashToken(raw), inv.TokenHash);
        Assert.Equal(64, inv.TokenHash.Length);
        Assert.True(raw.Length >= 43);                                    // 32 bytes in Base64Url
        Assert.Equal(Now.AddDays(7), inv.ExpiresAt);
        Assert.NotEqual(raw, OrganizationInvitation.Create(Org, Admin, "a@b.co", OrganizationRole.Recruiter, Now).RawToken);
    }

    [Fact]
    public void Only_a_recruiter_can_be_invited_and_the_email_must_be_clean()
    {
        Assert.Equal("role", Assert.Throws<InvitationValidationException>(() => OrganizationInvitation.Create(Org, Admin, "a@b.co", OrganizationRole.OrganizationAdmin, Now)).Field);
        foreach (var bad in new[] { null, "", "not-an-email", "a@b.co‮", "a b@c.co", new string('x', 260) + "@b.co" })
            Assert.Throws<InvitationValidationException>(() => OrganizationInvitation.Create(Org, Admin, bad, OrganizationRole.Recruiter, Now));
    }

    [Fact]
    public void Lifecycle_accept_revoke_and_expiry()
    {
        var (inv, _) = OrganizationInvitation.Create(Org, Admin, "a@b.co", OrganizationRole.Recruiter, Now);
        Assert.True(inv.IsUsable(Now.AddDays(6))); Assert.False(inv.IsUsable(Now.AddDays(7)));
        Assert.True(inv.Revoke(Admin, Now)); Assert.True(inv.Revoke(Admin, Now));      // idempotent
        Assert.False(inv.IsUsable(Now));
        var (inv2, _) = OrganizationInvitation.Create(Org, Admin, "c@d.co", OrganizationRole.Recruiter, Now);
        inv2.Accept(Guid.NewGuid(), Now);
        Assert.False(inv2.Revoke(Admin, Now));                                          // cannot revoke an accepted one
        Assert.Throws<InvalidOperationException>(() => inv2.Accept(Guid.NewGuid(), Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("tok\u0000en")]
    [InlineData("é")]
    public void Implausible_tokens_are_rejected_before_hashing(string? token) => Assert.False(OrganizationInvitation.IsPlausibleToken(token));

    [Fact]
    public void Token_length_is_capped() { Assert.True(OrganizationInvitation.IsPlausibleToken(new string('a', 128))); Assert.False(OrganizationInvitation.IsPlausibleToken(new string('a', 129))); }

    [Fact]
    public void Notification_payload_allows_ids_and_codes_only()
    {
        var id = Guid.NewGuid();
        var n = new Notification(Guid.NewGuid(), Org, NotificationType.InterviewProposed, new Dictionary<string, string> { ["interviewId"] = id.ToString("D"), ["version"] = "2" }, "k", Now);
        Assert.Contains(id.ToString("D"), n.PayloadJson);
        Assert.Equal(DeliveryStatus.Pending, n.DeliveryStatus);
        foreach (var bad in new[] { ("meetingUrl", "x"), ("note", "x"), ("location", "x") })
            Assert.Throws<ArgumentException>(() => new Notification(Guid.NewGuid(), Org, NotificationType.InterviewProposed, new Dictionary<string, string> { [bad.Item1] = bad.Item2 }, "k", Now));
        foreach (var value in new[] { "https://meet.example.com/x", "free text here", "a/b", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => new Notification(Guid.NewGuid(), Org, NotificationType.InterviewProposed, new Dictionary<string, string> { ["code"] = value }, "k", Now));
    }

    [Fact]
    public void Only_the_stage_changed_notification_is_optional_and_critical_ones_cannot_be_turned_off()
    {
        Assert.True(NotificationTypes.IsOptional(NotificationType.StageChanged));
        foreach (var t in Enum.GetValues<NotificationType>().Where(t => t != NotificationType.StageChanged))
        {
            Assert.False(NotificationTypes.IsOptional(t));
            Assert.Throws<ArgumentException>(() => new NotificationPreference(Guid.NewGuid(), t, false, Now));
        }
        var p = new NotificationPreference(Guid.NewGuid(), NotificationType.StageChanged, false, Now);
        Assert.False(p.Enabled);
    }

    [Fact]
    public void Read_marks_once_and_backoff_grows_up_to_a_cap()
    {
        var n = new Notification(Guid.NewGuid(), null, NotificationType.ApplicationClosed, new Dictionary<string, string>(), "k", Now);
        n.MarkRead(Now); n.MarkRead(Now.AddHours(1));
        Assert.Equal(Now, n.ReadAt);
        Assert.True(NotificationLimits.Backoff(2) > NotificationLimits.Backoff(1));
        Assert.Equal(TimeSpan.FromHours(1), NotificationLimits.Backoff(30));
    }
}
