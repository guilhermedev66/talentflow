using System.Security.Cryptography;
using System.Text;
using TalentFlow.Application.Candidates;

namespace TalentFlow.Infrastructure.Storage;

public sealed class StorageException(string code, Exception? inner = null) : IOException(code, inner)
{
    public string Code { get; } = code;
}

/// <summary>Private, authenticated, encrypted local storage. Single-instance only; no public URLs.</summary>
public sealed class LocalFileStorage : IFileStorage
{
    private static readonly byte[] Magic = "TFEN"u8.ToArray();
    private const byte Version = 1;
    private const int NonceSize = 12, TagSize = 16, MaxKeyIdBytes = 32, MaxPlaintextBytes = 5 * 1024 * 1024;
    private const int MaxHeaderBytes = 4 + 1 + 1 + MaxKeyIdBytes + NonceSize + TagSize;
    private readonly string _root;
    private readonly string _keyId;
    private readonly IReadOnlyDictionary<string, byte[]> _keys;

    public LocalFileStorage(string root, string keyId, byte[] key, IReadOnlyDictionary<string, byte[]>? previousKeys = null)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("Storage root must be configured explicitly.");
        ValidateKeyId(keyId);
        ValidateKey(key);
        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (_root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("wwwroot", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Storage root must not be inside a statically served folder.");
        Directory.CreateDirectory(_root);
        if (IsLink(new DirectoryInfo(_root))) throw new InvalidOperationException("Storage root must not be a symbolic link.");
        _keyId = keyId;
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [keyId] = key.ToArray() };
        if (previousKeys is not null)
            foreach (var (id, previous) in previousKeys)
            {
                ValidateKeyId(id); ValidateKey(previous);
                if (!keys.TryAdd(id, previous.ToArray())) throw new InvalidOperationException("Storage key ids must be unique.");
            }
        _keys = keys;
    }

    public async Task SaveAsync(Guid key, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        if (content.Length > MaxPlaintextBytes) throw new StorageException("storage_size_invalid");
        var target = Resolve(key);
        if (File.Exists(target) || IsLink(new FileInfo(target))) throw new StorageException("storage_object_exists");
        var id = Encoding.ASCII.GetBytes(_keyId);
        var header = new byte[6 + id.Length];
        Magic.CopyTo(header, 0); header[4] = Version; header[5] = checked((byte)id.Length); id.CopyTo(header, 6);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize]; var cipher = new byte[content.Length];
        var aad = BuildAad(header, key);
        try { using var aes = new AesGcm(_keys[_keyId], TagSize); aes.Encrypt(nonce, content.Span, cipher, tag, aad); }
        catch (CryptographicException e) { throw new StorageException("storage_key_error", e); }

        var temp = Path.Combine(_root, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 4096, Options = FileOptions.Asynchronous | FileOptions.WriteThrough };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(header, ct); await stream.WriteAsync(nonce, ct); await stream.WriteAsync(tag, ct); await stream.WriteAsync(cipher, ct);
                await stream.FlushAsync(ct); stream.Flush(flushToDisk: true);
            }
            if (IsLink(new FileInfo(temp)) || IsLink(new DirectoryInfo(_root))) throw new StorageException("storage_path_invalid");
            File.Move(temp, target, overwrite: false);
        }
        catch (StorageException) { TryDeleteTemp(temp); throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { TryDeleteTemp(temp); throw new StorageException("storage_io_error", e); }
        catch { TryDeleteTemp(temp); throw; }
    }

    public async Task<Stream?> OpenReadAsync(Guid key, CancellationToken ct)
    {
        var path = Resolve(key);
        if (!File.Exists(path)) return null;
        if (IsLink(new FileInfo(path)) || IsLink(new DirectoryInfo(_root))) throw new StorageException("storage_path_invalid");
        byte[] envelope;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length < 6 + NonceSize + TagSize || stream.Length > MaxPlaintextBytes + MaxHeaderBytes) throw new StorageException("storage_format_error");
            envelope = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(envelope, ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (StorageException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new StorageException("storage_io_error", e); }

        try
        {
            if (!envelope.AsSpan(0, 4).SequenceEqual(Magic) || envelope[4] != Version) throw new StorageException("storage_format_error");
            var idLength = envelope[5];
            if (idLength is < 1 or > MaxKeyIdBytes) throw new StorageException("storage_format_error");
            var headerLength = 6 + idLength;
            if (envelope.Length < headerLength + NonceSize + TagSize) throw new StorageException("storage_format_error");
            var id = Encoding.ASCII.GetString(envelope, 6, idLength);
            if (!_keys.TryGetValue(id, out var secret)) throw new StorageException("storage_key_error");
            var cipherOffset = headerLength + NonceSize + TagSize;
            var plaintext = new byte[envelope.Length - cipherOffset];
            var aad = BuildAad(envelope.AsSpan(0, headerLength).ToArray(), key);
            using var aes = new AesGcm(secret, TagSize);
            aes.Decrypt(envelope.AsSpan(headerLength, NonceSize), envelope.AsSpan(cipherOffset), envelope.AsSpan(headerLength + NonceSize, TagSize), plaintext, aad);
            return new MemoryStream(plaintext, writable: false);
        }
        catch (StorageException) { CryptographicOperations.ZeroMemory(envelope); throw; }
        catch (CryptographicException e) { CryptographicOperations.ZeroMemory(envelope); throw new StorageException("storage_integrity_error", e); }
        finally { CryptographicOperations.ZeroMemory(envelope); }
    }

    public Task DeleteAsync(Guid key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Resolve(key);
        try
        {
            if (IsLink(new FileInfo(path)) || IsLink(new DirectoryInfo(_root))) throw new StorageException("storage_path_invalid");
            File.Delete(path); // File.Delete on a missing path is idempotent.
            return Task.CompletedTask;
        }
        catch (StorageException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new StorageException("storage_io_error", e); }
    }

    private string Resolve(Guid key)
    {
        if (key == Guid.Empty) throw new ArgumentException("Invalid storage key.", nameof(key));
        var full = Path.GetFullPath(Path.Combine(_root, key.ToString("N")));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new StorageException("storage_path_invalid");
        return full;
    }

    private static byte[] BuildAad(byte[] header, Guid key) => BuildAad((ReadOnlySpan<byte>)header, key);
    private static byte[] BuildAad(ReadOnlySpan<byte> header, Guid key)
    {
        var aad = new byte[header.Length + 16]; header.CopyTo(aad); key.TryWriteBytes(aad.AsSpan(header.Length), bigEndian: true, out _); return aad;
    }

    private static void ValidateKeyId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxKeyIdBytes || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            throw new InvalidOperationException("Storage:Encryption:KeyId is invalid.");
    }
    private static void ValidateKey(byte[] key)
    {
        if (key.Length != 32 || key.All(b => b == 0)) throw new InvalidOperationException("Storage encryption keys must be non-zero 256-bit keys.");
    }
    private static bool IsLink(FileSystemInfo info) => info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    private static void TryDeleteTemp(string path) { try { File.Delete(path); } catch { } }
}
