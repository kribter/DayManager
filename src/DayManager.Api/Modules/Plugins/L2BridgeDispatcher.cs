using System.Text.Json;
using DayManager.Core.Common;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Plugins;
using DayManager.Data.Common;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Plugins;

/// <summary>
/// Phase 4 · P4-1：L2 WebView JSON-RPC 2.0 Bridge 调度器：
/// - 严格按 L2BridgeRules 校验权限（预览态强制只读、未声明权限越权拦截、L4 底线永禁）；
/// - 合法核心写操作全部记录到 ActionLogRepository（来源 plugin:&lt;id&gt;）并支持整批 [撤回]；
/// - 允许调用本扩展自身声明的 L1 工具。
/// </summary>
public sealed class L2BridgeDispatcher
{
    private readonly PluginHostService _host;
    private readonly ItemRepository _items;
    private readonly MemoryRepository _memories;
    private readonly AchievementRepository _achievements;
    private readonly PolicyRepository _policy;
    private readonly ActionLogRepository _logs;

    public L2BridgeDispatcher(
        PluginHostService host,
        ItemRepository items,
        MemoryRepository memories,
        AchievementRepository achievements,
        PolicyRepository policy,
        ActionLogRepository logs)
    {
        _host = host;
        _items = items;
        _memories = memories;
        _achievements = achievements;
        _policy = policy;
        _logs = logs;
    }

    public async Task<L2BridgeResponse> DispatchAsync(
        string pluginId,
        L2BridgeRequest req,
        bool isPreviewMode = false,
        PluginPermissions? previewPermissionsOverride = null,
        CancellationToken ct = default)
    {
        var lp = _host.Find(pluginId);
        var perms = previewPermissionsOverride ?? lp?.Manifest.Permissions;
        var pluginName = lp?.Manifest.Name ?? pluginId;

        if (!isPreviewMode && (lp is null || !lp.Enabled))
        {
            return L2BridgeResponse.Fail(req.Id, -32001, $"扩展「{pluginId}」未启用或不存在。");
        }

        var auth = L2BridgeRules.EvaluatePermission(req.Method, perms, isPreviewMode);
        if (!auth.Allowed)
        {
            return L2BridgeResponse.Fail(req.Id, -32003, auth.Reason ?? "权限不足。");
        }

        try
        {
            switch (req.Method.Trim().ToLowerInvariant())
            {
                case "theme.current":
                {
                    var packId = await _policy.GetRawAsync(PolicyKeys.ActiveThemePack, ct);
                    var mode = await _policy.GetRawAsync(PolicyKeys.AppTheme, ct);
                    return L2BridgeResponse.Ok(req.Id, new
                    {
                        mode = string.IsNullOrWhiteSpace(mode) ? "light" : mode,
                        themePackId = string.IsNullOrWhiteSpace(packId) ? null : packId,
                        primaryColor = string.Equals(packId, "klein-pure", StringComparison.OrdinalIgnoreCase) ? "#1B57E8" : "#365FD2"
                    });
                }

                case "items.list":
                {
                    var hour = await _policy.GetDayStartHourAsync(ct);
                    var day = DayBoundary.Resolve(DateTimeOffset.Now, hour);
                    if (req.Params is { ValueKind: JsonValueKind.Object } p
                        && p.TryGetProperty("date", out var dProp)
                        && DateOnly.TryParse(dProp.GetString(), out var parsedDay))
                    {
                        day = parsedDay;
                    }

                    var list = await _items.GetDayListAsync(day, hour, ct);
                    return L2BridgeResponse.Ok(req.Id, new
                    {
                        date = day.ToString("yyyy-MM-dd"),
                        items = list.Select(i => new
                        {
                            id = i.Id,
                            title = i.Title,
                            status = i.Status.ToString(),
                            startAt = i.StartAt,
                            dueAt = i.DueAt,
                            timePeriod = i.TimePeriod.ToString()
                        })
                    });
                }

                case "items.create":
                {
                    if (req.Params is not { ValueKind: JsonValueKind.Object } p
                        || !p.TryGetProperty("title", out var tProp)
                        || string.IsNullOrWhiteSpace(tProp.GetString()))
                    {
                        return L2BridgeResponse.Fail(req.Id, -32602, "缺少必填参数 title。");
                    }

                    var title = tProp.GetString()!.Trim();
                    var hour = await _policy.GetDayStartHourAsync(ct);
                    var day = DayBoundary.Resolve(DateTimeOffset.Now, hour);
                    if (p.TryGetProperty("date", out var dProp) && DateOnly.TryParse(dProp.GetString(), out var parsedDay))
                    {
                        day = parsedDay;
                    }

                    var created = await _items.AddToDayAsync(title, day, ct: ct);
                    var batchId = Guid.NewGuid();
                    await _logs.LogBatchAsync(
                        ActionActor.Ai,
                        new[]
                        {
                            new ActionLogRepository.ActionEntry(
                                ActionType.Create,
                                created.Id,
                                null,
                                JsonSerializer.Serialize(new { created.Title, source = $"plugin:{pluginId}" }),
                                "items")
                        },
                        $"L2 扩展「{pluginName}」写入日程：{created.Title}",
                        ct,
                        batchId);

                    return L2BridgeResponse.Ok(req.Id, new { id = created.Id, title = created.Title, batchId });
                }

                case "memories.list":
                {
                    var mems = await _memories.GetRecentAsync(30, ct);
                    return L2BridgeResponse.Ok(req.Id, new
                    {
                        items = mems.Select(m => new { id = m.Id, content = m.Content, category = m.Category.ToString(), lifecycle = m.Lifecycle.ToString() })
                    });
                }

                case "footprints.list":
                {
                    var rows = await _achievements.GetRecentAsync(30, ct);
                    return L2BridgeResponse.Ok(req.Id, new
                    {
                        items = rows.Select(r => new { id = r.Id, title = r.Title, achievedAt = r.AchievedAt, source = r.Source.ToString() })
                    });
                }

                case "footprints.add":
                {
                    if (req.Params is not { ValueKind: JsonValueKind.Object } p
                        || !p.TryGetProperty("title", out var tProp)
                        || string.IsNullOrWhiteSpace(tProp.GetString()))
                    {
                        return L2BridgeResponse.Fail(req.Id, -32602, "缺少必填参数 title。");
                    }

                    var batchId = Guid.NewGuid();
                    var created = await _achievements.AddAsync(
                        tProp.GetString()!.Trim(),
                        ct: ct,
                        source: AchievementSource.Ai,
                        batchId: batchId);
                    if (created is null)
                    {
                        return L2BridgeResponse.Fail(req.Id, -32000, "足迹写入失败。");
                    }

                    await _logs.LogBatchAsync(
                        ActionActor.Ai,
                        new[]
                        {
                            new ActionLogRepository.ActionEntry(
                                ActionType.Create,
                                created.Id,
                                null,
                                JsonSerializer.Serialize(new { created.Title, source = $"plugin:{pluginId}" }),
                                "achievements")
                        },
                        $"L2 扩展「{pluginName}」写入足迹：{created.Title}",
                        ct,
                        batchId);

                    return L2BridgeResponse.Ok(req.Id, new { id = created.Id, title = created.Title, batchId });
                }

                case "plugin.invoke_tool":
                {
                    if (req.Params is not { ValueKind: JsonValueKind.Object } p
                        || !p.TryGetProperty("tool", out var toolProp)
                        || string.IsNullOrWhiteSpace(toolProp.GetString()))
                    {
                        return L2BridgeResponse.Fail(req.Id, -32602, "缺少必填参数 tool。");
                    }

                    var toolName = toolProp.GetString()!.Trim();
                    if (lp is null || !lp.Manifest.Tools.Any(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return L2BridgeResponse.Fail(req.Id, -32003, $"只能调用本扩展自身声明的工具：{toolName}");
                    }

                    object toolArgs = p.TryGetProperty("args", out var argsProp)
                        ? argsProp.Clone()
                        : new { };
                    var res = await _host.InvokeToolAsync(pluginId, toolName, toolArgs, dryRun: isPreviewMode, ct: ct);
                    return res.Ok
                        ? L2BridgeResponse.Ok(req.Id, new { ok = true, raw = res.RawStdout })
                        : L2BridgeResponse.Fail(req.Id, -32000, res.Error ?? "工具调用失败");
                }

                default:
                    return L2BridgeResponse.Fail(req.Id, -32601, $"未知方法：{req.Method}");
            }
        }
        catch (Exception ex)
        {
            return L2BridgeResponse.Fail(req.Id, -32000, ex.Message);
        }
    }
}
