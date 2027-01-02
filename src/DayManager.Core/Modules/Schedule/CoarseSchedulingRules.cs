using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Schedule;

/// <summary>W2：AI 排程三分决策模式。</summary>
public enum SchedulingDecisionMode
{
    /// <summary>直接排/改：用户明确交代或有效约定已授权、且无需取舍 → 直接落库、简短回执、附 [撤回]。</summary>
    DirectExecute = 0,

    /// <summary>给建议/草案：AI 主动优化或时段/用时仅为推测 → 说明理由与将改条目，用户可采用或忽略。</summary>
    SuggestDraft = 1,

    /// <summary>问一句再继续：有歧义且猜错会撞硬性安排/错过截止/影响他人承诺 → 只问能决定下一步的 1 个问题。</summary>
    AskOneQuestion = 2
}

/// <summary>W2：当日可用情况的诚实描述（含未估时事项时严禁反推“还空 X 小时”）。</summary>
public sealed record DayAvailabilityReport(
    bool HasUnestimatedItems,
    bool CanReportFreeHours,
    int? FreeMinutes,
    string HonestSummary);

/// <summary>W2：局部歧义拆分结果（明确且互不依赖的先办妥，只暂停有歧义的那项）。</summary>
public sealed record AmbiguousBatchSplit<T>(
    IReadOnlyList<T> ProceedNow,
    IReadOnlyList<T> PauseForQuestion);

/// <summary>W2：改期最小波及评估结果。</summary>
public sealed record MinimalRescheduleImpact(
    Guid MovedItemId,
    IReadOnlyList<Guid> UnaffectedItemIds,
    IReadOnlyList<Guid> DependentReminderIds,
    IReadOnlyList<Guid> TightPredecessorIds);

/// <summary>
/// 粗排程三分边界与三类时间分离纯规则（Phase 1.5 · W2）：
/// 1) 截止日（DueAt）/ 预计总用时（EstimateMinutes）/ 本次愿意投入时间（DurationMinutes）分离存储、互不覆盖；
/// 2) 只知开始时间时，结束时间留空（EndAt == null），绝不瞎填假结束时间；
/// 3) 同一粗时段多条普通待办不算撞车；含未估时事项时绝不反推宣称“还空 X 小时”；
/// 4) 三分决策边界（直接排/给建议/问一句）+ 局部歧义不阻塞明确项；
/// 5) 改期最小波及 + 单次拒绝绝不自动升格为长期规矩。
/// </summary>
public static class CoarseSchedulingRules
{
    /// <summary>
    /// 三类时间分离写入：截止日 / 预计总用时 / 本次愿意投入时间互不覆盖。
    /// </summary>
    public static void ApplyThreeTimeSplit(
        Item item,
        DateOnly? deadline = null,
        int? totalEstimateMinutes = null,
        int? sessionInvestMinutes = null,
        TimePeriod? coarsePeriod = null)
    {
        if (deadline is { } d)
        {
            item.DueAt = new DateTimeOffset(d.Year, d.Month, d.Day, 23, 59, 0, DateTimeOffset.Now.Offset);
        }

        if (totalEstimateMinutes is > 0)
        {
            item.EstimateMinutes = totalEstimateMinutes.Value;
        }

        if (sessionInvestMinutes is > 0)
        {
            item.DurationMinutes = sessionInvestMinutes.Value;
        }

        if (coarsePeriod is { } period && period != TimePeriod.None)
        {
            item.TimePeriod = period;
            // 同一粗时段普通待办绝不自动编造精确起止分钟
            if (item.Shape != ItemShape.Timed)
            {
                item.StartAt = null;
                item.EndAt = null;
            }
        }
    }

    /// <summary>只知道开始时间（如 10:00 答辩）时，只设 StartAt，EndAt 保持 null 不瞎填。</summary>
    public static void ApplyStartOnlyTime(Item item, DateTimeOffset startAt)
    {
        item.Shape = ItemShape.Timed;
        item.StartAt = startAt;
        item.EndAt = null;
    }

    /// <summary>两件同一粗时段的普通待办不算撞车；只有精确时刻日程才可能重叠。</summary>
    public static bool AreCoarseTodosConflicting(Item a, Item b)
    {
        if (a.Shape != ItemShape.Timed || b.Shape != ItemShape.Timed)
        {
            return false;
        }

        if (a.StartAt is null || b.StartAt is null)
        {
            return false;
        }

        var aEnd = a.EndAt ?? a.StartAt.Value.AddMinutes(a.DurationMinutes ?? a.EstimateMinutes ?? 30);
        var bEnd = b.EndAt ?? b.StartAt.Value.AddMinutes(b.DurationMinutes ?? b.EstimateMinutes ?? 30);
        return a.StartAt.Value < bEnd && b.StartAt.Value < aEnd;
    }

    /// <summary>
    /// 诚实描述当日空闲：只要存在未估时未完成任务，严禁反推宣称“还空 X 小时”。
    /// </summary>
    public static DayAvailabilityReport DescribeDayAvailability(
        IReadOnlyList<Item> dayItems,
        int dailyCapacityMinutes = 480)
    {
        var active = dayItems
            .Where(i => i.DeletedAt == null
                        && i.Status is ItemStatus.Pending or ItemStatus.InProgress
                        && !ItemAxes.IsContainer(i))
            .ToList();

        if (active.Count == 0)
        {
            return new DayAvailabilityReport(
                HasUnestimatedItems: false,
                CanReportFreeHours: false,
                FreeMinutes: null,
                HonestSummary: "今天目前没有别的已记安排。");
        }

        var hasUnestimated = active.Any(i => (i.EstimateMinutes ?? 0) <= 0 && (i.DurationMinutes ?? 0) <= 0);
        if (hasUnestimated)
        {
            return new DayAvailabilityReport(
                HasUnestimatedItems: true,
                CanReportFreeHours: false,
                FreeMinutes: null,
                HonestSummary: $"今天已记 {active.Count} 件安排（其中有未估时事项，不反推剩余空闲小时数）。");
        }

        var planned = active.Sum(i => i.DurationMinutes ?? i.EstimateMinutes ?? 0);
        var remaining = Math.Max(0, dailyCapacityMinutes - planned);
        return new DayAvailabilityReport(
            HasUnestimatedItems: false,
            CanReportFreeHours: true,
            FreeMinutes: remaining,
            HonestSummary: $"今天已填估时的安排合计 {planned} 分钟，相对日常余量约剩 {remaining} 分钟。");
    }

    /// <summary>AI 排程三分决策边界判定。</summary>
    public static SchedulingDecisionMode ClassifyDecision(
        bool userExplicitOrAuthorized,
        bool needsUserTradeoff,
        bool hasHighRiskAmbiguity)
    {
        if (hasHighRiskAmbiguity)
        {
            return SchedulingDecisionMode.AskOneQuestion;
        }

        if (userExplicitOrAuthorized && !needsUserTradeoff)
        {
            return SchedulingDecisionMode.DirectExecute;
        }

        return SchedulingDecisionMode.SuggestDraft;
    }

    /// <summary>局部歧义不阻塞明确项：把一批请求拆分为「立刻先办妥」与「只暂停这一项问一句」。</summary>
    public static AmbiguousBatchSplit<T> PartitionAmbiguousBatch<T>(
        IEnumerable<T> items,
        Func<T, bool> isAmbiguous)
    {
        var proceed = new List<T>();
        var pause = new List<T>();
        foreach (var item in items)
        {
            if (isAmbiguous(item)) pause.Add(item);
            else proceed.Add(item);
        }

        return new AmbiguousBatchSplit<T>(proceed, pause);
    }

    /// <summary>改期最小波及：仍然成立的原安排保持不动，仅标记受影响的依附提醒或变紧的前置任务。</summary>
    public static MinimalRescheduleImpact EvaluateMinimalReschedule(
        IReadOnlyList<Item> dayItems,
        Guid movedItemId,
        DateTimeOffset newStart,
        IReadOnlyCollection<Guid>? dependentReminderIds = null,
        IReadOnlyCollection<Guid>? predecessorItemIds = null)
    {
        var depSet = dependentReminderIds ?? Array.Empty<Guid>();
        var predSet = predecessorItemIds ?? Array.Empty<Guid>();

        var unaffected = new List<Guid>();
        var tightPreds = new List<Guid>();

        foreach (var item in dayItems)
        {
            if (item.Id == movedItemId || depSet.Contains(item.Id)) continue;

            if (predSet.Contains(item.Id) && item.DueAt is { } predDue && predDue > newStart)
            {
                tightPreds.Add(item.Id);
            }
            else
            {
                unaffected.Add(item.Id);
            }
        }

        return new MinimalRescheduleImpact(
            movedItemId,
            unaffected,
            depSet.ToList(),
            tightPreds);
    }

    /// <summary>单次拒绝排程建议绝不自动升格为长期规矩。</summary>
    public static bool ShouldPromoteRejectionToRule(int rejectionCount) => false;
}
