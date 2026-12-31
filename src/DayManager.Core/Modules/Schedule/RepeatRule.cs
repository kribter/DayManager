namespace DayManager.Core.Modules.Schedule;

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
    /// <summary>每天。</summary>
    public const string Daily = "FREQ=DAILY";

    /// <summary>工作日（周一至周五）。</summary>
    public const string Workdays = "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR";

    /// <summary>周末（周六日）。</summary>
    public const string Weekend = "FREQ=WEEKLY;BYDAY=SA,SU";

    /// <summary>
    /// 界面上那三个预设：显示名 → RRule。
    ///
    /// 【为什么只有三个】设计定稿 B5：只做"每天 / 工作日 / 周末"，
    /// 每周几、每月几暂缓。再多就是给一个没人用的旋钮加界面。
    /// </summary>
    public static readonly IReadOnlyList<(string Label, string Value)> Presets = new[]
    {
        ("每天", Daily),
        ("工作日", Workdays),
        ("周末", Weekend)
    };

    /// <summary>把某条记录现有的 RRule 认回预设名（认不回就返回 null）。</summary>
    public static string? PresetLabelOf(string? rrule) => rrule switch
    {
        null or "" => null,
        Daily => "每天",
        Workdays => "工作日",
        Weekend => "周末",
        _ => null
    };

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
            "DAILY" => MatchesDaily(parts),
            "WEEKLY" => MatchesWeekly(parts, day),
            "MONTHLY" => MatchesMonthly(parts, day),
            _ => false
        };
    }

    /// <summary>裸的 FREQ=DAILY 才算每天；带 INTERVAL/COUNT/UNTIL/BYDAY 等修饰是冷门子集，别静默当每天展开。</summary>
    private static bool MatchesDaily(List<string> parts)
    {
        return !parts.Any(p =>
            p.StartsWith("INTERVAL=", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("COUNT=", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("BYDAY=", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("BYMONTHDAY=", StringComparison.OrdinalIgnoreCase));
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

        var days = bymonthday
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => int.TryParse(d, out var n) ? n : 0)
            .ToList();

        // 负数（"每月最后一天" -1）或 0（解析失败）都是冷门/无效写法，不展开。
        if (days.Any(d => d <= 0))
        {
            return false;
        }

        return days.Contains(day.Day);
    }
}
