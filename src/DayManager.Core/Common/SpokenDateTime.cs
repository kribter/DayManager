using System.Globalization;
using System.Text.RegularExpressions;
using DayManager.Core.Enums;

namespace DayManager.Core.Common;

/// <summary>
/// 口语与标准格式的日期、时刻、任务状态解析（唯一真值来源）。
///
/// 原本 ItemTools.Utils、GoalTools.Utils、EndpointHelpers 各自抄了一份；
/// 抽到 Core/Common 后，日程工具、目标工具与 HTTP 端点共享同一套口径。
/// </summary>
public static class SpokenDateTime
{
    private static readonly (string Word, int Shift)[] MeridiemWords =
    {
        ("下午", 12), ("傍晚", 12), ("晚上", 12), ("夜里", 12), ("半夜", 0),
        ("中午", 0), ("上午", 0), ("早上", 0), ("凌晨", 0)
    };

    /// <summary>严格解析 yyyy-MM-dd 日期，避免把不同地区格式混着解析。</summary>
    public static DateOnly? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var d)
            ? d
            : null;
    }

    /// <summary>解析具体时刻（HH:mm / H:mm / 带秒 / 中文口语如「下午三点半」）。</summary>
    public static TimeSpan? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var raw = text.Trim();

        if (TimeSpan.TryParseExact(raw, new[] { "HH:mm", "H:mm", "HH:mm:ss", "H:mm:ss" },
                CultureInfo.InvariantCulture, out var exact))
        {
            return exact >= TimeSpan.Zero && exact < TimeSpan.FromDays(1) ? exact : null;
        }

        if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var loose))
        {
            if (loose >= TimeSpan.Zero && loose < TimeSpan.FromDays(1))
            {
                return loose;
            }
        }

        return ParseSpokenTime(raw);
    }

    /// <summary>中文口语时刻 → TimeSpan（如「下午三点」「晚上十点半」「3点15分」）。</summary>
    public static TimeSpan? ParseSpokenTime(string text)
    {
        var hourMatch = Regex.Match(text, @"(\d{1,2}|[一二三四五六七八九十两]+)\s*[点时]");
        if (!hourMatch.Success)
        {
            return null;
        }

        var hourText = hourMatch.Groups[1].Value;
        var hour = int.TryParse(hourText, out var n) ? n : SpokenNumber(hourText);
        if (hour is < 0 or > 23)
        {
            return null;
        }

        var tail = text[(hourMatch.Index + hourMatch.Length)..];
        var minute = 0;

        if (tail.Contains('半'))
        {
            minute = 30;
        }
        else if (tail.Contains("一刻"))
        {
            minute = 15;
        }
        else
        {
            var minuteMatch = Regex.Match(tail, @"(\d{1,2})\s*分");
            if (minuteMatch.Success)
            {
                minute = int.Parse(minuteMatch.Groups[1].Value);
            }
        }

        foreach (var (word, shift) in MeridiemWords)
        {
            if (shift > 0 && hour < 12 && text.Contains(word))
            {
                hour += shift;
                break;
            }
        }

        return hour > 23 || minute > 59 ? null : new TimeSpan(hour, minute, 0);
    }

    /// <summary>请求或工具入参里的任务状态文本 → 枚举。认不出返回 null。</summary>
    public static ItemStatus? ParseItemStatus(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "pending" => ItemStatus.Pending,
        "in_progress" or "inprogress" => ItemStatus.InProgress,
        "done" => ItemStatus.Done,
        "skipped" => ItemStatus.Skipped,
        "abandoned" => ItemStatus.Abandoned,
        _ => null
    };

    private static int SpokenNumber(string text) => text switch
    {
        "一" => 1, "两" => 2, "二" => 2, "三" => 3, "四" => 4, "五" => 5,
        "六" => 6, "七" => 7, "八" => 8, "九" => 9, "十" => 10,
        "十一" => 11, "十二" => 12,
        _ => -1
    };
}
