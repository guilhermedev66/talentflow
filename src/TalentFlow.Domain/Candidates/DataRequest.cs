namespace TalentFlow.Domain.Candidates;

public enum DataRequestType { Export = 1, Deletion = 2 }
public enum DataRequestStatus { Pending = 1, Completed = 2, Cancelled = 3 }

/// <summary>
/// Data subject request. In M2 a Deletion request is only recorded (grace period); the destructive execution is M8.
/// </summary>
public sealed class DataRequest
{
    public static readonly TimeSpan DeletionGracePeriod = TimeSpan.FromDays(14);

    private DataRequest() { }

    private DataRequest(Guid userId, DataRequestType type, DateTimeOffset now)
    {
        if (userId == Guid.Empty) throw new ArgumentException("User is required.", nameof(userId));
        Id = Guid.NewGuid(); UserId = userId; Type = type; RequestedAt = now;
    }

    public static DataRequest NewDeletion(Guid userId, DateTimeOffset now) =>
        new(userId, DataRequestType.Deletion, now) { Status = DataRequestStatus.Pending, ScheduledFor = now + DeletionGracePeriod };

    public static DataRequest NewCompletedExport(Guid userId, DateTimeOffset now) =>
        new(userId, DataRequestType.Export, now) { Status = DataRequestStatus.Completed, CompletedAt = now };

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public DataRequestType Type { get; private set; }
    public DataRequestStatus Status { get; private set; }
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? ScheduledFor { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

    public void Cancel(DateTimeOffset now)
    {
        if (Status != DataRequestStatus.Pending) throw new InvalidOperationException("Only pending requests can be cancelled.");
        Status = DataRequestStatus.Cancelled; CancelledAt = now;
    }
}
