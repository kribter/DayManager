using DayManager.Core.Enums;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Profile;

/// <summary>
/// 容量校准的「落地」部分：读策略 / 取样本 / 调 <see cref="CapacityCalibration"/> / 写回策略。
///
/// 【判定为什么不在这个类里】
/// 样本够不够、15% 封顶、手动锚点到期、一周一次——这些规则都在 Core 的纯函数里，
/// 冒烟能直接验。这里只做"读库 → 把值交给它 → 按结论写库"这三步。
///
/// 【什么时候跑】
/// 启动时跑一次（<c>MauiProgram.StartCapacityCalibration</c>）。
/// 校准本来就是"最多一周一次"，没必要定时器；而"周一调"在这里落成
/// 「本周（周一起算）第一次运行时调」——没打开电脑的那天不会补，但本周内第一次打开就会。
/// </summary>
public sealed class CapacityCalibrationService
{
    private readonly ItemRepository _items;
    private readonly PolicyRepository _policy;
    private readonly DayClock _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CapacityCalibrationService(ItemRepository items, PolicyRepository policy, DayClock clock)
    {
        _items = items;
        _policy = policy;
        _clock = clock;
    }

    /// <summary>跑一次校准（如果该跑的话）。返回本次结论，方便日志/排查。</summary>
    public async Task<CapacityDecision?> RunIfDueAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
        {
            return null;
        }

        try
        {
            var today = _clock.Today;
            var current = await _policy.GetIntAsync(PolicyKeys.BalanceDailyMinutes, 0);

            // 还没问过容量 / 固定不自动调 / 上一次"到期询问"还没回答 → 不跑。
            if (current <= 0
                || await _policy.GetCapacityFixedAsync(ct)
                || await _policy.GetCapacityAskPendingAsync(ct) is not null)
            {
                return null;
            }

            var manual = await _policy.GetCapacityManualMinutesAsync(ct);
            var until = await _policy.GetCapacityManualUntilAsync(ct);
            var last = await _policy.GetCapacityLastCalibratedAsync(ct);

            var from = today.AddDays(-CapacityCalibration.WindowDays);
            var to = today.AddDays(-1);

            var raw = await _items.GetCompletedActualMinutesByDayAsync(from, to, _clock.StartHour, ct);
            var days = raw.Select(x => new CapacityDay(x.Day, x.Minutes)).ToList();

            var decision = CapacityCalibration.Decide(new CapacityInput(
                today,
                current,
                manual > 0 ? manual : null,
                until,
                Fixed: false,
                last,
                days));

            await ApplyAsync(today, decision, ct);
            return decision;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 「到期问一句」的两种回答：
    /// - 改成新的（accept）：把容量改成校准出的目标值；
    /// - 保持原样（keep）：容量不动，只是恢复自动。
    /// 两种都清掉手动锚点与待问项。
    /// </summary>
    public async Task AnswerPendingAsync(bool accept, CancellationToken ct = default)
    {
        var pending = await _policy.GetCapacityAskPendingAsync(ct);
        var today = _clock.Today;

        if (pending is { } p)
        {
            if (accept)
            {
                await _policy.SetAsync(
                    PolicyKeys.BalanceDailyMinutes,
                    p.Target.ToString(),
                    PolicySource.System,
                    "容量校准：用户接受到期后的新值",
                    ct);
            }
        }

        await ClearManualAnchorAsync(ct);
        await _policy.SetAsync(PolicyKeys.CapacityAskPending, string.Empty, PolicySource.System, "容量校准：已回答到期询问", ct);
        await _policy.SetAsync(
            PolicyKeys.CapacityLastCalibrated,
            today.ToString("yyyy-MM-dd"),
            PolicySource.System,
            "容量校准：已回答到期询问",
            ct);
    }

    /// <summary>
    /// 用户在设置里亲手改容量（"一天大概几小时能做事"）。
    /// 同时记成手动锚点 + 期限；清掉待问项。
    /// </summary>
    /// <param name="minutes">新的容量（分钟）。</param>
    /// <param name="until">期限（含当天）；null = 不设期限（长期）。</param>
    public async Task SetManualAsync(int minutes, DateOnly? until, CancellationToken ct = default)
    {
        var today = _clock.Today;
        var anchorMinutes = Math.Clamp(minutes, 30, 24 * 60);
        var anchorUntil = until ?? today.AddYears(10);

        await _policy.SetAsync(
            PolicyKeys.BalanceDailyMinutes,
            anchorMinutes.ToString(),
            PolicySource.User,
            "用户在设置里改了「一天大概几小时能做事」",
            ct);

        await _policy.SetAsync(
            PolicyKeys.CapacityManualMinutes,
            anchorMinutes.ToString(),
            PolicySource.User,
            "手动容量锚点",
            ct);

        await _policy.SetAsync(
            PolicyKeys.CapacityManualUntil,
            anchorUntil.ToString("yyyy-MM-dd"),
            PolicySource.User,
            "手动容量锚点的期限",
            ct);

        await _policy.SetAsync(PolicyKeys.CapacityAskPending, string.Empty, PolicySource.User, "改了容量，作废旧询问", ct);
    }

    /// <summary>切「固定，不自动调」。开的时候把待问项也清掉（既然不自动调，就没什么好问的）。</summary>
    public async Task SetFixedAsync(bool value, CancellationToken ct = default)
    {
        await _policy.SetAsync(
            PolicyKeys.CapacityFixed,
            value ? "true" : "false",
            PolicySource.User,
            value ? "用户选了「固定，不自动调」" : "用户恢复了自动校准",
            ct);

        if (value)
        {
            await _policy.SetAsync(PolicyKeys.CapacityAskPending, string.Empty, PolicySource.User, "固定不自动调，清掉待问项", ct);
        }
    }

    private async Task ApplyAsync(DateOnly today, CapacityDecision decision, CancellationToken ct)
    {
        switch (decision.Outcome)
        {
            case CapacityOutcome.Applied:
                await _policy.SetAsync(
                    PolicyKeys.BalanceDailyMinutes,
                    decision.EffectiveMinutes.ToString(),
                    PolicySource.System,
                    decision.Reason,
                    ct);

                if (decision.ClearManualAnchor)
                {
                    await ClearManualAnchorAsync(ct);
                }

                break;

            case CapacityOutcome.Ask:
                await _policy.SetAsync(
                    PolicyKeys.CapacityAskPending,
                    $"{{\"old\":{decision.AskOldMinutes},\"target\":{decision.AskTargetMinutes}}}",
                    PolicySource.System,
                    decision.Reason,
                    ct);
                break;
        }

        if (decision.SetLastCalibrated)
        {
            await _policy.SetAsync(
                PolicyKeys.CapacityLastCalibrated,
                today.ToString("yyyy-MM-dd"),
                PolicySource.System,
                decision.Reason ?? "容量校准",
                ct);
        }
    }

    private async Task ClearManualAnchorAsync(CancellationToken ct)
    {
        await _policy.SetAsync(PolicyKeys.CapacityManualMinutes, "0", PolicySource.System, "清掉手动容量锚点", ct);
        await _policy.SetAsync(PolicyKeys.CapacityManualUntil, string.Empty, PolicySource.System, "清掉手动容量期限", ct);
    }
}
