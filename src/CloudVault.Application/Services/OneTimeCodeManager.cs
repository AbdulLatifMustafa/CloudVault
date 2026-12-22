namespace CloudVault.Application.Services;

using System.Security.Cryptography;
using System.Text;

public enum OneTimeCodeVerifyStatus
{
    Valid,
    Invalid,
    Expired,
    TooManyAttempts,
    NoActiveChallenge
}

/// <summary>
/// Manages short-lived 6-digit one-time sign-in codes strictly in memory.
/// Only a SHA-256 digest of the active code is retained; verification uses constant-time comparison.
/// </summary>
public sealed class OneTimeCodeManager
{
    public const int DefaultTtlMinutes = 3;
    public const int MaxAttempts = 5;

    private readonly Func<DateTimeOffset> _clock;
    private readonly Lock _gate = new();
    private byte[]? _codeDigest;
    private DateTimeOffset _expiresAt;
    private int _failedAttempts;

    public OneTimeCodeManager(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool HasActiveChallenge
    {
        get
        {
            lock (_gate)
            {
                return _codeDigest is not null && _clock() <= _expiresAt && _failedAttempts < MaxAttempts;
            }
        }
    }

    public TimeSpan RemainingTime
    {
        get
        {
            lock (_gate)
            {
                if (_codeDigest is null) return TimeSpan.Zero;
                var rem = _expiresAt - _clock();
                return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            }
        }
    }

    public int RemainingAttempts
    {
        get
        {
            lock (_gate)
            {
                return _codeDigest is null ? 0 : Math.Max(0, MaxAttempts - _failedAttempts);
            }
        }
    }

    public string IssueCode(int ttlMinutes = DefaultTtlMinutes)
    {
        var value = RandomNumberGenerator.GetInt32(0, 1_000_000);
        var code = value.ToString("D6");
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(code));

        lock (_gate)
        {
            _codeDigest = digest;
            _expiresAt = _clock().AddMinutes(Math.Max(1, ttlMinutes));
            _failedAttempts = 0;
        }

        return code;
    }

    public OneTimeCodeVerifyStatus VerifyCode(string? candidate)
    {
        var normalized = new string((candidate ?? "").Where(char.IsDigit).ToArray());

        lock (_gate)
        {
            if (_codeDigest is null)
            {
                return OneTimeCodeVerifyStatus.NoActiveChallenge;
            }

            if (_clock() > _expiresAt)
            {
                ClearLocked();
                return OneTimeCodeVerifyStatus.Expired;
            }

            if (_failedAttempts >= MaxAttempts)
            {
                ClearLocked();
                return OneTimeCodeVerifyStatus.TooManyAttempts;
            }

            if (normalized.Length != 6)
            {
                _failedAttempts++;
                if (_failedAttempts >= MaxAttempts)
                {
                    ClearLocked();
                    return OneTimeCodeVerifyStatus.TooManyAttempts;
                }
                return OneTimeCodeVerifyStatus.Invalid;
            }

            var candidateDigest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            var ok = CryptographicOperations.FixedTimeEquals(candidateDigest, _codeDigest);
            CryptographicOperations.ZeroMemory(candidateDigest);

            if (ok)
            {
                ClearLocked();
                return OneTimeCodeVerifyStatus.Valid;
            }

            _failedAttempts++;
            if (_failedAttempts >= MaxAttempts)
            {
                ClearLocked();
                return OneTimeCodeVerifyStatus.TooManyAttempts;
            }

            return OneTimeCodeVerifyStatus.Invalid;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ClearLocked();
        }
    }

    private void ClearLocked()
    {
        if (_codeDigest is not null)
        {
            CryptographicOperations.ZeroMemory(_codeDigest);
            _codeDigest = null;
        }
        _expiresAt = DateTimeOffset.MinValue;
        _failedAttempts = 0;
    }
}
