using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DayManager.Core.Common;

namespace DayManager.Data.Modules.Plugins;

/// <summary>
/// 扩展独立凭据隔离存储（Phase 2 · P2-1）：
/// - 按 UserContext.CurrentUserId 物理隔离目录；
/// - 使用 AES-256-GCM 加密落盘，仅在启动扩展子进程时以环境变量注入；
/// - 严禁进入聊天记录、LLM Prompt 或普通日志。
/// </summary>
public sealed class PluginCredentialStore
{
    private readonly string _rootDir;
    private readonly byte[] _key;

    public PluginCredentialStore(string? rootDir = null)
    {
        var baseDir = rootDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayManager",
            "plugin-creds");
        _rootDir = baseDir;

        var machineSeed = $"{Environment.MachineName}:{Environment.UserName}:DayManager-PluginCreds-v1";
        _key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(machineSeed),
            Encoding.UTF8.GetBytes("DayManager.PluginVault.Salt.2027"),
            iterations: 60_000,
            hashAlgorithm: HashAlgorithmName.SHA256,
            outputLength: 32);
    }

    private string ResolvePath(string pluginId, Guid? userId = null)
    {
        var uid = (userId ?? UserContext.CurrentUserId)?.ToString("N") ?? "local_default";
        var safePlugin = Sanitize(pluginId);
        var dir = Path.Combine(_rootDir, uid);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{safePlugin}.enc");
    }

    public async Task SaveAsync(string pluginId, IDictionary<string, string> credentials, Guid? userId = null, CancellationToken ct = default)
    {
        var path = ResolvePath(pluginId, userId);
        var plain = JsonSerializer.SerializeToUtf8Bytes(credentials);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(_key, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        var blob = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, blob, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, blob, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, blob, nonce.Length + tag.Length, cipher.Length);
        await File.WriteAllBytesAsync(path, blob, ct);
    }

    public async Task<Dictionary<string, string>> LoadAsync(string pluginId, Guid? userId = null, CancellationToken ct = default)
    {
        var path = ResolvePath(pluginId, userId);
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var blob = await File.ReadAllBytesAsync(path, ct);
            if (blob.Length < 28)
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            var nonce = blob[..12];
            var tag = blob[12..28];
            var cipher = blob[28..];
            var plain = new byte[cipher.Length];

            using (var aes = new AesGcm(_key, 16))
            {
                aes.Decrypt(nonce, cipher, tag, plain);
            }

            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
            return parsed is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public Task DeleteAsync(string pluginId, Guid? userId = null)
    {
        var path = ResolvePath(pluginId, userId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public bool HasCredentials(string pluginId, Guid? userId = null) =>
        File.Exists(ResolvePath(pluginId, userId));

    private static string Sanitize(string id) =>
        string.Concat((id ?? "unknown").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
}
