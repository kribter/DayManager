using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Infrastructure;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Proactive;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Time;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Proactive;

/// <summary>
/// Phase 1.5 · W1 后台主动引擎闭环循环：
/// 使用 PeriodicTimer 定时串联：
/// 1) 每日记忆生命周期巡检（MemoryRepository.RunLifecycleMaintenanceAsync）；
/// 2) 勿扰到期瞬间合并补发（FlushDndQueue）；
/// 3) 到期约定 + 前台工作软件判定（工作软件前台时平时主动招呼 100% 沉默）→ WakeupPipeline（强提醒离线本地模板兜底）；
/// 4) 周日晚自动触发周日回顾与「足迹」写入（SundayReviewService）；
/// 5) 投递 WindowsNotifier 系统通知并广播 ProactiveSpokeMessage 刷新对话页。
/// </summary>
public sealed class CompanionBackgroundService : IDisposable
{
    public const string SundayReviewLastWeekKey = "proactive.sunday_review.last_week";
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    private readonly PromiseRepository _promises;
    private readonly MemoryRepository _memories;
    private readonly PolicyRepository _policy;
    private readonly ChatRepository _chat;
    private readonly ApiClient _api;
    private readonly BackendGuard _guard;
    private readonly DayClock _clock;
    private readonly ICurrentUsageSource? _usageSource;
    private readonly IInterventionNotifier? _notifier;
    private readonly DayManager.Data.Modules.Time.UsageRepository? _usage;

    private CancellationTokenSource? _cts;
    private DateOnly? _lastMaintenanceDay;
    private int _running;

    public CompanionBackgroundService(
        PromiseRepository promises,
        MemoryRepository memories,
        PolicyRepository policy,
        ChatRepository chat,
        ApiClient api,
        BackendGuard guard,
        DayClock clock,
        ICurrentUsageSource? usageSource = null,
        IInterventionNotifier? notifier = null,
        DayManager.Data.Modules.Time.UsageRepository? usage = null)
    {
        _promises = promises;
        _memories = memories;
        _policy = policy;
        _chat = chat;
        _api = api;
        _guard = guard;
        _clock = clock;
        _usageSource = usageSource;
        _notifier = notifier;
        _usage = usage;
    }

    /// <summary>判定当前前台是否处于工作软件（工作软件前台时，平时主动招呼 100% 沉默）。</summary>
    public bool IsWorkingAppForeground()
    {
        var cur = _usageSource?.Current;
        if (cur is null) return false;
        return EntertainmentApps.Classify(cur.AppId, null) == AppKind.Work;
    }

    public void Start()
    {
        if (_cts is not null) return;
        _notifier?.Initialize();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(FirstDelay, ct);
                await RunTickAsync(ct: ct);

                using var timer = new PeriodicTimer(PollInterval);
                while (await timer.WaitForNextTickAsync(ct))
                {
                    await RunTickAsync(ct: ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                CrashLogger.Write("CompanionBackgroundService 轮询异常", ex);
            }
        }, ct);
    }

    /// <summary>执行一轮后台巡检（公开供冒烟测试与手动验证调用）。</summary>
    public async Task RunTickAsync(DateTimeOffset? nowOverride = null, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;

        try
        {
            var now = nowOverride ?? DateTimeOffset.Now;
            var today = _clock.Resolve(now);

            // 1. 每日记忆生命周期到期巡检（每天一次）
            if (_lastMaintenanceDay != today)
            {
                await _memories.RunLifecycleMaintenanceAsync(now, ct);
                _lastMaintenanceDay = today;
            }

            // 2. 勿扰到期瞬间：若队列非空且已过 DndUntil，立刻触发合并补发 1 条
            var dndRaw = await _policy.GetRawAsync(PolicyKeys.DndUntil, ct);
            var queuedRaw = await _policy.GetRawAsync(PolicyKeys.WakeupDndQueue, ct);
            var dndExpiredWithQueue = !string.IsNullOrWhiteSpace(queuedRaw)
                && queuedRaw.Trim() != "[]"
                && (!DateTimeOffset.TryParse(dndRaw, out var dndUntil) || now >= dndUntil);

            // 3. 收集到期约定候选
            var candidates = new List<WakeupCandidate>();
            var activePromises = await _promises.GetActiveAsync(ct);
            foreach (var p in activePromises)
            {
                if (p.DueAt is null || p.DueAt > now) continue;
                if (p.LastTriggeredAt is { } last && (now - last) < TimeSpan.FromMinutes(30)) continue;

                candidates.Add(new WakeupCandidate(
                    FactKey: $"promise:{p.Id}:{p.DueAt:yyyyMMddHHmm}",
                    Source: WakeupTriggerSource.ScheduledScan,
                    Urgency: p.Urgency,
                    Title: p.Content,
                    Detail: string.IsNullOrWhiteSpace(p.ActionRule) ? p.Content : p.ActionRule,
                    CreatedAt: now,
                    PromiseId: p.Id,
                    WhySource: "约定到期"));
            }

            // 前台工作软件判定：工作软件前台时，平时主动招呼 100% 沉默
            var workingFg = IsWorkingAppForeground();
            if (!workingFg && candidates.Count == 0 && !dndExpiredWithQueue)
            {
                var lastGreeting = await _policy.GetRawAsync(PolicyKeys.GreetingLastDay, ct);
                var todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var ignored = await _policy.GetIntAsync(PolicyKeys.GreetingConsecutiveIgnored, 0, ct);
                var daysSinceLast = DateOnly.TryParse(lastGreeting, out var lastDay)
                    ? today.DayNumber - lastDay.DayNumber
                    : 99;
                var workStartRaw = await _policy.GetRawAsync(PolicyKeys.WorkHoursStart, ct);
                var workEndRaw = await _policy.GetRawAsync(PolicyKeys.WorkHoursEnd, ct);
                List<DayManager.Core.Entities.AiMemory>? routineMemories = null;
                List<NightActivitySample>? routineSamples = null;
                if (RestRoutineRules.IsAutoOrUnset(workStartRaw) || RestRoutineRules.IsAutoOrUnset(workEndRaw))
                {
                    routineMemories = await _memories.GetAllAsync(ct);
                    if (_usage is not null)
                    {
                        routineSamples = await _usage.GetRecentRoutineSamplesAsync(today, 7, ct);
                    }
                }
                var routine = RestRoutineRules.Resolve(workStartRaw, workEndRaw, routineMemories, routineSamples);
                var workStart = routine.WorkStart;
                var workEnd = routine.WorkEnd;
                var cur = _usageSource?.Current;
                var decision = WakeupRules.EvaluateGreeting(new GreetingContext(
                    Now: now,
                    WorkStart: workStart,
                    WorkEnd: workEnd,
                    ForegroundAppId: cur?.AppId,
                    ForegroundAppRule: null,
                    AlreadyFiredToday: lastGreeting == todayStr,
                    ConsecutiveIgnored: ignored,
                    DaysSinceLastGreeting: daysSinceLast,
                    JustFinishedFocusMinutes: 0,
                    AwayDays: 0,
                    StayedUpLateWithFreeBlock: false,
                    HasRecentCareTopic: false));
                if (decision.ShouldSpeak)
                {
                    await _policy.SetAsync(PolicyKeys.GreetingLastDay, todayStr, PolicySource.System, "主动招呼日期记录", ct);
                }
            }

            if (candidates.Count > 0 || dndExpiredWithQueue)
            {
                var backendReady = (await _guard.EnsureAsync(cancellationToken: ct)).Ok;
                if (backendReady)
                {
                    var res = await _api.WakeupAsync(candidates, flushDndOnly: candidates.Count == 0 && dndExpiredWithQueue, ct);
                    if (res.Ok && ((!string.Equals(res.Decision, "silent", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(res.Message))
                                   || (res.CircuitTripped && !string.IsNullOrWhiteSpace(res.Message))))
                    {
                        DeliverNoticeAndRefreshChat(res.Message);
                    }
                    else if (!res.Ok)
                    {
                        await DeliverStrongOfflineFallbackIfAnyAsync(candidates, now, ct);
                    }
                }
                else
                {
                    await DeliverStrongOfflineFallbackIfAnyAsync(candidates, now, ct);
                }
            }

            // 3.5 Phase 2 · P2-2：运行全部已启用的 L1 扩展 0-token 预检钩子（无变化 0 次模型调用）
            var precheckBackend = await _guard.EnsureAsync(cancellationToken: ct);
            if (precheckBackend.Ok)
            {
                var preRes = await _api.RunPrecheckAsync(ct);
                if (preRes.Ok && !string.Equals(preRes.Decision, "silent", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(preRes.Message))
                {
                    DeliverNoticeAndRefreshChat(preRes.Message);
                }
            }

            // 4. 周日晚自动触发周日回顾与「足迹」写入（每周一次）
            if (now.LocalDateTime.DayOfWeek == DayOfWeek.Sunday && now.LocalDateTime.Hour >= 20)
            {
                var isoWeek = $"{ISOWeek.GetYear(now.LocalDateTime)}-W{ISOWeek.GetWeekOfYear(now.LocalDateTime):D2}";
                var lastWeek = await _policy.GetRawAsync(SundayReviewLastWeekKey, ct);
                if (!string.Equals(lastWeek, isoWeek, StringComparison.Ordinal))
                {
                    var backendReady = (await _guard.EnsureAsync(cancellationToken: ct)).Ok;
                    if (backendReady)
                    {
                        var review = await _api.RunSundayReviewAsync(ct);
                        if (review.Ok)
                        {
                            await _policy.SetAsync(SundayReviewLastWeekKey, isoWeek, PolicySource.System, "周日回顾已完成", ct);
                            if (review.Triggered && !string.IsNullOrWhiteSpace(review.SummaryText))
                            {
                                DeliverNoticeAndRefreshChat(review.SummaryText);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("CompanionBackgroundService 单轮巡检失败", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task DeliverStrongOfflineFallbackIfAnyAsync(
        IReadOnlyList<WakeupCandidate> candidates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var strong = candidates.FirstOrDefault(c => c.Urgency == PromiseUrgency.Strong);
        if (strong is null) return;

        var fallbackText = WakeupRules.RenderStrongFallback(strong);
        await _chat.AddAsync(
            DayManager.Core.Entities.ChatMessage.RoleAssistant,
            fallbackText,
            ct: ct,
            whyRefJson: $"{{\"source\":\"StrongOfflineFallback\",\"title\":\"{strong.Title.Replace("\"", "'")}\"}}");

        if (strong.PromiseId is { } pid)
        {
            await _promises.MarkTriggeredAsync(pid, now, ct);
        }

        DeliverNoticeAndRefreshChat(fallbackText);
    }

    private void DeliverNoticeAndRefreshChat(string message)
    {
        _notifier?.Show("ai.companion", "小屿", message, NoticeKind.Proactive);
        WeakReferenceMessenger.Default.Send(new ProactiveSpokeMessage());
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
