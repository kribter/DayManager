namespace DayManager.Core.Planning;

/// <summary>
/// 重复规则的展开：判断某一天是否应该出现实例。
///
/// 【为什么只支持常见子集，不解析完整 RRule】
/// 设计定稿里重复规则只做常见子集（每天 / 每周某几天 / 每月某天），
/// 冷门的（每年、每 N 天、每月第几个周几）先不做——"三根轴大半空转"的教训：
/// 骨架别比实际用法长得快。这里只认 FREQ=DAILY / WEEKLY / MONTHLY 三种，
/// 别的一律返回 false（不展开），等真要用再加。
/// </summary>
public static class RepeatRule
{
    /// <summary>
    /// 判断 RRule 规则在某一天是否命中（该不该有实例）。
    /// rrule 为空 = 不重复（单次），返回 false，由调用方处理。
    /// </summary>
    public static bool Matches(string? rrule, DateOnly day)
    {
        if (string.IsNullOrWhiteSpace(rrule))
        {
            return false;
        }

        var parts = rrule
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var freq = parts
            .FirstOrDefault(p => p.StartsWith("FREQ=", StringComparison.OrdinalIgnoreCase))?
            .Substring("FREQ=".Length)
            .ToUpperInvariant();

        return freq switch
        {
            "DAILY" => true,
            "WEEKLY" => MatchesWeekly(parts, day),
            "MONTHLY" => MatchesMonthly(parts, day),
            _ => false
        };
    }

    private static bool MatchesWeekly(List<string> parts, DateOnly day)
    {
        var byday = parts
            .FirstOrDefault(p => p.StartsWith("BYDAY=", StringComparison.OrdinalIgnoreCase))?
            .Substring("BYDAY=".Length);

        if (string.IsNullOrWhiteSpace(byday))
        {
            return false;
        }

        var wanted = byday
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.ToUpperInvariant())
            .ToHashSet();

        var code = day.DayOfWeek switch
        {
            DayOfWeek.Monday => "MO",
            DayOfWeek.Tuesday => "TU",
            DayOfWeek.Wednesday => "WE",
            DayOfWeek.Thursday => "TH",
            DayOfWeek.Friday => "FR",
            DayOfWeek.Saturday => "SA",
            DayOfWeek.Sunday => "SU",
            _ => ""
        };

        return wanted.Contains(code);
    }

    private static bool MatchesMonthly(List<string> parts, DateOnly day)
    {
        var bymonthday = parts
            .FirstOrDefault(p => p.StartsWith("BYMONTHDAY=", StringComparison.OrdinalIgnoreCase))?
            .Substring("BYMONTHDAY=".Length);

        if (string.IsNullOrWhiteSpace(bymonthday))
        {
            return false;
        }

        return bymonthday
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => int.TryParse(d, out var n) ? n : 0)
            .Contains(day.Day);
    }
}
