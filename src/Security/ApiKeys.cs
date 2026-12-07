using System.Security.Cryptography;
using System.Text;

namespace KobraLanMonitor;

/// <summary>
/// The machine-access key used by slicers (OctoPrint-style X-Api-Key). Only a SHA-256 hash is
/// stored: the key is 256 random bits, so a fast hash is enough, and the plain key is shown to
/// the user once, when it's generated.
/// </summary>
public static class ApiKeys
{
    public static string Generate() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    public static bool Verify(string? presented, string? storedHash)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(storedHash)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Hash(presented)), Encoding.ASCII.GetBytes(storedHash));
    }
}
