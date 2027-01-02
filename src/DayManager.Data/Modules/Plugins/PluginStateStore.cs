using System.Text.Json;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Plugins;
using DayManager.Data.Modules.Settings;

namespace DayManager.Data.Modules.Plugins;

/// <summary>持久化某扩展的启停态、已批准权限快照与预检 fact_seen_log。</summary>
public sealed class PluginStateRecord
{
    public bool Enabled { get; set; }
    public string ApprovedVersion { get; set; } = string.Empty;
    public PluginPermissions? ApprovedPermissions { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public int LastNewCount { get; set; }
    public int ConsecutiveErrors { get; set; }
}

/// <summary>
/// 扩展状态与 0-token 预检 fact_seen_log 仓储（复用 policy_settings，无需额外迁移）。
/// </summary>
public sealed class PluginStateStore
{
    private const string StateKeyPrefix = "plugin.state.";
    private const string SeenKeyPrefix = "plugin.seen.";

    private readonly PolicyRepository _policy;

    public PluginStateStore(PolicyRepository policy)
    {
        _policy = policy;
    }

    public async Task<PluginStateRecord> GetStateAsync(string pluginId, CancellationToken ct = default)
    {
        var raw = await _policy.GetRawAsync(StateKeyPrefix + pluginId, ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new PluginStateRecord();
        }

        try
        {
            return JsonSerializer.Deserialize<PluginStateRecord>(raw) ?? new PluginStateRecord();
        }
        catch
        {
            return new PluginStateRecord();
        }
    }

    public async Task SaveStateAsync(string pluginId, PluginStateRecord state, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(state);
        await _policy.SetAsync(StateKeyPrefix + pluginId, json, PolicySource.User, $"更新扩展 {pluginId} 状态", ct);
    }

    public async Task<HashSet<string>> GetSeenFactsAsync(string pluginId, CancellationToken ct = default)
    {
        var raw = await _policy.GetRawAsync(SeenKeyPrefix + pluginId, ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(raw) ?? new List<string>();
            return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task AddSeenFactsAsync(string pluginId, IEnumerable<string> newKeys, CancellationToken ct = default)
    {
        var seen = await GetSeenFactsAsync(pluginId, ct);
        var added = false;
        foreach (var k in newKeys)
        {
            if (!string.IsNullOrWhiteSpace(k) && seen.Add(k.Trim()))
            {
                added = true;
            }
        }

        if (!added) return;

        // 保留最近 500 条防止无限增长
        var trimmed = seen.TakeLast(500).ToList();
        await _policy.SetAsync(SeenKeyPrefix + pluginId, JsonSerializer.Serialize(trimmed), PolicySource.System, "0-token 预检 fact_seen_log", ct);
    }
}
