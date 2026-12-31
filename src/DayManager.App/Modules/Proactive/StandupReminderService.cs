using System.Globalization;
using DayManager.App.Infrastructure;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;

namespace DayManager.App.Modules.Proactive;

/// <summary>
/// 起身提醒：连续在电脑前坐太久，弹一句「起来走走」。
///
/// 【为什么默认关】定稿把它划在"两条健康提醒"里，而健康提醒默认关：
/// 它管的是身体，不是他交代的事。开着不管、关着也不影响任何功能。
///
/// 【为什么用"连续前台时长"而不是"今天用了多久"】
/// 今天累计 6 小时可能是分三次、每次两小时——那没问题。
/// 连续坐 90 分钟才是真正需要动的信号，也是唯一值得打扰一次的时刻。
///
/// 【为什么不沿用干预引擎】干预的对象是**娱乐应用**（拦逃避），
/// 起身提醒的对象是**整个人在不在椅子上**，和工作、娱乐无关。
/// 塞进干预会把它变成"又在管我玩手机"，两件事搅在一起两头都不准。
/// </summary>
public sealed class StandupReminderService : IDisposable
{
    /// <summary>检查间隔。和别的后台服务同一节奏。</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>启动后先等一会儿：别和开机那一串初始化抢。</summary>
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(50);

    /// <summary>默认阈值（分钟）。</summary>
    public const int DefaultThresholdMinutes = 90;

    private const string NoticeTag = "standup";

    private readonly UsageRepository _usage;
    private readonly PolicyRepository _policy;
    private readonly IInterventionNotifier? _notifier;

    private System.Threading.Timer? _timer;
    private int _running;
    private bool _disposed;

    /// <summary>
    /// 该不该开口的判定（同一次久坐只说一次 + 「再坐 30 分钟」到点前不再说）。
    ///
    /// 【2026-12-14】以前这里自己拿 `_lastFiredAt` 做 `30 - 默认阈值` 的算术，
    /// 和判定用的配置阈值对不上：设 60 分钟时点完「再坐 30 分钟」下一分钟就再弹。
    /// 现在状态机在 Core（<see cref="StandupGate"/>），这里只负责读时长、弹通知、记账。
    /// </summary>
    private readonly StandupGate _gate = new();

    public StandupReminderService(
        UsageRepository usage,
        PolicyRepository policy,
        IInterventionNotifier? notifier = null)
    {
        _usage = usage;
        _policy = policy;
        _notifier = notifier;

        if (_notifier is not null)
        {
            _notifier.Invoked += OnInvoked;
        }
    }

    public void Start()
    {
        if (_disposed || _timer is not null)
        {
            return;
        }

        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstDelay, CheckInterval);
    }

    public async Task CheckAsync()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await CheckCoreAsync();
        }
        catch (Exception ex)
        {
            // 定时器回调里抛出去会变成未观察异常。健康提醒失败不需要用户知道。
            CrashLogger.Write("起身提醒检查", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task CheckCoreAsync()
    {
        var enabled = await _policy.GetBoolAsync(PolicyKeys.StandupEnabled, false);

        if (!enabled)
        {
            return;
        }

        var threshold = await _policy.GetIntAsync(PolicyKeys.StandupMinutes, DefaultThresholdMinutes);
        if (threshold <= 0)
        {
            threshold = DefaultThresholdMinutes;
        }

        var now = DateTimeOffset.Now;
        var continuous = await _usage.GetContinuousForegroundMinutesAsync(now);

        // 判定全在 Core 的状态机里：离开过 → 重置；「再坐 30 分钟」没到点 → 不说；
        // 同一次久坐已经说过 → 不说。这里不再自己做任何阈值算术。
        if (!_gate.ShouldFire(continuous, threshold, now))
        {
            return;
        }

        var shown = _notifier?.Show(
            NoticeTag,
            $"已经连续坐了 {continuous / 60.0:0.#} 小时",
            "起来动一下，倒杯水。这一句不用回。",
            NoticeKind.Standup) ?? false;

        if (shown)
        {
            // 真弹出来了才记账；没弹成功下一分钟还会再试。
            _gate.OnFired(now);
        }
    }

    private void OnInvoked(string appId, NoticeAction action)
    {
        if (!string.Equals(appId, NoticeTag, StringComparison.Ordinal))
        {
            return;
        }

        // 「再坐 30 分钟」：记一个明确的"最早再提醒时刻"，不另排定时器。
        // 【2026-12-14 修】旧写法把"上次提醒时刻"往前挪 `30 - 默认阈值` 分钟，
        // 判定时又拿**配置阈值**去比——两套数一混，设 60 就变成一分钟后立刻再弹。
        if (action == NoticeAction.Later30)
        {
            _gate.OnSnooze(DateTimeOffset.Now);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer?.Dispose();
        _timer = null;

        if (_notifier is not null)
        {
            _notifier.Invoked -= OnInvoked;
        }
    }
}
