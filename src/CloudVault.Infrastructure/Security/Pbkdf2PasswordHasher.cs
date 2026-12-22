namespace CloudVault.Infrastructure.Security;

using System.Security.Cryptography;
using CloudVault.Domain.Contracts;

/// <summary>
/// Built-in .NET 10 PBKDF2-SHA256 password hasher (OWASP 2025 recommendation: 600,000 iterations).
/// Format: pbkdf2-sha256$iterations$saltBase64$hashBase64
/// Zero external native dependencies.
/// </summary>
public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    public const int DefaultIterations = 600_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const string Prefix = "pbkdf2-sha256";

    private readonly int _iterations;

    public Pbkdf2PasswordHasher(int iterations = DefaultIterations)
    {
        _iterations = Math.Max(100_000, iterations);
    }

    public string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Password cannot be empty.", nameof(password));
        }

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, _iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Prefix}${_iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public bool VerifyPassword(string password, string encodedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encodedHash))
        {
            return false;
        }

        var parts = encodedHash.Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[1], out var iterations) || iterations < 10_000 || iterations > 5_000_000)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            try
            {
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(actual);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Generates a human-friendly 24-character recovery key formatted as XXXX-XXXX-XXXX-XXXX-XXXX-XXXX.
    /// Only its PBKDF2 hash is persisted in SQLite.
    /// </summary>
    public static string GenerateRecoveryKey()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // Ambiguous 0/O/1/I excluded
        var bytes = RandomNumberGenerator.GetBytes(24);
        var chars = new char[24];
        for (int i = 0; i < 24; i++)
        {
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        }

        return $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}-{new string(chars, 8, 4)}-{new string(chars, 12, 4)}-{new string(chars, 16, 4)}-{new string(chars, 20, 4)}";
    }

    public static string NormalizeRecoveryKey(string rawKey)
        => rawKey.Trim().Replace("-", "").Replace(" ", "").ToUpperInvariant();
}
