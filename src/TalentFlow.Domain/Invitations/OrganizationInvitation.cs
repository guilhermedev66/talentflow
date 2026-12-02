using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.Domain.Invitations;

public sealed class InvitationValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

public enum InvitationStatus { Pending = 1, Accepted = 2, Revoked = 3, Expired = 4 }

public static class InvitationLimits
{
    public const int MaxEmail = 256, MaxPendingPerOrganization = 100, MaxTokenInput = 128;
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
}

/// <summary>
/// An invitation to become a member. Only the SHA-256 of the 256-bit token is stored (and it never changes). The raw token goes ONLY to the
/// invitation delivery after the commit: never to the database, audit, notifications, logs or the HTTP response. The invitation only creates
/// a Recruiter; promotion to OrganizationAdmin happens after the acceptance through the existing role change.
/// </summary>
public sealed class OrganizationInvitation : ITenantEntity
{
    private OrganizationInvitation() { }

    /// <summary>Creates a pending invitation and returns the raw token (the caller hands it to the delivery, never persists it).</summary>
    public static (OrganizationInvitation Invitation, string RawToken) Create(Guid organizationId, Guid invitedByUserId, string? email, OrganizationRole role, DateTimeOffset now)
    {
        if (organizationId == Guid.Empty || invitedByUserId == Guid.Empty) throw new ArgumentException("Organization and inviter are required.");
        if (role != OrganizationRole.Recruiter) throw new InvitationValidationException("role", "role must be Recruiter.");
        var clean = CleanEmail(email);
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (new OrganizationInvitation
        {
            Id = Guid.NewGuid(), OrganizationId = organizationId, Email = clean, NormalizedEmail = Normalize(clean), Role = role, TokenHash = HashToken(raw),
            ExpiresAt = now + InvitationLimits.Lifetime, Status = InvitationStatus.Pending, InvitedByUserId = invitedByUserId, CreatedAt = now
        }, raw);
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Email { get; private set; } = string.Empty;
    public string NormalizedEmail { get; private set; } = string.Empty;
    public OrganizationRole Role { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; private set; }
    public InvitationStatus Status { get; private set; }
    public Guid InvitedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? AcceptedAt { get; private set; }
    public Guid? AcceptedByUserId { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public Guid? RevokedByUserId { get; private set; }
    public uint RowVersion { get; private set; }

    /// <summary>Same normalizer as ASP.NET Identity (upper invariant), so the comparison with AspNetUsers.NormalizedEmail is exact.</summary>
    public static string Normalize(string email) => email.Trim().ToUpperInvariant();

    public static string HashToken(string rawToken) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();

    /// <summary>Tokens are bounded and printable before anything is hashed (no CPU games with huge inputs).</summary>
    public static bool IsPlausibleToken(string? token) =>
        !string.IsNullOrEmpty(token) && token.Length <= InvitationLimits.MaxTokenInput && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public bool IsUsable(DateTimeOffset now) => Status == InvitationStatus.Pending && now < ExpiresAt;

    public void Accept(Guid userId, DateTimeOffset now)
    {
        if (!IsUsable(now)) throw new InvalidOperationException("The invitation is not usable.");
        Status = InvitationStatus.Accepted; AcceptedAt = now; AcceptedByUserId = userId;
    }

    /// <summary>Idempotent for Revoked; false when it cannot be revoked (Accepted).</summary>
    public bool Revoke(Guid byUserId, DateTimeOffset now)
    {
        if (Status == InvitationStatus.Revoked) return true;
        if (Status == InvitationStatus.Accepted) return false;
        Status = InvitationStatus.Revoked; RevokedAt = now; RevokedByUserId = byUserId;
        return true;
    }

    private static string CleanEmail(string? email)
    {
        var text = email?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > InvitationLimits.MaxEmail || text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || TextRules.IsBidiControl(c))
            || text.Any(c => c is '<' or '>' or '"' or ',' or ';')
            || !new EmailAddressAttribute().IsValid(text)
            || !System.Net.Mail.MailAddress.TryCreate(text, out var parsed) || !string.Equals(parsed.Address, text, StringComparison.Ordinal))
            throw new InvitationValidationException("email", "A valid email is required.");
        return text;
    }
}
