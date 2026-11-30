using TalentFlow.Domain;

namespace TalentFlow.UnitTests;

public class DomainRuleTests
{
    [Fact]
    public void Organization_slug_is_normalized_and_rejects_invalid_characters()
    {
        var organization = new Organization(" Example Co ", "Example-Co", Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal("example-co", organization.Slug);
        Assert.Equal("Example Co", organization.Name);
        Assert.Throws<ArgumentException>(() => Organization.NormalizeSlug("two words"));
    }

    [Fact]
    public void Removed_membership_cannot_be_reactivated_by_changing_role()
    {
        var membership = new Membership(Guid.NewGuid(), Guid.NewGuid(), OrganizationRole.Recruiter, DateTimeOffset.UtcNow);
        membership.Remove(DateTimeOffset.UtcNow);

        Assert.False(membership.IsActive);
        Assert.Throws<InvalidOperationException>(() => membership.ChangeRole(OrganizationRole.OrganizationAdmin));
    }

    [Fact]
    public void Membership_removal_is_single_use()
    {
        var membership = new Membership(Guid.NewGuid(), Guid.NewGuid(), OrganizationRole.OrganizationAdmin, DateTimeOffset.UtcNow);
        membership.Remove(DateTimeOffset.UtcNow);

        Assert.Throws<InvalidOperationException>(() => membership.Remove(DateTimeOffset.UtcNow));
    }
}
