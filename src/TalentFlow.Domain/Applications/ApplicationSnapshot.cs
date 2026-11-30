using System.Text.Json;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.Domain.Applications;

public sealed class ApplicationValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

public sealed class ApplicationStateException(string message) : Exception(message);

/// <summary>
/// Immutable snapshot of what the candidate deliberately sent. Three parts, all generated on the server from the caller's profile:
/// Core (always visible to the owning organization), Details (only with explicit consent AND a VisibleToApplied profile) and
/// Contact (phone/e-mail, only with explicit consent). The client never sends any of it.
/// </summary>
public sealed record SnapshotParts(string CoreJson, string? DetailsJson, string? ContactJson);

public static class ApplicationSnapshotBuilder
{
    public const string ConsentVersion = "m4-consent-v1";
    public const int MaxCoverLetter = 2000;

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    public static SnapshotParts Build(CandidateProfile profile, string? coverLetter, string? email, bool shareDetails, bool shareContact,
        IReadOnlyList<Education> education, IReadOnlyList<WorkExperience> experiences, IReadOnlyList<Certification> certifications,
        IReadOnlyList<Skill> skills, IReadOnlyList<LanguageProficiency> languages, IReadOnlyList<ProfessionalLink> links)
    {
        if (string.IsNullOrWhiteSpace(profile.FullName)) throw new ApplicationValidationException("profile", "A complete profile is required.");
        if (shareDetails && profile.Visibility != ProfileVisibility.VisibleToApplied)
            throw new ApplicationValidationException("shareProfileDetails", "Sharing profile details requires a profile visible to applied jobs.");

        var core = new
        {
            fullName = profile.FullName, headline = profile.Headline, city = profile.City, state = profile.State, country = profile.Country,
            coverLetter
        };
        var details = shareDetails
            ? JsonSerializer.Serialize(new
            {
                summary = profile.Summary,
                education = education.Select(e => new { e.Institution, e.Degree, e.FieldOfStudy, e.StartDate, e.EndDate, e.Description }),
                experiences = experiences.Select(x => new { x.Company, x.Title, x.Location, x.StartDate, x.EndDate, x.Description }),
                certifications = certifications.Select(c => new { c.Name, c.Issuer, c.IssuedOn, c.ExpiresOn, c.CredentialUrl }),
                skills = skills.Select(k => k.Name),
                languages = languages.Select(l => new { l.Language, level = l.Level.ToString() }),
                links = links.Select(l => new { type = l.Type.ToString(), l.Url })
            }, Options)
            : null;
        var contact = shareContact ? JsonSerializer.Serialize(new { phone = profile.Phone, email }, Options) : null;
        return new SnapshotParts(JsonSerializer.Serialize(core, Options), details, contact);
    }
}
