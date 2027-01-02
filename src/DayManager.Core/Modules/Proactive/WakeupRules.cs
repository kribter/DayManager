using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Time;

namespace DayManager.Core.Modules.Proactive;

/// <summary>WP2 触发源类别（4 类确定性触发源，平时 0 token）。</summary>
public enum WakeupTriggerSource
{
    Event = 0,          // 事件触发（首次打开 / 全完成 / 计时停）
    ScheduledScan = 1,  // 定时扫库（PeriodicTimer 纯 SQL）
    PrecheckHook = 2,   // 预检钩子（Phase 2 扩展预留）
    GreetingDraw = 3    // 主动招呼抽签（一般作息内）
}

/// <summary>WP2 合并缓冲前的一条触发候选。</summary>
public sealed record WakeupCandidate(
    string FactKey,
    WakeupTriggerSource Source,
    PromiseUrgency Urgency,
    string Title,
    string Detail,
    DateTimeOffset CreatedAt,
    Guid? PromiseId = null,
    string? WhySource = null);

/// <summary>WP2 统一闸门的放行/拦截结果。</summary>
public enum WakeupGateDecision
{
    Allow = 0,
    BlockedAllPaused = 1,
    DeferredByDnd = 2,
    TrippedDailyLimit = 3,
    SkippedDuplicateFact = 4,
    DeferredChatBusy = 5,
    AllowFallbackOnly = 6 // 熔断超限时，强时效仍走本地模板兜底
}

/// <summary>WP2 闸门输入上下文。</summary>
public sealed record WakeupGateContext(
    DateTimeOffset Now,
    bool AllPromisesPaused,
    DateTimeOffset? DndUntil,
    int DailyAutoCallCount,
    int DailyAutoCallLimit,
    DateTimeOffset? LastUserMessageAt,
    bool IsUserTyping,
    IReadOnlySet<string> SeenFactKeys);

/// <summary>WP2 主动招呼冒泡上下文。</summary>
public sealed record GreetingContext(
    DateTimeOffset Now,
    TimeOnly WorkStart,
    TimeOnly WorkEnd,
    string? ForegroundAppId,
    AppKind? ForegroundAppRule,
    bool AlreadyFiredToday,
    int ConsecutiveIgnored,
    int DaysSinceLastGreeting,
    int JustFinishedFocusMinutes,
    int AwayDays,
    bool StayedUpLateWithFreeBlock,
    bool HasRecentCareTopic);

/// <summary>WP2 主动招呼冒泡判定结果。</summary>
public sealed record GreetingDecision(bool ShouldSpeak, string? ReasonTag, string SkipReason);

/// <summary>WP2 Phase 2 扩展预检钩子空挂接口。</summary>
public interface IWakeupPrecheckHook
{
    string HookId { get; }
    Task<IReadOnlyList<WakeupCandidate>> CheckAsync(DateTimeOffset now, CancellationToken ct = default);
}

/// <summary>
/// WakeupPipeline 核心纯规则（Phase 1 · WP2）：
/// 合并缓冲 / 统一闸门 / 强时效 30s 本地模板兜底 / 勿扰补发 / 自动静默 / 主动招呼冒泡。
/// </summary>
public static class WakeupRules
{
    /// <summary>默认每日后台主动调模型熔断上限（不含用户手动聊天）。</summary>
    public const int DefaultDailyAutoCallLimit = 30;

    /// <summary>强时效提醒模型响应超时阈值（秒）；超过直接走本地模板弹出。</summary>
    public const int StrongFallbackTimeoutSeconds = 30;

    /// <summary>合并缓冲窗口（秒）：2–5 秒内的多条候选合并为 1 批。</summary>
    public const int CoalesceWindowMinSeconds = 2;
    public const int CoalesceWindowMaxSeconds = 5;

    /// <summary>刚发消息防插队静默窗口（分钟）。</summary>
    public const int ChatBusyGraceMinutes = 2;

    /// <summary>周期性约定连续未回应或报错自动静默阈值。</summary>
    public const int AutoSilenceThreshold = 3;

    /// <summary>主动招呼连续未回应退避阈值（连续 3 次不回 → 每 3 天最多 1 次）。</summary>
    public const int GreetingBackoffThreshold = 3;
    public const int GreetingBackoffDays = 3;

    /// <summary>② 合并缓冲：将同一窗口内的候选按 fact_key 去重并合并为 1 批（绝不连弹）。</summary>
    public static List<WakeupCandidate> Coalesce(
        IEnumerable<WakeupCandidate> candidates,
        TimeSpan? window = null)
    {
        var maxSpan = window ?? TimeSpan.FromSeconds(CoalesceWindowMaxSeconds);
        var ordered = candidates.OrderBy(c => c.CreatedAt).ToList();
        if (ordered.Count == 0)
        {
            return ordered;
        }

        var anchor = ordered[0].CreatedAt;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<WakeupCandidate>();

        foreach (var c in ordered)
        {
            if (c.CreatedAt - anchor > maxSpan)
            {
                break;
            }

            if (seen.Add(c.FactKey))
            {
                merged.Add(c);
            }
        }

        return merged;
    }

    /// <summary>③ 统一闸门（Gatekeeper）。</summary>
    public static WakeupGateDecision EvaluateGate(WakeupCandidate candidate, WakeupGateContext ctx)
    {
        // 总暂停开关拦截一切（含强时效）
        if (ctx.AllPromisesPaused)
        {
            return WakeupGateDecision.BlockedAllPaused;
        }

        // fact_key 去重
        if (!string.IsNullOrWhiteSpace(candidate.FactKey) && ctx.SeenFactKeys.Contains(candidate.FactKey))
        {
            return WakeupGateDecision.SkippedDuplicateFact;
        }

        var isStrong = candidate.Urgency == PromiseUrgency.Strong;
        var limit = ctx.DailyAutoCallLimit > 0 ? ctx.DailyAutoCallLimit : DefaultDailyAutoCallLimit;
        var overLimit = ctx.DailyAutoCallCount >= limit;

        if (isStrong)
        {
            // 强时效不受 [勿扰] 拦截，也不受聊天防插队拦截；若触发每日熔断，仍允许走本地模板兜底
            return overLimit ? WakeupGateDecision.AllowFallbackOnly : WakeupGateDecision.Allow;
        }

        // 弱时效：检查 [勿扰]
        if (ctx.DndUntil is { } dndUntil && ctx.Now < dndUntil)
        {
            return WakeupGateDecision.DeferredByDnd;
        }

        // 弱时效：检查每日主动调模型熔断上限
        if (overLimit)
        {
            return WakeupGateDecision.TrippedDailyLimit;
        }

        // 弱时效：用户打字中或刚发消息 2 分钟内暂存防插队
        if (ctx.IsUserTyping
            || (ctx.LastUserMessageAt is { } lastMsg
                && ctx.Now >= lastMsg
                && (ctx.Now - lastMsg).TotalMinutes < ChatBusyGraceMinutes))
        {
            return WakeupGateDecision.DeferredChatBusy;
        }

        return WakeupGateDecision.Allow;
    }

    /// <summary>强时效提醒断网或 >30s 超时的本地模板兜底文案。</summary>
    public static string RenderStrongFallback(WakeupCandidate candidate)
    {
        var title = string.IsNullOrWhiteSpace(candidate.Title) ? "到点提醒" : candidate.Title.Trim();
        var detail = string.IsNullOrWhiteSpace(candidate.Detail) ? string.Empty : $"（{candidate.Detail.Trim()}）";
        return $"到点了：{title}{detail}";
    }

    /// <summary>[勿扰] 结束时将攒下的弱时效正事合并为 1 句补说。</summary>
    public static string RenderDndCatchupSummary(IReadOnlyList<WakeupCandidate> queued)
    {
        if (queued.Count == 0)
        {
            return string.Empty;
        }

        if (queued.Count == 1)
        {
            return $"刚才勿扰期间有一件事：{queued[0].Title}";
        }

        var parts = queued.Take(3).Select(q => q.Title.Trim()).ToList();
        var extra = queued.Count > 3 ? $" 等共 {queued.Count} 件" : string.Empty;
        return $"刚才勿扰期间攒下了这几件事：{string.Join("；", parts)}{extra}。";
    }

    /// <summary>周期性约定连续 3 次未回应 → 自动切入已静默。</summary>
    public static bool RecordIgnored(Promise promise)
    {
        if (!promise.IsRecurring)
        {
            return false;
        }

        promise.ConsecutiveIgnored++;
        if (promise.ConsecutiveIgnored >= AutoSilenceThreshold && !promise.IsSilenced)
        {
            promise.IsSilenced = true;
            return true;
        }

        return false;
    }

    /// <summary>周期性约定连续 3 次报错 → 自动切入已静默。</summary>
    public static bool RecordError(Promise promise)
    {
        if (!promise.IsRecurring)
        {
            return false;
        }

        promise.ConsecutiveErrors++;
        if (promise.ConsecutiveErrors >= AutoSilenceThreshold && !promise.IsSilenced)
        {
            promise.IsSilenced = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 平时主动招呼冒泡判定：
    /// 1) 一般作息内，一天最多 1 条；
    /// 2) 连续 3 次不回自动退避（每 3 天最多 1 次）；
    /// 3) 前提：当前未使用工作软件（调用 EntertainmentApps.Classify != AppKind.Work）；
    /// 4) 至少命中 1 个真实由头（刚结束 ≥90m 专注 / 连续 ≥2 天未打开 / 昨晚熬夜且今天有大块空档 / 近期近况呼应）。
    /// </summary>
    public static GreetingDecision EvaluateGreeting(GreetingContext ctx)
    {
        if (ctx.AlreadyFiredToday)
        {
            return new GreetingDecision(false, null, "today_limit");
        }

        var localTime = TimeOnly.FromDateTime(ctx.Now.LocalDateTime);
        if (!RestRoutineRules.IsWithinWorkHours(localTime, ctx.WorkStart, ctx.WorkEnd))
        {
            return new GreetingDecision(false, null, "outside_work_hours");
        }

        if (ctx.ConsecutiveIgnored >= GreetingBackoffThreshold
            && ctx.DaysSinceLastGreeting < GreetingBackoffDays)
        {
            return new GreetingDecision(false, null, "backoff");
        }

        // 硬前提：当前正在使用工作软件 → 100% 沉默
        if (!string.IsNullOrWhiteSpace(ctx.ForegroundAppId))
        {
            var kind = EntertainmentApps.Classify(ctx.ForegroundAppId, ctx.ForegroundAppRule);
            if (kind == AppKind.Work)
            {
                return new GreetingDecision(false, null, "in_work_app");
            }
        }

        if (ctx.JustFinishedFocusMinutes >= 90)
        {
            return new GreetingDecision(true, "focus_finished_90m", string.Empty);
        }

        if (ctx.AwayDays >= 2)
        {
            return new GreetingDecision(true, "away_2_days", string.Empty);
        }

        if (ctx.StayedUpLateWithFreeBlock)
        {
            return new GreetingDecision(true, "stayed_up_late_free_block", string.Empty);
        }

        if (ctx.HasRecentCareTopic)
        {
            return new GreetingDecision(true, "recent_care_topic", string.Empty);
        }

        return new GreetingDecision(false, null, "no_real_reason");
    }
}
