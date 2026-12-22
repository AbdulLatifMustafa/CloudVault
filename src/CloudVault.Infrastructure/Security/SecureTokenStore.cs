namespace CloudVault.Infrastructure.Security;

using System.Text;
using CloudVault.Domain.Contracts;

/// <summary>
/// Persists the local session token using ISecretProtector (Windows DPAPI CurrentUser scope).
/// </summary>
public sealed class SecureTokenStore : ITokenStore
{
    private readonly string _tokenFilePath;
    private readonly ISecretProtector _protector;
    private string? _inMemoryToken;

    public SecureTokenStore(ISecretProtector? protector = null, string? storageDirectory = null)
    {
        _protector = protector ?? new DpapiSecretProtector();
        var dir = storageDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault");
        Directory.CreateDirectory(dir);
        _tokenFilePath = Path.Combine(dir, "local_session.bin");
    }

    public string? LoadToken()
    {
        if (_inMemoryToken is not null)
        {
            return _inMemoryToken;
        }

        if (!File.Exists(_tokenFilePath))
        {
            return null;
        }

        try
        {
            var protectedBytes = File.ReadAllBytes(_tokenFilePath);
            var rawBytes = _protector.UnprotectBytes(protectedBytes);
            if (rawBytes is null)
            {
                ClearToken();
                return null;
            }

            _inMemoryToken = Encoding.UTF8.GetString(rawBytes);
            return _inMemoryToken;
        }
        catch
        {
            ClearToken();
            return null;
        }
    }

    public void SaveToken(string token)
    {
        _inMemoryToken = token;
        var rawBytes = Encoding.UTF8.GetBytes(token);
        var protectedBytes = _protector.ProtectBytes(rawBytes);
        var tmp = _tokenFilePath + ".tmp";
        File.WriteAllBytes(tmp, protectedBytes);
        File.Move(tmp, _tokenFilePath, overwrite: true);
    }

    public void ClearToken()
    {
        _inMemoryToken = null;
        if (File.Exists(_tokenFilePath))
        {
            File.Delete(_tokenFilePath);
        }
    }
}
