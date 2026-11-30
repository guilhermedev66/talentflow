using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace TalentFlow.IntegrationTests.Adversarial;

/// <summary>
/// M1-N6: the chained per-IP ceiling must hold for every spelling of the protected path (trailing slash, casing).
/// Accounts stay below their own per-user ceiling, so only the aggregate per-IP limiter can reject.
/// Bare-path cases are controls and are expected to pass; slash variants are expected to expose the bypass.
/// </summary>
[Collection(AdversarialCollection.Name)]
[Trait("finding", "M1-N6")]
public sealed class RateLimitPathBypassN6Tests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    private const int MeIpCeiling = 120, MeUserCeiling = 60;
    private const int SessionWriteIpCeiling = 60, SessionWriteUserCeiling = 20;

    [Theory]
    [InlineData("/api/auth/me")]   // control
    [InlineData("/API/AUTH/ME")]   // control: casing is already handled
    [InlineData("/api/auth/me/")]
    [InlineData("/api/auth/Me/")]
    [InlineData("/API/AUTH/ME/")]
    public async Task Me_variant_shares_the_aggregate_per_ip_ceiling(string path)
    {
        // 3 accounts x 50 = 150 requests (each account < 60), aggregate ceiling 120.
        var users = await CreateUsersAsync(3);
        var result = await DriveAsync(users, 50, (_, _) => path, MeRequest, _ => Task.CompletedTask);
        AssertAggregate(path, result, MeIpCeiling, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Me_mixed_spellings_share_one_aggregate_per_ip_ceiling()
    {
        string[] paths = ["/api/auth/me", "/api/auth/me/", "/API/AUTH/ME", "/api/auth/Me/"];
        var users = await CreateUsersAsync(3);
        var result = await DriveAsync(users, 50, (_, i) => paths[i % paths.Length], MeRequest, _ => Task.CompletedTask);
        AssertAggregate("mixed /me spellings", result, MeIpCeiling, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/api/auth/logout")]   // control
    [InlineData("/API/AUTH/LOGOUT")]   // control
    [InlineData("/api/auth/logout/")]
    [InlineData("/api/auth/Logout/")]
    public async Task Logout_variant_shares_the_aggregate_per_ip_ceiling(string path)
    {
        // A wrong refresh token yields 401 without revoking the session, so each account can keep calling.
        // 4 accounts x 20 = 80 requests (each account at its own ceiling), aggregate ceiling 60.
        var users = await CreateUsersAsync(4);
        var result = await DriveAsync(users, SessionWriteUserCeiling, (_, _) => path, LogoutRequest, _ => Task.CompletedTask);
        AssertAggregate(path, result, SessionWriteIpCeiling, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("/api/auth/logout-all")]   // control
    [InlineData("/API/AUTH/LOGOUT-ALL")]   // control
    [InlineData("/api/auth/logout-all/")]
    [InlineData("/api/auth/Logout-All/")]
    public async Task LogoutAll_variant_shares_the_aggregate_per_ip_ceiling(string path)
    {
        var users = await CreateUsersAsync(4);
        // Logout-all revokes the session, so re-activate the account's refresh tokens before every call
        // to keep the same access token valid and the per-user partition constant.
        var result = await DriveAsync(users, SessionWriteUserCeiling, (_, _) => path, LogoutAllRequest, ReactivateAsync);
        AssertAggregate(path, result, SessionWriteIpCeiling, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Logout_and_logout_all_spellings_share_one_session_write_ceiling()
    {
        string[] paths = ["/api/auth/logout", "/api/auth/logout/", "/api/auth/logout-all", "/api/auth/logout-all/"];
        var users = await CreateUsersAsync(4);
        var result = await DriveAsync(users, SessionWriteUserCeiling, (_, i) => paths[i % paths.Length],
            (user, path) => path.Contains("logout-all", StringComparison.OrdinalIgnoreCase) ? LogoutAllRequest(user, path) : LogoutRequest(user, path),
            ReactivateAsync);
        Assert.Equal(SessionWriteIpCeiling, result.Admitted);
        Assert.Equal(users.Count * SessionWriteUserCeiling - SessionWriteIpCeiling, result.Limited);
        Assert.Empty(result.BadLimitedResponses);
    }

    // ---------- helpers ----------

    private async Task<List<Session>> CreateUsersAsync(int count)
    {
        var users = new List<Session>();
        for (var i = 0; i < count; i++) users.Add(await CreateSessionAsync());
        return users;
    }

    private HttpRequestMessage MeRequest(Session user, string path) => AuthorizedRequest(HttpMethod.Get, path, user);

    private HttpRequestMessage LogoutRequest(Session user, string path)
    {
        var request = AuthorizedRequest(HttpMethod.Post, path, user);
        request.Content = JsonContent.Create(new { refreshToken = "not-the-session-refresh-token" });
        return request;
    }

    private HttpRequestMessage LogoutAllRequest(Session user, string path) => AuthorizedRequest(HttpMethod.Post, path, user);

    private Task ReactivateAsync(Session user) => InDbAsync(db => db.RefreshTokens.Where(x => x.UserId == user.UserId)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, (DateTimeOffset?)null)));

    private sealed record Outcome(int Admitted, int Limited, List<string> BadLimitedResponses, Dictionary<HttpStatusCode, int> Other);

    private async Task<Outcome> DriveAsync(List<Session> users, int perUser, Func<Session, int, string> pathFor,
        Func<Session, string, HttpRequestMessage> build, Func<Session, Task> before, HttpStatusCode? admittedStatus = null)
    {
        var started = DateTimeOffset.UtcNow;
        var admitted = 0;
        var limited = 0;
        var bad = new List<string>();
        var other = new Dictionary<HttpStatusCode, int>();
        var counter = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < perUser; i++)
            {
                await before(user);
                using var request = build(user, pathFor(user, counter++));
                using var response = await Client.SendAsync(request);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    limited++;
                    if (response.Content.Headers.ContentType?.MediaType != "application/problem+json")
                        bad.Add($"{request.RequestUri}: {response.Content.Headers.ContentType?.MediaType ?? "<none>"}");
                }
                else
                {
                    admitted++;
                    other[response.StatusCode] = other.GetValueOrDefault(response.StatusCode) + 1;
                }
            }
        }
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(55), "Run too slow for a single fixed rate-limit window.");
        return new Outcome(admitted, limited, bad, other);
    }

    private static void AssertAggregate(string label, Outcome result, int ceiling, HttpStatusCode expectedAdmitted)
    {
        var statuses = string.Join(", ", result.Other.Select(kv => $"{(int)kv.Key}x{kv.Value}"));
        Assert.True(result.Other.Keys.All(k => k == expectedAdmitted), $"{label}: unexpected admitted statuses [{statuses}].");
        Assert.True(result.Admitted == ceiling,
            $"{label}: {result.Admitted} requests were admitted but the aggregate per-IP ceiling is {ceiling} " +
            $"({result.Limited} got 429).");
        Assert.Empty(result.BadLimitedResponses);
    }
}
