using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Proactive;

/// <summary>
/// 规矩的执行点（纯函数）。
///
/// 【为什么执行必须在代码里，而不是提示词里】
/// 定稿：「会伤到数据或行为的规矩 → 代码」。模型忘一次，周五就会排满——
/// 而它忘的方式是安静的，人只会觉得"它又没记住"。
/// 所以时间型在**排程候选生成之前**拦，对象型在**开口判定之前**滤。
///
/// 【手动操作优先】这些判断只用在"系统自己决定"的路径上：
/// 用户手动把事排到周五、手动点开口，一律照做——他的明确指令比他说过的规矩优先。
/// </summary>
public static class RuleFilter
{
    /// <summary>
    /// 这一天是不是"不排事"的日子（时间免打扰）。
    /// </summary>
    /// <param name="rules">生效中的规矩。</param>
    /// <param name="day">要判断的那一天（本地日）。</param>
    public static bool IsDayBlocked(IReadOnlyList<UserRule> rules, DateOnly day)
    {
        foreach (var rule in rules)
        {
            if (rule.Kind != RuleKind.TimeUnavailable || rule.Status != RuleStatus.Active)
            {
                continue;
            }

            if (!InDateRange(rule, day))
            {
                continue;
            }

            if (MatchesWeekday(rule.ScopeValue, day.DayOfWeek))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>返回这一天挡住它的那条规矩（要跟用户说清"因为你设过 XX"）。</summary>
    public static UserRule? BlockingRuleFor(IReadOnlyList<UserRule> rules, DateOnly day)
    {
        foreach (var rule in rules)
        {
            if (rule.Kind != RuleKind.TimeUnavailable || rule.Status != RuleStatus.Active)
            {
                continue;
            }

            if (InDateRange(rule, day) && MatchesWeekday(rule.ScopeValue, day.DayOfWeek))
            {
                return rule;
            }
        }

        return null;
    }

    /// <summary>
    /// 这个对象是不是"别提、别催"的（对象豁免）。
    /// 匹配项目名或标题里的关键词——他说的通常是"别催开题报告"，不是 id。
    /// </summary>
    public static bool IsObjectExempt(IReadOnlyList<UserRule> rules, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var rule in rules)
        {
            if (rule.Kind != RuleKind.ObjectExempt || rule.Status != RuleStatus.Active)
            {
                continue;
            }

            if (rule.ScopeValue.Length > 0 &&
                text.Contains(rule.ScopeValue, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>拼给提示词看的那几句（语气类 + 时间/对象类都带上，让它知道为什么被拦）。</summary>
    public static string ToPromptLines(IReadOnlyList<UserRule> rules)
    {
        var active = rules.Where(x => x.Status == RuleStatus.Active).ToList();

        if (active.Count == 0)
        {
            return string.Empty;
        }

        return "【他定过的规矩（必须遵守，代码也会拦）】\n"
            + string.Join('\n', active.Select(r => $"- {r.Summary}（原话：「{r.SourceText}」）"));
    }

    private static bool InDateRange(UserRule rule, DateOnly day)
    {
        var date = day.ToDateTime(TimeOnly.MinValue);

        if (rule.FromAt is { } from && date < from.LocalDateTime.Date)
        {
            return false;
        }

        if (rule.ToAt is { } to && date > to.LocalDateTime.Date)
        {
            return false;
        }

        return true;
    }

    private static bool MatchesWeekday(string value, DayOfWeek dayOfWeek)
    {
        var clean = value?.Trim() ?? string.Empty;

        if (clean.Equals("Weekend", StringComparison.OrdinalIgnoreCase))
        {
            return dayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        }

        return Enum.TryParse<DayOfWeek>(clean, ignoreCase: true, out var parsed) && parsed == dayOfWeek;
    }
}
