using TalentFlow.Domain.Candidates;

namespace TalentFlow.UnitTests.Candidates;

public class CandidateDomainTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);

    // ---- CandidateProfile ----
    [Fact]
    public void Profile_defaults_to_private_and_requires_user()
    {
        var profile = new CandidateProfile(Guid.NewGuid(), Now);
        Assert.Equal(ProfileVisibility.Private, profile.Visibility);
        Assert.Throws<ArgumentException>(() => new CandidateProfile(Guid.Empty, Now));
    }

    [Fact]
    public void Profile_update_sets_and_trims_fields()
    {
        var profile = new CandidateProfile(Guid.NewGuid(), Now);
        profile.Update("  Ana Silva ", " Dev ", "Line1\nLine2", "+55 (11) 99999-0000", " SP ", null, "BR", ProfileVisibility.VisibleToApplied, Now.AddHours(1));
        Assert.Equal("Ana Silva", profile.FullName);
        Assert.Equal("Dev", profile.Headline);
        Assert.Equal("Line1\nLine2", profile.Summary);
        Assert.Equal("SP", profile.City);
        Assert.Null(profile.State);
        Assert.Equal(ProfileVisibility.VisibleToApplied, profile.Visibility);
        Assert.Equal(Now.AddHours(1), profile.UpdatedAt);
    }

    [Theory]
    [InlineData(null, "phone-ok", "fullName")]
    [InlineData("", "1", "fullName")]
    public void Profile_requires_full_name(string? name, string phone, string field)
    {
        var profile = new CandidateProfile(Guid.NewGuid(), Now);
        Assert.Equal(field, Assert.Throws<CandidateValidationException>(() => profile.Update(name, null, null, null, null, null, null, ProfileVisibility.Private, Now)).Field);
        _ = phone;
    }

    [Fact]
    public void Profile_rejects_bad_phone_oversize_and_invalid_visibility()
    {
        var profile = new CandidateProfile(Guid.NewGuid(), Now);
        Assert.Equal("phone", Assert.Throws<CandidateValidationException>(() => profile.Update("A", null, null, "call me", null, null, null, ProfileVisibility.Private, Now)).Field);
        Assert.Equal("fullName", Assert.Throws<CandidateValidationException>(() => profile.Update(new string('a', 201), null, null, null, null, null, null, ProfileVisibility.Private, Now)).Field);
        Assert.Equal("summary", Assert.Throws<CandidateValidationException>(() => profile.Update("A", null, new string('a', 3001), null, null, null, null, ProfileVisibility.Private, Now)).Field);
        Assert.Equal("visibility", Assert.Throws<CandidateValidationException>(() => profile.Update("A", null, null, null, null, null, null, (ProfileVisibility)99, Now)).Field);
    }

    [Fact]
    public void Collection_limits_match_spec()
    {
        Assert.Equal((20, 30, 30, 50, 15, 10), (CandidateProfile.MaxEducation, CandidateProfile.MaxExperiences,
            CandidateProfile.MaxCertifications, CandidateProfile.MaxSkills, CandidateProfile.MaxLanguages, CandidateProfile.MaxLinks));
    }

    // ---- Education / WorkExperience / Certification ----
    [Fact]
    public void Education_valid_and_open_ended()
    {
        var e = new Education(Guid.NewGuid(), "USP", "BSc", null, new DateOnly(2018, 1, 1), null, null, Today);
        Assert.Null(e.EndDate);
        e.Update("USP", "MSc", "CS", new DateOnly(2018, 1, 1), new DateOnly(2020, 1, 1), "desc", Today);
        Assert.Equal("MSc", e.Degree);
    }

    [Fact]
    public void Education_rejects_incoherent_and_future_dates()
    {
        var p = Guid.NewGuid();
        Assert.Equal("endDate", Assert.Throws<CandidateValidationException>(() => new Education(p, "I", "D", null, new DateOnly(2020, 5, 1), new DateOnly(2020, 4, 1), null, Today)).Field);
        Assert.Equal("startDate", Assert.Throws<CandidateValidationException>(() => new Education(p, "I", "D", null, Today.AddDays(1), null, null, Today)).Field);
        Assert.Equal("endDate", Assert.Throws<CandidateValidationException>(() => new Education(p, "I", "D", null, new DateOnly(2020, 1, 1), Today.AddDays(1), null, Today)).Field);
        Assert.Equal("institution", Assert.Throws<CandidateValidationException>(() => new Education(p, " ", "D", null, new DateOnly(2020, 1, 1), null, null, Today)).Field);
    }

    [Fact]
    public void WorkExperience_rules()
    {
        var p = Guid.NewGuid();
        var w = new WorkExperience(p, "ACME", "Dev", "Remote", new DateOnly(2021, 1, 1), null, "did stuff\nmore", Today);
        Assert.Null(w.EndDate);
        Assert.Throws<CandidateValidationException>(() => new WorkExperience(p, "ACME", "Dev", null, new DateOnly(2022, 1, 1), new DateOnly(2021, 1, 1), null, Today));
        Assert.Throws<CandidateValidationException>(() => new WorkExperience(p, "ACME", "Dev", null, Today.AddDays(5), null, null, Today));
        Assert.Throws<CandidateValidationException>(() => new WorkExperience(p, "ACME", "", null, new DateOnly(2021, 1, 1), null, null, Today));
        Assert.Throws<CandidateValidationException>(() => new WorkExperience(p, "ACME", "Dev", null, new DateOnly(2021, 1, 1), null, new string('x', 2001), Today));
    }

    [Fact]
    public void Certification_rules()
    {
        var p = Guid.NewGuid();
        var c = new Certification(p, "AZ-900", "Microsoft", new DateOnly(2024, 1, 1), new DateOnly(2026, 1, 1), "https://example.com/c", Today);
        Assert.Equal("https://example.com/c", c.CredentialUrl);
        Assert.Null(new Certification(p, "A", "B", new DateOnly(2024, 1, 1), null, "  ", Today).CredentialUrl);
        Assert.Equal("issuedOn", Assert.Throws<CandidateValidationException>(() => new Certification(p, "A", "B", Today.AddDays(1), null, null, Today)).Field);
        Assert.Equal("expiresOn", Assert.Throws<CandidateValidationException>(() => new Certification(p, "A", "B", new DateOnly(2024, 1, 1), new DateOnly(2023, 1, 1), null, Today)).Field);
        Assert.Equal("credentialUrl", Assert.Throws<CandidateValidationException>(() => new Certification(p, "A", "B", new DateOnly(2024, 1, 1), null, "javascript:alert(1)", Today)).Field);
    }

    // ---- Skill / Language / Link ----
    [Fact]
    public void Skill_normalizes_case_and_whitespace()
    {
        var a = new Skill(Guid.NewGuid(), "  c#  ");
        var b = new Skill(Guid.NewGuid(), "C#");
        Assert.Equal("c#", a.Name);
        Assert.Equal(a.NormalizedName, b.NormalizedName);
        Assert.Equal(new Skill(Guid.NewGuid(), "Machine   Learning").NormalizedName, new Skill(Guid.NewGuid(), "machine learning").NormalizedName);
        Assert.Throws<CandidateValidationException>(() => new Skill(Guid.NewGuid(), new string('a', 81)));
        Assert.Throws<CandidateValidationException>(() => new Skill(Guid.NewGuid(), ""));
    }

    [Fact]
    public void Language_normalizes_and_rejects_invalid_level()
    {
        var l = new LanguageProficiency(Guid.NewGuid(), "Português", LanguageLevel.Native);
        Assert.Equal("PORTUGUÊS", l.NormalizedLanguage);
        Assert.Equal("level", Assert.Throws<CandidateValidationException>(() => new LanguageProficiency(Guid.NewGuid(), "EN", (LanguageLevel)0)).Field);
        Assert.Equal("level", Assert.Throws<CandidateValidationException>(() => new LanguageProficiency(Guid.NewGuid(), "EN", (LanguageLevel)42)).Field);
    }

    [Fact]
    public void Link_validates_url_and_type()
    {
        var link = new ProfessionalLink(Guid.NewGuid(), LinkType.GitHub, "https://github.com/x");
        Assert.Equal(LinkType.GitHub, link.Type);
        Assert.Equal("url", Assert.Throws<CandidateValidationException>(() => new ProfessionalLink(Guid.NewGuid(), LinkType.Other, "javascript:alert(1)")).Field);
        Assert.Equal("type", Assert.Throws<CandidateValidationException>(() => new ProfessionalLink(Guid.NewGuid(), (LinkType)77, "https://a.com")).Field);
    }

    // ---- ResumeFile ----
    [Fact]
    public void Resume_storage_key_is_independent_of_name_and_download_name_is_fixed()
    {
        var a = new ResumeFile(Guid.NewGuid(), "../../evil\r\n.html", ResumeKind.Pdf, 100, Hash, Now, true);
        var b = new ResumeFile(Guid.NewGuid(), "../../evil\r\n.html", ResumeKind.Pdf, 100, Hash, Now, false);
        Assert.NotEqual(Guid.Empty, a.StorageKey);
        Assert.NotEqual(a.StorageKey, b.StorageKey);
        Assert.NotEqual(a.Id, a.StorageKey);
        Assert.Equal("evil.html", a.OriginalFileName);
        Assert.Equal($"resume-{a.Id:N}.pdf", a.DownloadFileName);
        Assert.Equal("application/pdf", a.ContentType);
        var docx = new ResumeFile(Guid.NewGuid(), "x.pdf", ResumeKind.Docx, 100, Hash, Now, false);
        Assert.Equal($"resume-{docx.Id:N}.docx", docx.DownloadFileName);
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", docx.ContentType);
    }

    [Fact]
    public void Resume_rejects_bad_size_kind_and_hash()
    {
        var p = Guid.NewGuid();
        Assert.Throws<CandidateValidationException>(() => new ResumeFile(p, "a.pdf", ResumeKind.Pdf, 0, Hash, Now, false));
        Assert.Throws<CandidateValidationException>(() => new ResumeFile(p, "a.pdf", ResumeKind.Pdf, ResumeFile.MaxSizeBytes + 1, Hash, Now, false));
        Assert.Throws<ArgumentException>(() => new ResumeFile(p, "a.pdf", (ResumeKind)9, 10, Hash, Now, false));
        Assert.Throws<ArgumentException>(() => new ResumeFile(p, "a.pdf", ResumeKind.Pdf, 10, "short", Now, false));
        Assert.Equal(5, ResumeFile.MaxActivePerCandidate);
    }

    [Fact]
    public void Resume_delete_clears_current_and_blocks_further_changes()
    {
        var r = new ResumeFile(Guid.NewGuid(), "a.pdf", ResumeKind.Pdf, 10, Hash, Now, true);
        r.Delete(Now.AddMinutes(1));
        Assert.False(r.IsCurrent);
        Assert.Equal(Now.AddMinutes(1), r.DeletedAt);
        Assert.Throws<InvalidOperationException>(() => r.SetCurrent(true));
        Assert.Throws<InvalidOperationException>(() => r.Delete(Now));
    }

    [Fact]
    public void Resume_set_current_toggles_when_active()
    {
        var r = new ResumeFile(Guid.NewGuid(), "a.pdf", ResumeKind.Pdf, 10, Hash, Now, false);
        r.SetCurrent(true);
        Assert.True(r.IsCurrent);
        r.SetCurrent(false);
        Assert.False(r.IsCurrent);
    }

    // ---- DataRequest ----
    [Fact]
    public void Deletion_request_is_pending_with_14_day_grace()
    {
        var userId = Guid.NewGuid();
        var r = DataRequest.NewDeletion(userId, Now);
        Assert.Equal(DataRequestType.Deletion, r.Type);
        Assert.Equal(DataRequestStatus.Pending, r.Status);
        Assert.Equal(Now.AddDays(14), r.ScheduledFor);
        Assert.Equal(userId, r.UserId);
        Assert.Throws<ArgumentException>(() => DataRequest.NewDeletion(Guid.Empty, Now));
    }

    [Fact]
    public void Only_pending_requests_can_be_cancelled()
    {
        var r = DataRequest.NewDeletion(Guid.NewGuid(), Now);
        r.Cancel(Now.AddDays(1));
        Assert.Equal(DataRequestStatus.Cancelled, r.Status);
        Assert.Equal(Now.AddDays(1), r.CancelledAt);
        Assert.Throws<InvalidOperationException>(() => r.Cancel(Now));
        Assert.Throws<InvalidOperationException>(() => DataRequest.NewCompletedExport(Guid.NewGuid(), Now).Cancel(Now));
    }

    [Fact]
    public void Export_request_is_completed_immediately()
    {
        var r = DataRequest.NewCompletedExport(Guid.NewGuid(), Now);
        Assert.Equal(DataRequestType.Export, r.Type);
        Assert.Equal(DataRequestStatus.Completed, r.Status);
        Assert.Equal(Now, r.CompletedAt);
    }
}
