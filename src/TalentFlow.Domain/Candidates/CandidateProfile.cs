namespace TalentFlow.Domain.Candidates;

public enum ProfileVisibility { Private = 0, VisibleToApplied = 1 }

/// <summary>
/// Global professional profile of a candidate (1:1 with the user account). It is NOT tenant scoped and is distinct
/// from the ApplicationUser account. RowVersion maps to PostgreSQL xmin for optimistic concurrency.
/// </summary>
public sealed class CandidateProfile
{
    public const int MaxEducation = 20, MaxExperiences = 30, MaxCertifications = 30, MaxSkills = 50, MaxLanguages = 15, MaxLinks = 10;

    private CandidateProfile() { }

    public CandidateProfile(Guid userId, DateTimeOffset now)
    {
        if (userId == Guid.Empty) throw new ArgumentException("User is required.", nameof(userId));
        Id = Guid.NewGuid(); UserId = userId; CreatedAt = now; UpdatedAt = now;
        FullName = string.Empty; Headline = string.Empty; Summary = string.Empty;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public string FullName { get; private set; } = string.Empty;
    public string Headline { get; private set; } = string.Empty;
    public string Summary { get; private set; } = string.Empty;
    public string? Phone { get; private set; }
    public string? City { get; private set; }
    public string? State { get; private set; }
    public string? Country { get; private set; }
    public ProfileVisibility Visibility { get; private set; } = ProfileVisibility.Private;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public uint RowVersion { get; private set; }

    public void Update(string? fullName, string? headline, string? summary, string? phone, string? city, string? state,
        string? country, ProfileVisibility visibility, DateTimeOffset now)
    {
        if (!Enum.IsDefined(visibility)) throw new CandidateValidationException("visibility", "Visibility is invalid.");
        FullName = TextRules.Required(fullName, "fullName", 200);
        Headline = TextRules.Optional(headline, "headline", 200) ?? string.Empty;
        Summary = TextRules.Optional(summary, "summary", 3000, multiline: true) ?? string.Empty;
        Phone = TextRules.Optional(phone, "phone", 30);
        if (Phone is not null && Phone.Any(c => !(char.IsDigit(c) || c is '+' or '-' or ' ' or '(' or ')' or '.')))
            throw new CandidateValidationException("phone", "phone contains invalid characters.");
        City = TextRules.Optional(city, "city", 100);
        State = TextRules.Optional(state, "state", 100);
        Country = TextRules.Optional(country, "country", 100);
        Visibility = visibility;
        UpdatedAt = now;
    }
}
