using System.Security.Cryptography;
using System.Text;

namespace VrcCompanion.Services;

/// <summary>
/// The interface lock's code, stored as a PBKDF2 hash (never the code itself).
/// The format is <c>v1$iterations$salt$hash</c> with base64url parts, so a future
/// iteration count can be read without guessing.
/// </summary>
public static class PinLock
{
    private const int Iterations = 120_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    /// <summary>A code needs at least four characters so a stray key press cannot set one.</summary>
    public const int MinimumLength = 4;

    public static string Create(string pin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        if (pin.Length < MinimumLength)
        {
            throw new ArgumentException($"A code needs at least {MinimumLength} characters.", nameof(pin));
        }

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(pin, salt, Iterations);
        return $"v1${Iterations}${ToBase64Url(salt)}${ToBase64Url(hash)}";
    }

    public static bool Verify(string? pin, string? stored)
    {
        if (string.IsNullOrEmpty(pin) || string.IsNullOrEmpty(stored))
        {
            return false;
        }

        var parts = stored.Split('$');
        if (parts.Length != 4 ||
            !string.Equals(parts[0], "v1", StringComparison.Ordinal) ||
            !int.TryParse(parts[1], out var iterations) ||
            iterations <= 0)
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = FromBase64Url(parts[2]);
            expected = FromBase64Url(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length == 0 || expected.Length == 0)
        {
            return false;
        }

        var actual = Derive(pin, salt, iterations);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>True when the window should lock itself after this much idle time.</summary>
    public static bool ShouldAutoLock(int minutes, TimeSpan idle)
        => minutes > 0 && idle >= TimeSpan.FromMinutes(minutes);

    private static byte[] Derive(string pin, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(pin),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            HashBytes);

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }
}
