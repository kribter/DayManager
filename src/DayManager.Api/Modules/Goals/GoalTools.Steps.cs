using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Api.Modules.Goals;

public sealed partial class GoalTools
{
    // ---------- set_goal_milestones ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        SetGoalMilestonesAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要改哪个目标的路标，没改成。",
                "没给要改哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (action.Milestones is null)
        {
            return (Fail(op, "没给路标列表，没改成。",
                "没给 milestones。要传一份完整、有序的路标列表（空数组 = 清空路标）。"), null, null);
        }

        if (action.Milestones.Count > MaxMilestones)
        {
            return (Fail(op, $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个），没改成。",
                $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个，milestones）。"), null, null);
        }

        var oldById = before.Milestones
            .GroupBy(m => m.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<Guid>();
        var next = new List<GoalMilestone>();

        for (var i = 0; i < action.Milestones.Count; i++)
        {
            var m = action.Milestones[i];
            var title = m?.Title?.Trim() ?? string.Empty;
            if (title.Length == 0)
            {
                return (Fail(op, $"第 {i + 1} 个路标没写名字，没改成。",
                    $"第 {i + 1} 个路标没给 title。"), null, null);
            }

            if (title.Length > MaxMilestoneTitleLength)
            {
                return (Fail(op, $"第 {i + 1} 个路标标题太长了（{title.Length} 字），最多 {MaxMilestoneTitleLength} 字，没改成。",
                    $"第 {i + 1} 个路标标题太长了（{title.Length} 字），最多 {MaxMilestoneTitleLength} 字（milestones[{i}].title）。"), null, null);
            }

            Guid milestoneId;
            if (m?.Id is { } givenId && givenId != Guid.Empty)
            {
                // 带了 id 就必须是**这个目标现有的**路标：模型编一个 id 过来，按「新增」处理会悄悄多一站，
                // 按「保留」处理又找不到原来那站的状态——两种都是猜。明确报错让它先 query_goals 拿真 id。
                if (!oldById.ContainsKey(givenId))
                {
                    return (Fail(op,
                        "路标没对上，没改成；可以让我先查一下当前目标再改。",
                        $"第 {i + 1} 个路标的 id（{givenId}）不属于这个目标。新增路标不要带 id；保留原路标要带 query_goals 里的原 id。"), null, null);
                }

                if (!seen.Add(givenId))
                {
                    return (Fail(op,
                        "路标有重复，没改成；可以让我先查一下当前目标再改。",
                        $"路标 id 重复了（{givenId}）。每个已有路标只能出现一次；请先 query_goals 核对原 id。"), null, null);
                }

                milestoneId = givenId;
            }
            else
            {
                do
                {
                    milestoneId = Guid.NewGuid();
                } while (oldById.ContainsKey(milestoneId) || seen.Contains(milestoneId));

                seen.Add(milestoneId);
            }

            GoalMilestone? old = oldById.TryGetValue(milestoneId, out var found) ? found : null;

            // done 没给 = 沿用原来的状态（新增默认未点亮）；给了就按给的来（false = 取消点亮）。
            var done = m?.Done ?? old?.Done ?? false;
            var doneAt = done ? (old?.DoneAt ?? DateTimeOffset.Now) : (DateTimeOffset?)null;

            next.Add(new GoalMilestone
            {
                Id = milestoneId,
                Title = title,
                Done = done,
                DoneAt = doneAt
            });
        }

        var after = await _goals.SetMilestonesAsync(id, next, ct);
        if (after is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                $"找不到这个目标（{id}），可能刚被删了（SetMilestonesAsync）。"), null, null);
        }

        // 被移出地图且原已完成的路标：仓储会记进已走过；这里在结果里说明一声，别让用户以为记录丢了。
        var removedDone = before.Milestones.Count(m => m.Done && next.All(x => x.Id != m.Id));

        string detail;
        if (after.TotalMilestones == 0)
        {
            detail = $"路标已更新：「{after.Name}」现在没有路标（已清空）";
        }
        else
        {
            var marks = after.Milestones.Select((m, i) => $"{i + 1}. {m.Title}{(m.Done ? " ✓" : " ○")}");
            detail = $"路标已更新：「{after.Name}」共 {after.TotalMilestones} 站（已到 {after.DoneMilestoneCount}/{after.TotalMilestones}）："
                     + string.Join(" → ", marks);
        }

        if (removedDone > 0)
        {
            detail += $"；移除了 {removedDone} 个已完成路标，已记入已走过";
        }

        return (Ok(op, after.Id, after.Name, detail), after, null);
    }

    // ---------- set_goal_next_step ----------

    /// <summary>
    /// 换 / 清下一段（P2-5a）：省略 nextStepNotes / nextStepMinutes（null）→ 沿用旧下一段的说明 / 预计分钟
    /// （和界面「换一段 / 拆小一点」的 keepMeta 一致：换标题不意味着备注 / 估时作废）；
    /// 显式给 "" / 0 → 清空；给新值 → 用新值。before.NextStep 为 null（本来没下一段）时「沿用」即 null。
    /// </summary>
    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        SetGoalNextStepAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要改哪个目标的下一段，没改成。",
                "没给要改哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (action.NextStepTitle is null)
        {
            return (Fail(op, "没给下一段的名字，没改成。",
                "没给 nextStepTitle（新的下一段是什么）。"), null, null);
        }

        var title = action.NextStepTitle.Trim();
        if (title.Length == 0)
        {
            return (Fail(op, "下一段的名字是空的，没改成。",
                "nextStepTitle 是空的；下一段要有一句话的名字。"), null, null);
        }

        if (title.Length > MaxNextStepTitleLength)
        {
            return (Fail(op, $"下一段标题太长了（{title.Length} 字），最多 {MaxNextStepTitleLength} 字，没改成。",
                $"下一段标题太长了（{title.Length} 字），最多 {MaxNextStepTitleLength} 字（nextStepTitle）。"), null, null);
        }

        // P2-5a：省略 notes / minutes（null）→ 沿用旧下一段的值（和界面「换一段 / 拆小一点」的 keepMeta 一致）；
        // 显式给 "" / 0 才清空；给新值就用新值。before.NextStep 为 null（本来没下一段）时沿用即 null。
        var oldStep = before.NextStep;
        string? notes;
        if (action.NextStepNotes is null)
        {
            notes = oldStep?.Notes;
        }
        else
        {
            notes = NormalizeNotes(action.NextStepNotes, out var notesError);
            if (notesError is not null)
            {
                return (Fail(op, notesError, notesError), null, null);
            }
        }

        // 0 是「清空预计时长」的显式写法，不算非法值；负数 / 超过上限才拒绝。
        if (action.NextStepMinutes is { } givenMinutes && givenMinutes != 0
            && (givenMinutes < 1 || givenMinutes > MaxEstimateMinutes))
        {
            return (Fail(op, $"下一段的预计时长要在 1–{MaxEstimateMinutes} 分钟之间（这次是 {givenMinutes} 分钟），没改成。",
                $"nextStepMinutes 要在 1–{MaxEstimateMinutes} 之间（这次是 {givenMinutes}）；清空请显式传 0。"), null, null);
        }

        int? estimateMinutes = action.NextStepMinutes is null
            ? oldStep?.EstimateMinutes
            : action.NextStepMinutes == 0 ? null : action.NextStepMinutes;

        var nextStep = new GoalNextStep
        {
            Title = title,
            Notes = notes,
            EstimateMinutes = estimateMinutes
        };

        var after = await _goals.SetNextStepAsync(id, nextStep, ct);
        if (after is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                $"找不到这个目标（{id}），可能刚被删了（SetNextStepAsync）。"), null, null);
        }

        var oldTitle = before.NextStep?.Title ?? string.Empty;
        var detail = oldTitle.Length == 0
            ? $"下一段已定：「{title}」"
            : string.Equals(oldTitle, title, StringComparison.Ordinal)
                ? $"下一段已更新：「{title}」"
                : $"下一段已换成「{title}」";

        if (before.NextStepItemId is not null && after.NextStepItemId is null)
        {
            detail += "；之前排好的那条日程还在，只是不再挂在这一段上";
        }

        return (Ok(op, after.Id, after.Name, detail), after, null);
    }

    // ---------- schedule_next_step ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        ScheduleGoalNextStepAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要排哪个目标，没排成。",
                "没给要排哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没排成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (before.NextStep is null)
        {
            return (Fail(op, "这个目标还没定下一段，没排成；先定一段再排。",
                "这个目标还没定下一段；先用 set_goal_next_step 定一段，再排进日程。"), null, null);
        }

        if (before.Status != ProjectStatus.Active)
        {
            return (Fail(op, $"目标现在是「{before.Status.ToDisplayName()}」状态，没排成；先改回进行中再排。",
                $"目标现在是「{before.Status.ToDisplayName()}」状态（status={before.Status}）；先 update_goal 把 status 改回 active，再排下一段。"), null, null);
        }

        var dateRaw = action.Date?.Trim();
        if (string.IsNullOrEmpty(dateRaw))
        {
            return (Fail(op, "没给要排到哪一天，没排成。",
                "没给 date（排到哪一天，yyyy-MM-dd）。"), null, null);
        }

        var day = ParseDate(dateRaw);
        if (day is null)
        {
            return (Fail(op, "日期没看懂，没排成。",
                $"日期「{dateRaw}」看不懂，要写成 yyyy-MM-dd（date）。"), null, null);
        }

        var onDay = day.Value;

        TimeSpan? time = null;
        var timeRaw = action.Time?.Trim();
        if (!string.IsNullOrEmpty(timeRaw))
        {
            time = ParseTime(timeRaw);
            if (time is null)
            {
                return (Fail(op, "时间没看懂，没排成。",
                    $"时间「{timeRaw}」看不懂，要写成 HH:mm（time）。"), null, null);
            }
        }

        // 排之前先拍旧日程：如果这次是改期原来那条，撤销要把旧日期 / 旧标题还回去。
        Item? oldItem = null;
        if (before.NextStepItemId is { } oldItemId)
        {
            oldItem = await _items.GetByIdAsync(oldItemId, ct);
        }

        var itemId = await _goals.ScheduleNextStepAsync(id, onDay, time, ct);
        if (itemId is null)
        {
            return (Fail(op, "没排成：目标可能刚被删了，或者下一段已经被清掉。",
                $"没排成：目标（{id}）可能刚被删了，或下一段已被清掉（ScheduleNextStepAsync 返回 null）。"), null, null);
        }

        var after = await _goals.GetByIdAsync(id, ct);
        var afterItem = await _items.GetByIdAsync(itemId.Value, ct);
        if (after is null || afterItem is null)
        {
            return (Fail(op, "排程没有完整保存下来，没排成；可以让我先核对一下再试。",
                "排程没有完整落库（目标或日程找不到），请先 query_goals / query_items 核对再重试。"), null, null);
        }

        // 同批记 item 的改动：新建 → Create（before=null）；改期旧日程 → Update（before/after 快照）。
        List<ActionLogRepository.ActionEntry>? extra = null;
        var itemAfterJson = JsonSerializer.Serialize(ItemSnapshot.From(afterItem));
        var rescheduled = oldItem is not null && oldItem.Id == afterItem.Id;
        if (rescheduled)
        {
            var itemBeforeJson = JsonSerializer.Serialize(ItemSnapshot.From(oldItem!));
            if (!string.Equals(itemBeforeJson, itemAfterJson, StringComparison.Ordinal))
            {
                extra = new List<ActionLogRepository.ActionEntry>
                {
                    new(ActionType.Update, afterItem.Id, itemBeforeJson, itemAfterJson, "items")
                };
            }
        }
        else
        {
            extra = new List<ActionLogRepository.ActionEntry>
            {
                new(ActionType.Create, afterItem.Id, null, itemAfterJson, "items")
            };
        }

        var when = time is null
            ? $"{DayText(onDay, DateOnly.FromDateTime(DateTime.Now))}（全天）"
            : $"{DayText(onDay, DateOnly.FromDateTime(DateTime.Now))} {time.Value.ToString(@"hh\:mm")}";
        var detail = $"已把下一段排到 {when}：{before.NextStep.Title}（目标：{after.Name}"
                     + (rescheduled ? "；原来的日程已改期" : string.Empty) + "）";

        // 返回的 Id 是那条日程的 id（模型接下来想改它、或用户点开它，都靠这个 id）。
        return (Ok(op, afterItem.Id, before.NextStep.Title, detail), after, extra);
    }

    // ---------- complete_next_step ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        CompleteGoalNextStepAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说是哪个目标做完了，没改成。",
                "没给哪个目标做完了（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (before.NextStep is null)
        {
            return (Fail(op, "这个目标还没有下一段，没法标记完成。",
                "这个目标还没有下一段（nextStep 为空），没法标记完成；先 set_goal_next_step 定一段。"), null, null);
        }

        // 先拍挂着的那条日程（如有）：它若被自动勾完成，撤销时要把「未完成」还回去。
        var linkedItemId = before.NextStepItemId;
        Item? oldItem = linkedItemId is { } lid ? await _items.GetByIdAsync(lid, ct) : null;

        var after = await _goals.CompleteNextStepAsync(id, ct);
        if (after is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                $"找不到这个目标（{id}），可能刚被删了（CompleteNextStepAsync）。"), null, null);
        }

        var itemToggled = false;
        List<ActionLogRepository.ActionEntry>? extra = null;

        if (linkedItemId is { } itemId
            && oldItem is not null
            && oldItem.Status is ItemStatus.Pending or ItemStatus.InProgress)
        {
            var afterItem = await _items.GetByIdAsync(itemId, ct);
            if (afterItem is not null && afterItem.Status == ItemStatus.Done)
            {
                itemToggled = true;
                extra = new List<ActionLogRepository.ActionEntry>
                {
                    new(ActionType.Update, afterItem.Id,
                        JsonSerializer.Serialize(ItemSnapshot.From(oldItem)),
                        JsonSerializer.Serialize(ItemSnapshot.From(afterItem)), "items")
                };
            }
        }

        var detail = $"下一段已完成，已记入已走过：{before.NextStep.Title}"
                     + (itemToggled ? "（挂着的日程也勾完成了）" : string.Empty);
        return (Ok(op, after.Id, after.Name, detail), after, extra);
    }

    public async Task<Guid?> LogNextStepAutoCompletedAsync(
        Guid itemId,
        string? summary = null,
        CancellationToken ct = default,
        Guid? batchId = null)
    {
        var changed = await _goals.OnItemCompletedAsync(itemId, ct);
        if (changed.Count == 0)
        {
            return batchId;
        }

        var entries = changed.Select(x => new ActionLogRepository.ActionEntry(
            ActionType.Update,
            x.After.Id,
            JsonSerializer.Serialize(GoalSnapshot.From(x.Before)),
            JsonSerializer.Serialize(GoalSnapshot.From(x.After)),
            "goals")).ToList();

        return await _logs.LogBatchAsync(
            ActionActor.Ai, entries, summary ?? "完成日程，自动记入已走过", ct, batchId);
    }

    // ==================================================================
    // 文本小工具
    // ==================================================================

    private static string Short(string? text, int max)
    {
        var one = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }

}
