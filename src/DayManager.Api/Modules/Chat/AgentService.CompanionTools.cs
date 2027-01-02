using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Common;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Common;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// AgentService 的 Phase 1.5 · W3 UI/Agent 能力对等工具实现：
/// - 读：query_footprints、query_time_summary（仅汇总时长与分类，严禁暴露窗口标题）
/// - 写：control_timer、set_dnd、add_footprint（只增不改删）、resolve_memory_confirm（全进 ActionLog）
/// </summary>
public sealed partial class AgentService
{
    private static bool IsQueryFootprints(AiAction a) =>
        string.Equals(OpOf(a), "query_footprints", StringComparison.OrdinalIgnoreCase);

    private static bool IsQueryTimeSummary(AiAction a) =>
        string.Equals(OpOf(a), "query_time_summary", StringComparison.OrdinalIgnoreCase);

    private static bool IsCompanionWrite(AiAction a) =>
        OpOf(a) is "control_timer" or "set_dnd" or "add_footprint" or "resolve_memory_confirm";

    private async Task<string> RunQueryFootprintsAsync(List<AiAction> queries, CancellationToken ct)
    {
        if (_footprints is null)
        {
            return "【足迹】当前未接入足迹库。";
        }

        var limit = Math.Clamp(queries[0].Limit ?? 20, 1, 50);
        var rows = await _footprints.GetRecentAsync(limit, ct);
        if (rows.Count == 0)
        {
            return "【足迹】目前还没有记录。";
        }

        var lines = rows.Select(r =>
            $"- [{r.AchievedAt.LocalDateTime:yyyy-MM-dd}] {r.Title}"
            + (r.Source == AchievementSource.Ai ? "（AI）" : string.Empty)
            + (string.IsNullOrWhiteSpace(r.Topic) ? string.Empty : $" · {r.Topic}"));
        return "【足迹】\n" + string.Join("\n", lines);
    }

    private async Task<string> RunQueryTimeSummaryAsync(List<AiAction> queries, DateOnly today, int dayStartHour, CancellationToken ct)
    {
        if (_timeUsage is null)
        {
            return "【时间账】当前未接入时间统计库。";
        }

        var range = (queries[0].TimeRange ?? "today").Trim().ToLowerInvariant();
        DateTimeOffset from;
        DateTimeOffset to = DateTimeOffset.Now;
        string label;
        if (range == "week")
        {
            var offset = ((int)today.DayOfWeek + 6) % 7; // 周一 = 0
            var monday = today.AddDays(-offset);
            from = new DateTimeOffset(monday.Year, monday.Month, monday.Day, dayStartHour, 0, 0, to.Offset);
            label = "本周";
        }
        else
        {
            from = new DateTimeOffset(today.Year, today.Month, today.Day, dayStartHour, 0, 0, to.Offset);
            label = "今日";
        }

        var stat = await _timeUsage.GetRangeAsync(from, to, ct);
        // 严格只输出汇总时长与分类，绝不暴露任何窗口标题
        return $"【{label}时间账汇总（无窗口标题）】有效总时长 {stat.AccountedSeconds / 60} 分钟，"
            + $"其中任务计时 {stat.WorkSeconds / 60} 分钟，屏幕记录 {stat.TotalSeconds / 60} 分钟，娱乐 {stat.EntertainmentSeconds / 60} 分钟。";
    }

    private async Task<(ActionOutcome Outcome, Guid? BatchId)> RunCompanionWriteAsync(
        AiAction action,
        Guid? batchId,
        CancellationToken ct)
    {
        var op = OpOf(action);
        try
        {
            return op switch
            {
                "control_timer" => await RunControlTimerAsync(action, batchId, ct),
                "set_dnd" => await RunSetDndAsync(action, batchId, ct),
                "add_footprint" => await RunAddFootprintAsync(action, batchId, ct),
                "resolve_memory_confirm" => await RunResolveMemoryConfirmAsync(action, batchId, ct),
                _ => (Fail(action, $"不认识的操作：{op}"), batchId)
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "W3 工具执行异常：{Op}", op);
            return (Fail(action, $"执行 {op} 失败：{ex.Message}"), batchId);
        }
    }

    private async Task<(ActionOutcome, Guid?)> RunControlTimerAsync(AiAction action, Guid? batchId, CancellationToken ct)
    {
        if (action.Id is not { } itemId)
        {
            return (Fail(action, "缺少任务 id，请先查询任务。"), batchId);
        }

        var mode = (action.TimerAction ?? string.Empty).Trim().ToLowerInvariant();
        var before = await _items.GetByIdAsync(itemId, ct);
        if (before is null)
        {
            return (Fail(action, "找不到这条任务。"), batchId);
        }

        DayManager.Core.Entities.Item? updated = mode switch
        {
            "start" or "focus_10m" => await _items.EnsureCountingAsync(itemId, ct),
            "pause" => before.RunningSince is not null ? await _items.ToggleStartPauseAsync(itemId, ct) : before,
            "complete" => await _items.SetStatusAsync(itemId, ItemStatus.Done, null, ct),
            _ => null
        };

        if (updated is null)
        {
            return (Fail(action, $"无法执行计时动作「{mode}」。"), batchId);
        }

        var bid = batchId ?? Guid.NewGuid();
        await _logs.LogBatchAsync(
            ActionActor.Ai,
            new[]
            {
                new ActionLogRepository.ActionEntry(
                    ActionType.Update,
                    itemId,
                    JsonSerializer.Serialize(new { before.Status, before.RunningSince }),
                    JsonSerializer.Serialize(new { updated.Status, updated.RunningSince }),
                    "items")
            },
            $"计时控制：{mode}「{updated.Title}」",
            ct,
            bid);

        return (new ActionOutcome
        {
            Op = "control_timer",
            Ok = true,
            Id = itemId,
            Title = updated.Title,
            Detail = mode switch
            {
                "focus_10m" => $"已开始 10 分钟专注：{updated.Title}",
                "start" => $"已开始计时：{updated.Title}",
                "pause" => $"已暂停计时：{updated.Title}",
                "complete" => $"已完成：{updated.Title}",
                _ => $"已更新计时：{updated.Title}"
            }
        }, bid);
    }

    private async Task<(ActionOutcome, Guid?)> RunSetDndAsync(AiAction action, Guid? batchId, CancellationToken ct)
    {
        var preset = (action.DndPreset ?? "1h").Trim().ToLowerInvariant();
        var now = DateTimeOffset.Now;
        DateTimeOffset? until = preset switch
        {
            "1h" => now.AddHours(1),
            "today" => new DateTimeOffset(now.Year, now.Month, now.Day, 23, 59, 59, now.Offset),
            "tomorrow" => new DateTimeOffset(now.Date.AddDays(1).AddHours(8), now.Offset),
            "off" => null,
            _ => now.AddHours(1)
        };

        var before = await _policy.GetRawAsync(PolicyKeys.DndUntil, ct);
        await _policy.SetAsync(PolicyKeys.DndUntil, until?.ToString("O") ?? string.Empty, PolicySource.User, "AI 切换勿扰", ct);

        var bid = batchId ?? Guid.NewGuid();
        await _logs.LogBatchAsync(
            ActionActor.Ai,
            new[]
            {
                new ActionLogRepository.ActionEntry(
                    ActionType.Update,
                    Guid.Empty,
                    before,
                    until?.ToString("O") ?? string.Empty,
                    "policy")
            },
            $"设置勿扰：{preset}",
            ct,
            bid);

        var detail = until is null ? "已关闭勿扰模式" : $"已开启勿扰至 {until.Value.LocalDateTime:MM-dd HH:mm}";
        return (new ActionOutcome { Op = "set_dnd", Ok = true, Detail = detail }, bid);
    }

    private async Task<(ActionOutcome, Guid?)> RunAddFootprintAsync(AiAction action, Guid? batchId, CancellationToken ct)
    {
        if (_footprints is null)
        {
            return (Fail(action, "当前未接入足迹库。"), batchId);
        }

        var title = (action.Title ?? action.Content ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            return (Fail(action, "足迹标题不能为空。"), batchId);
        }

        var category = Enum.TryParse<AchievementCategory>(action.Category, true, out var parsedCat)
            ? parsedCat
            : AchievementCategory.DoneThing;

        var bid = batchId ?? Guid.NewGuid();
        var created = await _footprints.AddAsync(
            title,
            topic: action.Topic,
            note: action.Notes,
            ct: ct,
            source: AchievementSource.Ai,
            category: category,
            batchId: bid);

        if (created is null)
        {
            return (Fail(action, "未能记入足迹。"), batchId);
        }

        await _logs.LogBatchAsync(
            ActionActor.Ai,
            new[]
            {
                new ActionLogRepository.ActionEntry(
                    ActionType.Create,
                    created.Id,
                    null,
                    JsonSerializer.Serialize(new { created.Title, created.Source, created.Category }),
                    "achievements")
            },
            $"记入足迹：{created.Title}",
            ct,
            bid);

        return (new ActionOutcome
        {
            Op = "add_footprint",
            Ok = true,
            Id = created.Id,
            Title = created.Title,
            Detail = $"已记入足迹：{created.Title}"
        }, bid);
    }

    private async Task<(ActionOutcome, Guid?)> RunResolveMemoryConfirmAsync(AiAction action, Guid? batchId, CancellationToken ct)
    {
        if (action.Id is not { } memId)
        {
            return (Fail(action, "缺少待确认记忆的 id。"), batchId);
        }

        var decision = (action.ConfirmDecision ?? "confirm").Trim().ToLowerInvariant();
        var existing = await _memories.GetByIdAsync(memId, ct: ct);
        if (existing is null)
        {
            return (Fail(action, "找不到这条记忆。"), batchId);
        }

        bool ok;
        string detail;
        if (decision == "delete")
        {
            ok = await _memories.DeleteAsync(memId, ct);
            detail = $"已删掉记忆：{existing.Content}";
        }
        else
        {
            ok = await _memories.ConfirmValidAsync(memId, ct: ct);
            detail = $"已确认继续有效：{existing.Content}";
        }

        if (!ok)
        {
            return (Fail(action, "处理待确认记忆失败。"), batchId);
        }

        var bid = batchId ?? Guid.NewGuid();
        await _logs.LogBatchAsync(
            ActionActor.Ai,
            new[]
            {
                new ActionLogRepository.ActionEntry(
                    decision == "delete" ? ActionType.SoftDelete : ActionType.Update,
                    memId,
                    JsonSerializer.Serialize(new { existing.Content, existing.Lifecycle }),
                    JsonSerializer.Serialize(new { decision }),
                    "memories")
            },
            detail,
            ct,
            bid);

        return (new ActionOutcome { Op = "resolve_memory_confirm", Ok = true, Id = memId, Title = existing.Content, Detail = detail }, bid);
    }
}
