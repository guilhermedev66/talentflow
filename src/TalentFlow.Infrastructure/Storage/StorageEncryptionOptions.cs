using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;

namespace TalentFlow.Infrastructure.Storage;

public sealed record StorageEncryptionOptions(string KeyId, byte[] Key, IReadOnlyDictionary<string, byte[]> PreviousKeys)
{
    private static readonly byte[] LocalOnlyKey = SHA256.HashData("TalentFlow explicit local-only development storage key"u8);

    public static StorageEncryptionOptions Load(IConfiguration configuration, IHostEnvironment environment)
    {
        var relaxed = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var id = configuration["Storage:Encryption:KeyId"];
        var encoded = configuration["Storage:Encryption:Key"];
        if (relaxed && (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(encoded)))
            return new StorageEncryptionOptions("local-only", LocalOnlyKey.ToArray(), new Dictionary<string, byte[]>());

        if (string.IsNullOrWhiteSpace(id) || id.Length > 32 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            throw new InvalidOperationException("Configure a valid Storage:Encryption:KeyId.");
        byte[] key;
        try { key = Convert.FromBase64String(encoded ?? string.Empty); }
        catch (FormatException e) { throw new InvalidOperationException("Storage:Encryption:Key must be base64 encoded.", e); }
        if (key.Length != 32 || key.All(b => b == 0)) throw new InvalidOperationException("Storage:Encryption:Key must decode to a non-zero 256-bit key.");
        if (!relaxed && (string.Equals(id, "local-only", StringComparison.OrdinalIgnoreCase) || IsWeak(key)))
            throw new InvalidOperationException("Storage:Encryption:Key must not be the local-only development key or a constant/low-variety key outside Development and Testing.");

        var previous = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var item in configuration.GetSection("Storage:Encryption:PreviousKeys").GetChildren())
        {
            if (string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 32 || item.Key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
                throw new InvalidOperationException("Storage:Encryption:PreviousKeys contains an invalid key id.");
            byte[] previousKey;
            try { previousKey = Convert.FromBase64String(item.Value ?? string.Empty); }
            catch (FormatException e) { throw new InvalidOperationException("A previous storage key must be base64 encoded.", e); }
            if (previousKey.Length != 32 || previousKey.All(b => b == 0) || item.Key == id)
                throw new InvalidOperationException("Previous storage keys must be distinct, non-zero 256-bit keys.");
            // A previous key only DECRYPTS (e.g. objects written under the local-only key before the move to a real key), so that one id/key stays allowed;
            // constant or low-variety previous keys are refused.
            if (!relaxed && key.Length == previousKey.Length && previousKey.Distinct().Count() < 8)
                throw new InvalidOperationException("Previous storage keys must not be constant/low-variety keys outside Development and Testing.");
            previous.Add(item.Key, previousKey);
        }
        return new StorageEncryptionOptions(id, key, previous);
    }

    private static bool IsWeak(byte[] key) => CryptographicOperations.FixedTimeEquals(key, LocalOnlyKey) || key.Distinct().Count() < 8;
}
