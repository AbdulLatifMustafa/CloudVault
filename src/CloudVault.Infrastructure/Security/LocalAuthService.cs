namespace CloudVault.Infrastructure.Security;

using System.Security.Cryptography;
using System.Text;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Completely offline local authentication service backed by SQLite + PBKDF2-SHA256 (600k iterations)
/// + DPAPI-protected session tokens + optional App Lock + one-time Recovery Key.
/// </summary>
public sealed class LocalAuthService : ILocalAuthService
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly IPasswordHasher _hasher;
    private readonly ITokenStore _tokenStore;
    private readonly ILogger<LocalAuthService>? _logger;

    public UserProfile? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public bool IsLocked { get; private set; }

    public LocalAuthService(
        ICloudVaultDbContextFactory dbFactory,
        IPasswordHasher hasher,
        ITokenStore tokenStore,
        ILogger<LocalAuthService>? logger = null)
    {
        _dbFactory = dbFactory;
        _hasher = hasher;
        _tokenStore = tokenStore;
        _logger = logger;
    }

    public async Task<bool> HasAnyUserAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        return await db.LocalUsers.AsNoTracking().AnyAsync(ct);
    }

    public async Task<Result<UserProfile>> RestoreSessionAsync(CancellationToken ct = default)
    {
        var rawToken = _tokenStore.LoadToken();
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            CurrentUser = null;
            IsLocked = false;
            return Result<UserProfile>.Failure(ErrorKind.Unauthorized, "No active local session.");
        }

        var tokenHash = HashSessionToken(rawToken);
        await using var db = _dbFactory.CreateDbContext();
        var session = await db.LocalSessions
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.TokenHash == tokenHash && s.RevokedAt == null, ct);

        if (session is null || session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _tokenStore.ClearToken();
            CurrentUser = null;
            IsLocked = false;
            return Result<UserProfile>.Failure(ErrorKind.Unauthorized, "Local session expired. Please sign in.");
        }

        var usedBytes = await ComputeUserLogicalBytesAsync(db, session.UserId, ct);
        var profile = MapUser(session.User, usedBytes);
        CurrentUser = profile;
        IsLocked = session.User.AppLockEnabled;
        return Result<UserProfile>.Success(profile);
    }

    public async Task<Result<UserProfile>> RegisterAsync(string name, string email, string password, CancellationToken ct = default)
    {
        var cleanName = name?.Trim() ?? "";
        var cleanEmail = email?.Trim() ?? "";
        if (cleanName.Length < 2)
        {
            return Result<UserProfile>.Failure(ErrorKind.Validation, "Display name must be at least 2 characters.");
        }

        if (cleanEmail.Length < 4 || !cleanEmail.Contains('@'))
        {
            return Result<UserProfile>.Failure(ErrorKind.Validation, "Please enter a valid local account email.");
        }

        var pwdCheck = ValidatePasswordStrength(password);
        if (!pwdCheck.IsSuccess)
        {
            return Result<UserProfile>.Failure(ErrorKind.Validation, pwdCheck.Error!.Message);
        }

        var normalizedEmail = cleanEmail.ToLowerInvariant();

        await using var db = _dbFactory.CreateDbContext();
        var exists = await db.LocalUsers.AnyAsync(u => u.EmailNormalized == normalizedEmail, ct);
        if (exists)
        {
            return Result<UserProfile>.Failure(ErrorKind.Conflict, "A local account with this email already exists.");
        }

        var isFirstUser = !await db.LocalUsers.AnyAsync(ct);
        var now = DateTimeOffset.UtcNow;

        var user = new LocalUserEntity
        {
            Id = Guid.NewGuid(),
            Name = cleanName,
            Email = cleanEmail,
            EmailNormalized = normalizedEmail,
            PasswordHash = _hasher.HashPassword(password),
            Role = isFirstUser ? "owner" : "user",
            StorageQuotaBytes = 0, // Unlimited by default (bounded only by real storage free space)
            AppLockEnabled = false,
            AutoLockMinutes = 15,
            CreatedAt = now,
            LastLoginAt = now
        };

        var rawToken = CreateRawToken();
        var session = new LocalSessionEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = HashSessionToken(rawToken),
            DeviceName = Environment.MachineName,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime)
        };

        db.LocalUsers.Add(user);
        db.LocalSessions.Add(session);
        db.Folders.Add(new FolderEntryEntity
        {
            Id = Guid.NewGuid(),
            OwnerId = user.Id,
            Path = "/",
            Name = "Home",
            ParentPath = "/",
            CreatedAt = now
        });
        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Category = "auth",
            Action = "register",
            Summary = $"Created local account ({cleanEmail}).",
            TargetId = user.Id.ToString(),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        _tokenStore.SaveToken(rawToken);
        var profile = MapUser(user, 0);
        CurrentUser = profile;
        IsLocked = false;
        _logger?.LogInformation("Registered local account {UserId}.", user.Id);
        return Result<UserProfile>.Success(profile);
    }

    public async Task<Result<UserProfile>> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var normalized = (email ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || string.IsNullOrEmpty(password))
        {
            return Result<UserProfile>.Failure(ErrorKind.Validation, "Email and password are required.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(u => u.EmailNormalized == normalized, ct);
        if (user is null || !_hasher.VerifyPassword(password, user.PasswordHash))
        {
            return Result<UserProfile>.Failure(ErrorKind.Unauthorized, "Invalid email or password.");
        }

        var now = DateTimeOffset.UtcNow;
        user.LastLoginAt = now;

        var rawToken = CreateRawToken();
        db.LocalSessions.Add(new LocalSessionEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = HashSessionToken(rawToken),
            DeviceName = Environment.MachineName,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime)
        });
        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Category = "auth",
            Action = "login",
            Summary = $"Signed in locally ({user.Email}).",
            TargetId = user.Id.ToString(),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        _tokenStore.SaveToken(rawToken);
        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        var profile = MapUser(user, usedBytes);
        CurrentUser = profile;
        IsLocked = false;
        _logger?.LogInformation("Local sign-in succeeded for {UserId}.", user.Id);
        return Result<UserProfile>.Success(profile);
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try
        {
            var rawToken = _tokenStore.LoadToken();
            if (!string.IsNullOrWhiteSpace(rawToken))
            {
                var hash = HashSessionToken(rawToken);
                await using var db = _dbFactory.CreateDbContext();
                var session = await db.LocalSessions.FirstOrDefaultAsync(s => s.TokenHash == hash, ct);
                if (session is not null)
                {
                    session.RevokedAt = DateTimeOffset.UtcNow;
                    db.AuditEvents.Add(new AuditEventEntity
                    {
                        Id = Guid.NewGuid(),
                        UserId = session.UserId,
                        Category = "auth",
                        Action = "logout",
                        Summary = "Signed out of local session.",
                        TargetId = session.UserId.ToString(),
                        CreatedAt = DateTimeOffset.UtcNow
                    });
                    await db.SaveChangesAsync(ct);
                }
            }
        }
        finally
        {
            _tokenStore.ClearToken();
            CurrentUser = null;
            IsLocked = false;
        }
    }

    public void LockSession()
    {
        if (CurrentUser is not null)
        {
            IsLocked = true;
        }
    }

    public async Task<Result> UnlockAsync(string password, CancellationToken ct = default)
    {
        if (CurrentUser is null)
        {
            return Result.Failure(ErrorKind.Unauthorized, "No active session to unlock.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == CurrentUser.Id, ct);
        if (user is null || !_hasher.VerifyPassword(password, user.PasswordHash))
        {
            return Result.Failure(ErrorKind.Unauthorized, "Incorrect password.");
        }

        IsLocked = false;
        return Result.Success();
    }

    public async Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (CurrentUser is null)
        {
            return Result.Failure(ErrorKind.Unauthorized, "Not signed in.");
        }

        var check = ValidatePasswordStrength(newPassword);
        if (!check.IsSuccess) return check;

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(u => u.Id == CurrentUser.Id, ct);
        if (user is null)
        {
            return Result.Failure(ErrorKind.NotFound, "Account not found.");
        }

        if (!_hasher.VerifyPassword(currentPassword, user.PasswordHash))
        {
            return Result.Failure(ErrorKind.Unauthorized, "Current password is incorrect.");
        }

        user.PasswordHash = _hasher.HashPassword(newPassword);

        // Revoke other sessions on password change while keeping the current active token valid.
        var activeHash = _tokenStore.LoadToken() is { } tok ? HashSessionToken(tok) : null;
        var otherSessions = await db.LocalSessions
            .Where(s => s.UserId == user.Id && s.RevokedAt == null && s.TokenHash != activeHash)
            .ToListAsync(ct);
        foreach (var s in otherSessions) s.RevokedAt = DateTimeOffset.UtcNow;

        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Category = "security",
            Action = "password_changed",
            Summary = "Account password changed locally.",
            TargetId = user.Id.ToString(),
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result<string>> RegenerateRecoveryKeyAsync(string currentPassword, CancellationToken ct = default)
    {
        if (CurrentUser is null)
        {
            return Result<string>.Failure(ErrorKind.Unauthorized, "Not signed in.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(u => u.Id == CurrentUser.Id, ct);
        if (user is null)
        {
            return Result<string>.Failure(ErrorKind.NotFound, "Account not found.");
        }

        var isBotLinkedAccount = user.EmailNormalized.StartsWith("tg_", StringComparison.OrdinalIgnoreCase)
            && user.EmailNormalized.EndsWith("@vault.local", StringComparison.OrdinalIgnoreCase);

        if (!isBotLinkedAccount && !_hasher.VerifyPassword(currentPassword, user.PasswordHash))
        {
            return Result<string>.Failure(ErrorKind.Unauthorized, "Current password is incorrect.");
        }

        if (IsLocked)
        {
            return Result<string>.Failure(ErrorKind.Unauthorized, "Unlock the vault first.");
        }

        var rawKey = Pbkdf2PasswordHasher.GenerateRecoveryKey();
        user.RecoveryKeyHash = _hasher.HashPassword(Pbkdf2PasswordHasher.NormalizeRecoveryKey(rawKey));

        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Category = "security",
            Action = "recovery_key_regenerated",
            Summary = "Generated a new offline recovery key.",
            TargetId = user.Id.ToString(),
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);

        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        CurrentUser = MapUser(user, usedBytes);
        return Result<string>.Success(rawKey);
    }

    public async Task<Result> ResetPasswordWithRecoveryKeyAsync(string email, string recoveryKey, string newPassword, CancellationToken ct = default)
    {
        var check = ValidatePasswordStrength(newPassword);
        if (!check.IsSuccess) return check;

        var normalizedEmail = (email ?? "").Trim().ToLowerInvariant();
        var normalizedKey = Pbkdf2PasswordHasher.NormalizeRecoveryKey(recoveryKey ?? "");
        if (string.IsNullOrWhiteSpace(normalizedEmail) || normalizedKey.Length < 12)
        {
            return Result.Failure(ErrorKind.Validation, "Valid email and recovery key are required.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(u => u.EmailNormalized == normalizedEmail, ct);
        if (user is null || string.IsNullOrWhiteSpace(user.RecoveryKeyHash))
        {
            return Result.Failure(ErrorKind.Unauthorized, "Recovery key is invalid or not configured for this account.");
        }

        if (!_hasher.VerifyPassword(normalizedKey, user.RecoveryKeyHash))
        {
            return Result.Failure(ErrorKind.Unauthorized, "Recovery key is invalid.");
        }

        user.PasswordHash = _hasher.HashPassword(newPassword);
        user.RecoveryKeyHash = null; // One-time use! Force generating a fresh key after sign-in.

        var sessions = await db.LocalSessions.Where(s => s.UserId == user.Id && s.RevokedAt == null).ToListAsync(ct);
        foreach (var s in sessions) s.RevokedAt = DateTimeOffset.UtcNow;

        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Category = "security",
            Action = "password_reset_recovery_key",
            Summary = "Password reset using one-time recovery key.",
            TargetId = user.Id.ToString(),
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        _tokenStore.ClearToken();
        CurrentUser = null;
        IsLocked = false;
        return Result.Success();
    }

    public async Task<Result<UserProfile>> UpdateProfileAsync(string name, bool appLockEnabled, int autoLockMinutes, CancellationToken ct = default)
    {
        if (CurrentUser is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.Unauthorized, "Not signed in.");
        }

        var cleanName = name?.Trim() ?? "";
        if (cleanName.Length < 2)
        {
            return Result<UserProfile>.Failure(ErrorKind.Validation, "Display name must be at least 2 characters.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(u => u.Id == CurrentUser.Id, ct);
        if (user is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.NotFound, "Account not found.");
        }

        user.Name = cleanName;
        user.AppLockEnabled = appLockEnabled;
        user.AutoLockMinutes = Math.Clamp(autoLockMinutes, 1, 240);
        await db.SaveChangesAsync(ct);

        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        var profile = MapUser(user, usedBytes);
        CurrentUser = profile;
        return Result<UserProfile>.Success(profile);
    }

    public async Task<Result<UserProfile>> RefreshCurrentUserAsync(CancellationToken ct = default)
    {
        if (CurrentUser is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.Unauthorized, "Not signed in.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == CurrentUser.Id, ct);
        if (user is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.NotFound, "Account not found.");
        }

        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        var profile = MapUser(user, usedBytes);
        CurrentUser = profile;
        return Result<UserProfile>.Success(profile);
    }

    public async Task<Result<(UserProfile User, string RecoveryKey)>> RegisterOrLinkRemoteAccountAsync(
        string displayName,
        string remoteDestinationRef,
        CancellationToken ct = default)
    {
        var safeRef = new string((remoteDestinationRef ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
        if (string.IsNullOrWhiteSpace(safeRef))
        {
            return Result<(UserProfile, string)>.Failure(ErrorKind.Validation, "A linked chat/channel identifier is required.");
        }

        var cleanName = string.IsNullOrWhiteSpace(displayName) ? "Vault Owner" : displayName.Trim();
        var now = DateTimeOffset.UtcNow;
        var rawRecoveryKey = Pbkdf2PasswordHasher.GenerateRecoveryKey();
        var recoveryHash = _hasher.HashPassword(Pbkdf2PasswordHasher.NormalizeRecoveryKey(rawRecoveryKey));

        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(ct);

        if (user is null)
        {
            var internalEmail = $"tg_{safeRef.Replace('-', 'n')}@vault.local".ToLowerInvariant();
            var randomSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            user = new LocalUserEntity
            {
                Id = Guid.NewGuid(),
                Name = cleanName,
                Email = internalEmail,
                EmailNormalized = internalEmail,
                PasswordHash = _hasher.HashPassword(randomSecret),
                RecoveryKeyHash = recoveryHash,
                Role = "owner",
                StorageQuotaBytes = 0, // Unlimited
                AppLockEnabled = false,
                AutoLockMinutes = 15,
                CreatedAt = now,
                LastLoginAt = now
            };
            db.LocalUsers.Add(user);
            db.Folders.Add(new FolderEntryEntity
            {
                Id = Guid.NewGuid(),
                OwnerId = user.Id,
                Path = "/",
                Name = "Home",
                ParentPath = "/",
                CreatedAt = now
            });
            db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Category = "auth",
                Action = "bot_account_created",
                Summary = "Created local vault account linked to user bot destination.",
                TargetId = user.Id.ToString(),
                CreatedAt = now
            });
        }
        else
        {
            if (string.IsNullOrWhiteSpace(user.Name) || user.Name.Equals("Admin", StringComparison.OrdinalIgnoreCase))
            {
                user.Name = cleanName;
            }
            user.RecoveryKeyHash = recoveryHash;
            user.LastLoginAt = now;
            db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Category = "auth",
                Action = "bot_account_linked",
                Summary = "Linked existing local vault account to user bot destination and rotated recovery key.",
                TargetId = user.Id.ToString(),
                CreatedAt = now
            });
        }

        var rawToken = CreateRawToken();
        db.LocalSessions.Add(new LocalSessionEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = HashSessionToken(rawToken),
            DeviceName = Environment.MachineName,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime)
        });

        await db.SaveChangesAsync(ct);

        _tokenStore.SaveToken(rawToken);
        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        var profile = MapUser(user, usedBytes);
        CurrentUser = profile;
        IsLocked = false;
        _logger?.LogInformation("Linked bot-authenticated account {UserId}.", user.Id);
        return Result<(UserProfile, string)>.Success((profile, rawRecoveryKey));
    }

    public async Task<Result<UserProfile>> CompleteVerifiedRemoteLoginAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.FirstOrDefaultAsync(ct);
        if (user is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.NotFound, "No local vault account exists yet. Complete bot setup first.");
        }

        var now = DateTimeOffset.UtcNow;
        user.LastLoginAt = now;

        var rawToken = CreateRawToken();
        db.LocalSessions.Add(new LocalSessionEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = HashSessionToken(rawToken),
            DeviceName = Environment.MachineName,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime)
        });
        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Category = "auth",
            Action = "login_bot_otp",
            Summary = "Signed in using one-time code delivered via linked bot.",
            TargetId = user.Id.ToString(),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        _tokenStore.SaveToken(rawToken);
        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        var profile = MapUser(user, usedBytes);
        CurrentUser = profile;
        IsLocked = false;
        return Result<UserProfile>.Success(profile);
    }

    public async Task<Result<UserProfile>> LoginWithRecoveryKeyAsync(string recoveryKey, CancellationToken ct = default)
    {
        var normalizedKey = Pbkdf2PasswordHasher.NormalizeRecoveryKey(recoveryKey ?? "");
        if (normalizedKey.Length < 12)
        {
            return Result<UserProfile>.Failure(ErrorKind.Validation, "Enter your complete recovery key.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var users = await db.LocalUsers.Where(u => u.RecoveryKeyHash != null).ToListAsync(ct);
        var matched = users.FirstOrDefault(u => _hasher.VerifyPassword(normalizedKey, u.RecoveryKeyHash!));
        if (matched is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.Unauthorized, "Recovery key is invalid or not configured.");
        }

        var now = DateTimeOffset.UtcNow;
        matched.LastLoginAt = now;

        var rawToken = CreateRawToken();
        db.LocalSessions.Add(new LocalSessionEntity
        {
            Id = Guid.NewGuid(),
            UserId = matched.Id,
            TokenHash = HashSessionToken(rawToken),
            DeviceName = Environment.MachineName,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime)
        });
        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = matched.Id,
            Category = "auth",
            Action = "login_recovery_key",
            Summary = "Signed in offline using saved recovery key.",
            TargetId = matched.Id.ToString(),
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        _tokenStore.SaveToken(rawToken);
        var usedBytes = await ComputeUserLogicalBytesAsync(db, matched.Id, ct);
        var profile = MapUser(matched, usedBytes);
        CurrentUser = profile;
        IsLocked = false;
        return Result<UserProfile>.Success(profile);
    }

    public async Task<Result<UserProfile>> GetPrimaryLocalUserAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(ct);
        if (user is null)
        {
            return Result<UserProfile>.Failure(ErrorKind.NotFound, "No local user found.");
        }

        var usedBytes = await ComputeUserLogicalBytesAsync(db, user.Id, ct);
        return Result<UserProfile>.Success(MapUser(user, usedBytes));
    }

    private static Result ValidatePasswordStrength(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8)
        {
            return Result.Failure(ErrorKind.Validation, "Password must be at least 8 characters long.");
        }
        return Result.Success();
    }

    private static string CreateRawToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string HashSessionToken(string rawToken)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();

    private static async Task<long> ComputeUserLogicalBytesAsync(CloudVaultDbContext db, Guid userId, CancellationToken ct)
        => await db.Files.AsNoTracking()
            .Where(f => f.OwnerId == userId && f.Status == "active")
            .SumAsync(f => (long?)f.SizeBytes, ct) ?? 0L;

    private static UserProfile MapUser(LocalUserEntity u, long usedLogicalBytes) => new(
        u.Id,
        u.Name,
        u.Email,
        u.Role,
        u.StorageQuotaBytes,
        usedLogicalBytes,
        u.AppLockEnabled,
        u.AutoLockMinutes,
        !string.IsNullOrWhiteSpace(u.RecoveryKeyHash),
        u.CreatedAt,
        u.LastLoginAt);
}
