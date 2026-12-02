using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.UnitTests.Candidates;

public sealed class LocalFileStorageTests : IDisposable
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tf-storage-test-" + Guid.NewGuid().ToString("N"));
    private LocalFileStorage CreateStorage(string? root = null) => new(root ?? _root, "test-key", Key);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
        var outside = _root + "-outside";
        try { Directory.Delete(outside, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task Save_read_delete_roundtrip_by_guid()
    {
        var storage = CreateStorage();
        var key = Guid.NewGuid();
        byte[] content = [1, 2, 3, 4, 5];
        await storage.SaveAsync(key, content, CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_root, key.ToString("N"))));
        await using (var stream = await storage.OpenReadAsync(key, CancellationToken.None))
        {
            Assert.NotNull(stream);
            using var ms = new MemoryStream();
            await stream!.CopyToAsync(ms);
            Assert.Equal(content, ms.ToArray());
        }

        await storage.DeleteAsync(key, CancellationToken.None);
        Assert.Null(await storage.OpenReadAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_is_idempotent_and_missing_read_is_null()
    {
        var storage = CreateStorage();
        var key = Guid.NewGuid();
        await storage.DeleteAsync(key, CancellationToken.None);
        await storage.DeleteAsync(key, CancellationToken.None);
        Assert.Null(await storage.OpenReadAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Empty_guid_is_rejected_before_touching_the_filesystem()
    {
        var storage = CreateStorage();
        await Assert.ThrowsAsync<ArgumentException>(() => storage.SaveAsync(Guid.Empty, new byte[] { 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.OpenReadAsync(Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteAsync(Guid.Empty, CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task Saving_the_same_key_twice_does_not_overwrite()
    {
        var storage = CreateStorage();
        var key = Guid.NewGuid();
        await storage.SaveAsync(key, new byte[] { 1 }, CancellationToken.None);
        await Assert.ThrowsAnyAsync<IOException>(() => storage.SaveAsync(key, new byte[] { 2 }, CancellationToken.None));
    }

    [Theory]
    [InlineData("wwwroot")]
    [InlineData("WWWROOT")]
    public void Root_inside_wwwroot_is_rejected(string folder)
    {
        var path = Path.Combine(Path.GetTempPath(), "tf-" + Guid.NewGuid().ToString("N"), folder, "files");
        Assert.Throws<InvalidOperationException>(() => CreateStorage(path));
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Root_must_be_configured(string root) => Assert.Throws<InvalidOperationException>(() => CreateStorage(root));

    [SymlinkFact]
    public async Task Symbolic_link_inside_root_is_not_read()
    {
        var storage = CreateStorage();
        var outside = _root + "-outside";
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.txt");
        await File.WriteAllTextAsync(secret, "secret");
        var key = Guid.NewGuid();
        File.CreateSymbolicLink(Path.Combine(_root, key.ToString("N")), secret);
        await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync(key, CancellationToken.None));
    }

    [SymlinkFact]
    public void Symbolic_link_root_is_rejected()
    {
        var real = _root + "-outside";
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(_root, real);
        Assert.Throws<InvalidOperationException>(() => CreateStorage(_root));
    }

    [Fact]
    public async Task Stored_bytes_are_encrypted_and_nonce_is_fresh()
    {
        var storage = CreateStorage(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        byte[] content = [9, 8, 7, 6];
        await storage.SaveAsync(first, content, default); await storage.SaveAsync(second, content, default);
        var a = await File.ReadAllBytesAsync(Path.Combine(_root, first.ToString("N")));
        var b = await File.ReadAllBytesAsync(Path.Combine(_root, second.ToString("N")));
        Assert.StartsWith("TFEN", System.Text.Encoding.ASCII.GetString(a));
        Assert.NotEqual(content, a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task Tampered_ciphertext_is_rejected_before_a_stream_is_returned()
    {
        var storage = CreateStorage(); var key = Guid.NewGuid();
        await storage.SaveAsync(key, new byte[] { 1, 2, 3, 4 }, default);
        var path = Path.Combine(_root, key.ToString("N")); var envelope = await File.ReadAllBytesAsync(path);
        envelope[^1] ^= 0x01; await File.WriteAllBytesAsync(path, envelope);
        await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync(key, default));
    }

    [Fact]
    public async Task Envelope_cannot_be_moved_to_another_storage_key_or_downgraded_to_plaintext()
    {
        var storage = CreateStorage(); var key = Guid.NewGuid(); var other = Guid.NewGuid();
        await storage.SaveAsync(key, new byte[] { 4, 5, 6 }, default);
        var source = Path.Combine(_root, key.ToString("N"));
        File.Copy(source, Path.Combine(_root, other.ToString("N")));
        await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync(other, default));
        await File.WriteAllBytesAsync(source, new byte[] { 1, 2, 3, 4, 5, 6, 7 });
        await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync(key, default));
    }

    [Fact]
    public async Task Failed_delete_is_not_silently_reported_as_success()
    {
        var storage = CreateStorage(); var key = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(_root, key.ToString("N")));
        await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync(key, default));
    }
}

file sealed class SymlinkFactAttribute : FactAttribute
{
    private static readonly string? SkipReason = ProbeSymlinkSupport();

    public SymlinkFactAttribute()
    {
        if (SkipReason is not null) Skip = SkipReason;
    }

    private static string? ProbeSymlinkSupport()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tf-symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "target.txt");
            var link = Path.Combine(dir, "link.txt");
            File.WriteAllText(target, "probe");
            File.CreateSymbolicLink(link, target);
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return "Symbolic links cannot be created in this environment (requires symlink privilege).";
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
