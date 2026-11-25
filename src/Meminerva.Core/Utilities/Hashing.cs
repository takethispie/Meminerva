using System.Security.Cryptography;
using System.Text;

namespace Meminerva.Core.Utilities;

/// <summary>Deterministic hashing used for summary invalidation keys.</summary>
public static class Hashing
{
    public static string Stable(string? input, int hexChars = 16)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return hex[..Math.Min(hexChars, hex.Length)];
    }
}
