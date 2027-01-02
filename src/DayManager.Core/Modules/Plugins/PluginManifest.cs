using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DayManager.Core.Modules.Chat;

namespace DayManager.Core.Modules.Plugins;

/// <summary>扩展的人话权限声明（plugin.json）。</summary>
public sealed class PluginPermissions
{
    [JsonPropertyName("network_domains")]
    public List<string> NetworkDomains { get; set; } = new();

    [JsonPropertyName("core_data_read")]
    public List<string> CoreDataRead { get; set; } = new();

    [JsonPropertyName("core_data_write")]
    public List<string> CoreDataWrite { get; set; } = new();

    [JsonPropertyName("requires_credentials")]
    public List<string> RequiresCredentials { get; set; } = new();
}

/// <summary>扩展声明的单个工具。</summary>
public sealed class PluginToolDecl
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("access")]
    public string Access { get; set; } = "read"; // read / daily_write / high_impact

    [JsonPropertyName("parameters_schema")]
    public string? ParametersSchema { get; set; }
}

/// <summary>两段式 0-token 预检钩子声明。</summary>
public sealed class PluginPrecheckDecl
{
    [JsonPropertyName("tool_name")]
    public string ToolName { get; set; } = string.Empty;

    [JsonPropertyName("interval_minutes")]
    public int IntervalMinutes { get; set; } = 60;

    [JsonPropertyName("fact_key_field")]
    public string FactKeyField { get; set; } = "id";
}

/// <summary>PLUGIN_SPEC v1 标准 plugin.json 清单。</summary>
public sealed class PluginManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("tier")]
    public string Tier { get; set; } = "L1"; // L1 / L2 / L3

    [JsonPropertyName("runtime")]
    public string Runtime { get; set; } = "python"; // mcp_stdio / python / node / cli

    [JsonPropertyName("run_location")]
    public string RunLocation { get; set; } = "local"; // local / cloud

    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = new();

    [JsonPropertyName("timeout_seconds")]
    public int TimeoutSeconds { get; set; } = 30;

    [JsonPropertyName("permissions")]
    public PluginPermissions? Permissions { get; set; }

    [JsonPropertyName("tools")]
    public List<PluginToolDecl> Tools { get; set; } = new();

    [JsonPropertyName("precheck")]
    public PluginPrecheckDecl? Precheck { get; set; }

    /// <summary>Phase 4 · P4-1：L2 WebView 独立模块 UI 声明。</summary>
    [JsonPropertyName("ui")]
    public PluginUiDecl? Ui { get; set; }
}

/// <summary>扩展校验结果（供 /api/plugins/validate 与安装审查共用）。</summary>
public sealed record PluginValidationResult(
    bool Valid,
    PluginManifest? Manifest,
    string PermissionsSummary,
    List<string> Errors);

/// <summary>
/// PLUGIN_SPEC 纯规则校验器（Phase 2 · P2-1 / P2-5）：
/// 校验 Schema、L4 安全禁区、权限升级对比与人话权限摘要生成。
/// </summary>
public static class PluginValidator
{
    public const string LocalTrustNotice = "本地扩展与你同权限运行，请只安装你信任或审查过的扩展。";

    public static readonly Regex IdRegex = new(@"^[a-z0-9][a-z0-9\-_]{1,48}$", RegexOptions.Compiled);
    private static readonly Regex SafeDomainRegex = new(@"^(https?://)?[a-zA-Z0-9\-\.]+(:[0-9]{1,5})?$", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidTiers = new(StringComparer.OrdinalIgnoreCase) { "L1", "L2", "L3" };
    private static readonly HashSet<string> ValidRuntimes = new(StringComparer.OrdinalIgnoreCase) { "mcp_stdio", "python", "node", "cli" };
    private static readonly HashSet<string> ValidLocations = new(StringComparer.OrdinalIgnoreCase) { "local", "cloud" };

    public static PluginValidationResult ValidateJson(string json)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            errors.Add("plugin.json 内容为空。");
            return new PluginValidationResult(false, null, string.Empty, errors);
        }

        PluginManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (JsonException ex)
        {
            errors.Add($"plugin.json 解析失败：{ex.Message}");
            return new PluginValidationResult(false, null, string.Empty, errors);
        }

        if (manifest is null)
        {
            errors.Add("plugin.json 解析结果为空。");
            return new PluginValidationResult(false, null, string.Empty, errors);
        }

        return ValidateManifest(manifest);
    }

    public static PluginValidationResult ValidateManifest(PluginManifest m)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(m.Id) || !IdRegex.IsMatch(m.Id))
        {
            errors.Add("id 不合法：需为 2–49 位小写字母/数字/连字符/下划线。");
        }

        if (string.IsNullOrWhiteSpace(m.Name))
        {
            errors.Add("缺少扩展名称 name。");
        }

        if (!ValidTiers.Contains(m.Tier ?? string.Empty))
        {
            errors.Add($"不支持的 tier：{m.Tier}（仅允许 L1/L2/L3）。");
        }

        if (!ValidLocations.Contains(m.RunLocation ?? string.Empty))
        {
            errors.Add($"不支持的 run_location：{m.RunLocation}（仅允许 local/cloud）。");
        }

        if (m.Permissions is null)
        {
            errors.Add("缺少必填的 permissions 权限声明块。");
        }

        if (string.Equals(m.Tier, "L1", StringComparison.OrdinalIgnoreCase))
        {
            if (!ValidRuntimes.Contains(m.Runtime ?? string.Empty))
            {
                errors.Add($"不支持的 runtime：{m.Runtime}（仅允许 mcp_stdio/python/node/cli）。");
            }

            if (string.IsNullOrWhiteSpace(m.Command))
            {
                errors.Add("L1 扩展必须声明启动命令 command。");
            }

            if (m.Tools.Count == 0)
            {
                errors.Add("L1 扩展至少需声明 1 个工具。");
            }

            if (m.Precheck is not null && !m.Tools.Any(t => string.Equals(t.Name, m.Precheck.ToolName, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"预检钩子引用的工具「{m.Precheck.ToolName}」未在 tools 中声明。");
            }
        }

        // 所有 tier（含 L1/L2）声明的工具均需接受 L4 安全底线检查
        foreach (var tool in m.Tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Name))
            {
                errors.Add("工具清单中存在空名称工具。");
                continue;
            }

            if (ToolRegistry.IsSafetyFloorBlocked(tool.Name))
            {
                errors.Add($"工具「{tool.Name}」触及 L4 安全底线，禁止注册。");
            }
        }

        if (string.Equals(m.Tier, "L2", StringComparison.OrdinalIgnoreCase))
        {
            if (m.Ui is null || string.IsNullOrWhiteSpace(m.Ui.Entry) || string.IsNullOrWhiteSpace(m.Ui.NavTitle))
            {
                errors.Add("L2 扩展必须声明 ui.entry 与 ui.nav_title。");
            }
            else if (m.Ui.Entry.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(m.Ui.Entry))
            {
                errors.Add("L2 扩展 ui.entry 必须为扩展目录内的安全相对路径。");
            }
        }

        if (m.Permissions is not null)
        {
            foreach (var d in m.Permissions.NetworkDomains)
            {
                if (string.IsNullOrWhiteSpace(d) || !SafeDomainRegex.IsMatch(d.Trim()))
                {
                    errors.Add($"联网域名声明不合法：「{d}」（禁止空格、分号、引号或非法字符）。");
                }
            }

            foreach (var w in m.Permissions.CoreDataWrite)
            {
                if (ToolRegistry.IsSafetyFloorBlocked(null, w))
                {
                    errors.Add($"权限声明尝试写入受保护的 L4 核心键「{w}」，已拦截。");
                }
            }
        }

        var summary = BuildPermissionsSummary(m);
        return new PluginValidationResult(errors.Count == 0, m, summary, errors);
    }

    /// <summary>检测版本升级是否新增了权限（新增联网域名或核心数据写权限 → 必须自动停用并重新审查）。</summary>
    public static bool HasPermissionEscalation(PluginPermissions? approved, PluginPermissions? incoming)
    {
        if (incoming is null) return false;
        if (approved is null)
        {
            return incoming.NetworkDomains.Count > 0
                || incoming.CoreDataWrite.Count > 0
                || incoming.RequiresCredentials.Count > 0;
        }

        var oldDomains = new HashSet<string>(approved.NetworkDomains, StringComparer.OrdinalIgnoreCase);
        if (incoming.NetworkDomains.Any(d => !oldDomains.Contains(d)))
        {
            return true;
        }

        var oldReads = new HashSet<string>(approved.CoreDataRead, StringComparer.OrdinalIgnoreCase);
        if (incoming.CoreDataRead.Any(r => !oldReads.Contains(r)))
        {
            return true;
        }

        var oldWrites = new HashSet<string>(approved.CoreDataWrite, StringComparer.OrdinalIgnoreCase);
        if (incoming.CoreDataWrite.Any(w => !oldWrites.Contains(w)))
        {
            return true;
        }

        var oldCreds = new HashSet<string>(approved.RequiresCredentials, StringComparer.OrdinalIgnoreCase);
        if (incoming.RequiresCredentials.Any(c => !oldCreds.Contains(c)))
        {
            return true;
        }

        return false;
    }

    public static string BuildPermissionsSummary(PluginManifest m)
    {
        var p = m.Permissions ?? new PluginPermissions();
        var loc = string.Equals(m.RunLocation, "cloud", StringComparison.OrdinalIgnoreCase) ? "云端运行" : "本机运行";
        var net = p.NetworkDomains.Count == 0 ? "无联网" : $"联网域名：{string.Join("、", p.NetworkDomains)}";
        var read = p.CoreDataRead.Count == 0 ? "无核心读" : $"读取：{string.Join("、", p.CoreDataRead)}";
        var write = p.CoreDataWrite.Count == 0 ? "只读（不写核心数据）" : $"写入：{string.Join("、", p.CoreDataWrite)}";
        var cred = p.RequiresCredentials.Count == 0 ? "无需独立凭据" : $"需独立凭据：{string.Join("、", p.RequiresCredentials)}";
        return $"{loc} · {net} · {read} · {write} · {cred}";
    }

    public static ToolAccess ParseToolAccess(string? access) =>
        (access ?? "read").Trim().ToLowerInvariant() switch
        {
            "daily_write" or "write" => ToolAccess.DailyWrite,
            "high_impact" or "high" => ToolAccess.HighImpact,
            _ => ToolAccess.Read
        };
}
