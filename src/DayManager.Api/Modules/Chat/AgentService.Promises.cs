using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Common;
using DayManager.Core.Enums;
using DayManager.Data.Common;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// AgentService 的一部分（WP2：「约定」读/写工具：query_promises / create_promise / update_promise）。
/// 平时对话轮只在稳定前缀带 1 行标题，需要修改或核对细节时走 query_promises 拿完整 3 行规则。
/// </summary>
public sealed partial class AgentService
{
    private static bool IsQueryPromises(AiAction a) =>
        string.Equals(OpOf(a), "query_promises", StringComparison.OrdinalIgnoreCase);

    private static bool IsPromiseWrite(AiAction a)
    {
        var op = OpOf(a);
        return string.Equals(op, "create_promise", StringComparison.OrdinalIgnoreCase)
               || string.Equals(op, "update_promise", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> RunQueryPromisesAsync(IReadOnlyList<AiAction> queries, CancellationToken ct)
    {
        if (_promises is null)
        {
            return "当前未启用约定仓储。";
        }

        var lines = new List<string>();
        foreach (var q in queries)
        {
            var status = (q.Status ?? "active").Trim().ToLowerInvariant();
            var list = status switch
            {
                "silenced" or "已静默" => await _promises.GetSilencedAsync(ct),
                "all" or "全部" => await _promises.GetPendingAsync(ct),
                _ => await _promises.GetActiveAsync(ct)
            };

            if (list.Count == 0)
            {
                lines.Add($"约定（{status}）：当前没有记录。");
                continue;
            }

            lines.Add($"约定（{status}），共 {list.Count} 条：");
            foreach (var p in list.Take(30))
            {
                var parts = new List<string>
                {
                    $"id={p.Id}",
                    p.Content,
                    p.StateLabel,
                    p.Urgency == PromiseUrgency.Strong ? "强提醒" : "弱时效"
                };
                if (!string.IsNullOrWhiteSpace(p.TriggerRule)) parts.Add("触发：" + p.TriggerRule);
                if (!string.IsNullOrWhiteSpace(p.ActionRule)) parts.Add("动作：" + p.ActionRule);
                if (!string.IsNullOrWhiteSpace(p.BoundaryRule)) parts.Add("边界：" + p.BoundaryRule);
                if (!string.IsNullOrWhiteSpace(p.DueText)) parts.Add("时间：" + p.DueText);
                lines.Add("- " + string.Join(" | ", parts));
            }
        }

        return string.Join("\n", lines);
    }

    private async Task<(ActionOutcome Outcome, Guid? Batch)> RunPromiseWriteAsync(
        AiAction a, Guid? batchId, DateOnly today, CancellationToken ct)
    {
        if (_promises is null)
        {
            return (Fail(a, "当前未启用约定功能。"), batchId);
        }

        var op = OpOf(a);
        if (string.Equals(op, "create_promise", StringComparison.OrdinalIgnoreCase))
        {
            var title = (a.Title ?? a.Content ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                return (Fail(a, "约定缺少标题，没有创建。"), batchId);
            }

            var urgency = string.Equals(a.Urgency?.Trim(), "strong", StringComparison.OrdinalIgnoreCase)
                ? PromiseUrgency.Strong
                : PromiseUrgency.Weak;

            DateTimeOffset? dueAt = null;
            if (!string.IsNullOrWhiteSpace(a.Date) && DateOnly.TryParse(a.Date.Trim(), out var d))
            {
                var time = TimeOnly.MinValue;
                if (!string.IsNullOrWhiteSpace(a.Time) && TimeOnly.TryParse(a.Time.Trim(), out var t))
                {
                    time = t;
                }

                var local = d.ToDateTime(time);
                dueAt = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            }
            else if (!string.IsNullOrWhiteSpace(a.Time) && TimeOnly.TryParse(a.Time.Trim(), out var tOnly))
            {
                var local = today.ToDateTime(tOnly);
                dueAt = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
            }

            var created = await _promises.AddStructuredPromiseAsync(
                title,
                a.TriggerRule?.Trim() ?? string.Empty,
                a.ActionRule?.Trim() ?? string.Empty,
                a.BoundaryRule?.Trim() ?? string.Empty,
                urgency,
                dueAt,
                a.IsRecurring == true,
                a.ScheduleExpr?.Trim(),
                ct: ct);

            var afterJson = JsonSerializer.Serialize(new
            {
                created.Id,
                created.Content,
                created.TriggerRule,
                created.ActionRule,
                created.BoundaryRule,
                created.Urgency,
                created.IsSilenced
            }, JsonOpts);

            var batch = await _logs.LogBatchAsync(
                ActionActor.Ai,
                new[] { new ActionLogRepository.ActionEntry(ActionType.Create, created.Id, null, afterJson, "promises") },
                $"建立约定：{title}", ct, batchId);

            return (new ActionOutcome
            {
                Op = "create_promise",
                Ok = true,
                Id = created.Id,
                Title = title,
                Detail = $"已建立约定：{title}"
            }, batch);
        }

        if (string.Equals(op, "update_promise", StringComparison.OrdinalIgnoreCase))
        {
            if (a.Id is null)
            {
                return (Fail(a, "修改约定缺少 id。", "请先调 query_promises 拿真实 id，再调 update_promise。"), batchId);
            }

            var existing = await _promises.GetByIdAsync(a.Id.Value, ct);
            if (existing is null)
            {
                return (Fail(a, "找不到这条约定。"), batchId);
            }

            var beforeJson = JsonSerializer.Serialize(new
            {
                existing.Id,
                existing.TriggerRule,
                existing.ActionRule,
                existing.BoundaryRule,
                existing.IsSilenced
            }, JsonOpts);

            await _promises.UpdateRulesAsync(
                existing.Id,
                actionRule: a.ActionRule?.Trim(),
                triggerRule: a.TriggerRule?.Trim(),
                boundaryRule: a.BoundaryRule?.Trim(),
                isSilenced: a.IsSilenced,
                ct: ct);

            var afterJson = JsonSerializer.Serialize(new
            {
                existing.Id,
                TriggerRule = a.TriggerRule?.Trim() ?? existing.TriggerRule,
                ActionRule = a.ActionRule?.Trim() ?? existing.ActionRule,
                BoundaryRule = a.BoundaryRule?.Trim() ?? existing.BoundaryRule,
                IsSilenced = a.IsSilenced ?? existing.IsSilenced
            }, JsonOpts);

            var batch = await _logs.LogBatchAsync(
                ActionActor.Ai,
                new[] { new ActionLogRepository.ActionEntry(ActionType.Update, existing.Id, beforeJson, afterJson, "promises") },
                $"更新约定：{existing.Content}", ct, batchId);

            return (new ActionOutcome
            {
                Op = "update_promise",
                Ok = true,
                Id = existing.Id,
                Title = existing.Content,
                Detail = a.IsSilenced == true ? $"已将约定「{existing.Content}」切入已静默" : $"已更新约定「{existing.Content}」的规则"
            }, batch);
        }

        return (Fail(a, $"不支持的约定操作：{op}"), batchId);
    }
}
