namespace CloudVault.Infrastructure.Security;

using System.Security.Cryptography;
using System.Text;
using CloudVault.Domain.Contracts;

/// <summary>
/// Protects local secrets (tokens, master encryption key, provider credentials) using
/// Windows DPAPI (CurrentUser scope). Falls back safely only on non-Windows hosts
/// (e.g., Linux CI test runners).
/// </summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("CloudVault.LocalFirst.DPAPI.v1");

    public bool IsPlatformProtected => OperatingSystem.IsWindows();

    public string ProtectString(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        var raw = Encoding.UTF8.GetBytes(plainText);
        try
        {
            var protectedBytes = ProtectBytes(raw);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    public string? UnprotectString(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return null;
        }

        try
        {
            var cipher = Convert.FromBase64String(protectedBase64.Trim());
            var plain = UnprotectBytes(cipher);
            if (plain is null)
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch
        {
            return null;
        }
    }

    public byte[] ProtectBytes(byte[] plainBytes)
    {
        ArgumentNullException.ThrowIfNull(plainBytes);
        return OperatingSystem.IsWindows()
            ? ProtectedData.Protect(plainBytes, AppEntropy, DataProtectionScope.CurrentUser)
            : (byte[])plainBytes.Clone();
    }

    public byte[]? UnprotectBytes(byte[] protectedBytes)
    {
        if (protectedBytes is null || protectedBytes.Length == 0)
        {
            return null;
        }

        try
        {
            return OperatingSystem.IsWindows()
                ? ProtectedData.Unprotect(protectedBytes, AppEntropy, DataProtectionScope.CurrentUser)
                : (byte[])protectedBytes.Clone();
        }
        catch
        {
            return null;
        }
    }
}
