using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 月历格子里一条重点的优先级（设计稿 §2.3 / §10）。数字只用来排序，不是 <see cref="CalendarEntryKind"/> 的数值。
///
/// 【为什么单独定义一个枚举，而不是直接拿 CalendarEntryKind 的数值比大小】
/// CalendarEntryKind 的取值顺序是 Timed=0 / DayTask=1 / Deadline=2 / GoalDeadline=3——
/// 它的数值是「这个形态最早什么时候加进来的」的历史顺序，不是展示优先级；
/// 拿它当排序键，无时间待办会跑到截止前面，正好和设计稿相反。
/// 优先级是产品口径（会变），Kind 是数据形态；把映射写在一处、显式列出来，
/// 以后调优先级只改这里。
/// </summary>
public enum CalendarAgendaPriority
{
    /// <summary>① 截止：只有截止日的事项（Deadline）与进行中目标的 DDL（GoalDeadline）。</summary>
    Deadline = 0,

    /// <summary>② 有具体时刻的一次性安排（Timed）。</summary>
    Timed = 1,

    /// <summary>③ 无时间待办（DayTask）：像日历的全天条目，排最后，有位置才显示。</summary>
    Anytime = 2
}

/// <summary>
/// 月历格子待排的一条：一条事项，或一个进行中目标的 DDL。
///
/// 【为什么这句文案也放在这里】
/// 文案规则（⚑ / ◇ / HH:mm）本来就住在 Core 的 <see cref="CalendarText"/>；
/// 把「这一行写成什么字」和「这条排第几」放在同一条记录里，
/// 纯函数返回的就是可以直接断言的整格结果（Shown 里每条的 Text），
/// 界面不用再拿着一个下标回查原列表。
/// </summary>
public sealed record CalendarAgendaEntry
{
    /// <summary>显示形态（定时 / 无时间待办 / 截止 / 目标 DDL）。</summary>
    public required CalendarEntryKind Kind { get; init; }

    /// <summary>格子里那一行字（含 ⚑ / ◇ / HH:mm）。由 <see cref="CalendarText"/> 生成。</summary>
    public required string Text { get; init; }

    /// <summary>原始标题（排序 tie-break 用，不带标记）。</summary>
    public required string Title { get; init; }

    /// <summary>
    /// 本地时刻换算成分钟（0–1439）；没有钟点时为 -1。
    /// 只有截止日的 23:59:59.999 算 1439（即「当天结束」，在截止类里排最后）。
    /// </summary>
    public int MinuteOfDay { get; init; } = -1;

    /// <summary>
    /// 是不是日常重复（每天 / 工作日 / 周末 / 每月；见 <see cref="CalendarAgenda.IsRoutine(Item)"/>）。
    /// 日常不列标题、不进重点、不进 +N，只在「日常 N」里计数。
    /// </summary>
    public bool IsRoutine { get; init; }

    /// <summary>已完成：不占格子（不列、不 +N、不计入日常 N）。</summary>
    public bool IsDone { get; init; }

    /// <summary>人工排序号（事项的 SortOrder；目标 DDL 为 0）。只做同标题 tie-break。</summary>
    public int SortOrder { get; init; }

    /// <summary>事项 id（目标 DDL 为 null）；用于排序最终 tie-break，保证顺序确定。</summary>
    public Guid? ItemId { get; init; }

    /// <summary>目标 id（普通事项为 null）。</summary>
    public Guid? GoalId { get; init; }

    public bool IsGoalDeadline => Kind == CalendarEntryKind.GoalDeadline;
}

/// <summary>
/// 一个格子的压缩结果：显示哪些重点、藏了几个、日常有几条。
///
/// 【和界面 VM 的分工】
/// 这里只算「显示什么、藏什么、日常几条」（纯函数、可离线断言）；
/// 颜色 / 字号 / 单元格尺寸这些属于界面，留在 CalendarDayViewModel。
/// </summary>
public sealed record CalendarDayPlan
{
    /// <summary>空格的计划（没有重点、没有 +N、没有日常）。</summary>
    public static CalendarDayPlan Empty { get; } = new() { Shown = Array.Empty<CalendarAgendaEntry>() };

    /// <summary>这一格要显示的重点（最多 2 条，已按优先级 + 时刻排好）。</summary>
    public required IReadOnlyList<CalendarAgendaEntry> Shown { get; init; }

    /// <summary>没显示出来的非日常重点条数（日期行右侧的 +N）。</summary>
    public int MoreCount { get; init; }

    /// <summary>当天未完成的日常条数（小灰字「日常 N」）。</summary>
    public int RoutineCount { get; init; }

    public bool HasMore => MoreCount > 0;

    public bool HasRoutine => RoutineCount > 0;

    /// <summary>小灰字文案：`日常 N`（没有日常时不显示，文案仍可安全绑定）。</summary>
    public string RoutineText => $"日常 {RoutineCount}";

    /// <summary>空白日：不写「无安排」，留白（设计稿 §2.3）。</summary>
    public bool IsEmpty => Shown.Count == 0 && MoreCount == 0 && RoutineCount == 0;
}

/// <summary>
/// 月历格子的信息压缩规则（设计稿 §2.3 / §10；交接单 §5.1）：分组、优先级、截断、日常计数。
///
/// 【为什么抽成 Core 纯函数】
/// 这一堆规则全是产品口径，且互相牵连：哪些算「日常」、完成后算不算、+N 数不数日常……
/// 写在 ViewModel 里只能靠真机截图和扫源码来验，改一个条件很容易让 +N 悄悄算错。
/// 抽成纯函数后冒烟可以逐条断言（2026-12-22 第一单 §2.5）。
///
/// 【口径（逐条对应设计稿 §10.1）】
///   - 每格最多 2 条重点：① 截止（事项 Deadline / 目标 GoalDeadline）→ ② 有具体时刻的一次性安排（Timed）
///     → ③ 无时间待办（DayTask）；
///   - 同优先级按本地时刻升序；无时间待办没有时刻，按标题；同时刻事项在目标前，再按标题 / 排序号 / id；
///   - 日常（CompletionMode=PerOccurrence 或 RRule 非空）不列标题、不进重点、不进 +N，只计 `日常 N`；
///   - +N 只数「非日常、没显示出来」的重点条目；
///   - 已完成不占格：不列、不 +N、不计入日常 N（跳过 / 放弃由取数查询排除，不会走到这里）；
///   - 空日留白：没有重点、没有 +N、没有日常 → IsEmpty。
///
/// 【为什么 Done 在这里过滤，而不是在查询里】
/// 取数查询保留 Done（第二刀旧断言「完成的仍显示」仍成立，且「今天清单」口径仍是 Done 显示），
/// 「已完成不占格」是月历格子的展示口径，和 +N、日常计数同属这套压缩规则——
/// 放一起才能保证三条计数（Shown / MoreCount / RoutineCount）用的是同一份「哪些条不占格」。
/// </summary>
public static class CalendarAgenda
{
    /// <summary>每格最多显示的重点条数；多出来的折成 +N（设计稿 §10.1）。</summary>
    public const int MaxFocusEntries = 2;

    /// <summary>
    /// 是不是「日常」：每天 / 工作日 / 周末 / 每月重复（现数据模型：CompletionMode=PerOccurrence 或 RRule 非空）。
    ///
    /// 【为什么两条都认】
    /// 真实库里每天重复的任务是 PerOccurrence 的 DayTask，RRule 为空；
    /// 而按 RFC 5545 写的重复可能只填了 RRule。两条任一成立都按日常处理。
    /// 只有空白字符的 RRule 不算（当作没填）。
    /// </summary>
    public static bool IsRoutine(CompletionMode completionMode, string? rrule) =>
        completionMode == CompletionMode.PerOccurrence || !string.IsNullOrWhiteSpace(rrule);

    /// <summary>便捷重载：直接吃实体。</summary>
    public static bool IsRoutine(Item item) => IsRoutine(item.CompletionMode, item.RRule);

    /// <summary>形态 → 优先级。显式映射，不依赖枚举数值顺序（见 <see cref="CalendarAgendaPriority"/>）。</summary>
    public static CalendarAgendaPriority PriorityOf(CalendarEntryKind kind) => kind switch
    {
        CalendarEntryKind.Deadline or CalendarEntryKind.GoalDeadline => CalendarAgendaPriority.Deadline,
        CalendarEntryKind.Timed => CalendarAgendaPriority.Timed,
        _ => CalendarAgendaPriority.Anytime
    };

    /// <summary>
    /// 同一天里两条重点的展示顺序：优先级升序 → 时刻升序 → 事项在目标前 → 标题 → 排序号 → id。
    ///
    /// 【为什么无时间的截止排在同优先级最后】
    /// 只有截止日的条目没填时刻时库里写的是 23:59:59.999（当天结束）。
    /// 让它在截止类里排最后，既符合「越晚到期越靠后」，也和 23:59 带时刻的截止一致。
    /// 无时间待办（③）没有时刻可比，直接按标题。
    ///
    /// 【为什么最后要落到 id】
    /// 同一时刻、同标题的两条（比如两个同名目标）也要有确定顺序，
    /// 否则每次刷新 +N 藏起来的是谁都会变——点进去看到的和格子里暗示的可能对不上。
    /// </summary>
    public static int CompareForDisplay(CalendarAgendaEntry a, CalendarAgendaEntry b)
    {
        var priority = PriorityOf(a.Kind);
        var priorityCompare = priority.CompareTo(PriorityOf(b.Kind));
        if (priorityCompare != 0)
        {
            return priorityCompare;
        }

        // ① 截止 / ② 定时：按本地时刻升序。没有时刻的（-1）排有时刻的后面。
        // ③ 无时间待办：没有时刻可比，落到标题。
        if (priority != CalendarAgendaPriority.Anytime)
        {
            var minuteA = a.MinuteOfDay < 0 ? int.MaxValue : a.MinuteOfDay;
            var minuteB = b.MinuteOfDay < 0 ? int.MaxValue : b.MinuteOfDay;
            var minuteCompare = minuteA.CompareTo(minuteB);
            if (minuteCompare != 0)
            {
                return minuteCompare;
            }
        }

        // 同一时刻（或同为无时间待办）：事项在目标 DDL 之前——沿用第二刀 CompareForDay 的 tie-break。
        var goalCompare = (a.IsGoalDeadline ? 1 : 0).CompareTo(b.IsGoalDeadline ? 1 : 0);
        if (goalCompare != 0)
        {
            return goalCompare;
        }

        // 标题用序数比较：不随系统语言 / 区域设置变化，同一份数据在哪台机器上顺序都一样。
        var titleCompare = string.CompareOrdinal(a.Title, b.Title);
        if (titleCompare != 0)
        {
            return titleCompare;
        }

        var sortCompare = a.SortOrder.CompareTo(b.SortOrder);
        if (sortCompare != 0)
        {
            return sortCompare;
        }

        var itemCompare = CompareIds(a.ItemId, b.ItemId);
        return itemCompare != 0 ? itemCompare : CompareIds(a.GoalId, b.GoalId);
    }

    /// <summary>
    /// 把一个格子的全部条目压成「最多 2 条重点 + +N + 日常 N」。
    ///
    /// 步骤：先剔掉已完成 → 分出日常并计数（不列标题）→ 其余按 <see cref="CompareForDisplay"/> 排序
    /// → 取前 2 条为 Shown，剩下的是 MoreCount。
    /// </summary>
    public static CalendarDayPlan Plan(IReadOnlyList<CalendarAgendaEntry> entries)
    {
        if (entries.Count == 0)
        {
            return CalendarDayPlan.Empty;
        }

        var focus = new List<CalendarAgendaEntry>(entries.Count);
        var routineCount = 0;

        foreach (var entry in entries)
        {
            // 已完成不占格：不列、不 +N、也不计入日常 N（回看走当天清单）。
            if (entry.IsDone)
            {
                continue;
            }

            if (entry.IsRoutine)
            {
                // 日常不列标题、不进重点、不进 +N，只计「日常 N」。
                routineCount++;
                continue;
            }

            focus.Add(entry);
        }

        focus.Sort(CompareForDisplay);

        var shownCount = Math.Min(MaxFocusEntries, focus.Count);
        var shown = focus.GetRange(0, shownCount);
        var moreCount = focus.Count - shownCount;

        return new CalendarDayPlan
        {
            Shown = shown,
            MoreCount = moreCount,
            RoutineCount = routineCount
        };
    }

    private static int CompareIds(Guid? a, Guid? b)
    {
        if (a is null)
        {
            return b is null ? 0 : -1;
        }

        return b is null ? 1 : a.Value.CompareTo(b.Value);
    }
}
