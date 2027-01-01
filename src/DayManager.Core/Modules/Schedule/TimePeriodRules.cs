using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 粗颗粒度排程时段纯规则（Phase 1 · WP4）：
/// 上午 08:00–12:00 / 下午 13:00–18:00 / 晚上 18:00–23:00。
/// </summary>
public static class TimePeriodRules
{
    public static readonly TimeOnly MorningStart = new(8, 0);
    public static readonly TimeOnly MorningEnd = new(12, 0);
    public static readonly TimeOnly AfternoonStart = new(13, 0);
    public static readonly TimeOnly AfternoonEnd = new(18, 0);
    public static readonly TimeOnly EveningStart = new(18, 0);
    public static readonly TimeOnly EveningEnd = new(23, 0);

    public static string Label(this TimePeriod period) => period switch
    {
        TimePeriod.Morning => "上午",
        TimePeriod.Afternoon => "下午",
        TimePeriod.Evening => "晚上",
        _ => string.Empty
    };

    public static (TimeOnly Start, TimeOnly End)? RangeOf(TimePeriod period) => period switch
    {
        TimePeriod.Morning => (MorningStart, MorningEnd),
        TimePeriod.Afternoon => (AfternoonStart, AfternoonEnd),
        TimePeriod.Evening => (EveningStart, EveningEnd),
        _ => null
    };

    public static TimePeriod Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return TimePeriod.None;
        return raw.Trim().ToLowerInvariant() switch
        {
            "morning" or "am" or "上午" or "早上" => TimePeriod.Morning,
            "afternoon" or "pm" or "下午" => TimePeriod.Afternoon,
            "evening" or "night" or "晚上" or "傍晚" => TimePeriod.Evening,
            _ => TimePeriod.None
        };
    }

    public static TimePeriod FromClock(TimeOnly time)
    {
        if (time >= MorningStart && time < MorningEnd) return TimePeriod.Morning;
        if (time >= AfternoonStart && time < AfternoonEnd) return TimePeriod.Afternoon;
        if (time >= EveningStart && time <= EveningEnd) return TimePeriod.Evening;
        return TimePeriod.None;
    }
}
