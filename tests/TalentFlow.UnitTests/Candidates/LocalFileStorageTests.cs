using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.UnitTests.Candidates;

public sealed class LocalFileStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tf-storage-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
        var outside = _root + "-outside";
        try { Directory.Delete(outside, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task Save_read_delete_roundtrip_by_guid()
    {
        var storage = new LocalFileStorage(_root);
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
        var storage = new LocalFileStorage(_root);
        var key = Guid.NewGuid();
        await storage.DeleteAsync(key, CancellationToken.None);
        await storage.DeleteAsync(key, CancellationToken.None);
        Assert.Null(await storage.OpenReadAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Empty_guid_is_rejected_before_touching_the_filesystem()
    {
        var storage = new LocalFileStorage(_root);
        await Assert.ThrowsAsync<ArgumentException>(() => storage.SaveAsync(Guid.Empty, new byte[] { 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.OpenReadAsync(Guid.Empty, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteAsync(Guid.Empty, CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task Saving_the_same_key_twice_does_not_overwrite()
    {
        var storage = new LocalFileStorage(_root);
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
        Assert.Throws<InvalidOperationException>(() => new LocalFileStorage(path));
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Root_must_be_configured(string root) => Assert.Throws<InvalidOperationException>(() => new LocalFileStorage(root));

    [SymlinkFact]
    public async Task Symbolic_link_inside_root_is_not_read()
    {
        var storage = new LocalFileStorage(_root);
        var outside = _root + "-outside";
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.txt");
        await File.WriteAllTextAsync(secret, "secret");
        var key = Guid.NewGuid();
        File.CreateSymbolicLink(Path.Combine(_root, key.ToString("N")), secret);
        Assert.Null(await storage.OpenReadAsync(key, CancellationToken.None));
    }

    [SymlinkFact]
    public void Symbolic_link_root_is_rejected()
    {
        var real = _root + "-outside";
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(_root, real);
        Assert.Throws<InvalidOperationException>(() => new LocalFileStorage(_root));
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
