using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Memory;

namespace DayManager.Core.Modules.Schedule;

/// <summary>WP4 5 类安静「日程建议」类型（数字越小优先级越高）。</summary>
public enum ScheduleAdviceKind
{
    /// <summary>① 精确时刻冲突。</summary>
    TimeConflict = 1,

    /// <summary>② 排太多（已填估时子集 ≥ 每日余量 × 1.25）。</summary>
    Overloaded = 2,

    /// <summary>③ 与有效常驻/阶段记忆不符（引原话与日期，连否 2 次降级为待确认）。</summary>
    MemoryMismatch = 3,

    /// <summary>④ 精确日程结束晚于一般作息 30 分钟以上。</summary>
    TooLate = 4,

    /// <summary>⑤ 熬夜主动减负（昨晚活跃超作息结束 > 90 分钟，且今天有不紧急待办）。</summary>
    LateNightRelief = 5
}

/// <summary>单条日程建议（日程页顶部最多展示 1 条，绝不弹系统通知）。</summary>
public sealed record ScheduleAdvice(
    ScheduleAdviceKind Kind,
    string Text,
    string ActionLabel,
    Guid? TargetItemId = null,
    Guid? RelatedMemoryId = null);

/// <summary>日程建议计算输入上下文。</summary>
public sealed record ScheduleAdviceContext(
    DateOnly Day,
    IReadOnlyList<Item> DayItems,
    IReadOnlyList<AiMemory> Memories,
    int DailyCapacityMinutes = 480,
    TimeOnly? WorkEnd = null,
    int LastNightLateMinutes = 0,
    Guid? WorkEndMemoryId = null);

/// <summary>
/// 日程建议与逾期/重复流转纯规则（Phase 1 · WP4）：
/// 5 类安静建议全在 Core 计算，日程页顶部最多只显示最要紧的 1 条，绝不弹系统通知。
/// </summary>
public static class ScheduleAdvisor
{
    public const double OverloadFactor = 1.25;
    public const int TooLateGraceMinutes = 30;
    public const int LateNightReliefThresholdMinutes = 90;
    public static readonly TimeOnly DefaultWorkEnd = new(23, 0);

    /// <summary>计算全部命中的建议，按优先级 ①→⑤ 排序。</summary>
    public static List<ScheduleAdvice> EvaluateAll(ScheduleAdviceContext ctx)
    {
        var results = new List<ScheduleAdvice>();
        var active = ctx.DayItems
            .Where(i => i.DeletedAt == null
                        && i.Status is ItemStatus.Pending or ItemStatus.InProgress
                        && i.VerdictMode != VerdictMode.Never
                        && !ItemAxes.IsContainer(i))
            .ToList();

        // ① 精确时刻冲突
        var timed = active
            .Where(i => i.Shape == ItemShape.Timed && i.StartAt is not null)
            .OrderBy(i => i.StartAt!.Value)
            .ToList();

        for (var i = 0; i < timed.Count - 1; i++)
        {
            var a = timed[i];
            var b = timed[i + 1];
            var aStart = a.StartAt!.Value;
            var (aEnd, aHasDuration) = GetEffectiveEnd(a);
            var bStart = b.StartAt!.Value;

            if (aHasDuration ? bStart < aEnd : bStart == aStart)
            {
                results.Add(new ScheduleAdvice(
                    ScheduleAdviceKind.TimeConflict,
                    $"「{a.Title}」和「{b.Title}」精确时刻有重叠，要错开一下吗？",
                    "调整时间",
                    TargetItemId: b.Id));
                break;
            }
        }

        // ② 排太多：仅统计今天未完成中「已填估时子集」>= 每日余量 × 1.25
        var capacity = ctx.DailyCapacityMinutes > 0 ? ctx.DailyCapacityMinutes : 480;
        var estimatedMinutes = active
            .Where(i => i.EstimateMinutes is > 0)
            .Sum(i => i.EstimateMinutes!.Value);
        if (estimatedMinutes >= capacity * OverloadFactor)
        {
            results.Add(new ScheduleAdvice(
                ScheduleAdviceKind.Overloaded,
                $"今天已填估时的安排合计 {estimatedMinutes / 60.0:0.#} 小时，超过日常余量不少，要不要顺延 1 件不急的？",
                "顺延 1 件",
                TargetItemId: active.FirstOrDefault(i => i.Priority != Priority.High)?.Id));
        }

        // ③ 与有效常驻/阶段记忆不符（严格过滤待确认条目，引用原话与日期）
        var activeConstraints = ctx.Memories
            .Where(m => MemoryLifecycleRules.IsActiveConstraint(m)
                        && (m.Lifecycle == MemoryLifecycle.Permanent || m.Lifecycle == MemoryLifecycle.Phase)
                        && !string.IsNullOrWhiteSpace(m.Content))
            .ToList();

        foreach (var mem in activeConstraints)
        {
            var mismatch = FindMemoryMismatch(mem, active, ctx.Day);
            if (mismatch is not null)
            {
                results.Add(mismatch);
                break;
            }
        }

        // ④ 太晚：精确时刻日程结束晚于一般作息结束时间 30 分钟以上
        var workEnd = ctx.WorkEnd ?? DefaultWorkEnd;
        var workEndMins = RestRoutineRules.ToRoutineMinutes(workEnd);
        foreach (var item in timed)
        {
            if (RestRoutineRules.IsSleepOrRestReminderTitle(item.Title))
            {
                continue;
            }

            var startLocal = item.StartAt!.Value.LocalDateTime;
            var (effectiveEnd, hasDuration) = GetEffectiveEnd(item);
            var endLocal = effectiveEnd.LocalDateTime;
            var endMins = RestRoutineRules.ToRoutineMinutes(startLocal, endLocal);

            if (endMins > workEndMins + TooLateGraceMinutes)
            {
                var text = hasDuration
                    ? $"「{item.Title}」结束预计在 {endLocal:HH:mm}，晚于一般作息（{workEnd:HH:mm}），要不要挪早一点？"
                    : $"「{item.Title}」排在 {startLocal:HH:mm}，晚于一般作息（{workEnd:HH:mm}），要不要挪早一点？";
                results.Add(new ScheduleAdvice(
                    ScheduleAdviceKind.TooLate,
                    text,
                    "挪早一点",
                    TargetItemId: item.Id,
                    RelatedMemoryId: ctx.WorkEndMemoryId));
                break;
            }
        }

        // ⑤ 熬夜主动减负：昨晚活跃超过一般作息结束时间 > 90 分钟，且今天有不紧急待办
        if (ctx.LastNightLateMinutes > LateNightReliefThresholdMinutes)
        {
            var deferrable = active.FirstOrDefault(i => i.Priority != Priority.High && i.Shape != ItemShape.Timed);
            if (deferrable is not null)
            {
                results.Add(new ScheduleAdvice(
                    ScheduleAdviceKind.LateNightRelief,
                    $"昨晚比平时晚睡了约 {ctx.LastNightLateMinutes} 分钟，今天要不要先把「{deferrable.Title}」顺延到明天？",
                    "顺延到明天",
                    TargetItemId: deferrable.Id));
            }
        }

        return results;
    }

    /// <summary>只返回最要紧的 1 条建议（日程页顶部最多展示 1 条）。</summary>
    public static ScheduleAdvice? PickTopSuggestion(ScheduleAdviceContext ctx) =>
        EvaluateAll(ctx).FirstOrDefault();

    /// <summary>
    /// 划分今日清单 vs 「待顺延 / 逾期」折叠区：
    /// 普通待办（Once）逾期自动进折叠区；重复事项（PerOccurrence）漏做直接跳过不堆积。
    /// </summary>
    public static (List<Item> Today, List<Item> OverdueRollover) PartitionTodayAndOverdue(
        IReadOnlyList<Item> items, DateOnly viewingDay)
    {
        var todayList = new List<Item>();
        var overdueList = new List<Item>();

        foreach (var item in items)
        {
            if (item.CompletionMode == CompletionMode.PerOccurrence)
            {
                // 重复事项漏做直接跳过不堆积：只有属于今天的才留今天清单
                var itemDay = item.StartAt is { } s ? DateOnly.FromDateTime(s.LocalDateTime) : viewingDay;
                if (itemDay == viewingDay)
                {
                    todayList.Add(item);
                }
                continue;
            }

            var startDay = item.StartAt is { } st ? DateOnly.FromDateTime(st.LocalDateTime) : (DateOnly?)null;
            if (ItemAxes.OverdueDays(item, viewingDay) is > 0
                || (item.Status is ItemStatus.Pending or ItemStatus.InProgress
                    && item.Shape != ItemShape.DeadlineOnly
                    && startDay is { } sd && sd < viewingDay))
            {
                overdueList.Add(item);
            }
            else
            {
                todayList.Add(item);
            }
        }

        return (todayList, overdueList);
    }

    private static (DateTimeOffset End, bool HasDuration) GetEffectiveEnd(Item item)
    {
        var start = item.StartAt!.Value;
        if (item.EndAt is { } end && end >= start)
        {
            return (end, end > start);
        }

        var mins = item.DurationMinutes is > 0
            ? item.DurationMinutes.Value
            : item.EstimateMinutes is > 0
                ? item.EstimateMinutes.Value
                : 0;
        return mins > 0 ? (start.AddMinutes(mins), true) : (start, false);
    }

    private static ScheduleAdvice? FindMemoryMismatch(AiMemory mem, IReadOnlyList<Item> active, DateOnly day)
    {
        var c = mem.Content;
        var dateTag = string.IsNullOrWhiteSpace(mem.CreatedText) ? string.Empty : $"（{mem.CreatedText} 记）";

        // 规则示例 1：晚上/9点后/21点后 别排事/难事
        if ((c.Contains("晚上") || c.Contains("9点后") || c.Contains("21点后"))
            && (c.Contains("别排") || c.Contains("不排") || c.Contains("学不动")))
        {
            var hit = active.FirstOrDefault(i =>
                i.TimePeriod == TimePeriod.Evening
                || (i.Shape == ItemShape.Timed && i.StartAt is { } s && s.LocalDateTime.Hour >= 21));
            if (hit is not null)
            {
                return new ScheduleAdvice(
                    ScheduleAdviceKind.MemoryMismatch,
                    $"你之前说过「{c}」{dateTag}，但「{hit.Title}」排在晚上，要调整吗？",
                    "挪到白天",
                    TargetItemId: hit.Id,
                    RelatedMemoryId: mem.Id);
            }
        }

        // 规则示例 2：周X 上午/下午 满课/不排事
        var weekdayNames = new Dictionary<DayOfWeek, string>
        {
            [DayOfWeek.Monday] = "周一",
            [DayOfWeek.Tuesday] = "周二",
            [DayOfWeek.Wednesday] = "周三",
            [DayOfWeek.Thursday] = "周四",
            [DayOfWeek.Friday] = "周五",
            [DayOfWeek.Saturday] = "周六",
            [DayOfWeek.Sunday] = "周日"
        };

        var todayCn = weekdayNames[day.DayOfWeek];
        if (c.Contains(todayCn, StringComparison.Ordinal)
            && (c.Contains("满课") || c.Contains("别排") || c.Contains("没空")))
        {
            var wantsMorning = c.Contains("上午");
            var wantsAfternoon = c.Contains("下午");
            var hit = active.FirstOrDefault(i =>
                (wantsMorning && (i.TimePeriod == TimePeriod.Morning || (i.StartAt is { } sm && sm.LocalDateTime.Hour < 12)))
                || (wantsAfternoon && (i.TimePeriod == TimePeriod.Afternoon || (i.StartAt is { } sa && sa.LocalDateTime.Hour >= 13 && sa.LocalDateTime.Hour < 18)))
                || (!wantsMorning && !wantsAfternoon));

            if (hit is not null)
            {
                return new ScheduleAdvice(
                    ScheduleAdviceKind.MemoryMismatch,
                    $"你之前说过「{c}」{dateTag}，「{hit.Title}」可能撞上了，要挪一下吗？",
                    "调整时间",
                    TargetItemId: hit.Id,
                    RelatedMemoryId: mem.Id);
            }
        }

        return null;
    }
}
