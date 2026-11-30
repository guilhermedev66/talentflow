namespace TalentFlow.Application.Candidates;

/// <summary>Private binary storage addressed only by server generated GUIDs. There is no public URL.</summary>
public interface IFileStorage
{
    Task SaveAsync(Guid key, ReadOnlyMemory<byte> content, CancellationToken ct);
    /// <returns>A readable stream, or null if the object does not exist.</returns>
    Task<Stream?> OpenReadAsync(Guid key, CancellationToken ct);
    /// <summary>Best effort and idempotent: a missing object is not an error.</summary>
    Task DeleteAsync(Guid key, CancellationToken ct);
}
