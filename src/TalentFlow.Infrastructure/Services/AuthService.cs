using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using TalentFlow.Domain;
using TalentFlow.Infrastructure.Identity;
using TalentFlow.Infrastructure.Persistence;

namespace TalentFlow.Infrastructure.Services;

public sealed record AuthTokens(string AccessToken, string RefreshToken, DateTimeOffset AccessTokenExpiresAt);
public sealed record UserProfile(Guid Id, string Email, string DisplayName, string GlobalRole);
public sealed record AuthResult(AuthTokens Tokens, UserProfile User);

public sealed class AuthService(
    UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn,
    ApplicationDbContext db,
    IConfiguration configuration,
    TimeProvider time,
    TalentFlow.Infrastructure.Email.EmailSettings emailSettings)
{
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(14);
    private static readonly ApplicationUser DummyLoginUser = new();
    private static readonly string DummyPasswordHash = new PasswordHasher<ApplicationUser>()
        .HashPassword(DummyLoginUser, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    /// <summary>
    /// With e-mail confirmation required (always in Staging/Production) the account is created UNCONFIRMED, with no session until the address is
    /// confirmed, and the confirmation request is written to the durable outbox in the SAME transaction (the message is sent later, outside it).
    /// Otherwise (Development/Testing) the account is created already confirmed, which keeps the M1-M8 flows intact.
    /// </summary>
    public async Task<(IdentityResult? Result, UserProfile? User)> RegisterAsync(string email, string password, string displayName, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email.Trim(), Email = email.Trim(), DisplayName = displayName.Trim(), CreatedAt = now, IsActive = true, EmailConfirmed = !emailSettings.RequireConfirmation };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var result = await users.CreateAsync(user, password);
        if (!result.Succeeded) return (result, null);
        var role = await users.AddToRoleAsync(user, "Candidate");
        if (!role.Succeeded) return (role, null);   // the transaction is rolled back on dispose: no half-created account
        if (emailSettings.RequireConfirmation)
        {
            db.EmailOutbox.Add(new TalentFlow.Infrastructure.Email.EmailOutboxItem(user.Id, TalentFlow.Infrastructure.Email.EmailOutboxKind.ConfirmEmail, now));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return (IdentityResult.Success, Profile(user, "Candidate"));
    }

    public async Task<AuthResult?> LoginAsync(string email, string password, string? ip, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(email);
        var now = time.GetUtcNow();
        if (user is null)
        {
            _ = users.PasswordHasher.VerifyHashedPassword(DummyLoginUser, DummyPasswordHash, password);
            await AuditAsync(null, null, "auth.login.failed", null, null, ip, ct);
            return null;
        }
        var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        // The unconfirmed-address check comes AFTER the password check (same cost, same 401, same audit): no oracle about the account or its state.
        if (!result.Succeeded || !user.IsActive || (emailSettings.RequireConfirmation && !user.EmailConfirmed))
        {
            await AuditAsync(user.Id, null, "auth.login.failed", null, null, ip, ct);
            return null;
        }
        var roles = await users.GetRolesAsync(user);
        var globalRole = roles.Contains("PlatformAdmin", StringComparer.Ordinal) ? "PlatformAdmin" : "Candidate";
        var family = Guid.NewGuid();
        var (raw, refresh) = NewRefresh(user.Id, family, user.SecurityStamp ?? string.Empty, now, now + RefreshLifetime, ip);
        db.RefreshTokens.Add(refresh);
        await AuditAsync(user.Id, null, "auth.login.succeeded", "Session", family.ToString(), ip, ct);
        await db.SaveChangesAsync(ct);
        var access = CreateAccess(user, globalRole, family, now);
        return new AuthResult(access with { RefreshToken = raw }, Profile(user, globalRole));
    }

    public async Task<AuthResult?> RefreshAsync(string rawToken, string? ip, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var hash = Hash(rawToken);
        var token = await db.RefreshTokens.AsNoTracking().Where(x => x.TokenHash == hash)
            .Select(x => new { x.Id, x.UserId }).SingleOrDefaultAsync(ct);
        if (token is null || !await LockUserAsync(token.UserId, ct)) return null;
        var old = await db.RefreshTokens.FromSqlInterpolated($"SELECT * FROM \"RefreshTokens\" WHERE \"Id\" = {token.Id} FOR UPDATE").SingleAsync(ct);
        var now = time.GetUtcNow();
        if (old.UsedAt is not null || old.RevokedAt is not null)
        {
            await RevokeFamilyAsync(old.FamilyId, now, ct);
            await AuditAsync(old.UserId, null, "auth.refresh.replay", "Session", old.FamilyId.ToString(), ip, ct);
            await tx.CommitAsync(ct);
            return null;
        }
        if (old.ExpiresAt <= now)
        {
            await tx.RollbackAsync(ct);
            return null;
        }

        var consumed = await db.RefreshTokens.Where(x => x.Id == old.Id && x.UsedAt == null && x.RevokedAt == null && x.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UsedAt, now), ct);
        if (consumed != 1)
        {
            await RevokeFamilyAsync(old.FamilyId, now, ct);
            await AuditAsync(old.UserId, null, "auth.refresh.replay", "Session", old.FamilyId.ToString(), ip, ct);
            await tx.CommitAsync(ct);
            return null;
        }
        var user = await users.FindByIdAsync(old.UserId.ToString());
        if (user is null || !user.IsActive || !string.Equals(old.SecurityStampSnapshot, user.SecurityStamp, StringComparison.Ordinal))
        {
            await RevokeFamilyAsync(old.FamilyId, now, ct);
            await tx.CommitAsync(ct);
            return null;
        }
        var (raw, next) = NewRefresh(old.UserId, old.FamilyId, old.SecurityStampSnapshot, now, old.ExpiresAt, ip);
        old.ReplacedById = next.Id;
        db.RefreshTokens.Add(next);
        var roles = await users.GetRolesAsync(user);
        var globalRole = roles.Contains("PlatformAdmin", StringComparer.Ordinal) ? "PlatformAdmin" : "Candidate";
        var access = CreateAccess(user, globalRole, old.FamilyId, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new AuthResult(access with { RefreshToken = raw }, Profile(user, globalRole));
    }

    public async Task RevokeFamilyAsync(Guid familyId, DateTimeOffset now, CancellationToken ct) =>
        await db.RefreshTokens.Where(x => x.FamilyId == familyId && x.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);

    public async Task<bool> LogoutAsync(Guid userId, Guid familyId, string rawToken, string? ip, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockUserAsync(userId, ct)) return false;
        var hash = Hash(rawToken);
        if (!await db.RefreshTokens.AnyAsync(x => x.UserId == userId && x.FamilyId == familyId && x.TokenHash == hash, ct)) return false;
        await db.RefreshTokens.Where(x => x.UserId == userId && x.FamilyId == familyId && x.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, time.GetUtcNow()), ct);
        await AuditAsync(userId, null, "auth.logout", "Session", familyId.ToString(), ip, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task LogoutAllAsync(Guid userId, string? ip, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await LockUserAsync(userId, ct)) return;
        await db.RefreshTokens.Where(x => x.UserId == userId && x.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, time.GetUtcNow()), ct);
        await AuditAsync(userId, null, "auth.logout_all", null, null, ip, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<UserProfile?> GetProfileAsync(Guid userId)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null) return null;
        var roles = await users.GetRolesAsync(user);
        return Profile(user, roles.Contains("PlatformAdmin", StringComparer.Ordinal) ? "PlatformAdmin" : "Candidate");
    }

    public async Task AuditAsync(Guid? actorId, Guid? orgId, string action, string? targetType, string? targetId, string? ip, CancellationToken ct)
    {
        db.AuditEvents.Add(new AuditEvent(time.GetUtcNow(), actorId, orgId, action, targetType, targetId, ip));
        await db.SaveChangesAsync(ct);
    }

    private AuthTokens CreateAccess(ApplicationUser user, string role, Guid family, DateTimeOffset now)
    {
        var keyText = configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is required.");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(keyText));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var issuer = configuration["Jwt:Issuer"]!;
        var audience = configuration["Jwt:Audience"]!;
        var expires = now + AccessLifetime;
        var token = new JwtSecurityToken(issuer, audience,
        [
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(JwtRegisteredClaimNames.Email, user.Email ?? string.Empty),
            new Claim("role", role),
            new Claim("sid", family.ToString()),
            new Claim("ssv", user.SecurityStamp ?? string.Empty)
        ], now.UtcDateTime, expires.UtcDateTime, credentials);
        return new AuthTokens(new JwtSecurityTokenHandler().WriteToken(token), string.Empty, expires);
    }

    private (string Raw, RefreshToken Entity) NewRefresh(Guid userId, Guid family, string securityStamp, DateTimeOffset now, DateTimeOffset expiresAt, string? ip)
    {
        var raw = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        return (raw, new RefreshToken { Id = Guid.NewGuid(), UserId = userId, TokenHash = Hash(raw), SecurityStampSnapshot = securityStamp, FamilyId = family, CreatedAt = now, ExpiresAt = expiresAt, CreatedByIp = ip });
    }

    private static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    private static UserProfile Profile(ApplicationUser user, string role) => new(user.Id, user.Email ?? string.Empty, user.DisplayName, role);

    private async Task<bool> LockUserAsync(Guid userId, CancellationToken ct) =>
        await db.Users.FromSqlInterpolated($"SELECT * FROM \"AspNetUsers\" WHERE \"Id\" = {userId} FOR UPDATE").SingleOrDefaultAsync(ct) is not null;
}
