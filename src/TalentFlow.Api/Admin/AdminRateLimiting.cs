using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using TalentFlow.Api.Analytics;

namespace TalentFlow.Api.Admin;

/// <summary>
/// M8 admin rate limits (per user + chained per-IP ceiling), selected by endpoint metadata, never by path:
/// members-read 60/120 and audit-read 60/120 per minute; membership-write 20/60 per minute.
/// </summary>
public static class AdminRateLimiting
{
    public const string MembersReadPolicy = "members-read";
    public const string AuditReadPolicy = "audit-read";
    public const string MembershipWritePolicy = "membership-write";

    public static (PartitionedRateLimiter<HttpContext> MembersRead, PartitionedRateLimiter<HttpContext> AuditRead, PartitionedRateLimiter<HttpContext> MembershipWrite) Register(RateLimiterOptions options) =>
        (AnalyticsRateLimiting.AddUserOrIpPolicy(options, MembersReadPolicy, 60, 120, TimeSpan.FromMinutes(1)),
         AnalyticsRateLimiting.AddUserOrIpPolicy(options, AuditReadPolicy, 60, 120, TimeSpan.FromMinutes(1)),
         AnalyticsRateLimiting.AddUserOrIpPolicy(options, MembershipWritePolicy, 20, 60, TimeSpan.FromMinutes(1)));
}
