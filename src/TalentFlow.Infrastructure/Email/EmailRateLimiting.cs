using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace TalentFlow.Infrastructure.Email;

/// <summary>
/// Limits of the two anonymous e-mail endpoints, registered from <see cref="EmailRegistration"/> through <c>Configure&lt;RateLimiterOptions&gt;</c> (the
/// options are additive, so Program.cs needs no edit). Per client IP (the forwarded-headers middleware decides what the IP is): confirm 10/minute,
/// resend 3/hour (the per-account 60 s cooldown is enforced in <see cref="EmailConfirmationService"/>). Per-instance state, like every other limiter.
/// </summary>
public static class EmailRateLimiting
{
    public const string ConfirmPolicy = "auth-email-confirm";
    public const string ResendPolicy = "auth-email-resend";

    public static void Register(RateLimiterOptions options, IConfiguration configuration)
    {
        var confirm = Math.Clamp(configuration.GetValue<int?>("Email:RateLimit:ConfirmPerMinute") ?? 10, 1, 1000);
        var resend = Math.Clamp(configuration.GetValue<int?>("Email:RateLimit:ResendPerHour") ?? 3, 1, 1000);
        Add(options, ConfirmPolicy, confirm, TimeSpan.FromMinutes(1));
        Add(options, ResendPolicy, resend, TimeSpan.FromHours(1));
    }

    private static void Add(RateLimiterOptions options, string name, int permits, TimeSpan window) =>
        options.AddPolicy(name, (HttpContext httpContext) => RateLimitPartition.GetFixedWindowLimiter(
            $"{name}:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, QueueLimit = 0, AutoReplenishment = true }));
}
