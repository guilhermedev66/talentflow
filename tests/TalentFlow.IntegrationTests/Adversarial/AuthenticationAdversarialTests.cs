using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace TalentFlow.IntegrationTests.Adversarial;

[Collection(AdversarialCollection.Name)]
public sealed class AuthenticationAdversarialTests(PostgresFixture postgres) : AdversarialTestBase(postgres)
{
    [Fact]
    public async Task Expired_access_token_is_401()
    {
        var user = await CreateSessionAsync();
        var token = CreateJwt(user.UserId, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(-1));
        using var request = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", user with { AccessToken = token });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Invalid_signature_is_401()
    {
        var user = await CreateSessionAsync();
        var chunks = user.AccessToken.Split('.');
        var forged = $"{chunks[0]}.{chunks[1]}.{Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(64))}";
        using var request = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", user with { AccessToken = forged });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task None_algorithm_is_rejected_with_401()
    {
        var user = await CreateSessionAsync();
        var chunks = user.AccessToken.Split('.');
        var noneHeader = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var forged = $"{noneHeader}.{chunks[1]}.";
        using var request = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", user with { AccessToken = forged });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Deactivated_user_token_is_immediately_401()
    {
        var user = await CreateSessionAsync();
        await InDbAsync(async db =>
        {
            var entity = await db.Users.SingleAsync(x => x.Id == user.UserId);
            entity.IsActive = false;
            await db.SaveChangesAsync();
        });
        using var request = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", user);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Logout_immediately_invalidates_access_token()
    {
        var user = await CreateSessionAsync();
        using var logout = AuthorizedRequest(HttpMethod.Post, "/api/auth/logout", user);
        logout.Content = JsonContent.Create(new { refreshToken = user.RefreshToken });
        Assert.Equal(HttpStatusCode.NoContent, (await Client.SendAsync(logout)).StatusCode);
        using var me = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", user);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(me)).StatusCode);
    }

    [Fact]
    public async Task Logout_all_immediately_invalidates_all_access_tokens()
    {
        var user = await RegisterAsync();
        var first = await LoginAsync(user.Email) with { UserId = user.Id, Email = user.Email };
        var second = await LoginAsync(user.Email);
        using var logout = AuthorizedRequest(HttpMethod.Post, "/api/auth/logout-all", first);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.SendAsync(logout)).StatusCode);
        using var me1 = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", first);
        using var me2 = AuthorizedRequest(HttpMethod.Get, "/api/auth/me", second);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(me1)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.SendAsync(me2)).StatusCode);
    }

    [Fact]
    public async Task Exhausting_anonymous_refresh_limit_does_not_block_logout_or_logout_all()
    {
        var userA = await CreateSessionAsync();
        var userB = await CreateSessionAsync();
        HttpResponseMessage? lastRefresh = null;
        for (var i = 0; i < 21; i++)
        {
            lastRefresh?.Dispose();
            lastRefresh = await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = "invalid-refresh-token" });
        }
        using (lastRefresh)
            Assert.Equal(HttpStatusCode.TooManyRequests, lastRefresh!.StatusCode);

        using var logout = AuthorizedRequest(HttpMethod.Post, "/api/auth/logout", userA);
        logout.Content = JsonContent.Create(new { refreshToken = userA.RefreshToken });
        Assert.Equal(HttpStatusCode.NoContent, (await Client.SendAsync(logout)).StatusCode);
        using var logoutAll = AuthorizedRequest(HttpMethod.Post, "/api/auth/logout-all", userB);
        Assert.Equal(HttpStatusCode.NoContent, (await Client.SendAsync(logoutAll)).StatusCode);
    }

    [Fact]
    public async Task Oversized_registration_password_and_refresh_token_are_rejected_as_400()
    {
        var registration = await Client.PostAsJsonAsync("/api/auth/register", new
        {
            email = $"long-password-{Guid.NewGuid():N}@example.test",
            password = new string('x', 129),
            displayName = "Oversized password"
        });
        Assert.Equal(HttpStatusCode.BadRequest, registration.StatusCode);

        var refresh = await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = new string('x', 257) });
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_and_replay_revokes_new_token_family_member()
    {
        var user = await CreateSessionAsync();
        var rotatedResponse = await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = user.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, rotatedResponse.StatusCode);
        var rotated = await ReadSessionAsync(rotatedResponse);
        Assert.NotEqual(user.RefreshToken, rotated.RefreshToken);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = user.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = rotated.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task Concurrent_refresh_of_same_token_has_one_success()
    {
        var user = await CreateSessionAsync();
        var responses = await Task.WhenAll(
            Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = user.RefreshToken }),
            Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = user.RefreshToken }));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Expired_refresh_token_is_401()
    {
        var user = await CreateSessionAsync();
        await InDbAsync(async db =>
        {
            var hash = HashRefresh(user.RefreshToken);
            var entity = await db.RefreshTokens.SingleAsync(x => x.TokenHash == hash);
            entity.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = user.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task Eleventh_login_attempt_from_same_ip_is_rate_limited()
    {
        var user = await RegisterAsync();
        HttpResponseMessage? last = null;
        for (var i = 0; i < 11; i++)
        {
            last?.Dispose();
            last = await Client.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = "wrong password" });
        }
        using (last)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, last!.StatusCode);
            Assert.Equal("application/problem+json", last.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Wrong_password_and_unknown_user_have_identical_response()
    {
        var user = await RegisterAsync();
        var existing = await Client.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = "not the password" });
        var missing = await Client.PostAsJsonAsync("/api/auth/login", new { email = $"absent-{Guid.NewGuid():N}@example.test", password = "not the password" });
        Assert.Equal(HttpStatusCode.Unauthorized, existing.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(await existing.Content.ReadAsStringAsync(), await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Error_response_contains_no_stack_trace_or_internal_exception_details()
    {
        var owner = await CreateSessionAsync();
        var org = await CreateOrgAsync(owner);
        var duplicate = await CreateOrganizationResponseAsync(owner, (await InDbAsync(db => db.Organizations
            .Where(x => x.Id == org.Id).Select(x => x.Slug).SingleAsync())));
        var body = await duplicate.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.DoesNotContain(" at ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Postgres.ConnectionString, body, StringComparison.Ordinal);
    }

    private string CreateJwt(Guid userId, Guid familyId, DateTime notBefore, DateTime expires)
    {
        var handler = new JwtSecurityTokenHandler();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(TestIssuer, TestAudience,
        [
            new Claim("sub", userId.ToString()), new Claim("sid", familyId.ToString()),
            new Claim("ssv", "irrelevant-stamp"), new Claim("role", "Candidate")
        ], notBefore, expires, credentials);
        return handler.WriteToken(token);
    }

    private async Task<HttpResponseMessage> CreateOrganizationResponseAsync(Session user, string slug)
    {
        using var request = AuthorizedRequest(HttpMethod.Post, "/api/organizations", user);
        request.Content = JsonContent.Create(new { name = "duplicate slug", slug });
        return await Client.SendAsync(request);
    }
}
