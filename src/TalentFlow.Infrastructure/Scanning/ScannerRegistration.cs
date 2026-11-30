using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TalentFlow.Application.Candidates;

namespace TalentFlow.Infrastructure.Scanning;

public static class ScannerRegistration
{
    /// <summary>
    /// Scanner:Mode = ClamAv | Skipped | (empty). Only Development and Testing may run without a real scanner (Skipped, also the default
    /// there when empty). EVERY other environment (Production, Staging, any unknown name) must configure ClamAv with a valid
    /// Scanner:ClamAv:Host/Port, otherwise the application fails at startup with a clear message (fail closed).
    /// </summary>
    public static IServiceCollection AddMalwareScanning(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var mode = config["Scanner:Mode"]?.Trim();
        var relaxed = env.IsDevelopment() || env.IsEnvironment("Testing");
        var skipped = string.Equals(mode, "Skipped", StringComparison.OrdinalIgnoreCase);
        if (skipped && !relaxed)
            throw new InvalidOperationException("Scanner:Mode=Skipped is only allowed in the Development and Testing environments.");

        if (string.Equals(mode, "ClamAv", StringComparison.OrdinalIgnoreCase))
        {
            var host = config["Scanner:ClamAv:Host"];
            if (!string.IsNullOrWhiteSpace(host) && int.TryParse(config["Scanner:ClamAv:Port"], out var port) && port is >= 1 and <= 65535)
            {
                services.AddSingleton<IMalwareScanner>(new ClamAvScanner(host.Trim(), port));
                services.AddHostedService<ResumeScanService>();
                return services;
            }
            if (!relaxed)
                throw new InvalidOperationException("Scanner:Mode=ClamAv requires a valid Scanner:ClamAv:Host and Scanner:ClamAv:Port.");
            services.AddSingleton<IMalwareScanner, UnconfiguredScanner>();
            return services;
        }

        if (skipped || (string.IsNullOrWhiteSpace(mode) && relaxed))
        {
            services.AddSingleton<IMalwareScanner, SkippedScanner>();
            return services;
        }
        if (!relaxed)
            throw new InvalidOperationException("A malware scanner is required outside Development and Testing: configure Scanner:Mode=ClamAv with Scanner:ClamAv:Host and Scanner:ClamAv:Port.");
        services.AddSingleton<IMalwareScanner, UnconfiguredScanner>();
        return services;
    }
}
