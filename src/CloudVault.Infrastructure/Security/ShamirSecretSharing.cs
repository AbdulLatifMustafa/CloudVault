namespace CloudVault.Infrastructure.Security;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Real Shamir's Secret Sharing over GF(2^8) using the AES irreducible polynomial (x^8 + x^4 + x^3 + x + 1 = 0x11B)
/// with primitive generator 0x03.
/// - Default: 2-of-3 threshold split for master.key (Share A = pinned bot channel, Share B = DPAPI device, Share C = user backup).
/// - Any 2 shares reconstruct the exact 32-byte secret; any single share reveals zero information.
/// - Encoded shares include a 4-byte SHA-256 checksum to catch transcription typos immediately.
/// </summary>
public static class ShamirSecretSharing
{
    public readonly record struct ShamirShare(byte Index, byte[] Data);

    private const string SharePrefix = "CVS1";
    private static readonly byte[] ExpTable = new byte[512];
    private static readonly byte[] LogTable = new byte[256];
    private static readonly byte[] BotAnchorInfo = Encoding.UTF8.GetBytes("cloudvault-bot-anchor-v1");
    private static readonly byte[] AnchorMagic = Encoding.ASCII.GetBytes("CVAW01\0\0");

    static ShamirSecretSharing()
    {
        // Generator g = 0x03 is primitive in GF(2^8) modulo 0x11B (order 255).
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            ExpTable[i] = (byte)x;
            LogTable[x] = (byte)i;
            x = MultiplyNoTable(x, 0x03);
        }
        for (int i = 255; i < 512; i++)
        {
            ExpTable[i] = ExpTable[i - 255];
        }
    }

    public static ShamirShare[] Split(ReadOnlySpan<byte> secret, byte threshold = 2, byte totalShares = 3)
    {
        if (secret.IsEmpty) throw new ArgumentException("Secret cannot be empty.", nameof(secret));
        if (threshold < 2) throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be at least 2.");
        if (totalShares < threshold) throw new ArgumentOutOfRangeException(nameof(totalShares), "Total shares must be >= threshold.");

        var shares = new ShamirShare[totalShares];
        for (int s = 0; s < totalShares; s++)
        {
            shares[s] = new ShamirShare((byte)(s + 1), new byte[secret.Length]);
        }

        var coeffs = new byte[threshold];
        try
        {
            for (int byteIdx = 0; byteIdx < secret.Length; byteIdx++)
            {
                coeffs[0] = secret[byteIdx];
                RandomNumberGenerator.Fill(coeffs.AsSpan(1));

                for (int s = 0; s < totalShares; s++)
                {
                    byte x = (byte)(s + 1);
                    shares[s].Data[byteIdx] = EvaluatePolynomial(coeffs, x);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(coeffs);
        }

        return shares;
    }

    public static byte[] Combine(ReadOnlySpan<ShamirShare> shares)
    {
        if (shares.Length < 2)
            throw new CryptographicException("At least 2 shares are required to reconstruct the secret.");

        int secretLen = shares[0].Data.Length;
        var seen = new HashSet<byte>();
        for (int i = 0; i < shares.Length; i++)
        {
            if (shares[i].Index == 0 || !seen.Add(shares[i].Index))
                throw new CryptographicException("Share indices must be non-zero and unique.");
            if (shares[i].Data.Length != secretLen)
                throw new CryptographicException("All shares must have identical byte lengths.");
        }

        // Compute Lagrange basis coefficients at x = 0 once for the whole secret.
        var lagrange = new byte[shares.Length];
        for (int i = 0; i < shares.Length; i++)
        {
            byte xi = shares[i].Index;
            byte num = 1;
            byte den = 1;
            for (int j = 0; j < shares.Length; j++)
            {
                if (i == j) continue;
                byte xj = shares[j].Index;
                num = GfMul(num, xj);           // (0 ^ xj) == xj in GF(2^8)
                den = GfMul(den, (byte)(xi ^ xj));
            }
            lagrange[i] = GfDiv(num, den);
        }

        var secret = new byte[secretLen];
        for (int b = 0; b < secretLen; b++)
        {
            byte acc = 0;
            for (int i = 0; i < shares.Length; i++)
            {
                acc ^= GfMul(shares[i].Data[b], lagrange[i]);
            }
            secret[b] = acc;
        }
        return secret;
    }

    public static string EncodeShare(ShamirShare share)
    {
        var payload = new byte[1 + share.Data.Length];
        payload[0] = share.Index;
        share.Data.CopyTo(payload, 1);

        var hash = SHA256.HashData(payload);
        var withCheck = new byte[payload.Length + 4];
        payload.CopyTo(withCheck, 0);
        hash.AsSpan(0, 4).CopyTo(withCheck.AsSpan(payload.Length));

        var b64Url = Convert.ToBase64String(withCheck).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{SharePrefix}-{share.Index}-{b64Url}";
    }

    public static bool TryDecodeShare(string? encoded, out ShamirShare share)
    {
        share = default;
        if (string.IsNullOrWhiteSpace(encoded)) return false;

        var parts = encoded.Trim().Split('-', 3);
        if (parts.Length != 3 || !string.Equals(parts[0], SharePrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!byte.TryParse(parts[1], out var idx) || idx == 0)
            return false;

        try
        {
            var b64 = parts[2].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var raw = Convert.FromBase64String(b64);
            if (raw.Length < 6) return false;
            var canonical = Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (!string.Equals(canonical, parts[2], StringComparison.Ordinal)) return false;

            var payload = raw.AsSpan(0, raw.Length - 4);
            var providedCheck = raw.AsSpan(raw.Length - 4, 4);
            var computed = SHA256.HashData(payload);
            if (!CryptographicOperations.FixedTimeEquals(providedCheck, computed.AsSpan(0, 4)))
                return false;
            if (payload[0] != idx)
                return false;

            share = new ShamirShare(idx, payload[1..].ToArray());
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Optional Bot-Anchored key wrap (explicit opt-in for convenience mode — Bot Token + Chat ID alone unlock).
    /// Format ("CVAW01\0\0"): [magic 8B][salt 16B][nonce 12B][ciphertext 32B][tag 16B] = 84 bytes.
    /// </summary>
    public static string WrapMasterKeyWithAnchor(ReadOnlySpan<byte> masterKey, string anchorSecret, string destinationId)
    {
        if (masterKey.Length != 32) throw new CryptographicException("Master key must be 32 bytes.");

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ikm = Encoding.UTF8.GetBytes($"{anchorSecret.Trim()}|{destinationId.Trim()}");
        var wrapKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt.ToArray(), BotAnchorInfo);
        CryptographicOperations.ZeroMemory(ikm);

        try
        {
            var output = new byte[8 + 16 + 12 + 32 + 16];
            AnchorMagic.CopyTo(output, 0);
            salt.CopyTo(output, 8);
            nonce.CopyTo(output, 24);
            using var aes = new AesGcm(wrapKey, 16);
            aes.Encrypt(nonce, masterKey, output.AsSpan(36, 32), output.AsSpan(68, 16), output.AsSpan(0, 36));
            return Convert.ToBase64String(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    public static byte[] UnwrapMasterKeyWithAnchor(string wrappedBase64, string anchorSecret, string destinationId)
    {
        var raw = Convert.FromBase64String(wrappedBase64.Trim());
        if (raw.Length != 84 || !raw.AsSpan(0, 8).SequenceEqual(AnchorMagic))
            throw new CryptographicException("Invalid bot-anchored key wrap header.");

        var salt = raw.AsSpan(8, 16);
        var nonce = raw.AsSpan(24, 12);
        var ikm = Encoding.UTF8.GetBytes($"{anchorSecret.Trim()}|{destinationId.Trim()}");
        var wrapKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt.ToArray(), BotAnchorInfo);
        CryptographicOperations.ZeroMemory(ikm);

        try
        {
            var master = new byte[32];
            using var aes = new AesGcm(wrapKey, 16);
            aes.Decrypt(nonce, raw.AsSpan(36, 32), raw.AsSpan(68, 16), master.AsSpan(), raw.AsSpan(0, 36));
            return master;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    private static byte EvaluatePolynomial(ReadOnlySpan<byte> coeffs, byte x)
    {
        // Horner's method over GF(2^8): coeffs[0] + coeffs[1]*x + ... + coeffs[k-1]*x^(k-1)
        byte result = 0;
        for (int i = coeffs.Length - 1; i >= 0; i--)
        {
            result = (byte)(GfMul(result, x) ^ coeffs[i]);
        }
        return result;
    }

    private static byte GfMul(byte a, byte b)
        => (a == 0 || b == 0) ? (byte)0 : ExpTable[LogTable[a] + LogTable[b]];

    private static byte GfDiv(byte a, byte b)
    {
        if (b == 0) throw new DivideByZeroException("Division by zero in GF(2^8).");
        return a == 0 ? (byte)0 : ExpTable[LogTable[a] + 255 - LogTable[b]];
    }

    private static int MultiplyNoTable(int a, int b)
    {
        int p = 0;
        for (int i = 0; i < 8; i++)
        {
            if ((b & 1) != 0) p ^= a;
            bool hi = (a & 0x80) != 0;
            a = (a << 1) & 0xFF;
            if (hi) a ^= 0x1B; // reduction modulo 0x11B
            b >>= 1;
        }
        return p;
    }
}
