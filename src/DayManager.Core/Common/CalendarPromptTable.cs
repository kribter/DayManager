using System.Text;

namespace DayManager.Core.Common;

/// <summary>
/// 铁律 ①（计算绝不交给 AI）：由 Core 确定性生成当前精确时刻、04:00 日界「今天」
/// 以及未来 14 天「日期 ↔ 星期」对照表，直接注入 Prompt。
/// </summary>
public static class CalendarPromptTable
{
    public const int DefaultHorizonDays = 14;

    private static readonly string[] ChineseWeekdays =
        { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    public static string WeekdayZh(DateOnly day) => ChineseWeekdays[(int)day.DayOfWeek];

    public static string Build14DayTable(DateOnly logicalToday, DateTimeOffset now, int dayStartHour, int days = DefaultHorizonDays)
    {
        var count = Math.Clamp(days, 1, 31);
        var sb = new StringBuilder();
        sb.AppendLine($"【确定性日历表（严格以此为准，禁止自行推算星期或日期）】");
        sb.AppendLine($"- 当前精确时刻：{now.LocalDateTime:yyyy-MM-dd HH:mm}（{WeekdayZh(DateOnly.FromDateTime(now.LocalDateTime))}）");
        sb.AppendLine($"- 按 {dayStartHour:00}:00 日界归属的「今天」：{logicalToday:yyyy-MM-dd}（{WeekdayZh(logicalToday)}）");
        sb.Append("- 未来 14 天对照：");
        for (var i = 0; i < count; i++)
        {
            var d = logicalToday.AddDays(i);
            if (i > 0) sb.Append(" | ");
            sb.Append($"{d:yyyy-MM-dd}({WeekdayZh(d)})");
        }

        return sb.ToString();
    }
}
