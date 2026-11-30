namespace TalentFlow.Domain;

public enum OrganizationRole { Recruiter = 1, OrganizationAdmin = 2 }

public sealed class Membership : ITenantEntity
{
    private Membership() { }

    public Membership(Guid userId, Guid organizationId, OrganizationRole role, DateTimeOffset createdAt)
    {
        if (userId == Guid.Empty) throw new ArgumentException("User is required.", nameof(userId));
        if (organizationId == Guid.Empty) throw new ArgumentException("Organization is required.", nameof(organizationId));
        Id = Guid.NewGuid(); UserId = userId; OrganizationId = organizationId; Role = role; CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid OrganizationId { get; private set; }
    public OrganizationRole Role { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? RemovedAt { get; private set; }
    public bool IsActive => RemovedAt is null;

    public void ChangeRole(OrganizationRole role)
    {
        if (!IsActive) throw new InvalidOperationException("Removed membership cannot be changed.");
        Role = role;
    }

    public void Remove(DateTimeOffset removedAt)
    {
        if (!IsActive) throw new InvalidOperationException("Membership has already been removed.");
        RemovedAt = removedAt;
    }
}
