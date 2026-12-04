namespace DayManager.Core.Planning;

/// <summary>
/// 「一天」从几点算起。
///
/// 【为什么需要它：按午夜切跟实际作息对不上】
/// 实测五天里有三天是跨午夜连续用的（到 00:51 / 01:05 / 00:45）。
/// 按日历日切的话，凌晨 1 点在程序眼里已经是"第二天"：
/// 开场白会在人还没睡的时候冒出来，而当天的日结又会把还没过完的一天结算掉。
///
/// 【2026-12-05：从"只有画像用"改成"全系统一个边界"】
/// 之前这里默认 5 点，但只接在画像 / 日结 / 主动开口 / 委托过期上；
/// 日程页和完成率还是日历日。代价是同一个动作两个归属：
/// 0:10 完成的事，画像算昨天、日程页算今天。用户原话：
/// 「我 12 点多才睡觉，所以我会认为在睡前都还是同一天」。
/// 所以现在：日程页、完成率、重复封账、提醒判定全部走这一个口径，
/// 而且边界值**默认 0 点、可在设置里调到 0–6 点**。
///
/// 【为什么默认 0 点】
/// 0 点就是日历日，等于不改变任何人的现状，也不惊动不知道这件事的人；
/// 需要的人自己调（熬夜的人一般会设 4 点左右）。
///
/// 【为什么必须是纯函数】
/// 跨午夜是它唯一存在的理由，而这种边界最容易写错又最难靠用发现。
/// 纯函数才能被离线冒烟逐条断言（跨天、起点前后一分钟、起点整点）。
/// 「现在是几点边界」由 <see cref="DayClock"/> 拿着，这里只做算术。
/// </summary>
public static class DayBoundary
{
    /// <summary>
    /// 默认的起点小时。2026-12-05 改成 0 点：默认等于日历日，不改变任何人的现状。
    /// 历史数据（画像 / 日结）是按 5 点算出来的，改这里不会重算它们——
    /// 定稿明确「改边界不重算历史，只影响之后的判定」。
    /// </summary>
    public const int DefaultStartHour = 0;

    /// <summary>设置里允许调到几：0–6 点。再大的数字对"睡前都算今天"没有意义，只会把白天割开。</summary>
    public const int MaxSettingHour = 6;

    /// <summary>把设置值收进 0–6。非数字/越界都退回默认，不让一次手改把日期算飞。</summary>
    public static int ClampSetting(int hour) => hour is >= 0 and <= MaxSettingHour ? hour : DefaultStartHour;

    /// <summary>
    /// 某个时刻属于哪一天。
    /// </summary>
    /// <param name="moment">要判定的时刻。</param>
    /// <param name="startHour">一天从几点算起。传了非法值就退回默认。</param>
    public static DateOnly Resolve(DateTimeOffset moment, int startHour = DefaultStartHour)
    {
        var hour = Normalize(startHour);
        var local = moment.LocalDateTime;

        // 还没到起点 → 这一刻仍归昨天。
        // 凌晨 2 点 → 前一天；早上 6 点 → 当天。
        return local.Hour < hour
            ? DateOnly.FromDateTime(local).AddDays(-1)
            : DateOnly.FromDateTime(local);
    }

    /// <summary>
    /// 某一天覆盖的时间区间（左闭右开）：起点那刻 → 次日起点那刻。
    ///
    /// 【为什么要这个方法】
    /// 日结要按"这一天"去库里捞明细。有了边界之后，
    /// 一天的区间不再是 00:00–24:00，而是「起点那刻 → 次日起点那刻」（设 4 点就是 04:00–次日 04:00）。
    /// 这个换算写一次，日结和画像趋势共用，免得两处各算一遍。
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End) RangeOf(
        DateOnly day,
        int startHour = DefaultStartHour)
    {
        var hour = Normalize(startHour);

        var start = ToLocal(day.ToDateTime(new TimeOnly(hour, 0)));
        var end = ToLocal(day.AddDays(1).ToDateTime(new TimeOnly(hour, 0)));

        return (start, end);
    }

    /// <summary>
    /// 把本地时间转成带正确偏移的时刻。
    ///
    /// 【为什么不直接 new DateTimeOffset(local)】
    /// 那个构造会在偏移不合法时抛异常，而这里只是想表达"本地墙上时间"。
    /// 走 TimeZoneInfo 拿当前偏移，中国没有夏令时，够用。
    /// </summary>
    private static DateTimeOffset ToLocal(DateTime local)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    /// <summary>小时越界就退回默认值，不让调用方的一步失误把日期算飞。</summary>
    private static int Normalize(int startHour) =>
        startHour is >= 0 and <= 23 ? startHour : DefaultStartHour;
}
