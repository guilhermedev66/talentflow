using System.Security.Cryptography;
using System.Text;

namespace TalentFlow.Infrastructure.Email;

public static class EmailLimits
{
    public const int MaxAttempts = 5, BatchSize = 50, TokenLength = 43, UnconfirmedAccountDays = 7, RetainTerminalDays = 30;
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));
}

/// <summary>
/// One-time e-mail confirmation token. Only the SHA-256 (lower-case hex, 64 chars) of 32 random bytes (43 Base64Url chars) is stored; the raw
/// value exists only in the message sent to the address and in the confirm request body. Never in the database, audit, logs or any response.
/// </summary>
public sealed class EmailConfirmationToken
{
    private EmailConfirmationToken() { }

    public static (EmailConfirmationToken Token, string Raw) Create(Guid userId, string normalizedEmail, DateTimeOffset now)
    {
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (new EmailConfirmationToken
        {
            Id = Guid.NewGuid(), UserId = userId, NormalizedEmail = normalizedEmail, TokenHash = Hash(raw), CreatedAt = now, ExpiresAt = now + EmailLimits.TokenLifetime
        }, raw);
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public string NormalizedEmail { get; private set; } = string.Empty;
    public string TokenHash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    public static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    /// <summary>Exactly 43 Base64Url characters, checked BEFORE anything is hashed.</summary>
    public static bool IsWellFormed(string? raw) =>
        raw is { Length: EmailLimits.TokenLength } && raw.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public bool IsUsable(DateTimeOffset now) => UsedAt is null && RevokedAt is null && now < ExpiresAt;
}

public enum EmailOutboxKind { ConfirmEmail = 1 }
public enum EmailOutboxStatus { Pending = 1, Processing = 2, Sent = 3, Failed = 4, Dead = 5 }

/// <summary>
/// Durable request to send an e-mail. It holds the user id and a kind, nothing else: no address, no token, no text. The worker creates the token
/// and reads the address at send time (outside the business transaction), so a crash or a provider failure loses nothing and leaks nothing.
/// </summary>
public sealed class EmailOutboxItem
{
    private EmailOutboxItem() { }

    public EmailOutboxItem(Guid userId, EmailOutboxKind kind, DateTimeOffset now)
    {
        Id = Guid.NewGuid(); UserId = userId; Kind = kind; Status = EmailOutboxStatus.Pending; NextAttemptAt = now; CreatedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public EmailOutboxKind Kind { get; private set; }
    public EmailOutboxStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public DateTimeOffset? LockedUntil { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? TerminalAt { get; private set; }
}
