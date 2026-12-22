namespace CloudVault.Infrastructure.Security;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CloudVault.Domain.Contracts;

/// <summary>
/// Streaming authenticated AES-256-GCM envelope encryption (migrated from CloudVault.TransferGateway).
/// Format ("CVEGCM01"):
///   [0..7]   Magic ASCII "CVEGCM01" (8 bytes)
///   [8..15]  Original plaintext length, int64 LE (8 bytes)
///   [16..19] Chunk size, uint32 LE (4 bytes)
///   [20..35] Per-file random HKDF salt (16 bytes)
///   [36..47] Per-file random base 96-bit nonce (12 bytes)
///   Followed by chunks:
///     [4-byte plainLen LE][ciphertext (plainLen bytes)][16-byte GCM tag]
/// </summary>
public static class FileEncryption
{
    public static readonly byte[] Magic = Encoding.ASCII.GetBytes("CVEGCM01");
    public const int HeaderSize = 48;
    public const int SaltSize = 16;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int DefaultChunkSize = 1024 * 1024; // 1 MiB
    private static readonly byte[] HkdfInfo = Encoding.UTF8.GetBytes("cloudvault-file-v1");

    public static bool StartsWithMagic(ReadOnlySpan<byte> prefix)
        => prefix.Length >= Magic.Length && prefix[..Magic.Length].SequenceEqual(Magic);

    public static async Task<(long PlaintextBytes, string PlaintextSha256)> EncryptStreamAsync(
        Stream plaintextInput,
        Stream ciphertextOutput,
        long declaredPlaintextLength,
        byte[] masterKey,
        long maxPlaintextBytes,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        if (masterKey.Length != 32)
        {
            throw new CryptographicException("Master key must be exactly 32 bytes (256 bits).");
        }

        var salt = new byte[SaltSize];
        var baseNonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(baseNonce);

        var fileKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, salt, HkdfInfo);

        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8, 8), declaredPlaintextLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), DefaultChunkSize);
        salt.CopyTo(header, 20);
        baseNonce.CopyTo(header, 36);
        await ciphertextOutput.WriteAsync(header, ct);

        using var aes = new AesGcm(fileKey, TagSize);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var plainBuf = new byte[DefaultChunkSize];
        var cipherBuf = new byte[DefaultChunkSize];
        var tagBuf = new byte[TagSize];
        var lenBuf = new byte[4];
        var nonce = new byte[NonceSize];
        var aad = new byte[12];
        Magic.CopyTo(aad, 0);

        long totalPlain = 0;
        uint chunkIndex = 0;

        try
        {
            while (true)
            {
                var read = await ReadFullChunkAsync(plaintextInput, plainBuf, ct);
                if (read == 0)
                {
                    break;
                }

                totalPlain += read;
                if (maxPlaintextBytes > 0 && totalPlain > maxPlaintextBytes)
                {
                    throw new InvalidOperationException("FILE_TOO_LARGE");
                }

                sha.AppendData(plainBuf, 0, read);

                DeriveChunkNonce(baseNonce, chunkIndex, nonce);
                BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(8, 4), chunkIndex);

                aes.Encrypt(nonce, plainBuf.AsSpan(0, read), cipherBuf.AsSpan(0, read), tagBuf, aad);

                BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)read);
                await ciphertextOutput.WriteAsync(lenBuf, ct);
                await ciphertextOutput.WriteAsync(cipherBuf.AsMemory(0, read), ct);
                await ciphertextOutput.WriteAsync(tagBuf, ct);

                chunkIndex++;
                progress?.Report(totalPlain);
            }

            if (totalPlain != declaredPlaintextLength && ciphertextOutput.CanSeek)
            {
                var savedPos = ciphertextOutput.Position;
                var lenFix = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(lenFix, totalPlain);
                ciphertextOutput.Position = 8;
                await ciphertextOutput.WriteAsync(lenFix, ct);
                ciphertextOutput.Position = savedPos;
            }

            var hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            return (totalPlain, hex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
            CryptographicOperations.ZeroMemory(plainBuf);
        }
    }

    public static (long OriginalLength, byte[] Salt, byte[] BaseNonce) ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || !StartsWithMagic(header))
        {
            throw new CryptographicException("Invalid CloudVault encrypted header.");
        }

        var originalLength = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(8, 8));
        var salt = header.Slice(20, SaltSize).ToArray();
        var baseNonce = header.Slice(36, NonceSize).ToArray();
        return (originalLength, salt, baseNonce);
    }

    public static async Task<(long PlaintextBytes, string PlaintextSha256)> DecryptStreamAsync(
        Stream ciphertextInput,
        Stream plaintextOutput,
        byte[] masterKey,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var header = new byte[HeaderSize];
        var read = await ReadExactOrEofAsync(ciphertextInput, header, ct);
        if (read < HeaderSize || !StartsWithMagic(header))
        {
            throw new CryptographicException("Invalid or truncated CloudVault encrypted header.");
        }

        var (originalLength, salt, baseNonce) = ParseHeader(header);
        return await DecryptBodyAsync(ciphertextInput, plaintextOutput, originalLength, salt, baseNonce, masterKey, progress, ct);
    }

    public static async Task<(long PlaintextBytes, string PlaintextSha256)> DecryptBodyAsync(
        Stream ciphertextInput,
        Stream plaintextOutput,
        long expectedOriginalLength,
        byte[] salt,
        byte[] baseNonce,
        byte[] masterKey,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var fileKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, salt, HkdfInfo);
        using var aes = new AesGcm(fileKey, TagSize);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var lenBuf = new byte[4];
        var nonce = new byte[NonceSize];
        var aad = new byte[12];
        Magic.CopyTo(aad, 0);

        byte[] cipherBuf = [];
        byte[] plainBuf = [];
        var tagBuf = new byte[TagSize];

        long totalDecrypted = 0;
        uint chunkIndex = 0;

        try
        {
            while (true)
            {
                var lenRead = await ReadExactOrEofAsync(ciphertextInput, lenBuf, ct);
                if (lenRead == 0)
                {
                    break;
                }
                if (lenRead < 4)
                {
                    throw new CryptographicException("Truncated encrypted chunk length.");
                }

                var chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                if (chunkLen == 0 || chunkLen > 16 * 1024 * 1024)
                {
                    throw new CryptographicException($"Invalid encrypted chunk size: {chunkLen}.");
                }

                if (cipherBuf.Length < chunkLen)
                {
                    cipherBuf = new byte[chunkLen];
                    plainBuf = new byte[chunkLen];
                }

                if (!await ReadExactAsync(ciphertextInput, cipherBuf.AsMemory(0, (int)chunkLen), ct))
                {
                    throw new CryptographicException("Truncated encrypted chunk payload.");
                }

                if (!await ReadExactAsync(ciphertextInput, tagBuf, ct))
                {
                    throw new CryptographicException("Truncated GCM authentication tag.");
                }

                DeriveChunkNonce(baseNonce, chunkIndex, nonce);
                BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(8, 4), chunkIndex);

                aes.Decrypt(nonce, cipherBuf.AsSpan(0, (int)chunkLen), tagBuf, plainBuf.AsSpan(0, (int)chunkLen), aad);

                sha.AppendData(plainBuf, 0, (int)chunkLen);
                await plaintextOutput.WriteAsync(plainBuf.AsMemory(0, (int)chunkLen), ct);
                totalDecrypted += chunkLen;
                chunkIndex++;
                progress?.Report(totalDecrypted);
            }

            if (totalDecrypted != expectedOriginalLength)
            {
                throw new CryptographicException($"Decrypted length mismatch (expected {expectedOriginalLength}, got {totalDecrypted}).");
            }

            var hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            return (totalDecrypted, hex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
            if (plainBuf.Length > 0) CryptographicOperations.ZeroMemory(plainBuf);
        }
    }

    public static async Task<int> ReadExactOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            var r = await stream.ReadAsync(buffer[offset..], ct);
            if (r == 0)
            {
                return offset;
            }
            offset += r;
        }
        return offset;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
        => await ReadExactOrEofAsync(stream, buffer, ct) == buffer.Length;

    private static async Task<int> ReadFullChunkAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            var r = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (r == 0) break;
            offset += r;
        }
        return offset;
    }

    private static void DeriveChunkNonce(ReadOnlySpan<byte> baseNonce, uint chunkIndex, Span<byte> output)
    {
        baseNonce.CopyTo(output);
        var counterBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(counterBytes, chunkIndex);
        output[8] ^= counterBytes[0];
        output[9] ^= counterBytes[1];
        output[10] ^= counterBytes[2];
        output[11] ^= counterBytes[3];
    }
}

/// <summary>
/// Manages a per-installation 256-bit master content encryption key protected via DPAPI.
/// Stored separately from the SQLite database inside LocalAppData.
/// </summary>
public sealed class LocalMasterKeyProvider
{
    private readonly string _keyFilePath;
    private readonly ISecretProtector _protector;
    private readonly Lock _gate = new();
    private byte[]? _cachedKey;

    public LocalMasterKeyProvider(string dataRootPath, ISecretProtector protector)
    {
        Directory.CreateDirectory(dataRootPath);
        _keyFilePath = Path.Combine(dataRootPath, "master.key.bin");
        _protector = protector;
    }

    /// <summary>
    /// Attempts to load an existing DPAPI-protected master key without EVER generating
    /// or overwriting master.key.bin. Returns null if the key file does not exist yet.
    /// </summary>
    public byte[]? TryLoadExistingMasterKey()
    {
        lock (_gate)
        {
            if (_cachedKey is { Length: 32 }) return _cachedKey;
            if (!File.Exists(_keyFilePath)) return null;

            var protectedBytes = File.ReadAllBytes(_keyFilePath);
            var raw = _protector.UnprotectBytes(protectedBytes);
            if (raw is { Length: 32 })
            {
                _cachedKey = raw;
                return _cachedKey;
            }
            throw new CryptographicException("Local master key could not be unprotected. Restore master.key.bin from backup.");
        }
    }

    public byte[] GetOrCreateMasterKey()
    {
        lock (_gate)
        {
            if (_cachedKey is { Length: 32 })
            {
                return _cachedKey;
            }

            if (File.Exists(_keyFilePath))
            {
                var protectedBytes = File.ReadAllBytes(_keyFilePath);
                var raw = _protector.UnprotectBytes(protectedBytes);
                if (raw is { Length: 32 })
                {
                    _cachedKey = raw;
                    return _cachedKey;
                }

                // Do NOT silently overwrite a corrupted key file if encrypted objects may exist — fail loudly.
                throw new CryptographicException("Local master key could not be unprotected. Restore master.key.bin from backup.");
            }

            var generated = RandomNumberGenerator.GetBytes(32);
            var cipher = _protector.ProtectBytes(generated);
            var tmp = _keyFilePath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, _keyFilePath, overwrite: true);
            _cachedKey = generated;
            return _cachedKey;
        }
    }

    public void ReplaceMasterKey(byte[] newMasterKey, string? backupDirectory = null)
    {
        if (newMasterKey.Length != 32)
        {
            throw new CryptographicException("Master key must be exactly 32 bytes (256 bits).");
        }

        lock (_gate)
        {
            if (File.Exists(_keyFilePath) && !string.IsNullOrWhiteSpace(backupDirectory))
            {
                Directory.CreateDirectory(backupDirectory);
                var prevBackup = Path.Combine(backupDirectory, $"master.key.pre_restore_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.bin");
                File.Copy(_keyFilePath, prevBackup, overwrite: true);
            }

            var copy = newMasterKey.ToArray();
            var cipher = _protector.ProtectBytes(copy);
            var tmp = _keyFilePath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, _keyFilePath, overwrite: true);
            _cachedKey = copy;
        }
    }
}
