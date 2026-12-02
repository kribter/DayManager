namespace DayManager.Core.Timing;

/// <summary>忘停保护这一刻该做什么。</summary>
public enum RunawayAction
{
    /// <summary>什么都不用做。</summary>
    None = 0,

    /// <summary>该问他一句"还在做吗"。</summary>
    Ask = 1,

    /// <summary>问过了没人回答，替他停表。</summary>
    AutoStop = 2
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

    /// <summary>这一轮 4 小时从什么时候算起。</summary>
    public static DateTimeOffset CheckpointOf(RunawayContext ctx) => ctx.Checkpoint ?? ctx.SegmentStart;

    /// <summary>判断这一刻该干什么。</summary>
    public static RunawayAction Decide(RunawayContext ctx)
    {
        if (ctx.AskedAt is { } askedAt)
        {
            // 问过了：等的是回答，不是等时间自己过去。
            return ctx.Now - askedAt >= Grace ? RunawayAction.AutoStop : RunawayAction.None;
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
