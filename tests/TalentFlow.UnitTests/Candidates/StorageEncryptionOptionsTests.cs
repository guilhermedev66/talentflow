using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.UnitTests.Candidates;

public sealed class StorageEncryptionOptionsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-base64")]
    [InlineData("AQ==")]
    public void Production_requires_a_valid_32_byte_base64_key(string? encoded)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Encryption:KeyId"] = "key-a", ["Storage:Encryption:Key"] = encoded
        }).Build();
        Assert.Throws<InvalidOperationException>(() => StorageEncryptionOptions.Load(config, Env("Production")));
    }

    [Fact]
    public void Production_rejects_an_all_zero_key()
    {
        var config = Config("key-a", Convert.ToBase64String(new byte[32]));
        Assert.Throws<InvalidOperationException>(() => StorageEncryptionOptions.Load(config, Env("Production")));
    }

    [Fact]
    public void Development_default_key_is_explicitly_local_only()
    {
        var options = StorageEncryptionOptions.Load(new ConfigurationBuilder().Build(), Env("Development"));
        Assert.Equal("local-only", options.KeyId);
        Assert.Equal(32, options.Key.Length);
    }

    private static IConfiguration Config(string id, string key) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    { ["Storage:Encryption:KeyId"] = id, ["Storage:Encryption:Key"] = key }).Build();
    private static IHostEnvironment Env(string name) => new TestEnvironment(name);

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
