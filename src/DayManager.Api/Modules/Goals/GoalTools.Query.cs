using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Data.Modules.Goals;

namespace DayManager.Api.Modules.Goals;

public sealed partial class GoalTools
{

    /// <summary>
    /// 给 AgentService 的 RunQueryGoalsAsync 用：按一条 query_goals 动作查目标，返回回喂给模型的文本。
    ///
    /// 支持：id（单个详情，忽略 keyword/status）、keyword（名称 / 为什么 / 路标 / 已走过 / 下一段模糊）、
    /// status（active / paused / achieved / all，默认 all）。最多列 20 个；空则明说没有。
    /// 会把「下一段排到哪条日程的什么时候」也写进去（为此会按 NextStepItemId 去取那条日程）。
    /// </summary>
    public async Task<string> QueryForModelAsync(AiAction query, DateOnly today, CancellationToken ct = default)
    {
        var all = await _goals.GetAllAsync(ct);

        if (query.Id is { } id)
        {
            var one = all.FirstOrDefault(g => g.Id == id);
            if (one is null)
            {
                return $"没有找到这个目标（id={id}）；可能已被删除。可以先用 query_goals（不带 id）列出全部目标。";
            }

            return await FormatForModelAsync(one, today, ct);
        }

        var notes = new List<string>();
        var matched = all;

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var raw = query.Status.Trim();
            if (TryParseQueryStatus(raw, out var wanted))
            {
                if (wanted is not null)
                {
                    matched = matched.Where(g => g.Status == wanted.Value).ToList();
                }
            }
            else
            {
                notes.Add($"- status「{raw}」不认识，没有按状态筛（可用：active / paused / achieved / all）。");
            }
        }

        var keyword = query.Keyword?.Trim() ?? string.Empty;
        if (keyword.Length > 0)
        {
            matched = matched.Where(g => Matches(g, keyword)).ToList();
        }

        var lines = new List<string>(notes);
        var head = keyword.Length > 0 ? $"关键词「{keyword}」的目标" : "目标";

        if (matched.Count == 0)
        {
            lines.Add($"{head}：没有符合条件的。");
            if (all.Count == 0)
            {
                lines.Add("现在还没有任何目标（一个目标都没有）。");
            }

            return string.Join("\n", lines);
        }

        lines.Add($"{head}，共 {matched.Count} 个：");
        foreach (var g in matched.Take(MaxQueryRows))
        {
            Item? item = null;
            if (g.NextStepItemId is { } itemId)
            {
                item = await _items.GetByIdAsync(itemId, ct);
            }

            lines.Add(BuildLine(g, today, item));
        }

        if (matched.Count > MaxQueryRows)
        {
            lines.Add($"（还有 {matched.Count - MaxQueryRows} 个没列出；可以加 keyword 或 status 缩小范围。）");
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// 单个目标的文本（不查日程：「已排」只能显示成「已排进日程」，没有具体日期）。
    /// 要带「已排到 12-22 09:00」的完整版用 <see cref="FormatForModelAsync"/> 或
    /// <see cref="QueryForModelAsync"/>。
    /// </summary>
    public static string FormatForModel(Goal goal, DateOnly today) => FormatForModel(goal, today, null);

    /// <summary>单个目标的文本，带上下一步挂着的那条日程（可为 null）。</summary>
    public static string FormatForModel(Goal goal, DateOnly today, Item? scheduledItem) =>
        BuildLine(goal, today, scheduledItem);

    /// <summary>单个目标的完整文本：会按 NextStepItemId 取那条日程，把「已排到哪天几点」写出来。</summary>
    public async Task<string> FormatForModelAsync(Goal goal, DateOnly today, CancellationToken ct = default)
    {
        Item? item = null;
        if (goal.NextStepItemId is { } itemId)
        {
            item = await _items.GetByIdAsync(itemId, ct);
        }

        return BuildLine(goal, today, item);
    }

    /// <summary>
    /// 一条目标给模型的精简行。格式（和 ItemTools 的 FormatItemLine 同一风格，一行一个目标）：
    /// <code>
    /// - id=&lt;guid&gt; | 开题报告 | 进行中 | 截止 12-25 18:00 | 为什么：把选题定下来 | 你在这：第 2/4 站 | 路标: 1. [id=&lt;路标 id&gt;] 定题 ✓ | 2. [id=&lt;路标 id&gt;] 查文献 ○ | 3. [id=&lt;路标 id&gt;] 写提纲 ○ | 已走过: ✓ 定题（12-18） | ✓ 读完 3 篇文献（12-19） | 下一段: 写提纲初稿（约 25 分钟；已排到 12-22 09:00）；说明：只写三级标题
    /// </code>
    /// 路标两处规矩（P1-A / N-1）：
    ///   1. 每一站都带 original id：`序号. [id=&lt;guid&gt;] 标题 ○/✓`，已完成 / 未完成都带。
    ///      模型回传 set_goal_milestones 时带这个 id + 原 title，仓储才能按 id 保留 Done / DoneAt，
    ///      不把已完成路标当成「被移出地图」再记一遍已走过。
    ///   2. 路标标题不截断（最长 MaxMilestoneTitleLength=100 字原样输出）：模型照抄回来才不会被截短。
    /// 目标名 / 为什么 / 下一段 / 说明 / 已走过 仍按原长度截断（它们不需要回传）。
    /// 没有路标的老目标：`路标: 无`，不写「你在这」。
    /// </summary>
    private static string BuildLine(Goal goal, DateOnly today, Item? scheduledItem)
    {
        var parts = new List<string>
        {
            $"id={goal.Id}",
            Short(goal.Name, 80),
            goal.Status.ToDisplayName()
        };

        parts.Add(goal.Deadline is { } deadline
            ? "截止 " + DeadlineText(deadline, today)
            : "截止 未定");

        if (!string.IsNullOrWhiteSpace(goal.Why))
        {
            parts.Add("为什么：" + Short(goal.Why, 100));
        }

        if (goal.TotalMilestones > 0)
        {
            parts.Add($"你在这：第 {goal.CurrentStop}/{goal.TotalMilestones} 站");
            var marks = goal.Milestones.Select((m, i) =>
                $"{i + 1}. [id={m.Id}] {m.Title} {(m.Done ? "✓" : "○")}");
            parts.Add("路标: " + string.Join(" | ", marks));
        }
        else
        {
            // 旧 9 个项目 / 还没拆的目标：不要编一个假进度出来。
            parts.Add("路标: 无");
        }

        // 已走过 = 已点亮的路标（按路标顺序） + Walked 里记下的已完成段 / 被移走的旧路标。
        var walked = new List<string>();
        foreach (var m in goal.Milestones.Where(m => m.Done))
        {
            walked.Add("✓ " + WalkedText(m.Title, m.DoneAt, today));
        }

        foreach (var w in goal.Walked)
        {
            walked.Add("✓ " + WalkedText(w.Title, w.DoneAt, today));
        }

        if (walked.Count > 0)
        {
            var shown = string.Join(" | ", walked.Take(MaxWalkedInLine));
            if (walked.Count > MaxWalkedInLine)
            {
                shown += $" | …等 {walked.Count} 条";
            }

            parts.Add("已走过: " + shown);
        }

        if (goal.NextStep is { } next)
        {
            var meta = new List<string>();
            if (next.EstimateMinutes is > 0)
            {
                meta.Add($"约 {next.EstimateMinutes} 分钟");
            }

            meta.Add(ScheduledText(goal, scheduledItem));

            var line = $"下一段: {Short(next.Title, 80)}（{string.Join("；", meta)}）";
            if (!string.IsNullOrWhiteSpace(next.Notes))
            {
                line += "；说明：" + Short(next.Notes, 100);
            }

            parts.Add(line);
        }
        else
        {
            parts.Add("下一段: 无");
        }

        return "- " + string.Join(" | ", parts);
    }

    // ==================================================================
    // 给 lead 的接线小工具：AI 勾完成日程 → 自动记入已走过，并进同一个撤销批次
    // ==================================================================

    /// <summary>
    /// 当 AI 的 set_status / update_item 把某条「挂着下一段」的日程勾完成时调用：
    /// 走 <see cref="GoalRepository.OnItemCompletedAsync"/> 自动把下一段记入已走过，
    /// 并把目标的前后快照写进 ActionLog（TargetType="goals"）。
    ///
    /// 【怎么接】AgentService 在 ItemTools.ExecuteAsync 拿到 writeBatch 之后，对每个
    /// 「成功且把 item 改成 Done」的动作调用本方法，把 writeBatch 当 batchId 传进来：
    /// 这样 item 的改动和目标侧的自动完成共用一个撤销批次，undo_last 一次全撤。
    /// 没有命中目标时返回传入的 batchId（或 null），不写空日志。
    /// </summary>

    private static string DayText(DateOnly day, DateOnly today) =>
        day.Year == today.Year ? $"{day:MM-dd}" : $"{day:yyyy-MM-dd}";

    private static string DateText(DateTimeOffset at, DateOnly today)
    {
        var local = at.ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        return DayText(day, today);
    }

    /// <summary>
    /// 截止时间的显示口径：有具体时刻 → 「12-25 18:00」；没有（当天 23:59:59.999）→ 「12-25」；
    /// 已经过了 → 后面加「（已过）」。只陈述事实，不标红、不催。
    /// </summary>
    private static string DeadlineText(DateTimeOffset deadline, DateOnly today)
    {
        var local = deadline.ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        var text = DayText(day, today);
        if (local.TimeOfDay != EndOfDayTime)
        {
            text += " " + local.ToString("HH:mm");
        }

        if (day < today)
        {
            text += "（已过）";
        }

        return text;
    }

    /// <summary>「23:59:59.999」是「没有具体时刻」的哨兵（见 DateHelper.EndOfDay）。</summary>
    /// <remarks>四参 TimeSpan 是（天, 时, 分, 秒）——不是（时, 分, 秒, 毫秒）；毫秒要写五参，别写错。</remarks>
    private static readonly TimeSpan EndOfDayTime = new(0, 23, 59, 59, 999);

    private static string WalkedText(string title, DateTimeOffset? doneAt, DateOnly today) =>
        doneAt is { } d
            ? $"{Short(title, 40)}（{DateText(d, today)}）"
            : Short(title, 40);

    /// <summary>下一段排到哪了。未排 / 已排但日程找不到 / 已排到具体时刻（附日程状态）。</summary>
    private static string ScheduledText(Goal goal, Item? scheduledItem)
    {
        if (goal.NextStepItemId is null)
        {
            return "未排";
        }

        if (scheduledItem is null)
        {
            return "已排进日程（那条日程没找到，可能已被删）";
        }

        var when = ItemWhenText(scheduledItem);
        var state = scheduledItem.Status switch
        {
            ItemStatus.Done => "（已完成）",
            ItemStatus.Abandoned => "（已放弃）",
            ItemStatus.Skipped => "（已跳过）",
            _ => string.Empty
        };

        return $"已排到 {when}{state}";
    }

    /// <summary>一条日程什么时候：有 StartAt 用 StartAt；只有 DueAt 且不是 23:59 的也算有具体时刻。</summary>
    private static string ItemWhenText(Item item)
    {
        var at = item.StartAt ?? item.DueAt;
        if (at is null)
        {
            return "（没日期）";
        }

        var local = at.Value.ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var text = DayText(day, today);
        if (item.StartAt is not null || local.TimeOfDay != EndOfDayTime)
        {
            text += " " + local.ToString("HH:mm");
        }

        return text;
    }

    // ==================================================================
    // 参数解析 / 校验小工具
    // ==================================================================

    private static bool IsNone(string text) =>
        text.Equals("none", StringComparison.OrdinalIgnoreCase)
        || text.Equals("null", StringComparison.OrdinalIgnoreCase)
        || text.Equals("无", StringComparison.Ordinal);

    private static string? NormalizeNotes(string? notes, out string? error)
    {
        error = null;
        if (notes is null)
        {
            return null;
        }

        var clean = notes.Trim();
        if (clean.Length == 0)
        {
            return null;
        }

        if (clean.Length > MaxNextStepNotesLength)
        {
            error = $"下一段说明太长了（{clean.Length} 字），最多 {MaxNextStepNotesLength} 字。";
            return null;
        }

        return clean;
    }

    /// <summary>目标状态的入参：active（进行中）/ paused（先放下）/ achieved（已达成）。</summary>
}
