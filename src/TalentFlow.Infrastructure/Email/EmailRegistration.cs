using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TalentFlow.Application.Notifications;

namespace TalentFlow.Infrastructure.Email;

public static class EmailRegistration
{
    /// <summary>
    /// Registers the e-mail settings (validated NOW: Staging/Production without a complete SMTP configuration refuse to start), the transport for the
    /// environment, the confirmation service and, outside Testing, the outbox worker. Idempotent (TryAdd), so calling it twice is harmless.
    /// Providers: Smtp (any environment, the only one allowed in Staging/Production), Sink (Development only), Fake (Testing).
    /// </summary>
    public static IServiceCollection AddTalentFlowEmail(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = EmailSettings.Validate(configuration, environment);
        services.TryAddSingleton(settings);
        switch (settings.Provider)
        {
            case EmailProviderKind.Smtp: services.TryAddSingleton<IEmailTransport, SmtpEmailTransport>(); break;
            case EmailProviderKind.Sink: services.TryAddSingleton<IEmailTransport, ConsoleSinkEmailTransport>(); break;
            default:
                services.TryAddSingleton<InMemoryEmailTransport>();
                services.TryAddSingleton<IEmailTransport>(sp => sp.GetRequiredService<InMemoryEmailTransport>());
                break;
        }
        services.TryAddScoped<EmailConfirmationService>();
        services.Configure<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>(options => EmailRateLimiting.Register(options, configuration));
        if (!environment.IsEnvironment("Testing") && !services.Any(d => d.ImplementationType == typeof(EmailOutboxService)))
            services.AddHostedService<EmailOutboxService>();
        return services;
    }
}
