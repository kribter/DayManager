namespace DayManager.Core.Planning;

/// <summary>
/// 「现在属于哪一天」的唯一出口：手里拿着当前的日界（0–6 点），把算术交给 <see cref="DayBoundary"/>。
///
/// 【为什么需要一个对象，而不是到处传 int】
/// 日界是一个**会变**的设置（用户可能从 0 调成 4），而且它决定的东西遍布整个程序：
/// 日程页的"今天"、完成率、重复封账、提醒判定、晚间总结的上限。
/// 每处各自读一次库、各自算一遍，横竖会有一条链路用旧值、另一条用新值——
/// 而那正是这次要消灭的"同一个动作两个归属"。
/// 所以：**一个进程里只有一个实例**（DI 单例），设置改了它就改，
/// 谁要算"今天"就问它，不要再自己写 `DateOnly.FromDateTime(DateTime.Now)`。
///
/// 【为什么默认 0 点】
/// 0 = 日历日，等于不改变任何人的现状（见 DayBoundary 的说明）。
/// 熬夜的人自己在设置里调到 4 点左右。
///
/// 【为什么不是静态类】
/// 冒烟测试要能一个用例换一个日界、互不影响；静态可变状态会让"测试顺序决定结果"。
/// 单例 + 显式注入，测试里 new 一个就够。
///
/// 【它为什么在 Core】
/// 它只持有"一个小整数"和纯算术，不碰库也不碰界面；
/// Data / App / Api 三层都要用它，放在 Core 才不会让任意一层被迫依赖另一层。
/// </summary>
public sealed class DayClock
{
    /// <summary>日界小时（0 = 日历日）。只由 <see cref="Set"/> 改，且收进 0–6。</summary>
    public int StartHour { get; private set; } = DayBoundary.DefaultStartHour;

    /// <summary>改日界（设置页保存时调）。越界值退回默认，不让一次手改把日期算飞。</summary>
    public void Set(int startHour) => StartHour = DayBoundary.ClampSetting(startHour);

    /// <summary>这一刻属于哪一天（按当前日界）。</summary>
    public DateOnly Resolve(DateTimeOffset moment) => DayBoundary.Resolve(moment, StartHour);

    /// <summary>现在属于哪一天。</summary>
    public DateOnly Today => Resolve(DateTimeOffset.Now);

    /// <summary>某一天覆盖的时间区间（左闭右开）。</summary>
    public (DateTimeOffset Start, DateTimeOffset End) RangeOf(DateOnly day) =>
        DayBoundary.RangeOf(day, StartHour);
}
