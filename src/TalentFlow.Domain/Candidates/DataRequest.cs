namespace TalentFlow.Domain.Candidates;

public enum DataRequestType { Export = 1, Deletion = 2 }
public enum DataRequestStatus { Pending = 1, Executing = 2, Failed = 3, Completed = 4, Cancelled = 5 }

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
    public DateTimeOffset? ExecutionStartedAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    public DateTimeOffset? NextAttemptAt { get; private set; }
    public string? Checkpoint { get; private set; }
    public int AttemptCount { get; private set; }
    public string? LastErrorCode { get; private set; }
    public uint RowVersion { get; private set; }

    public void BeginExecution(DateTimeOffset now, DateTimeOffset leaseUntil)
    {
        if (Status is not (DataRequestStatus.Pending or DataRequestStatus.Executing or DataRequestStatus.Failed))
            throw new InvalidOperationException("Request cannot be executed in its current state.");
        Status = DataRequestStatus.Executing;
        ExecutionStartedAt ??= now;
        LockedUntil = leaseUntil;
        NextAttemptAt = null;
        AttemptCount++;
        LastErrorCode = null;
    }

    public void SetCheckpoint(string checkpoint)
    {
        if (Status != DataRequestStatus.Executing) throw new InvalidOperationException("Request is not executing.");
        Checkpoint = checkpoint;
    }

    public void RecordFailure(DateTimeOffset nextAttemptAt, string code, bool permanent)
    {
        if (Status != DataRequestStatus.Executing) throw new InvalidOperationException("Request is not executing.");
        LastErrorCode = code is "db_transient" or "lock_timeout" or "storage_io_error" or "storage_key_error" or "unexpected_error"
            ? code : "unexpected_error";
        Status = permanent ? DataRequestStatus.Failed : DataRequestStatus.Executing;
        LockedUntil = null;
        NextAttemptAt = permanent ? null : nextAttemptAt;
    }

    public void Complete(DateTimeOffset now)
    {
        if (Status != DataRequestStatus.Executing) throw new InvalidOperationException("Request is not executing.");
        Status = DataRequestStatus.Completed;
        CompletedAt = now;
        LockedUntil = null;
        NextAttemptAt = null;
        LastErrorCode = null;
    }

    public void Cancel(DateTimeOffset now)
    {
        if (Status != DataRequestStatus.Pending) throw new InvalidOperationException("Only pending requests can be cancelled.");
        Status = DataRequestStatus.Cancelled; CancelledAt = now;
    }
}
