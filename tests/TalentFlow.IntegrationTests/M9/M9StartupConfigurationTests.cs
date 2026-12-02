using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TalentFlow.Api;
using TalentFlow.Infrastructure.Storage;

namespace TalentFlow.IntegrationTests.M9;

public sealed class M9StartupConfigurationTests
{
    private const string StrongKey = "A91!mZ7_qL4xP3vT8nK2cR5yW6dH0sB9fQ1eU3gX7jC8";

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Required_production_settings_fail_closed(string environmentName)
    {
        foreach (var missing in new[]
        {
            "ConnectionStrings:DefaultConnection", "Jwt:Issuer", "Jwt:Audience", "Jwt:SigningKey",
            "AllowedHosts", "Storage:Root", "Proxy:Mode"
        })
        {
            var values = ValidValues();
            values.Remove(missing);
            var exception = Assert.Throws<InvalidOperationException>(() => Validate(values, environmentName));
            Assert.Contains(missing.Split(':').Last(), exception.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("change-me-change-me-change-me-1234")]
    [InlineData("test-key-test-key-test-key-123456")]
    [InlineData("adversarial-integration-test-signing-key-7731")]
    public void Weak_or_placeholder_production_jwt_key_is_rejected(string key)
    {
        var values = ValidValues();
        values["Jwt:SigningKey"] = key;
        Assert.Contains("Jwt:SigningKey", Assert.Throws<InvalidOperationException>(() => Validate(values, "Production")).Message);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("api.example.test;*")]
    public void Wildcard_allowed_hosts_are_rejected(string allowedHosts)
    {
        var values = ValidValues();
        values["AllowedHosts"] = allowedHosts;
        Assert.Contains("AllowedHosts", Assert.Throws<InvalidOperationException>(() => Validate(values, "Staging")).Message);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Missing_storage_encryption_keys_fail_closed(string environmentName)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(ValidValues()).Build();
        Assert.Contains("Storage:Encryption", Assert.Throws<InvalidOperationException>(() =>
            StorageEncryptionOptions.Load(config, Environment(environmentName))).Message);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("not-a-network")]
    public void Reverse_proxy_rejects_wildcard_or_malformed_networks(string network)
    {
        var values = ValidValues();
        values["Proxy:Mode"] = "ReverseProxy";
        values.Remove("Proxy:KnownProxies:0");
        values["Proxy:KnownNetworks:0"] = network;
        Assert.Contains("Proxy:KnownNetworks", Assert.Throws<InvalidOperationException>(() => Validate(values, "Production")).Message);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Reverse_proxy_requires_explicit_trusted_proxy(string environmentName)
    {
        var values = ValidValues();
        values["Proxy:Mode"] = "ReverseProxy";
        values.Remove("Proxy:KnownProxies:0");
        Assert.Contains("KnownProxies", Assert.Throws<InvalidOperationException>(() => Validate(values, environmentName)).Message);
    }

    [Fact]
    public void Forwarded_header_options_clear_framework_loopback_defaults_and_never_enable_host()
    {
        var values = ValidValues();
        values["Proxy:Mode"] = "ReverseProxy";
        values["Proxy:KnownProxies:0"] = "192.0.2.12";
        values["Proxy:KnownNetworks:0"] = "198.51.100.0/24";
        values["Proxy:ForwardLimit"] = "2";
        var settings = Validate(values, "Production");
        var options = new ForwardedHeadersOptions();

        StartupConfiguration.ConfigureForwardedHeaders(options, settings);

        Assert.Equal(IPAddress.Parse("192.0.2.12"), Assert.Single(options.KnownProxies));
        Assert.DoesNotContain(IPAddress.IPv6Loopback, options.KnownProxies);
        Assert.Single(options.KnownIPNetworks);
        Assert.Equal(2, options.ForwardLimit);
        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
    }

    [Fact]
    public void Development_and_testing_can_use_explicit_local_defaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "*"
        }).Build();

        var settings = StartupConfiguration.Validate(config, Environment("Testing"));

        Assert.Equal("Host=localhost;Database=talentflow;Username=talentflow", settings.ConnectionString);
        Assert.Equal("Direct", settings.ProxyMode);
    }

    private static ApiStartupSettings Validate(Dictionary<string, string?> values, string environmentName) =>
        StartupConfiguration.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), Environment(environmentName));

    private static Dictionary<string, string?> ValidValues() => new()
    {
        ["ConnectionStrings:DefaultConnection"] = "Host=db.example.test;Database=talentflow;Username=app;Password=not-a-real-secret",
        ["Jwt:SigningKey"] = StrongKey,
        ["Jwt:Issuer"] = "TalentFlow.TestIssuer",
        ["Jwt:Audience"] = "TalentFlow.TestAudience",
        ["AllowedHosts"] = "api.example.test",
        ["Storage:Root"] = Path.Combine(Path.GetTempPath(), "talentflow-m9-test-storage"),
        ["Proxy:Mode"] = "Direct"
    };

    private static IHostEnvironment Environment(string name) => new TestHostEnvironment
    {
        EnvironmentName = name,
        ApplicationName = "TalentFlow.Tests",
        ContentRootPath = Path.GetTempPath(),
        ContentRootFileProvider = new NullFileProvider()
    };

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = string.Empty;
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
