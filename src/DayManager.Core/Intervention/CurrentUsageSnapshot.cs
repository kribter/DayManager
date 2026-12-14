namespace DayManager.Core.Intervention;

/// <summary>
/// 此刻前台是什么、这一段从几点开始。
///
/// 【为什么给的是 StartedAt 而不是"已经几分钟"】
/// 一个现成的分钟数在传出去的那一刻就开始过期了。调用方拿到它再去判断
/// "够不够 30 分钟"，中间差的可能是几十秒到几分钟。
/// 给起点、让读的人自己减，永远不会拿到一个已经过时的数字。
/// </summary>
public sealed record CurrentUsageSnapshot(
    string AppId,
    string AppName,
    DateTimeOffset StartedAt,
    string? Title)
{
    /// <summary>这一段连续用了多久（分钟）。未来的时间点算出 0，不会算出负数。</summary>
    public int MinutesSince(DateTimeOffset now)
    {
        var span = now - StartedAt;
        return span <= TimeSpan.Zero ? 0 : (int)span.TotalMinutes;
    }
}

/// <summary>
/// "现在在用什么"的来源。
///
/// 【为什么要抽一个接口，而不是让干预服务直接拿 WindowsUsageTracker】
/// 干预服务是共享代码，Android 上也要用；而采集器每个平台一份实现
/// （Windows 是 user32.dll，Android 是 UsageStatsManager）。
/// 如果干预服务直接依赖 Windows 那个类，Android 端连编译都过不去。
/// 接口里只有一个只读属性，实现起来几乎没有成本。
/// </summary>
public interface ICurrentUsageSource
{
    /// <summary>现在这一刻的应用。没人用（空闲、锁屏、刚启动）时为 null。</summary>
    CurrentUsageSnapshot? Current { get; }
}

/// <summary>用户在通知上点了什么。</summary>
public enum NoticeAction
{
    /// <summary>点了「知道了」。什么都不改，只是收起来。</summary>
    Dismissed = 0,

    /// <summary>点了「今天别再提了」。要记下来，今天不再提醒这个应用。</summary>
    Snooze = 1,

    /// <summary>点了「还在做」。忘停保护用：确认表该继续走。</summary>
    KeepGoing = 2,

    /// <summary>点了「已经停了」。忘停保护用：立刻停表。</summary>
    Stopped = 3,

    /// <summary>点了「开始」。日程前提醒用：直接开始计时。</summary>
    Start = 4,

    /// <summary>点了「推后 10 分钟」。日程前提醒用：10 分钟后再提一次。</summary>
    Delay = 5,

    /// <summary>点了「5 分钟后再提」（「等会儿」量化）。干预用。</summary>
    Later5 = 8,

    /// <summary>点了「10 分钟后再提」（「等会儿」量化）。干预用。</summary>
    Later10 = 6,

    /// <summary>点了「30 分钟后再提」。</summary>
    Later30 = 7,

    /// <summary>点了「起来走走」。起身提醒用（只收起通知）。</summary>
    Acknowledged = 9,

    /// <summary>
    /// 点了「打开」。AI 主动开口（早晨计划/晚间总结/委托追问）的通知用：
    /// 把窗口叫到前面并切到对话页，那条话就在那儿。
    ///
    /// 【为什么要和「知道了」分开】2026-12-04 的坑：早先这类通知直接套用了
    /// 干预按钮，而点「等 10 分钟」对一个纯消息通知没有任何意义（没有可延后的拦截）。
    /// 拆开之后左边仍然"做一个动作"（去读它），右边仍然是"别管我"。
    /// </summary>
    Open = 10
}

/// <summary>
/// 这条通知是哪一类。
///
/// 【为什么需要它，而不是让每条通知自己带按钮文案】
/// 「知道了 / 今天别再提了」这两个按钮只对干预有意义；
/// 忘停保护要问的是「还在做吗」，按钮得是「还在做 / 已经停了」。
/// 同一个 Show 方法服务两种场合时，必须有一个参数告诉平台方画哪两个按钮——
/// 否则用户点「知道了」在他们看来是"我知道了"，程序却理解成"继续计时"。
/// </summary>
public enum NoticeKind
{
    /// <summary>
    /// 娱乐干预：刷某个应用太久，拦一句。
    ///
    /// 【AI 主动开口不再走这一种】以前早晨计划/晚间总结也套这套按钮，
    /// 结果一条总结上挂着「等 5 / 10 / 30 分钟」——那些按钮只对"拦截"有意义，
    /// 对一条纯消息等于四个假按钮。现在它们走 <see cref="Proactive"/>。
    /// </summary>
    Intervention = 0,

    /// <summary>忘停保护：这条日程已经连续计时太久了，问一句还在不在。</summary>
    RunawayTimer = 1,

    /// <summary>
    /// 日程前提醒：马上要开始的一件事。
    ///
    /// 【为什么它要单独一种】定稿 5.3 的按钮规则：左边永远"做一个动作"，右边永远"别管我"。
    /// 这一种的左边动作是**开始计时**（不是"知道了"），右边是「推后 10 分钟」——
    /// 用干预那套「知道了 / 今天别再提」在这里既不对，也会让"知道了"变成一次空点击。
    /// </summary>
    UpcomingTask = 2,

    /// <summary>
    /// 起身提醒：连续坐太久，提醒起来动一下。
    ///
    /// 【为什么单独一种】定稿把它划在"两条健康提醒"里（默认关）。
    /// 左边「起来走走」是做一个动作，右边「再坐 30 分钟」是别管我——
    /// 和日程前那套"开始 / 推后"同构，只是动作不同。
    /// </summary>
    Standup = 3,

    /// <summary>
    /// AI 主动开口：早晨计划、晚间总结、低完成率谈话、委托到点追问。
    ///
    /// 【为什么和干预分开（2026-12-04 修）】
    /// 这几种都是一段话，没有一个"拦截"可以被延后。套上干预的
    /// 「5 / 10 / 30 分钟」等于给用户四个按了没用的按钮；
    /// 而且四个按钮在系统通知那条窄带里会把字挤成两行（"等 5 分/钟"）。
    /// 现在只有两个：左边「打开」去读那句话，右边「知道了」收起。
    /// </summary>
    Proactive = 4,

    /// <summary>
    /// 到点没动：过了开始时间还没勾的事，先问一次（去处理一个列表）。
    ///
    /// 【为什么单独一种】它和 AI 主动开口的"一段话"不同：
    /// 标题/正文都由系统直接说事实（几件、哪几件），不请模型写；
    /// 按钮只有一个「去处理」——左边的动作是"带我去处理"，
    /// 没有"别管我"按钮，因为这条提醒在定稿里是"否（可提前豁免）"：
    /// 不想被问的条目，右滑跳过 / 改期就提前豁免了，不是整条关掉。
    /// </summary>
    Missed = 5
}
