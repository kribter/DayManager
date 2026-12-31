namespace DayManager.Core.Modules.Timer;

/// <summary>忘停保护这一刻该做什么。</summary>
public enum RunawayAction
{
    /// <summary>什么都不用做。</summary>
    None = 0,

    /// <summary>该问他一句"还在做吗"。</summary>
    Ask = 1,

    /// <summary>问过了没人回答，且人不在电脑前，替他停表。</summary>
    AutoStop = 2,

    /// <summary>
    /// 问过了没人回答，但**他人在电脑前**——那就不替他停，重新计 4 小时。
    ///
    /// 【为什么这一档必须存在】
    /// 只看"没回答"就停表，会误伤真在做事的人：专注的时候通知根本不看。
    /// 而"没回答"和"人不在"是两件事——前者可能只是没抬头，后者有独立的证据
    /// （usage_sessions 里最后一次设备活动的时间）。
    /// 两条证据都指向不在，才停。
    /// </summary>
    Reset = 3
}

/// <summary>判断的全部输入。</summary>
public sealed record RunawayContext
{
    /// <summary>现在。</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>这一段计时的起点（Item.RunningSince）。</summary>
    public required DateTimeOffset SegmentStart { get; init; }

    /// <summary>
    /// 这一轮 4 小时从哪儿算起。为空表示从 SegmentStart 算。
    /// 他回答过"还在做"之后，它就是回答的那一刻。
    /// </summary>
    public DateTimeOffset? Checkpoint { get; init; }

    /// <summary>什么时候问过他。为空表示这一轮还没问。</summary>
    public DateTimeOffset? AskedAt { get; init; }

    /// <summary>
    /// 最后一次"他人在电脑前"的证据（usage_sessions 里最后一条的 EndAt）。
    /// 为空表示不知道（没有采集数据），这时不拿它当判据。
    /// </summary>
    public DateTimeOffset? LastActivityAt { get; init; }
}

/// <summary>
/// 忘停保护的全部判断：什么时候问、什么时候替他停。
///
/// 【为什么这段判断要放 Core，而不是写在客户端的定时器里】
/// 和「AI 主动开口」同一个理由：这是这个功能里唯一有资格叫"逻辑"的部分，
/// 而它的触发条件是按小时算的。写在客户端里就只能靠在真机上挂四个小时去验一次——
/// 做成纯函数，冒烟测试能把时钟拨到 4 小时、4 小时零 9 分、4 小时零 11 分，
/// 几毫秒全部验完。
/// </summary>
public static class RunawayDecider
{
    /// <summary>连续计时超过多久算"忘了停"。</summary>
    public const int RunawayHours = 4;

    /// <summary>问他之后等多久没回应就替他停。</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    /// <summary>"4 小时"的时长形式。</summary>
    public static readonly TimeSpan RunawayAfter = TimeSpan.FromHours(RunawayHours);

    /// <summary>
    /// 多久没有设备活动，就认为人已经不在电脑前。
    ///
    /// 【为什么是 30 分钟而不是 3 分钟】
    /// 采集器那边判断"人在不在"用的是 3 分钟（它要精确切分会话）。
    /// 这里问的是另一件事："他是不是已经离开这张桌子了"。
    /// 看视频、读文档、接个电话都会有十几分钟不碰键鼠，
    /// 用 3 分钟会把"人在看长视频"判成"人走了"，然后替他停掉一个真的在走的表。
    /// 宁可少停一次，也不要冤枉一次——停错了是丢他的真实记录。
    /// </summary>
    public static readonly TimeSpan AwayThreshold = TimeSpan.FromMinutes(30);

    /// <summary>这一轮 4 小时从什么时候算起。</summary>
    public static DateTimeOffset CheckpointOf(RunawayContext ctx) => ctx.Checkpoint ?? ctx.SegmentStart;

    /// <summary>
    /// 他这会儿是不是不在电脑前。
    ///
    /// 【为什么"没有采集数据"也当成不在】
    /// 采集不可用（平台不支持、被关掉、刚启动还没采样）时，
    /// 我们拿不到任何"他在"的证据。这种情况下按"不在"处理，
    /// 因为忘停保护要防的是"数据被写坏"，而没有任何在的证据时，
    /// 一段走了 4 小时的记录更可能是假的。
    /// </summary>
    public static bool IsAway(RunawayContext ctx) =>
        ctx.LastActivityAt is not { } last || ctx.Now - last >= AwayThreshold;

    /// <summary>判断这一刻该干什么。</summary>
    public static RunawayAction Decide(RunawayContext ctx)
    {
        if (ctx.AskedAt is { } askedAt)
        {
            // 问过了：等的是回答，不是等时间自己过去。
            if (ctx.Now - askedAt < Grace)
            {
                return RunawayAction.None;
            }

            // 没人回答时，才轮到"人到底在不在"这条独立证据。
            return IsAway(ctx) ? RunawayAction.AutoStop : RunawayAction.Reset;
        }

        return ctx.Now - CheckpointOf(ctx) >= RunawayAfter
            ? RunawayAction.Ask
            : RunawayAction.None;
    }

    /// <summary>
    /// 自动停表该记到哪个时刻。
    ///
    /// 【为什么是"4 小时那一刻"，不是"现在"】
    /// 问他之后到没人回应为止，这中间那 10 分钟同样没有任何证据说明他在做事。
    /// 停在 4 小时那一刻，账上多出来的最多是一段本来就该被质疑的时间；
    /// 停在"现在"则会再多记 10 分钟——而这段恰恰是最确定不在的时间。
    /// </summary>
    public static DateTimeOffset AutoStopAt(RunawayContext ctx) => CheckpointOf(ctx) + RunawayAfter;
}
