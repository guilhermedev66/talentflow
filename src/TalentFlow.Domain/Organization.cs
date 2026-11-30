namespace TalentFlow.Domain;

public sealed class Organization
{
    private Organization() { }

    public Organization(string name, string slug, Guid createdByUserId, DateTimeOffset createdAt)
    {
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("Name is required.", nameof(name)) : name.Trim();
        Slug = NormalizeSlug(slug);
        if (createdByUserId == Guid.Empty) throw new ArgumentException("Creator is required.", nameof(createdByUserId));
        CreatedByUserId = createdByUserId;
        Id = Guid.NewGuid();
        CreatedAt = createdAt;
        IsActive = true;
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string Slug { get; private set; } = string.Empty;
    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public bool IsActive { get; private set; }

    public static string NormalizeSlug(string slug)
    {
        var value = slug?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value.Length is < 3 or > 80 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')) || value[0] == '-' || value[^1] == '-')
            throw new ArgumentException("Slug must be 3-80 lowercase letters, numbers, or internal hyphens.", nameof(slug));
        return value;
    }

    public void Deactivate() => IsActive = false;
}
