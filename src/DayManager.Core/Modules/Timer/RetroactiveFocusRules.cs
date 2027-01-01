using DayManager.Core.Entities;

namespace DayManager.Core.Modules.Timer;

/// <summary>WP4 零摩擦补录轻 Toast 的判定结果。</summary>
public sealed record RetroactiveFocusOffer(
    Guid ItemId,
    string ItemTitle,
    int SuggestedMinutes,
    string ToastText,
    int AutoDismissSeconds = 5);

/// <summary>
/// 0 分钟任务勾完成时的零摩擦补录纯规则（Phase 1 · WP4）：
/// 勾掉一条 0 分钟任务且检测到刚才有一段连续工作应用活跃 → 出 5 秒轻 Toast 询问是否记上，不点自动消失。
/// </summary>
public static class RetroactiveFocusRules
{
    public const int MinWorkMinutesToOffer = 10;
    public const int MaxGapMinutesSinceWorkEnded = 15;
    public const int ToastDurationSeconds = 5;

    public static RetroactiveFocusOffer? Evaluate(
        Item completedItem,
        int recentContinuousWorkMinutes,
        DateTimeOffset? recentWorkEndedAt,
        DateTimeOffset now)
    {
        // 只对 0 分钟且当前未在计时的任务触发
        if ((completedItem.ActualMinutes ?? 0) > 0 || completedItem.RunningSince is not null)
        {
            return null;
        }

        if (recentContinuousWorkMinutes < MinWorkMinutesToOffer)
        {
            return null;
        }

        if (recentWorkEndedAt is { } ended && (now - ended).TotalMinutes > MaxGapMinutesSinceWorkEnded)
        {
            return null;
        }

        return new RetroactiveFocusOffer(
            completedItem.Id,
            completedItem.Title,
            recentContinuousWorkMinutes,
            $"刚才专注了约 {recentContinuousWorkMinutes} 分钟，要记到「{completedItem.Title}」上吗？",
            ToastDurationSeconds);
    }
}
