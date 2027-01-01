using DayManager.Core.Entities;
using DayManager.Core.Modules.Settings;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Settings;

/// <summary>登录/注册结果。</summary>
public sealed record AuthResult(bool Ok, string? Error, UserAccount? User = null, string? Token = null);

/// <summary>
/// 多用户账号仓储（Phase 1 · WP6）：
/// - 账号密码注册、登录、登出与 Token 鉴权；
/// - 本地单机自用时可自动使用默认本地账号免反复登录。
/// </summary>
public sealed class UserAccountRepository
{
    public const string LocalDefaultUsername = "local_default";
    private static readonly TimeSpan DefaultTokenTtl = TimeSpan.FromDays(30);

    private readonly IDbContextFactory<AppDbContext> _factory;

    public UserAccountRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    public async Task<AuthResult> RegisterAsync(
        string username,
        string password,
        string? displayName = null,
        CancellationToken ct = default)
    {
        var cleanUser = (username ?? string.Empty).Trim().ToLowerInvariant();
        if (cleanUser.Length < 3 || cleanUser.Length > 64)
        {
            return new AuthResult(false, "用户名长度需在 3 到 64 个字符之间。");
        }

        if (string.IsNullOrEmpty(password) || password.Length < 6)
        {
            return new AuthResult(false, "密码至少 6 位。");
        }

        await using var db = await _factory.CreateDbContextAsync(ct);
        var exists = await db.UserAccounts.AnyAsync(x => x.Username == cleanUser && x.DeletedAt == null, ct);
        if (exists)
        {
            return new AuthResult(false, "该用户名已被注册。");
        }

        var (hash, salt) = PasswordHasher.HashPassword(password);
        var token = PasswordHasher.GenerateSessionToken();
        var now = DateTimeOffset.UtcNow;

        var account = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = cleanUser,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? cleanUser : displayName.Trim(),
            PasswordHash = hash,
            PasswordSalt = salt,
            SessionTokenHash = PasswordHasher.HashToken(token),
            SessionExpiresAt = now.Add(DefaultTokenTtl),
            CreatedAt = now,
            UpdatedAt = now
        };

        db.UserAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        return new AuthResult(true, null, account, token);
    }

    public async Task<AuthResult> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        var cleanUser = (username ?? string.Empty).Trim().ToLowerInvariant();
        await using var db = await _factory.CreateDbContextAsync(ct);

        var account = await db.UserAccounts
            .FirstOrDefaultAsync(x => x.Username == cleanUser && x.DeletedAt == null, ct);

        if (account is null || !PasswordHasher.VerifyPassword(password, account.PasswordHash, account.PasswordSalt))
        {
            return new AuthResult(false, "用户名或密码错误。");
        }

        var token = PasswordHasher.GenerateSessionToken();
        var now = DateTimeOffset.UtcNow;
        account.SessionTokenHash = PasswordHasher.HashToken(token);
        account.SessionExpiresAt = now.Add(DefaultTokenTtl);
        account.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        return new AuthResult(true, null, account, token);
    }

    public async Task<UserAccount?> ValidateTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var tokenHash = PasswordHasher.HashToken(token.Trim());
        var now = DateTimeOffset.UtcNow;

        await using var db = await _factory.CreateDbContextAsync(ct);
        var account = await db.UserAccounts
            .FirstOrDefaultAsync(x => x.DeletedAt == null && x.SessionTokenHash == tokenHash, ct);

        if (account is null)
        {
            return null;
        }

        if (account.SessionExpiresAt is { } exp && now > exp)
        {
            return null;
        }

        return account;
    }

    public async Task<bool> LogoutAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var tokenHash = PasswordHasher.HashToken(token.Trim());
        await using var db = await _factory.CreateDbContextAsync(ct);

        var account = await db.UserAccounts
            .FirstOrDefaultAsync(x => x.DeletedAt == null && x.SessionTokenHash == tokenHash, ct);
        if (account is null)
        {
            return false;
        }

        account.SessionTokenHash = null;
        account.SessionExpiresAt = null;
        account.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>本地单机自用时获取或创建默认本地账号（免反复登录）。</summary>
    public async Task<UserAccount> GetOrCreateLocalDefaultAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var existing = await db.UserAccounts
            .FirstOrDefaultAsync(x => x.Username == LocalDefaultUsername && x.DeletedAt == null, ct);
        if (existing is not null)
        {
            return existing;
        }

        var (hash, salt) = PasswordHasher.HashPassword(Guid.NewGuid().ToString("N"));
        var now = DateTimeOffset.UtcNow;
        var local = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = LocalDefaultUsername,
            DisplayName = "本地用户",
            PasswordHash = hash,
            PasswordSalt = salt,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.UserAccounts.Add(local);
        await db.SaveChangesAsync(ct);
        return local;
    }
}
