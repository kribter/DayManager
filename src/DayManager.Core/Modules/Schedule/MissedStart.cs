using System;
using System.Globalization;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Common;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 「到点没动」：过了开始时间还没勾的事，先问一次——今晚补 / 明天 / 拆小 / 放弃。
///
/// 【为什么不自动顺延】
/// 自动顺延 = 免费 = 无限次。一件事每次到点都悄悄滚到明天，就永远不用面对"做不做"。
/// 所以必须由他亲手选一个去处，而且**一天只问一次、一个列表统一处理**，不逐条弹。
///
/// 【什么算「到点没动」】
/// - 今天（日界内）开始的事：`StartAt` 落在今天；
/// - 过点至少 <see cref="GraceMinutes"/> 分钟（刚过点那一两分钟，人可能正点开它）；
/// - 状态还是「待办」：已经开始的（进行中）算动了；跳过/放弃/做完都不算；
/// - 不是容器、不是守住类（0 点上床那种没有"开始做"这回事）。
///
/// 【提前豁免为什么不用额外记】
/// 他说过「这件今天不做」→ 那条已经是跳过态（右滑跳过）；说「挪到周四」→ 开始时间已经不在今天。
/// 两种都天然掉出这个集合，不需要第三个"豁免"标记。
///
/// 【放在 Core】
/// 判据、通知文案、「今晚补」的时间、被推次数的话术都要能冒烟直接测——
/// 否则只能等某天下午两点半真看到了才知道对不对。
/// </summary>
public static class MissedStart
{
    /// <summary>过点多久才算"没动"（分钟）。</summary>
    public const int GraceMinutes = 10;

    /// <summary>「今晚补」默认落在今天晚上几点（20:00）。</summary>
    public const int TonightHour = 20;

    /// <summary>今晚补的备选间隔：已过 20:00 时，从"现在"往后推多少分钟。</summary>
    public const int TonightPushMinutes = 30;

    /// <summary>这条此刻算不算「到点没动」。</summary>
    public static bool IsMissed(Item item, DateTimeOffset now, DateTimeOffset dayStart)
    {
        if (item.Status != ItemStatus.Pending)
        {
            return false;
        }

        if (item.VerdictMode == VerdictMode.Never || ItemAxes.IsContainer(item))
        {
            return false;
        }

        // 【每天 / 每次各算的不算】重复任务的口径是"当天封账、不累积欠债、不标逾期"
        // （运行框架第 4 节）。把它塞进"到点没动"会变成每天必弹一次，而且四个去处
        // （今晚补/明天/拆小/放弃）对"每天"都不对味——今天不想做，右滑跳过就是了。
        if (item.CompletionMode != CompletionMode.Once)
        {
            return false;
        }

        if (item.StartAt is not { } start)
        {
            return false;
        }

        // 只算「今天开始」的事：昨天没做的旧账属于逾期，不在这里再问一遍。
        if (start < dayStart)
        {
            return false;
        }

        return start <= now.AddMinutes(-GraceMinutes);
    }

    /// <summary>今天的清单里，此刻「到点没动」的那些，按开始时间从早到晚。</summary>
    public static List<Item> Collect(IReadOnlyList<Item> todayItems, DateTimeOffset now, DateTimeOffset dayStart)
    {
        return todayItems
            .Where(x => IsMissed(x, now, dayStart))
            .OrderBy(x => x.StartAt)
            .ToList();
    }

    /// <summary>
    /// 「今晚补」落在今天几点：
    /// 现在还没到 20:00 → 今天 20:00；已经过了 20:00 → 从现在往后推 30 分钟（向上取整到 5 分钟）。
    /// 不会越过日界（留 5 分钟余量）——过了日界就成"明天"了，那不叫今晚补。
    /// </summary>
    public static DateTimeOffset TonightTime(DateTimeOffset now, int dayStartHour)
    {
        var today = DayBoundary.Resolve(now, dayStartHour);
        var (dayStart, dayEnd) = DayBoundary.RangeOf(today, dayStartHour);

        var tonight = new DateTimeOffset(dayStart.Date.AddHours(TonightHour), dayStart.Offset);

        if (now < tonight)
        {
            return tonight;
        }

        var next = now.AddMinutes(TonightPushMinutes);

        // 向上取整到 5 分钟，秒和毫秒归零。
        var add = (5 - next.Minute % 5) % 5;
        next = new DateTimeOffset(next.Year, next.Month, next.Day, next.Hour, next.Minute, 0, next.Offset).AddMinutes(add);

        var cap = dayEnd.AddMinutes(-5);

        return next > cap ? cap : next;
    }

    /// <summary>通知标题：系统直接说事实（几件），不让模型写。</summary>
    public static string NotificationTitle(int count) =>
        count <= 1 ? "1 件到点没动" : $"{count} 件到点没动";

    /// <summary>通知正文：最多点两件名字，多了说"等 N 件"，最后一句给动作。</summary>
    public static string NotificationText(IReadOnlyList<string> titles)
    {
        if (titles.Count == 0)
        {
            return "有几件过了开始时间还没勾，去处理一下。";
        }

        string names;

        if (titles.Count <= 2)
        {
            names = string.Join("", titles.Select(t => $"「{t}」"));
        }
        else
        {
            names = $"「{titles[0]}」「{titles[1]}」等 {titles.Count} 件";
        }

        return $"{names}过了开始时间还没勾，去处理一下。";
    }

    /// <summary>
    /// 「这是它第几次被推」——只在处理列表里出现，不挂在界面上。
    /// 之前已被推过 N 次就说 N；第一次被推就直说第一次（不编数字）。
    /// </summary>
    public static string DeferNote(int deferCount) =>
        deferCount <= 0 ? "第一次被推" : $"已经被推过 {deferCount} 次";

    /// <summary>处理列表里每一行的副标题：开始时间 · 预计 · 被推次数（· 第一步）。</summary>
    public static string Describe(Item item)
    {
        var parts = new List<string>();

        if (item.StartAt is { } start)
        {
            parts.Add($"{start.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)} 开始");
        }

        if (item.EstimateMinutes is > 0)
        {
            parts.Add(DurationText.Format(item.EstimateMinutes.Value));
        }

        parts.Add(DeferNote(item.DeferCount));

        if (!string.IsNullOrWhiteSpace(item.MinimalStep))
        {
            parts.Add($"第一步：{item.MinimalStep.Trim()}");
        }

        return string.Join(" · ", parts);
    }
}
