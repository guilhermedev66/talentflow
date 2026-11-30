using TalentFlow.Application.Candidates;

namespace TalentFlow.Infrastructure.Storage;

/// <summary>
/// Local disk implementation of <see cref="IFileStorage"/> for development and single-instance deployments.
/// Keys are GUIDs only; every resolved path must stay strictly inside the root; symbolic links are rejected.
/// No encryption at rest and no retention policy: production needs private object storage (planned for M8).
/// </summary>
public sealed class LocalFileStorage : IFileStorage
{
    private readonly string _root;

    public LocalFileStorage(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("Storage root must be configured explicitly.");
        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (_root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("wwwroot", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Storage root must not be inside a statically served folder.");
        Directory.CreateDirectory(_root);
        if (IsLink(new DirectoryInfo(_root))) throw new InvalidOperationException("Storage root must not be a symbolic link.");
    }

    public async Task SaveAsync(Guid key, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var path = Resolve(key);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await stream.WriteAsync(content, ct);
    }

    public Task<Stream?> OpenReadAsync(Guid key, CancellationToken ct)
    {
        var path = Resolve(key);
        if (!File.Exists(path) || IsLink(new FileInfo(path))) return Task.FromResult<Stream?>(null);
        return Task.FromResult<Stream?>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true));
    }

    public Task DeleteAsync(Guid key, CancellationToken ct)
    {
        var path = Resolve(key);
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
        return Task.CompletedTask;
    }

    private string Resolve(Guid key)
    {
        if (key == Guid.Empty) throw new ArgumentException("Invalid storage key.", nameof(key));
        var full = Path.GetFullPath(Path.Combine(_root, key.ToString("N")));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Path escapes the storage root.");
        return full;
    }

    private static bool IsLink(FileSystemInfo info) => info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
}
