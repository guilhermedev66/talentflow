using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace TalentFlow.Api.Analytics;

/// <summary>
/// M8 analytics rate limits (spec: analytics-read 60/min user + 120/min IP; analytics-job 30/min user + 90/min IP). Policies are selected by the
/// endpoint's EnableRateLimiting metadata, never by path. Program.cs owner: call <see cref="Register"/> inside AddRateLimiter and append the two
/// returned limiters to the options.GlobalLimiter chain (omitting them silently disables the per-IP ceiling).
/// </summary>
public static class AnalyticsRateLimiting
{
    public const string ReadPolicy = "analytics-read";
    public const string JobPolicy = "analytics-job";

    public static (PartitionedRateLimiter<HttpContext> Read, PartitionedRateLimiter<HttpContext> Job) Register(RateLimiterOptions options) =>
        (AddUserOrIpPolicy(options, ReadPolicy, 60, 120, TimeSpan.FromMinutes(1)),
         AddUserOrIpPolicy(options, JobPolicy, 30, 90, TimeSpan.FromMinutes(1)));

    internal static PartitionedRateLimiter<HttpContext> AddUserOrIpPolicy(RateLimiterOptions options, string name, int userPermits, int ipPermits, TimeSpan window)
    {
        options.AddPolicy(name, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirstValue("sub") ?? $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = userPermits, Window = window, QueueLimit = 0, AutoReplenishment = true }));

        return PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        {
            var endpointPolicy = httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
            if (!string.Equals(endpointPolicy, name, StringComparison.Ordinal))
                return RateLimitPartition.GetNoLimiter<string>("not-applicable");
            var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter($"{name}:{ip}",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = ipPermits, Window = window, QueueLimit = 0, AutoReplenishment = true });
        });
    }
}
