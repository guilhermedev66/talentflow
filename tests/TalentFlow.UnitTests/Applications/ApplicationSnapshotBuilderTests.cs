using System.Text.Json;
using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Candidates;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;

namespace TalentFlow.UnitTests.Applications;

public class ApplicationSnapshotBuilderTests
{
    private static SnapshotParts BuildFull(CandidateProfile profile, bool details, bool contact)
    {
        var id = profile.Id;
        return ApplicationSnapshotBuilder.Build(profile, "My cover letter", Email, details, contact,
            [new Education(id, "USP", "BSc", "CS", new DateOnly(2015, 1, 1), new DateOnly(2019, 12, 1), "Thesis", Today)],
            [new WorkExperience(id, "Acme", "Dev", "Remote", new DateOnly(2020, 1, 1), null, "Built APIs", Today)],
            [new Certification(id, "AZ-204", "Microsoft", new DateOnly(2022, 5, 1), null, "https://example.com/cert", Today)],
            [new Skill(id, "C#"), new Skill(id, "PostgreSQL")],
            [new LanguageProficiency(id, "English", LanguageLevel.Fluent)],
            [new ProfessionalLink(id, LinkType.GitHub, "https://github.com/example")]);
    }

    [Fact]
    public void Core_always_has_name_headline_location_and_cover_letter()
    {
        var parts = BuildFull(Profile(), details: false, contact: false);
        using var core = JsonDocument.Parse(parts.CoreJson);
        Assert.Equal("Ada Candidate", core.RootElement.GetProperty("fullName").GetString());
        Assert.Equal("Engineer", core.RootElement.GetProperty("headline").GetString());
        Assert.Equal("Sao Paulo", core.RootElement.GetProperty("city").GetString());
        Assert.Equal("SP", core.RootElement.GetProperty("state").GetString());
        Assert.Equal("BR", core.RootElement.GetProperty("country").GetString());
        Assert.Equal("My cover letter", core.RootElement.GetProperty("coverLetter").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Core_never_contains_phone_or_email(bool details, bool contact)
    {
        var parts = BuildFull(Profile(), details, contact);
        Assert.DoesNotContain(Phone, parts.CoreJson, StringComparison.Ordinal);
        Assert.DoesNotContain(Email, parts.CoreJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("phone", parts.CoreJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("email", parts.CoreJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Contact_is_only_present_with_consent_and_holds_phone_and_email()
    {
        Assert.Null(BuildFull(Profile(), details: false, contact: false).ContactJson);
        var parts = BuildFull(Profile(), details: false, contact: true);
        Assert.NotNull(parts.ContactJson);
        using var contact = JsonDocument.Parse(parts.ContactJson!);
        Assert.Equal(Phone, contact.RootElement.GetProperty("phone").GetString());
        Assert.Equal(Email, contact.RootElement.GetProperty("email").GetString());
    }

    [Fact]
    public void Details_are_absent_without_consent_even_for_a_visible_profile()
    {
        Assert.Null(BuildFull(Profile(ProfileVisibility.VisibleToApplied), details: false, contact: false).DetailsJson);
    }

    [Fact]
    public void Details_contain_every_profile_section_when_consented_and_visible()
    {
        var parts = BuildFull(Profile(ProfileVisibility.VisibleToApplied), details: true, contact: false);
        Assert.NotNull(parts.DetailsJson);
        using var details = JsonDocument.Parse(parts.DetailsJson!);
        var root = details.RootElement;
        Assert.Equal("Builds things.", root.GetProperty("summary").GetString());
        Assert.Equal("USP", root.GetProperty("education")[0].GetProperty("institution").GetString());
        Assert.Equal("Acme", root.GetProperty("experiences")[0].GetProperty("company").GetString());
        Assert.Equal("AZ-204", root.GetProperty("certifications")[0].GetProperty("name").GetString());
        Assert.Equal(["C#", "PostgreSQL"], root.GetProperty("skills").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("English", root.GetProperty("languages")[0].GetProperty("language").GetString());
        Assert.Equal("https://github.com/example", root.GetProperty("links")[0].GetProperty("url").GetString());
    }

    [Fact]
    public void Sharing_details_of_a_private_profile_is_rejected()
    {
        var ex = Assert.Throws<ApplicationValidationException>(() => BuildFull(Profile(ProfileVisibility.Private), details: true, contact: false));
        Assert.Equal("shareProfileDetails", ex.Field);
    }

    [Fact]
    public void A_private_profile_can_still_apply_with_core_only()
    {
        var parts = BuildFull(Profile(ProfileVisibility.Private), details: false, contact: false);
        Assert.Null(parts.DetailsJson);
        Assert.Contains("Ada Candidate", parts.CoreJson);
    }

    [Fact]
    public void A_profile_without_a_name_is_rejected()
    {
        var profile = new CandidateProfile(UserId, Now); // never updated: FullName is empty
        Assert.Throws<ApplicationValidationException>(() =>
            ApplicationSnapshotBuilder.Build(profile, null, Email, false, false, [], [], [], [], [], []));
    }

    [Fact]
    public void Snapshots_hold_no_user_ids_and_no_sensitive_attributes()
    {
        var profile = Profile();
        var parts = BuildFull(profile, details: true, contact: true);
        foreach (var json in new[] { parts.CoreJson, parts.DetailsJson!, parts.ContactJson! })
        {
            Assert.DoesNotContain(UserId.ToString(), json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(profile.Id.ToString(), json, StringComparison.OrdinalIgnoreCase);
            foreach (var forbidden in new[] { "userId", "candidateProfileId", "dateOfBirth", "gender", "race", "maritalStatus", "religion", "disability", "photo" })
                Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Missing_cover_letter_is_serialized_as_null()
    {
        var parts = ApplicationSnapshotBuilder.Build(Profile(), null, Email, false, false, [], [], [], [], [], []);
        using var core = JsonDocument.Parse(parts.CoreJson);
        Assert.Equal(JsonValueKind.Null, core.RootElement.GetProperty("coverLetter").ValueKind);
    }

    [Fact]
    public void Consent_version_is_a_stable_non_empty_label()
    {
        Assert.False(string.IsNullOrWhiteSpace(ApplicationSnapshotBuilder.ConsentVersion));
        Assert.Equal(2000, ApplicationSnapshotBuilder.MaxCoverLetter);
    }
}
