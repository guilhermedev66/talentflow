using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace TalentFlow.IntegrationTests.Adversarial;

/// <summary>M1 round 2 / N4: invalid Cors:AllowedOrigins must make the host fail at startup.</summary>
[Collection(AdversarialCollection.Name)]
public sealed class CorsStartupRound2Tests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("*")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("example.com")]
    [InlineData("ftp://example.com")]
    [InlineData("https://*.example.com")]
    [InlineData("https://example.com/path")]
    [InlineData("https://example.com/")]
    [InlineData(" https://example.com")]
    public void Invalid_origin_fails_host_startup(string origin)
    {
        // Index 0 valid + index 1 invalid also proves that every item is validated, not just the first.
        var ex = Record.Exception(() => StartHost(["https://app.example.com", origin]));
        Assert.NotNull(ex);
        Assert.Contains("Cors:AllowedOrigins", Flatten(ex!), StringComparison.Ordinal);
    }

    [Fact]
    public void Origin_only_item_alone_fails_host_startup()
    {
        var ex = Record.Exception(() => StartHost(["*"]));
        Assert.NotNull(ex);
        Assert.Contains("Cors:AllowedOrigins", Flatten(ex!), StringComparison.Ordinal);
    }

    [Fact]
    public void Valid_origins_start_the_host()
    {
        var ex = Record.Exception(() => StartHost(["https://app.example.com", "http://localhost:5173"]));
        Assert.Null(ex);
    }

    private void StartHost(string[] origins)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", postgres.ConnectionString);
            builder.UseSetting("Jwt:SigningKey", "adversarial-integration-test-signing-key-7731");
            builder.UseSetting("Jwt:Issuer", "TalentFlow.AdversarialTests");
            builder.UseSetting("Jwt:Audience", "TalentFlow.AdversarialTests");
            for (var i = 0; i < origins.Length; i++) builder.UseSetting($"Cors:AllowedOrigins:{i}", origins[i]);
        });
        using var client = factory.CreateClient(); // forces host construction
    }

    private static string Flatten(Exception exception)
    {
        var parts = new List<string>();
        for (var e = exception; e is not null; e = e.InnerException) parts.Add(e.Message);
        return string.Join(" | ", parts);
    }
}
