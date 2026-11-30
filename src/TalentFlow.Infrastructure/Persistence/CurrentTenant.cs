namespace TalentFlow.Infrastructure.Persistence;

public interface ICurrentTenant { Guid? OrganizationId { get; set; } }

public sealed class CurrentTenant : ICurrentTenant
{
    public Guid? OrganizationId { get; set; }
}
