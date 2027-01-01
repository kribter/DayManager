namespace DayManager.Core.Entities;

/// <summary>
/// 多用户账号实体（Phase 1 · WP6）：
/// 本地单机自用时可自动使用默认本地账号免反复登录；接入云端时走标准账号密码登录与 Token 鉴权。
/// </summary>
public class UserAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>登录用户名（全库唯一，大小写不敏感归一化存储）。</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>展示昵称。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>PBKDF2-SHA256 密码哈希（Base64）。</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>16 字节随机盐（Base64）。</summary>
    public string PasswordSalt { get; set; } = string.Empty;

    /// <summary>当前有效会话 Token 的 SHA-256 十六进制哈希（登出时置空，不存明文 Token）。</summary>
    public string? SessionTokenHash { get; set; }

    /// <summary>当前会话过期时间（UTC）。</summary>
    public DateTimeOffset? SessionExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? DeletedAt { get; set; }
}
