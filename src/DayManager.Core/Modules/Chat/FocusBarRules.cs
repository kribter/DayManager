using DayManager.Core.Common;

namespace DayManager.Core.Modules.Chat;

/// <summary>焦点条卡片类型（数字越小优先级越高）。</summary>
public enum FocusCardKind
{
    /// <summary>① 正在计时（永远第 1 位，[暂停] [完成]）。</summary>
    RunningTimer = 0,

    /// <summary>② 异常 / 待确认提案（[去重连] / [看方案] [忽略]）。</summary>
    AlertOrProposal = 1,

    /// <summary>③ 断点接力（昨晚做了 N 分钟停下的未完成任务，过当天 04:00 日界自动收走）。</summary>
    BreakpointRelay = 2
}

/// <summary>焦点条单张卡片。</summary>
public sealed record FocusCardItem(
    string Id,
    FocusCardKind Kind,
    string Title,
    string Subtitle,
    string PrimaryActionText,
    string SecondaryActionText,
    Guid? RelatedItemId = null,
    DateTimeOffset? StoppedAt = null);

/// <summary>焦点条布局结果（最多展示 2 张，超出折叠 +N）。</summary>
public sealed record FocusBarLayout(
    IReadOnlyList<FocusCardItem> VisibleCards,
    int OverflowCount)
{
    public bool IsVisible => VisibleCards.Count > 0;
    public bool HasOverflow => OverflowCount > 0;
    public string OverflowText => OverflowCount > 0 ? $"+{OverflowCount} 条待处理" : string.Empty;
}

/// <summary>
/// 顶部「焦点条」纯规则（Phase 1 · WP3）：
/// - 平时高度为 0（无卡时隐藏）；
/// - 最多同时显示 2 张，超出折叠 +N；
/// - 优先级：① 正在计时 > ② 异常/待确认提案 > ③ 断点接力；
/// - 断点接力卡过了当天 04:00 日界自动收走，不跨多日反复挂着。
/// </summary>
public static class FocusBarRules
{
    public const int MaxVisibleCards = 2;
    public const int DefaultRelayDayStartHour = 4;

    /// <summary>判断一张断点接力卡在 now 时刻是否已过期（过了次日 04:00 日界自动收走）。</summary>
    public static bool IsBreakpointRelayExpired(
        DateTimeOffset stoppedAt,
        DateTimeOffset now,
        int dayStartHour = DefaultRelayDayStartHour)
    {
        var stoppedDay = DayBoundary.Resolve(stoppedAt, dayStartHour);
        var currentDay = DayBoundary.Resolve(now, dayStartHour);

        // 昨晚停下的任务在「次日」当天有效；再过次日 04:00（currentDay > stoppedDay + 1 天）自动收走
        // 若停下时间本身就早于昨天，直接过期。
        return currentDay > stoppedDay.AddDays(1);
    }

    /// <summary>过滤过期断点接力卡、按优先级排序并裁至最多 2 张。</summary>
    public static FocusBarLayout BuildLayout(
        IEnumerable<FocusCardItem> rawCards,
        DateTimeOffset now,
        int dayStartHour = DefaultRelayDayStartHour)
    {
        var valid = rawCards
            .Where(c => c.Kind != FocusCardKind.BreakpointRelay
                        || c.StoppedAt is null
                        || !IsBreakpointRelayExpired(c.StoppedAt.Value, now, dayStartHour))
            .OrderBy(c => (int)c.Kind)
            .ToList();

        if (valid.Count == 0)
        {
            return new FocusBarLayout(Array.Empty<FocusCardItem>(), 0);
        }

        var visible = valid.Take(MaxVisibleCards).ToList();
        var overflow = Math.Max(0, valid.Count - MaxVisibleCards);
        return new FocusBarLayout(visible, overflow);
    }
}
