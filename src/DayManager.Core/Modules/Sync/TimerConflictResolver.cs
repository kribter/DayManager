using DayManager.Core.Modules.Time;

namespace DayManager.Core.Modules.Sync;

/// <summary>被冲突裁决自动封口的旧计时会话（绝不丢时长）。</summary>
public sealed record SettledTimerConflict(
    Guid ItemId,
    string DeviceId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset ClosedAtUtc,
    int SettledMinutes);

/// <summary>单活跃计时会话离线冲突裁决结果。</summary>
public sealed record TimerConflictResolution(
    SyncTimerSessionDto? ActiveWinner,
    List<SettledTimerConflict> SettledLosers,
    string? Notice);

/// <summary>
/// P3-2 单活跃 TimerSession 离线冲突裁决 + 多端时间区间并集 + 跨端忘停判定纯规则：
/// - 同一账号全局最多 1 个活跃计时会话；
/// - 离线双端撞车时，最新 StartedAt 胜出保持活跃，旧会话在冲突时刻 T2 自动封口结算并累加分钟数（绝不丢时长）；
/// - 跨端时间区间统一走区间并集（绝不翻倍）；
/// - 4 小时忘停保护以 max(各设备最近活跃时间) 为准。
/// </summary>
public static class TimerConflictResolver
{
    public static TimerConflictResolution ResolveActiveTimers(IEnumerable<SyncTimerSessionDto> sessions)
    {
        var active = sessions
            .Where(s => s.IsActive && s.EndedAtUtc is null)
            .OrderByDescending(s => s.StartedAtUtc)
            .ToList();

        if (active.Count == 0)
        {
            return new TimerConflictResolution(null, new List<SettledTimerConflict>(), null);
        }

        var winner = active[0];
        if (active.Count == 1)
        {
            return new TimerConflictResolution(winner, new List<SettledTimerConflict>(), null);
        }

        var losers = new List<SettledTimerConflict>();
        for (var i = 1; i < active.Count; i++)
        {
            var old = active[i];
            var closeAt = winner.StartedAtUtc > old.StartedAtUtc ? winner.StartedAtUtc : old.StartedAtUtc;
            var mins = (int)Math.Max(1, Math.Round((closeAt - old.StartedAtUtc).TotalMinutes));
            losers.Add(new SettledTimerConflict(old.ItemId, old.DeviceId, old.StartedAtUtc, closeAt, mins));
        }

        var notice = $"检测到多端同时计时：已保留较新的会话（设备 {winner.DeviceId}），并将 {losers.Count} 条较早会话在冲突时刻自动封口结算，累计时长已完整保留。";
        return new TimerConflictResolution(winner, losers, notice);
    }

    /// <summary>跨端重叠时间区间并集总秒数（复用 IntervalUnion 思路，绝不翻倍）。</summary>
    public static int ComputeCrossDeviceUnionSeconds(IEnumerable<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> intervals)
    {
        var valid = intervals
            .Where(x => x.EndUtc > x.StartUtc)
            .Select(x => (x.StartUtc.UtcDateTime, x.EndUtc.UtcDateTime))
            .OrderBy(x => x.Item1)
            .ToList();

        if (valid.Count == 0) return 0;

        double totalSeconds = 0;
        var curStart = valid[0].Item1;
        var curEnd = valid[0].Item2;

        for (var i = 1; i < valid.Count; i++)
        {
            var (s, e) = valid[i];
            if (s <= curEnd)
            {
                if (e > curEnd) curEnd = e;
            }
            else
            {
                totalSeconds += (curEnd - curStart).TotalSeconds;
                curStart = s;
                curEnd = e;
            }
        }

        totalSeconds += (curEnd - curStart).TotalSeconds;
        return (int)Math.Round(totalSeconds);
    }

    /// <summary>跨端 4 小时忘停判定：以 max(各设备最近活跃时间) 为准，避免手机活跃时误停。</summary>
    public static bool IsCrossDeviceRunaway(
        DateTimeOffset timerStartedAtUtc,
        IEnumerable<DateTimeOffset> deviceLastActiveUtcs,
        DateTimeOffset nowUtc,
        int thresholdHours = 4)
    {
        var lastActive = deviceLastActiveUtcs.DefaultIfEmpty(timerStartedAtUtc).Max();
        var reference = lastActive > timerStartedAtUtc ? lastActive : timerStartedAtUtc;
        return (nowUtc - reference) >= TimeSpan.FromHours(Math.Max(1, thresholdHours));
    }
}
