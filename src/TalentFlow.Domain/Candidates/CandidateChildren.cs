namespace TalentFlow.Domain.Candidates;

public sealed class Education
{
    private Education() { }
    public Education(Guid profileId, string? institution, string? degree, string? fieldOfStudy, DateOnly startDate, DateOnly? endDate,
        string? description, DateOnly today)
    {
        Id = Guid.NewGuid(); CandidateProfileId = profileId;
        Update(institution, degree, fieldOfStudy, startDate, endDate, description, today);
    }
    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public string Institution { get; private set; } = string.Empty;
    public string Degree { get; private set; } = string.Empty;
    public string? FieldOfStudy { get; private set; }
    public DateOnly StartDate { get; private set; }
    public DateOnly? EndDate { get; private set; }
    public string? Description { get; private set; }
    public void Update(string? institution, string? degree, string? fieldOfStudy, DateOnly startDate, DateOnly? endDate, string? description, DateOnly today)
    {
        Institution = TextRules.Required(institution, "institution", 200);
        Degree = TextRules.Required(degree, "degree", 200);
        FieldOfStudy = TextRules.Optional(fieldOfStudy, "fieldOfStudy", 200);
        Description = TextRules.Optional(description, "description", 2000, multiline: true);
        TextRules.Period(startDate, endDate, today, "startDate", "endDate");
        StartDate = startDate; EndDate = endDate;
    }
}

public sealed class WorkExperience
{
    private WorkExperience() { }
    public WorkExperience(Guid profileId, string? company, string? title, string? location, DateOnly startDate, DateOnly? endDate,
        string? description, DateOnly today)
    {
        Id = Guid.NewGuid(); CandidateProfileId = profileId;
        Update(company, title, location, startDate, endDate, description, today);
    }
    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public string Company { get; private set; } = string.Empty;
    public string Title { get; private set; } = string.Empty;
    public string? Location { get; private set; }
    public DateOnly StartDate { get; private set; }
    /// <summary>Null means the position is current.</summary>
    public DateOnly? EndDate { get; private set; }
    public string? Description { get; private set; }
    public void Update(string? company, string? title, string? location, DateOnly startDate, DateOnly? endDate, string? description, DateOnly today)
    {
        Company = TextRules.Required(company, "company", 200);
        Title = TextRules.Required(title, "title", 200);
        Location = TextRules.Optional(location, "location", 100);
        Description = TextRules.Optional(description, "description", 2000, multiline: true);
        TextRules.Period(startDate, endDate, today, "startDate", "endDate");
        StartDate = startDate; EndDate = endDate;
    }
}

public sealed class Certification
{
    private Certification() { }
    public Certification(Guid profileId, string? name, string? issuer, DateOnly issuedOn, DateOnly? expiresOn, string? credentialUrl, DateOnly today)
    {
        Id = Guid.NewGuid(); CandidateProfileId = profileId;
        Update(name, issuer, issuedOn, expiresOn, credentialUrl, today);
    }
    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string Issuer { get; private set; } = string.Empty;
    public DateOnly IssuedOn { get; private set; }
    public DateOnly? ExpiresOn { get; private set; }
    public string? CredentialUrl { get; private set; }
    public void Update(string? name, string? issuer, DateOnly issuedOn, DateOnly? expiresOn, string? credentialUrl, DateOnly today)
    {
        Name = TextRules.Required(name, "name", 200);
        Issuer = TextRules.Required(issuer, "issuer", 200);
        TextRules.DateNotFuture(issuedOn, today, "issuedOn");
        if (expiresOn is not null && expiresOn < issuedOn) throw new CandidateValidationException("expiresOn", "expiresOn cannot be before issuedOn.");
        CredentialUrl = string.IsNullOrWhiteSpace(credentialUrl) ? null : TextRules.Url(credentialUrl, "credentialUrl");
        IssuedOn = issuedOn; ExpiresOn = expiresOn;
    }
}

public sealed class Skill
{
    private Skill() { }
    public Skill(Guid profileId, string? name) { Id = Guid.NewGuid(); CandidateProfileId = profileId; Update(name); }
    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    /// <summary>Whitespace-collapsed upper-invariant name; unique per profile (case-insensitive).</summary>
    public string NormalizedName { get; private set; } = string.Empty;
    public void Update(string? name)
    {
        Name = TextRules.Required(name, "name", 80);
        NormalizedName = TextRules.Normalize(Name);
    }
}

public enum LanguageLevel { Basic = 1, Intermediate = 2, Advanced = 3, Fluent = 4, Native = 5 }

public sealed class LanguageProficiency
{
    private LanguageProficiency() { }
    public LanguageProficiency(Guid profileId, string? language, LanguageLevel level) { Id = Guid.NewGuid(); CandidateProfileId = profileId; Update(language, level); }
    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public string Language { get; private set; } = string.Empty;
    public string NormalizedLanguage { get; private set; } = string.Empty;
    public LanguageLevel Level { get; private set; }
    public void Update(string? language, LanguageLevel level)
    {
        if (!Enum.IsDefined(level)) throw new CandidateValidationException("level", "level is invalid.");
        Language = TextRules.Required(language, "language", 80);
        NormalizedLanguage = TextRules.Normalize(Language);
        Level = level;
    }
}

public enum LinkType { LinkedIn = 1, GitHub = 2, Portfolio = 3, Website = 4, Other = 5 }

public sealed class ProfessionalLink
{
    private ProfessionalLink() { }
    public ProfessionalLink(Guid profileId, LinkType type, string? url) { Id = Guid.NewGuid(); CandidateProfileId = profileId; Update(type, url); }
    public Guid Id { get; private set; }
    public Guid CandidateProfileId { get; private set; }
    public LinkType Type { get; private set; }
    public string Url { get; private set; } = string.Empty;
    public void Update(LinkType type, string? url)
    {
        if (!Enum.IsDefined(type)) throw new CandidateValidationException("type", "type is invalid.");
        Url = TextRules.Url(url, "url");
        Type = type;
    }
}
