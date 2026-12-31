using System.Globalization;
using DayManager.Core.Enums;
using DayManager.Core.Common;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 月历里的一格：哪一天、是不是本月、落在第几行第几列（0 起）。
///
/// 【为什么把「InMonth」也带着】
/// 42 格里必然混进上/下个月的日期。界面要把它们淡显、点击仍能跳到那天的清单，
/// 而「是不是本月」这件事只由生成方知道——让界面自己拿 Date.Month 再比一遍，
/// 等于把同一套日历算术抄第二遍，抄错的时候还静默。
/// </summary>
public sealed record MonthDay(DateOnly Date, bool InMonth, int Row, int Col);

/// <summary>
/// 月历的纯算术：给定年月，生成固定 6 行 × 7 列（42 格）的月视图，周一开头。
///
/// 【为什么固定 42 格，而不是「这个月几周就几行」】
/// 5 行和 6 行的月历切换月份时整页高度会跳一下，上面的「今天」按钮和格子会来回跳。
/// 固定 6 行，翻月时只有格子里数字变，位置不动——日历的肌肉记忆才立得住。
///
/// 【为什么放 Core、为什么是纯函数】
/// 和 ItemPresence / DayBoundary 同一套理由：界面、冒烟、以后可能有的周视图共用一份答案。
/// 不碰时钟（「今天」由调用方给），不碰数据库，测试可以逐格断言。
/// </summary>
public static class MonthGrid
{
    /// <summary>一周七天。</summary>
    public const int DaysPerWeek = 7;

    /// <summary>月历固定六行（含相邻月日期）。</summary>
    public const int Weeks = 6;

    /// <summary>42 格。</summary>
    public const int CellCount = DaysPerWeek * Weeks;

    /// <summary>
    /// 星期几在「周一开头」的列号：周一 = 0 … 周日 = 6。
    ///
    /// 【为什么不是 (int)DayOfWeek】
    /// .NET 的 DayOfWeek 是周日 = 0、周一 = 1。直接拿它当列号，月历就变成周日开头了。
    /// 中文语境里日历默认周一开头，这里把偏移一次算对，调用方不再各调各的。
    /// </summary>
    public static int MondayIndex(DayOfWeek dayOfWeek) => ((int)dayOfWeek + 6) % 7;

    /// <summary>某年某月的第一天。</summary>
    public static DateOnly FirstOfMonth(int year, int month) => new(year, month, 1);

    /// <summary>
    /// 生成某年某月的 42 格（行优先：先第 0 行周一→周日，再第 1 行……）。
    ///
    /// 【起点怎么算】
    /// 本月 1 号若是周三（MondayIndex = 2），第一格就是上月 30 号（周一），
    /// 往前补到周一；然后一路排 42 天。多出来的（下月初）InMonth=false，淡显。
    /// </summary>
    public static MonthDay[] Build(int year, int month)
    {
        var first = FirstOfMonth(year, month);
        var lead = MondayIndex(first.DayOfWeek);
        var start = first.AddDays(-lead);

        var days = new MonthDay[CellCount];
        for (var i = 0; i < CellCount; i++)
        {
            var date = start.AddDays(i);
            days[i] = new MonthDay(
                date,
                date.Year == year && date.Month == month,
                i / DaysPerWeek,
                i % DaysPerWeek);
        }

        return days;
    }

    /// <summary>便捷重载：直接吃一个「某月任意一天」。</summary>
    public static MonthDay[] Build(DateOnly month) => Build(month.Year, month.Month);

    /// <summary>顶部标题：「2026年12月」。</summary>
    public static string MonthTitle(int year, int month) => $"{year}年{month}月";

    /// <summary>顶部标题（吃 DateOnly）。</summary>
    public static string MonthTitle(DateOnly month) => MonthTitle(month.Year, month.Month);
}

/// <summary>月历格子里一条条目的显示形态。排序和文案都靠它，不靠标题猜。</summary>
public enum CalendarEntryKind
{
    /// <summary>定时事项（StartAt 有值）：`HH:mm 标题`。</summary>
    Timed = 0,

    /// <summary>无时间待办（定日、没有钟点）：只显示标题，像日历的全天条目。</summary>
    DayTask = 1,

    /// <summary>只有截止日（DeadlineOnly）：`⚑ HH:mm 标题` 或 `⚑ 标题`。</summary>
    Deadline = 2,

    /// <summary>目标 DDL：`◇ 目标名 · HH:mm`。</summary>
    GoalDeadline = 3
}

/// <summary>
/// 月历格子里「这一条写成什么字」的纯文本规则。
///
/// 【为什么单独抽出来】
/// 这些规则是产品口径（只给日期的 23:59:59.999 哨兵视为没具体时刻、真填了 23:59 照写、无时间待办不带标记、目标 DDL 用 ◇ 区分），
/// 写在 ViewModel 里就只能靠真机截图和扫源码来验；抽成纯函数后冒烟可以逐条断言。
/// 界面只负责把字符串放进 Label。
/// </summary>
public static class CalendarText
{
    /// <summary>只有截止日的标记。设计稿 §2.3。</summary>
    public const string DeadlineMark = "⚑";

    /// <summary>目标 DDL 的标记。设计稿 §2.3。</summary>
    public const string GoalMark = "◇";

    /// <summary>「没具体时刻」的展示时刻：本地 HH:mm 恰好是 23:59（当天 EndOfDay 哨兵落在 23:59:59.999）。</summary>
    public const string EndOfDayClock = "23:59";

    /// <summary>
    /// EndOfDay 哨兵的本地时分秒毫秒：23:59:59.999。
    /// 和 GoalTools.EndOfDayTime / GoalEditViewModel 的判定同一口径（只有精确到这一刻才算「没填时刻」）。
    /// 注意 TimeSpan 五参构造是（天, 时, 分, 秒, 毫秒）。
    /// </summary>
    private static readonly TimeSpan EndOfDayTime = new(0, 23, 59, 59, 999);

    /// <summary>本地时刻 HH:mm（24 小时制，固定两位）。</summary>
    public static string Clock(DateTimeOffset moment) =>
        moment.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// 这个时刻算不算「有具体时刻」。
    ///
    /// 【为什么 23:59:59.999 算没有、23:59:00.000 算有】
    /// 只有截止日的条目没有填时刻时，库里写的是当天 EndOfDay（23:59:59.999）这个哨兵。
    /// 把它当成「晚上 11:59 截止」显示出来，是在给一个用户从没填过的时刻 → 只写 `⚑ 标题`。
    /// 但用户/工具真的填了 23:59 时，落库是 23:59:00.000（见 SetDeadlineWithTimeAsync / GoalEditViewModel），
    /// 那是他自己选的时刻 → 照写 `⚑ 23:59 标题`（设计稿 §2.3 / §10 的验收例子就是这个）。
    /// 以前只看 HH:mm 是不是 23:59，会把真填了 23:59 的也吞掉；现在和目标侧一样精确区分哨兵。
    /// </summary>
    public static bool HasExplicitTime(DateTimeOffset moment) => moment.ToLocalTime().TimeOfDay != EndOfDayTime;

    /// <summary>按一条日程的形态给出月历格子里那行字。</summary>
    public static string ItemLabel(string title, ItemShape shape, DateTimeOffset? startAt, DateTimeOffset? dueAt)
    {
        if (startAt is { } start)
        {
            // 定时事项：不管 Shape 写的是什么，有 StartAt 就按开始时刻显示。
            return $"{Clock(start)} {title}";
        }

        if (shape == ItemShape.DeadlineOnly)
        {
            // 只有截止日：有具体时刻就带时刻；没填时刻（EndOfDay 哨兵 23:59:59.999）只留 ⚑ 标记。
            return dueAt is { } due && HasExplicitTime(due)
                ? $"{DeadlineMark} {Clock(due)} {title}"
                : $"{DeadlineMark} {title}";
        }

        // 无时间待办（定日 / 无锚）：像日历的全天条目，直接显示标题。
        return title;
    }

    /// <summary>
    /// 目标 DDL 的那行字：`◇ 目标名 · HH:mm`。
    ///
    /// 【为什么目标没有「无时刻省略」】
    /// 设计稿 §2.3 的例子就是 `◇ 目标名 · 23:59`——目标没有具体时刻时 DDL 落在当天结束，
    /// 明确写出 23:59 反而和事项的 `⚑` 区分得更清楚（一个带时刻、一个带旗）。
    /// </summary>
    public static string GoalLabel(string name, DateTimeOffset deadline) =>
        $"{GoalMark} {name} · {Clock(deadline)}";
}
