using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace TalentFlow.Api.Admin;

/// <summary>
/// Opaque, SIGNED keyset cursor for GET /audit-events: Base64Url(ticks[8] | eventId[16] | mac[16]). The MAC (HMAC-SHA256, truncated) covers the
/// position AND the organization and the requested window, so a cursor cannot be forged, moved to another organization or reused with another
/// window. It carries no organization id and no ordering clause; anything malformed, oversized or tampered with is simply "invalid" (400).
/// </summary>
public static class AuditCursor
{
    public const int MaxLength = 128;
    private const int Payload = 24, MacLength = 16;

    public static string Create(byte[] key, Guid orgId, DateTimeOffset from, DateTimeOffset to, DateTimeOffset at, Guid id)
    {
        var buffer = new byte[Payload + MacLength];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 8), at.UtcTicks);
        id.TryWriteBytes(buffer.AsSpan(8, 16));
        Mac(key, orgId, from, to, buffer.AsSpan(0, Payload)).CopyTo(buffer.AsSpan(Payload));
        return Base64Url.EncodeToString(buffer);
    }

    public static bool TryParse(byte[] key, string? cursor, Guid orgId, DateTimeOffset from, DateTimeOffset to, out DateTimeOffset at, out Guid id)
    {
        at = default; id = default;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > MaxLength) return false;
        byte[] bytes;
        try { bytes = Base64Url.DecodeFromChars(cursor); } catch (FormatException) { return false; }
        if (bytes.Length != Payload + MacLength) return false;
        var expected = Mac(key, orgId, from, to, bytes.AsSpan(0, Payload));
        if (!CryptographicOperations.FixedTimeEquals(expected, bytes.AsSpan(Payload))) return false;
        var ticks = BitConverter.ToInt64(bytes, 0);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return false;
        at = new DateTimeOffset(ticks, TimeSpan.Zero);
        id = new Guid(bytes.AsSpan(8, 16));
        return true;
    }

    /// <summary>Key derived from the server signing secret with a purpose label (never the raw JWT key).</summary>
    public static byte[] DeriveKey(string secret) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), "talentflow.audit-cursor.v1"u8);

    private static byte[] Mac(byte[] key, Guid orgId, DateTimeOffset from, DateTimeOffset to, ReadOnlySpan<byte> payload)
    {
        var data = new byte[Payload + 16 + 16];
        payload.CopyTo(data);
        orgId.TryWriteBytes(data.AsSpan(Payload, 16));
        BitConverter.TryWriteBytes(data.AsSpan(Payload + 16, 8), from.UtcTicks);
        BitConverter.TryWriteBytes(data.AsSpan(Payload + 24, 8), to.UtcTicks);
        return HMACSHA256.HashData(key, data).AsSpan(0, MacLength).ToArray();
    }
}
