using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Plugins;
using DayManager.Data.Common;
using DayManager.Data.Modules.Plugins;

namespace DayManager.Api.Modules.Plugins;

/// <summary>宿主中已发现的一个扩展实例视图。</summary>
public sealed class LoadedPlugin
{
    public required PluginManifest Manifest { get; init; }
    public required string DirectoryPath { get; init; }
    public bool Enabled { get; set; }
    public bool NeedsReapproval { get; set; }
    public string? StatusNote { get; set; }
    public string PermissionsSummary => PluginValidator.BuildPermissionsSummary(Manifest);
}

/// <summary>单次 L1 扩展工具调用结果。</summary>
public sealed record PluginInvokeResult(
    bool Ok,
    string RawStdout,
    JsonElement? Payload,
    bool AuthExpired = false,
    string? Error = null);

/// <summary>/api/plugins/validate 校验与试跑响应。</summary>
public sealed record PluginValidateDryRunResponse(
    bool Valid,
    string PermissionsSummary,
    string DryRunOutput,
    List<string> Errors);

/// <summary>
/// Phase 2 · P2-1 L1 开放扩展热加载宿主：
/// - 扫描 plugins/&lt;id&gt;/ 目录并支持无需重启热加载；
/// - 同时支持 MCP (stdio JSON-RPC 2.0) 与 Python / Node / CLI (stdin/stdout JSON)；
/// - 启停瞬间同步 ToolRegistry，版本升级新增权限自动停用并要求重新审查；
/// - 独立凭据仅通过子进程环境变量注入，绝不进 Prompt / 日志；
/// - 写操作记录 ActionLogRepository（标明来源 plugin:&lt;id&gt;）支持整批撤回。
/// </summary>
public sealed partial class PluginHostService
{
    private readonly string _pluginsRoot;
    private readonly ToolRegistry _registry;
    private readonly PluginStateStore _stateStore;
    private readonly PluginCredentialStore _credStore;
    private readonly ActionLogRepository _logs;
    private readonly ILogger<PluginHostService> _logger;

    private readonly object _gate = new();
    private readonly Dictionary<string, LoadedPlugin> _loaded = new(StringComparer.OrdinalIgnoreCase);

    public PluginHostService(
        ToolRegistry registry,
        PluginStateStore stateStore,
        PluginCredentialStore credStore,
        ActionLogRepository logs,
        ILogger<PluginHostService> logger,
        string? pluginsRoot = null)
    {
        _registry = registry;
        _stateStore = stateStore;
        _credStore = credStore;
        _logs = logs;
        _logger = logger;
        _pluginsRoot = pluginsRoot ?? DayManager.Core.Common.AppPaths.ResolveRoot("plugins");
    }

    public string PluginsRoot => _pluginsRoot;

    public IReadOnlyList<LoadedPlugin> GetAll()
    {
        lock (_gate)
        {
            return _loaded.Values.OrderBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public LoadedPlugin? Find(string pluginId)
    {
        lock (_gate)
        {
            return _loaded.TryGetValue(pluginId, out var p) ? p : null;
        }
    }

    public LoadedPlugin? FindByToolName(string toolName)
    {
        lock (_gate)
        {
            return _loaded.Values.FirstOrDefault(p =>
                p.Manifest.Tools.Any(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>热扫描 plugins/ 目录并同步到 ToolRegistry（无需重启）。</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_pluginsRoot))
        {
            lock (_gate)
            {
                foreach (var oldId in _loaded.Keys)
                {
                    _registry.UnregisterPlugin(oldId);
                }

                _loaded.Clear();
            }

            return;
        }

        var discovered = new Dictionary<string, LoadedPlugin>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.GetDirectories(_pluginsRoot))
        {
            var manifestPath = Path.Combine(dir, "plugin.json");
            if (!File.Exists(manifestPath)) continue;

            var json = await File.ReadAllTextAsync(manifestPath, ct);
            var validation = PluginValidator.ValidateJson(json);
            if (!validation.Valid || validation.Manifest is null)
            {
                _logger.LogWarning("跳过无效扩展目录 {Dir}：{Errors}", dir, string.Join("；", validation.Errors));
                continue;
            }

            var manifest = validation.Manifest;
            var state = await _stateStore.GetStateAsync(manifest.Id, ct);
            var escalated = state.Enabled && PluginValidator.HasPermissionEscalation(state.ApprovedPermissions, manifest.Permissions);
            if (escalated)
            {
                // 权限升级自动停用，要求用户重新审查确认
                state.Enabled = false;
                await _stateStore.SaveStateAsync(manifest.Id, state, ct);
            }

            var lp = new LoadedPlugin
            {
                Manifest = manifest,
                DirectoryPath = dir,
                Enabled = state.Enabled && !escalated,
                NeedsReapproval = escalated,
                StatusNote = escalated ? "版本更新新增了权限，已自动停用，请重新审查后启用。" : null
            };
            discovered[manifest.Id] = lp;
        }

        lock (_gate)
        {
            // 先从 ToolRegistry 摘除所有旧插件工具
            foreach (var oldId in _loaded.Keys)
            {
                _registry.UnregisterPlugin(oldId);
            }

            _loaded.Clear();
            foreach (var (id, lp) in discovered)
            {
                _loaded[id] = lp;
                if (string.Equals(lp.Manifest.Tier, "L1", StringComparison.OrdinalIgnoreCase))
                {
                    var specs = lp.Manifest.Tools.Select(t =>
                    {
                        var access = PluginValidator.ParseToolAccess(t.Access);
                        var group = access switch
                        {
                            ToolAccess.Read => "read",
                            ToolAccess.HighImpact => "high",
                            _ => "daily"
                        };
                        return new ToolSpec
                        {
                            Name = t.Name,
                            Access = access,
                            Group = group,
                            Schema = $"- {t.Name}（扩展 {lp.Manifest.Name}）：{t.Description}"
                                + (string.IsNullOrWhiteSpace(t.ParametersSchema) ? string.Empty : $" 参数：{t.ParametersSchema}")
                        };
                    }).ToList();

                    try
                    {
                        _registry.RegisterPlugin(id, specs);
                        _registry.SetPluginEnabled(id, lp.Enabled);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "扩展 {PluginId} 工具注册冲突或失败，已自动停用隔离", id);
                        lp.Enabled = false;
                        lp.StatusNote = $"工具注册失败（可能与已有工具重名）：{ex.Message}";
                    }
                }
            }
        }
    }

    /// <summary>启用 / 停用扩展，瞬间同步到 ToolRegistry。</summary>
    public async Task<bool> SetEnabledAsync(string pluginId, bool enabled, bool approvePermissions = false, CancellationToken ct = default)
    {
        var lp = Find(pluginId);
        if (lp is null) return false;

        var state = await _stateStore.GetStateAsync(pluginId, ct);
        if (enabled && (approvePermissions || state.ApprovedPermissions is null))
        {
            state.ApprovedPermissions = lp.Manifest.Permissions;
            state.ApprovedVersion = lp.Manifest.Version;
        }

        state.Enabled = enabled;
        await _stateStore.SaveStateAsync(pluginId, state, ct);

        lock (_gate)
        {
            lp.Enabled = enabled;
            if (enabled)
            {
                lp.NeedsReapproval = false;
                lp.StatusNote = null;
            }

            _registry.SetPluginEnabled(pluginId, enabled);
        }

        return true;
    }

    /// <summary>安装本地扩展目录：校验通过后复制到 plugins/&lt;id&gt;/、热加载并启用。</summary>
    public async Task<(bool Ok, string Message, LoadedPlugin? Plugin)> InstallLocalDirectoryAsync(string directoryPath, CancellationToken ct = default)
    {
        var check = await ValidateDirectoryAsync(directoryPath, ct);
        if (!check.Valid)
        {
            return (false, $"校验未通过：{string.Join("；", check.Errors)}", null);
        }

        var manifestPath = Path.Combine(directoryPath, "plugin.json");
        var manifest = PluginValidator.ValidateJson(await File.ReadAllTextAsync(manifestPath, ct)).Manifest!;
        var targetDir = Path.Combine(_pluginsRoot, manifest.Id);
        var srcFull = Path.GetFullPath(directoryPath);
        var dstFull = Path.GetFullPath(targetDir);
        if (!string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(dstFull))
            {
                Directory.Delete(dstFull, recursive: true);
            }

            DayManager.Core.Common.AppPaths.CopyDirectory(srcFull, dstFull);
        }

        await ReloadAsync(ct);
        await SetEnabledAsync(manifest.Id, true, approvePermissions: true, ct);
        return (true, $"已安装并启用扩展「{manifest.Name}」。", Find(manifest.Id));
    }

    /// <summary>卸载扩展：从 ToolRegistry 瞬间摘除并清理凭据。</summary>
    public async Task<bool> UninstallAsync(string pluginId, bool deleteFiles = false, CancellationToken ct = default)
    {
        var lp = Find(pluginId);
        if (lp is null) return false;

        lock (_gate)
        {
            _registry.UnregisterPlugin(pluginId);
            _loaded.Remove(pluginId);
        }

        await _credStore.DeleteAsync(pluginId);
        var state = await _stateStore.GetStateAsync(pluginId, ct);
        state.Enabled = false;
        await _stateStore.SaveStateAsync(pluginId, state, ct);

        if (deleteFiles && Directory.Exists(lp.DirectoryPath))
        {
            Directory.Delete(lp.DirectoryPath, recursive: true);
        }

        return true;
    }

    public Task SaveCredentialsAsync(string pluginId, IDictionary<string, string> credentials, CancellationToken ct = default) =>
        _credStore.SaveAsync(pluginId, credentials, ct: ct);

    /// <summary>调用指定 L1 扩展工具（支持 mcp_stdio 与 python/node/cli，带超时与独立凭据环境变量注入）。</summary>
    public async Task<PluginInvokeResult> InvokeToolAsync(
        string pluginId,
        string toolName,
        object? args = null,
        bool dryRun = false,
        IDictionary<string, string>? extraEnv = null,
        CancellationToken ct = default)
    {
        var lp = Find(pluginId);
        if (lp is null)
        {
            return new PluginInvokeResult(false, string.Empty, null, Error: $"未找到扩展「{pluginId}」。");
        }

        if (!dryRun && !lp.Enabled)
        {
            return new PluginInvokeResult(false, string.Empty, null, Error: $"扩展「{lp.Manifest.Name}」当前已停用。");
        }

        var result = await RunProcessAsync(lp.Manifest, lp.DirectoryPath, toolName, args, dryRun, extraEnv, ct);

        // 若该工具属于写操作且调用成功，写入 ActionLogRepository 标明来源 plugin:<id>
        var toolDecl = lp.Manifest.Tools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase));
        if (!dryRun && result.Ok && toolDecl is not null && PluginValidator.ParseToolAccess(toolDecl.Access) != ToolAccess.Read)
        {
            await _logs.LogBatchAsync(
                ActionActor.Ai,
                new[]
                {
                    new ActionLogRepository.ActionEntry(
                        ActionType.Update,
                        Guid.Empty,
                        null,
                        JsonSerializer.Serialize(new { pluginId, toolName }),
                        $"plugin:{pluginId}")
                },
                $"扩展「{lp.Manifest.Name}」执行 {toolName}",
                ct);
        }

        return result;
    }

    /// <summary>P2-5：校验扩展目录并执行隔离超时只读试跑（供 /api/plugins/validate 与外部 Agent 共用）。</summary>
    public async Task<PluginValidateDryRunResponse> ValidateDirectoryAsync(string directoryPath, CancellationToken ct = default)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            errors.Add($"目录不存在：{directoryPath}");
            return new PluginValidateDryRunResponse(false, string.Empty, string.Empty, errors);
        }

        var manifestPath = Path.Combine(directoryPath, "plugin.json");
        if (!File.Exists(manifestPath))
        {
            // Phase 4 · P4-3 兼容 L3 theme.json 主题包草稿校验
            var themePath = Path.Combine(directoryPath, "theme.json");
            if (File.Exists(themePath))
            {
                var themeJson = await File.ReadAllTextAsync(themePath, ct);
                var themeCheck = ThemePackValidator.ValidateJson(themeJson);
                return new PluginValidateDryRunResponse(
                    themeCheck.Valid,
                    themeCheck.Valid && themeCheck.Pack is not null
                        ? $"L3 外观主题包 · {themeCheck.Pack.Name}（仅修改配色变量，无代码执行权限）"
                        : string.Empty,
                    themeCheck.Valid ? "theme.json L4 对比度与不透明度校验通过" : string.Empty,
                    themeCheck.Errors);
            }

            errors.Add("目录中缺少 plugin.json（或 L3 主题包 theme.json）。");
            return new PluginValidateDryRunResponse(false, string.Empty, string.Empty, errors);
        }

        var json = await File.ReadAllTextAsync(manifestPath, ct);
        var check = PluginValidator.ValidateJson(json);
        if (!check.Valid || check.Manifest is null)
        {
            return new PluginValidateDryRunResponse(false, check.PermissionsSummary, string.Empty, check.Errors);
        }

        var dryRunOut = string.Empty;
        if (string.Equals(check.Manifest.Tier, "L1", StringComparison.OrdinalIgnoreCase))
        {
            var firstRead = check.Manifest.Tools.FirstOrDefault(t => PluginValidator.ParseToolAccess(t.Access) == ToolAccess.Read)
                ?? check.Manifest.Tools[0];
            var run = await RunProcessAsync(check.Manifest, directoryPath, firstRead.Name, new { }, dryRun: true, extraEnv: null, ct);
            dryRunOut = run.RawStdout;
            if (!run.Ok)
            {
                errors.Add($"隔离试跑失败：{run.Error}");
                return new PluginValidateDryRunResponse(false, check.PermissionsSummary, dryRunOut, errors);
            }
        }

        return new PluginValidateDryRunResponse(true, check.PermissionsSummary, dryRunOut, errors);
    }
}
