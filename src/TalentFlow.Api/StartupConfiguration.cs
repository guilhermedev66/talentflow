using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NetIPNetwork = System.Net.IPNetwork;

namespace TalentFlow.Api;

public sealed record ApiStartupSettings(
    string ConnectionString,
    string JwtIssuer,
    string JwtAudience,
    string? ProxyMode,
    int ForwardLimit,
    IReadOnlyList<IPAddress> KnownProxies,
    IReadOnlyList<NetIPNetwork> KnownNetworks);

public static class StartupConfiguration
{
    private static readonly string[] WeakJwtKeys =
    [
        "change-me", "changeme", "development", "your-secret", "replace-this", "example-key",
        "test-key", "test-secret", "talentflow-secret", "adversarial-integration-test-signing-key-7731"
    ];

    public static ApiStartupSettings Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var relaxed = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            if (!relaxed)
                throw new InvalidOperationException("Configure ConnectionStrings:DefaultConnection outside Development and Testing.");
            connectionString = "Host=localhost;Database=talentflow;Username=talentflow";
        }

        var issuer = configuration["Jwt:Issuer"];
        var audience = configuration["Jwt:Audience"];
        var signingKey = configuration["Jwt:SigningKey"];
        if (!string.IsNullOrWhiteSpace(signingKey) && Encoding.UTF8.GetByteCount(signingKey) < 32)
            throw new InvalidOperationException("Jwt:SigningKey must contain at least 32 UTF-8 bytes.");
        if (!relaxed)
        {
            if (string.IsNullOrWhiteSpace(issuer))
                throw new InvalidOperationException("Configure Jwt:Issuer outside Development and Testing.");
            if (string.IsNullOrWhiteSpace(audience))
                throw new InvalidOperationException("Configure Jwt:Audience outside Development and Testing.");
            if (string.IsNullOrWhiteSpace(signingKey))
                throw new InvalidOperationException("Configure Jwt:SigningKey outside Development and Testing.");
            if (signingKey.Distinct().Count() < 10
                || WeakJwtKeys.Any(weak => signingKey.Contains(weak, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Jwt:SigningKey must be a non-placeholder key with at least 32 UTF-8 bytes and 10 distinct characters.");

            var allowedHosts = configuration["AllowedHosts"];
            if (string.IsNullOrWhiteSpace(allowedHosts)
                || allowedHosts.Split(';').Any(host => string.IsNullOrWhiteSpace(host.Trim()) || host.Contains('*')))
                throw new InvalidOperationException("Configure AllowedHosts with explicit host names outside Development and Testing; wildcards are not allowed.");

            var storageRoot = configuration["Storage:Root"];
            if (string.IsNullOrWhiteSpace(storageRoot))
                throw new InvalidOperationException("Configure Storage:Root outside Development and Testing.");
            var fullRoot = Path.GetFullPath(storageRoot);
            if (fullRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment.Equals("wwwroot", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Storage:Root must be outside statically served folders.");
        }

        var proxyMode = configuration["Proxy:Mode"]?.Trim();
        if (relaxed && string.IsNullOrEmpty(proxyMode)) proxyMode = "Direct";
        if (!string.Equals(proxyMode, "Direct", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(proxyMode, "ReverseProxy", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configure Proxy:Mode as Direct or ReverseProxy outside Development and Testing.");

        var proxies = ParseProxies(configuration.GetSection("Proxy:KnownProxies").GetChildren().Select(x => x.Value));
        var networks = ParseNetworks(configuration.GetSection("Proxy:KnownNetworks").GetChildren().Select(x => x.Value));
        var forwardLimit = configuration.GetValue<int?>("Proxy:ForwardLimit") ?? 1;
        if (forwardLimit is < 1 or > 5)
            throw new InvalidOperationException("Proxy:ForwardLimit must be between 1 and 5.");

        if (string.Equals(proxyMode, "ReverseProxy", StringComparison.OrdinalIgnoreCase)
            && proxies.Count == 0 && networks.Count == 0)
            throw new InvalidOperationException("Proxy:Mode=ReverseProxy requires explicit Proxy:KnownProxies and/or Proxy:KnownNetworks.");
        if (string.Equals(proxyMode, "Direct", StringComparison.OrdinalIgnoreCase)
            && (proxies.Count != 0 || networks.Count != 0))
            throw new InvalidOperationException("Proxy:KnownProxies/Proxy:KnownNetworks must be empty when Proxy:Mode=Direct.");

        return new ApiStartupSettings(
            connectionString,
            string.IsNullOrWhiteSpace(issuer) ? "TalentFlow" : issuer,
            string.IsNullOrWhiteSpace(audience) ? "TalentFlow.Api" : audience,
            proxyMode,
            forwardLimit,
            proxies,
            networks);
    }

    public static void ConfigureForwardedHeaders(ForwardedHeadersOptions options, ApiStartupSettings settings)
    {
        // ASP.NET Core seeds loopback entries in these collections. Never inherit implicit trust.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        options.ForwardedHeaders = ForwardedHeaders.None;
        options.ForwardLimit = settings.ForwardLimit;

        if (!string.Equals(settings.ProxyMode, "ReverseProxy", StringComparison.OrdinalIgnoreCase)) return;

        foreach (var proxy in settings.KnownProxies) options.KnownProxies.Add(proxy);
        foreach (var network in settings.KnownNetworks) options.KnownIPNetworks.Add(network);
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.RequireHeaderSymmetry = false;
    }

    private static IReadOnlyList<IPAddress> ParseProxies(IEnumerable<string?> configured)
    {
        var values = configured.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).ToArray();
        var parsed = new List<IPAddress>(values.Length);
        foreach (var value in values)
        {
            if (!IPAddress.TryParse(value, out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
                throw new InvalidOperationException("Proxy:KnownProxies must contain explicit proxy IP addresses.");
            parsed.Add(address);
        }
        if (parsed.Distinct().Count() != parsed.Count)
            throw new InvalidOperationException("Proxy:KnownProxies cannot contain duplicates.");
        return parsed;
    }

    private static IReadOnlyList<NetIPNetwork> ParseNetworks(IEnumerable<string?> configured)
    {
        var values = configured.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).ToArray();
        var parsed = new List<NetIPNetwork>(values.Length);
        foreach (var value in values)
        {
            if (!NetIPNetwork.TryParse(value, out var network) || network.PrefixLength == 0)
                throw new InvalidOperationException("Proxy:KnownNetworks must contain explicit CIDR networks; wildcard networks are forbidden.");
            parsed.Add(network);
        }
        if (parsed.Distinct().Count() != parsed.Count)
            throw new InvalidOperationException("Proxy:KnownNetworks cannot contain duplicates.");
        return parsed;
    }
}
