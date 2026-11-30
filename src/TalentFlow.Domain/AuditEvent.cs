namespace TalentFlow.Domain;

public sealed class AuditEvent
{
    private AuditEvent() { }
    public AuditEvent(DateTimeOffset at, Guid? actorUserId, Guid? organizationId, string action, string? targetType, string? targetId, string? ip)
    {
        Id = Guid.NewGuid(); At = at; ActorUserId = actorUserId; OrganizationId = organizationId;
        Action = action; TargetType = targetType; TargetId = targetId; Ip = ip;
    }
    public Guid Id { get; private set; }
    public DateTimeOffset At { get; private set; }
    public Guid? ActorUserId { get; private set; }
    public Guid? OrganizationId { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public string? TargetType { get; private set; }
    public string? TargetId { get; private set; }
    public string? Ip { get; private set; }
}
