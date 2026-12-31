using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Api.Modules.Chat;
using DayManager.Core.Common;
using DayManager.Data.Common;

namespace DayManager.Api.Modules.Goals;

public sealed partial class GoalTools
{

    // ---------- create_goal ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        CreateGoalAsync(AiAction action, string op, CancellationToken ct)
    {
        var name = action.Title?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return (Fail(op, "没给目标名称，建不出来。",
                "没给目标名称（title），建不出来。"), null, null);
        }

        if (name.Length > MaxNameLength)
        {
            return (Fail(op, $"目标名称太长了（{name.Length} 字），最多 {MaxNameLength} 字，没建成。",
                $"目标名称太长了（{name.Length} 字），最多 {MaxNameLength} 字（title）。"), null, null);
        }

        string? why = null;
        if (action.Why is not null)
        {
            var cleanWhy = action.Why.Trim();
            if (cleanWhy.Length > MaxWhyLength)
            {
                return (Fail(op, $"「为什么」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字，没建成。",
                    $"「为什么 / 终点」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字（why）。"), null, null);
            }

            why = cleanWhy.Length == 0 ? null : cleanWhy;
        }

        // ---- 截止日 + 时刻 ----
        var dueDateRaw = action.DueDate?.Trim();
        DateOnly? dueDay = null;
        if (!string.IsNullOrEmpty(dueDateRaw) && !IsNone(dueDateRaw!))
        {
            dueDay = ParseDate(dueDateRaw);
            if (dueDay is null)
            {
                return (Fail(op, "截止日没看懂，没建成。",
                    $"截止日「{dueDateRaw}」看不懂，要写成 yyyy-MM-dd（dueDate）。"), null, null);
            }
        }

        var dueTimeRaw = action.DueTime?.Trim();
        TimeSpan? dueTime = null;
        if (!string.IsNullOrEmpty(dueTimeRaw))
        {
            dueTime = ParseTime(dueTimeRaw);
            if (dueTime is null)
            {
                return (Fail(op, "截止时刻没看懂，没建成。",
                    $"截止时刻「{dueTimeRaw}」看不懂，要写成 HH:mm（dueTime）。"), null, null);
            }
        }

        if (dueTime is not null && dueDay is null)
        {
            return (Fail(op, "只给了时刻、没给日期，没建成。",
                "给了 dueTime 就要同时给 dueDate（要截止到哪一天几点）。"), null, null);
        }

        DateTimeOffset? deadline = null;
        if (dueDay is not null)
        {
            deadline = dueTime is null
                ? DateHelper.EndOfDay(dueDay.Value)
                : DateHelper.StartOfDay(dueDay.Value).Add(dueTime.Value);
        }

        // ---- 路标 ----
        List<GoalMilestone>? milestones = null;
        if (action.Milestones is not null)
        {
            if (action.Milestones.Count > MaxMilestones)
            {
                return (Fail(op, $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个），没建成。",
                    $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个，milestones）。"), null, null);
            }

            var built = new List<GoalMilestone>();
            for (var i = 0; i < action.Milestones.Count; i++)
            {
                var m = action.Milestones[i];
                var mTitle = m?.Title?.Trim() ?? string.Empty;
                if (mTitle.Length == 0)
                {
                    return (Fail(op, $"第 {i + 1} 个路标没写名字，没建成。",
                        $"第 {i + 1} 个路标没给 title。"), null, null);
                }

                if (mTitle.Length > MaxMilestoneTitleLength)
                {
                    return (Fail(op, $"第 {i + 1} 个路标标题太长了（{mTitle.Length} 字），最多 {MaxMilestoneTitleLength} 字，没建成。",
                        $"第 {i + 1} 个路标标题太长了（{mTitle.Length} 字），最多 {MaxMilestoneTitleLength} 字（milestones[{i}].title）。"), null, null);
                }

                // 新建时允许直接给已点到（用户录「已经在途」的目标）；没给 DoneAt 的由仓储补 now。
                var done = m?.Done == true;
                built.Add(new GoalMilestone
                {
                    Id = Guid.NewGuid(),
                    Title = mTitle,
                    Done = done,
                    DoneAt = done ? DateTimeOffset.Now : null
                });
            }

            milestones = built;
        }

        // ---- 下一段（只给第一段；不给也允许，先把目标建起来） ----
        GoalNextStep? nextStep = null;
        if (action.NextStepTitle is not null)
        {
            var nextTitle = action.NextStepTitle.Trim();
            if (nextTitle.Length == 0)
            {
                return (Fail(op, "下一段的名字是空的，没建成。",
                    "给了 nextStepTitle 但是空的；下一段要有一句话的名字（不想给就别传 nextStepTitle）。"), null, null);
            }

            if (nextTitle.Length > MaxNextStepTitleLength)
            {
                return (Fail(op, $"下一段标题太长了（{nextTitle.Length} 字），最多 {MaxNextStepTitleLength} 字，没建成。",
                    $"下一段标题太长了（{nextTitle.Length} 字），最多 {MaxNextStepTitleLength} 字（nextStepTitle）。"), null, null);
            }

            var notes = NormalizeNotes(action.NextStepNotes, out var notesError);
            if (notesError is not null)
            {
                return (Fail(op, notesError, notesError), null, null);
            }

            if (action.NextStepMinutes is { } minutes && (minutes < 1 || minutes > MaxEstimateMinutes))
            {
                return (Fail(op, $"下一段的预计时长要在 1–{MaxEstimateMinutes} 分钟之间（这次是 {minutes} 分钟），没建成。",
                    $"nextStepMinutes 要在 1–{MaxEstimateMinutes} 之间（这次是 {minutes}）。"), null, null);
            }

            nextStep = new GoalNextStep
            {
                Title = nextTitle,
                Notes = notes,
                EstimateMinutes = action.NextStepMinutes
            };
        }
        else if (action.NextStepNotes is not null || action.NextStepMinutes is not null)
        {
            return (Fail(op, "没给下一段的名字，却给了说明或预计时长，没建成。",
                "给了 nextStepNotes / nextStepMinutes，却没给 nextStepTitle；下一段要先有标题。"), null, null);
        }

        var created = await _goals.CreateAsync(name, why, deadline, milestones, nextStep, ct);

        var bits = new List<string> { $"{created.TotalMilestones} 站路标" };
        bits.Add(created.NextStep is null ? "还没定下一段" : $"下一段：{created.NextStep.Title}");
        if (created.Deadline is { } d)
        {
            bits.Add("截止 " + DeadlineText(d, DateOnly.FromDateTime(DateTime.Now)));
        }

        var detail = $"已建目标：{created.Name}（{string.Join("，", bits)}）";
        return (Ok(op, created.Id, created.Name, detail), created, null);
    }

    // ---------- update_goal ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        UpdateGoalAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要改哪个目标，没改成。",
                "没给要改哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        // ---------- 先把所有参数校验完，再动库 ----------
        // 【为什么先校验后写】update_goal 是部分更新；如果边校验边写，
        // 后面的参数不合法就会留下一个「改了一半」的目标。全部过了再写，失败就一点没动。

        var titleGiven = action.Title is not null;
        string? newTitle = null;
        if (titleGiven)
        {
            newTitle = action.Title!.Trim();
            if (newTitle.Length == 0)
            {
                return (Fail(op, "目标名称不能改成空的，没改成。",
                    "目标名称不能改成空的（不想改就别传 title）。"), null, null);
            }

            if (newTitle.Length > MaxNameLength)
            {
                return (Fail(op, $"目标名称太长了（{newTitle.Length} 字），最多 {MaxNameLength} 字，没改成。",
                    $"目标名称太长了（{newTitle.Length} 字），最多 {MaxNameLength} 字（title）。"), null, null);
            }
        }

        var whyGiven = action.Why is not null;
        string? newWhy = null;
        if (whyGiven)
        {
            var cleanWhy = action.Why!.Trim();
            if (cleanWhy.Length > MaxWhyLength)
            {
                return (Fail(op, $"「为什么」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字，没改成。",
                    $"「为什么 / 终点」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字（why）。"), null, null);
            }

            newWhy = cleanWhy.Length == 0 ? null : cleanWhy;
        }

        // ---- 截止：dueDate（"" / "none" = 清空）、dueTime（和 dueDate 一起，或只给时刻改现有日期） ----
        var dueDateRaw = action.DueDate?.Trim();
        var dueDateGiven = action.DueDate is not null;
        var dueDateIsClear = dueDateGiven && (string.IsNullOrEmpty(dueDateRaw) || IsNone(dueDateRaw!));

        DateOnly? newDueDay = null;
        if (dueDateGiven && !dueDateIsClear)
        {
            newDueDay = ParseDate(dueDateRaw);
            if (newDueDay is null)
            {
                return (Fail(op, "截止日没看懂，没改成。",
                    $"截止日「{dueDateRaw}」看不懂，要写成 yyyy-MM-dd（清空用 \"\" 或 \"none\"；dueDate）。"), null, null);
            }
        }

        var dueTimeRaw = action.DueTime?.Trim();
        TimeSpan? newDueTime = null;
        if (!string.IsNullOrEmpty(dueTimeRaw))
        {
            newDueTime = ParseTime(dueTimeRaw);
            if (newDueTime is null)
            {
                return (Fail(op, "截止时刻没看懂，没改成。",
                    $"截止时刻「{dueTimeRaw}」看不懂，要写成 HH:mm（dueTime）。"), null, null);
            }
        }

        var deadlineGiven = false;
        DateTimeOffset? newDeadline = null;

        if (dueDateIsClear)
        {
            if (newDueTime is not null)
            {
                return (Fail(op, "要清空截止日的时候不能再给时刻，没改成。",
                    "dueDate 要清空时不能再给 dueTime。"), null, null);
            }

            deadlineGiven = true;
            newDeadline = null;
        }
        else if (dueDateGiven)
        {
            deadlineGiven = true;
            // 只给日期 → 当天 23:59:59.999（没具体时刻）；给了时刻 → 那天的那个时刻。
            newDeadline = newDueTime is null
                ? DateHelper.EndOfDay(newDueDay!.Value)
                : DateHelper.StartOfDay(newDueDay!.Value).Add(newDueTime.Value);
        }
        else if (newDueTime is not null)
        {
            if (before.Deadline is null)
            {
                return (Fail(op, "这个目标还没定截止日，只给时刻不知道该改哪一天，没改成。",
                    "这个目标还没定截止日；只给 dueTime 不知道该改哪一天，请同时给 dueDate。"), null, null);
            }

            var existingLocal = before.Deadline.Value.ToLocalTime();
            var existingDay = DateOnly.FromDateTime(existingLocal.DateTime);
            deadlineGiven = true;
            newDeadline = DateHelper.StartOfDay(existingDay).Add(newDueTime.Value);
        }

        // ---- 状态 ----
        ProjectStatus? newStatus = null;
        if (action.Status is not null)
        {
            if (!TryParseGoalStatus(action.Status, out var parsedStatus))
            {
                return (Fail(op, "状态没看懂，只能是进行中、先放下或已达成，没改成。",
                    $"状态「{action.Status.Trim()}」不认识。只能用：active（进行中）/ paused（先放下）/ achieved（已达成）。"), null, null);
            }

            newStatus = parsedStatus;
        }

        if (!titleGiven && !whyGiven && !deadlineGiven && newStatus is null)
        {
            return (Fail(op, "没说要改什么，没改成。",
                "什么都没给：update_goal 至少要给 title / why / dueDate / dueTime / status 中的一样。"), null, null);
        }

        // ---------- 校验都过了，开始写 ----------
        var after = before;
        var changes = new List<string>();
        var wrote = false;

        if (titleGiven && !string.Equals(newTitle, before.Name, StringComparison.Ordinal))
        {
            var renamed = await _goals.RenameAsync(id, newTitle!, ct);
            if (renamed is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（RenameAsync）。"), null, null);
            }

            after = renamed;
            wrote = true;
            changes.Add($"名称改为「{newTitle}」");
        }

        if (whyGiven && !string.Equals(newWhy, before.Why, StringComparison.Ordinal))
        {
            var updated = await _goals.SetWhyAsync(id, newWhy, ct);
            if (updated is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（SetWhyAsync）。"), null, null);
            }

            after = updated;
            wrote = true;
            changes.Add(newWhy is null ? "清空了「为什么」" : "更新了「为什么」");
        }

        if (deadlineGiven && newDeadline != before.Deadline)
        {
            var updated = await _goals.SetDeadlineAsync(id, newDeadline, ct);
            if (updated is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（SetDeadlineAsync）。"), null, null);
            }

            after = updated;
            wrote = true;
            changes.Add(newDeadline is null
                ? "清空了截止日"
                : "截止改为 " + DeadlineText(newDeadline.Value, DateOnly.FromDateTime(DateTime.Now)));
        }

        if (newStatus is { } status && status != before.Status)
        {
            var updated = await _goals.SetStatusAsync(id, status, ct);
            if (updated is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（SetStatusAsync）。"), null, null);
            }

            after = updated;
            wrote = true;
            changes.Add($"状态改为「{status.ToDisplayName()}」");
        }

        if (!wrote)
        {
            // 给了值但和原来一样：如实说「没变化」，不假装改过，也不写一条空日志。
            return (Ok(op, before.Id, before.Name, $"目标「{before.Name}」没有变化（给的值和原来一样）。"), before, null);
        }

        var detail = $"已改目标「{after.Name}」：{string.Join("；", changes)}";
        return (Ok(op, after.Id, after.Name, detail), after, null);
    }

    // ---------- delete_goal（高影响） ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        DeleteGoalAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要删哪个目标，没删。",
                "没给要删哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没删。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        // 纵深防御：AgentService 的高影响门（权限开 + 上一轮问过 + 用户明确同意 + confirmed=true）
        // 应在到达这里之前就拦掉。但删目标这事不能只靠一道门——Confirmed 不是 true 就绝不删。
        // Detail 保持用户可读；「问用户 / confirmed=true」这种内部指令只放 ModelDetail（P1-4）。
        if (action.Confirmed != true)
        {
            return (Fail(op, "还没删——删除目标要先确认：真的要删掉这个目标吗？",
                "delete_goal 是高影响操作：必须先问过用户，等用户明确同意后才带 confirmed=true 再发；这一轮不要删。"),
                null, null);
        }

        var deleted = await _goals.DeleteAsync(id, ct);
        if (deleted is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没删。",
                $"找不到这个目标（{id}），可能刚被删了（DeleteAsync）。"), null, null);
        }

        // 只删目标：挂着的日程不删、也不清 ProjectId（它们仍是那天的普通日程）。
        var detail = $"已删除目标「{before.Name}」（只删目标，已排的日程都留着；可撤销）";
        return (Ok(op, deleted.Id, before.Name, detail), deleted, null);
    }

    // ==================================================================
    // 读：query_goals 的文本格式（AgentService 的 RunQueryGoalsAsync 调用）
    // ==================================================================
}
