using System;

namespace DayManager.Core.Modules.Proactive;

/// <summary>
/// 起身提醒的状态机：什么时候该开口、什么时候该闭嘴。
///
/// 【为什么把它从 <c>StandupReminderService</c> 里抽出来】
/// 2026-12-14 用户报了一个 bug：点「再坐 30 分钟」之后没多久又弹一次。
/// 根因是服务里把「上次提醒时刻」和「再坐 30 分钟」挤在同一个字段上，
/// 一边用配置阈值做减法（`AddMinutes(30 - DefaultThresholdMinutes)`），
/// 一边又拿配置阈值去比——阈值设 60 时，点完按钮下一分钟就再次满足条件。
/// 默认 90 时恰好对，所以平时躲着不显形。
///
/// 这类「时间到了没有」的判定放在界面/服务里就没法自动验证（要真坐 90 分钟）。
/// 抽成不碰库、不碰通知、不碰系统时钟的纯状态机之后，
/// 冒烟里换个时间点就能把 60 / 90 / 120 三档和「再坐 30 分钟」全走一遍。
///
/// 【两件事分开存】
/// - `_lastFiredAt`：这次连续久坐已经提醒过了吗？——提醒一次就够，
///   要等他真的离开过（连续段断了）才重置；
/// - `_snoozedUntil`：他点了「再坐 30 分钟」——到点之前都不许再弹。
///   **不参与任何与阈值有关的算术**，就是"最早可以再提醒的时刻"。
/// </summary>
public sealed class StandupGate
{
    /// <summary>「再坐 30 分钟」要等多久。</summary>
    public const int SnoozeMinutes = 30;

    private DateTimeOffset? _lastFiredAt;
    private DateTimeOffset? _snoozedUntil;

    /// <summary>此刻该不该弹起身提醒。会顺带处理"离开过 → 重置"。</summary>
    /// <param name="continuousMinutes">当前连续前台时长（分钟）。</param>
    /// <param name="thresholdMinutes">用户设的阈值（分钟）。</param>
    /// <param name="now">当前时刻。</param>
    public bool ShouldFire(int continuousMinutes, int thresholdMinutes, DateTimeOffset now)
    {
        // 连续段断了：这次久坐结束，下次久坐重新算。
        if (continuousMinutes < thresholdMinutes)
        {
            OnBreak();
            return false;
        }

        // 点了「再坐 30 分钟」：到点之前一律不弹；到点后即使这次久坐已经说过，也再提醒一次。
        if (_snoozedUntil is { } until)
        {
            return now >= until;
        }

        // 同一次连续久坐只说一次。
        return _lastFiredAt is null;
    }

    /// <summary>真的弹出来了之后调（没弹成功就别记账，下一分钟还会再试）。</summary>
    public void OnFired(DateTimeOffset now)
    {
        _lastFiredAt = now;
        _snoozedUntil = null;
    }

    /// <summary>他点了「再坐 30 分钟」。</summary>
    public void OnSnooze(DateTimeOffset now)
    {
        _snoozedUntil = now.AddMinutes(SnoozeMinutes);
    }

    /// <summary>他离开过（连续段断了）：两个状态都清掉，下次久坐从头开始。</summary>
    public void OnBreak()
    {
        _lastFiredAt = null;
        _snoozedUntil = null;
    }
}
