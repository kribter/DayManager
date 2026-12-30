using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Data.Repositories;
using DayManager.Data.Snapshots;

namespace DayManager.Api.Services;

public sealed partial class GoalTools
{
    private static bool TryParseGoalStatus(string? text, out ProjectStatus status)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "active":
            case "进行中":
                status = ProjectStatus.Active;
                return true;

            case "paused":
            case "archived":
            case "先放下":
            case "搁置":
                status = ProjectStatus.Archived;
                return true;

            case "achieved":
            case "done":
            case "completed":
            case "已达成":
                status = ProjectStatus.Achieved;
                return true;

            default:
                status = ProjectStatus.Active;
                return false;
        }
    }

    /// <summary>query_goals 的 status 过滤：active / paused / achieved / all（all → 返回 true 且 wanted=null）。</summary>
    private static bool TryParseQueryStatus(string text, out ProjectStatus? wanted)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "all":
            case "全部":
                wanted = null;
                return true;

            case "active":
            case "进行中":
                wanted = ProjectStatus.Active;
                return true;

            case "paused":
            case "archived":
            case "先放下":
                wanted = ProjectStatus.Archived;
                return true;

            case "achieved":
            case "done":
            case "已达成":
                wanted = ProjectStatus.Achieved;
                return true;

            default:
                wanted = null;
                return false;
        }
    }

    private static bool Matches(Goal goal, string keyword)
    {
        static bool Has(string? text, string k) =>
            !string.IsNullOrEmpty(text) && text.Contains(k, StringComparison.OrdinalIgnoreCase);

        if (Has(goal.Name, keyword) || Has(goal.Why, keyword))
        {
            return true;
        }

        if (goal.Milestones.Any(m => Has(m.Title, keyword)))
        {
            return true;
        }

        if (goal.Walked.Any(w => Has(w.Title, keyword)))
        {
            return true;
        }

        if (goal.NextStep is { } next && (Has(next.Title, keyword) || Has(next.Notes, keyword)))
        {
            return true;
        }

        return false;
    }

    // ---- 日期 / 时刻：和 ItemTools.Utils 同一套认法（复制，不动 ItemTools） ----

    private static DateOnly? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // 明确指定格式，避免把 "2026/10/27" 和 "10-27-2026" 混着解析出不同结果。
        return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var d)
            ? d
            : null;
    }

    private static TimeSpan? ParseTime(string? text)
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

        // 最后试中文口语："下午三点" "晚上十点半" "3点15"。
        return ParseSpokenTime(raw);
    }

    private static TimeSpan? ParseSpokenTime(string text)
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

    private static readonly (string Word, int Shift)[] MeridiemWords =
    {
        ("下午", 12), ("傍晚", 12), ("晚上", 12), ("夜里", 12), ("半夜", 0),
        ("中午", 0), ("上午", 0), ("早上", 0), ("凌晨", 0)
    };

    private static int SpokenNumber(string text) => text switch
    {
        "一" => 1, "两" => 2, "二" => 2, "三" => 3, "四" => 4, "五" => 5,
        "六" => 6, "七" => 7, "八" => 8, "九" => 9, "十" => 10,
        "十一" => 11, "十二" => 12,
        _ => -1
    };

    // ---- 结果拼装 ----

    private static ActionOutcome Ok(string op, Guid id, string title, string detail) => new()
    {
        Op = op, Ok = true, Id = id, Title = title, Detail = detail
    };

    /// <summary>
    /// 失败结果：Detail = 给用户看的短句；modelDetail = 给模型的原文（必填，P1-F）。
    /// 模型侧读 ModelDetail ?? Detail，所以每条失败都必须把工具名 / 参数格式 / 重试指引放进 modelDetail，
    /// 不能只写用户话，也不能把内部话留在 Detail 里。
    /// </summary>
    private static ActionOutcome Fail(string op, string userText, string modelDetail)
    {
        if (string.IsNullOrWhiteSpace(userText) || string.IsNullOrWhiteSpace(modelDetail))
        {
            throw new ArgumentException("GoalTools.Fail 必须同时带用户可读短句和模型原文（P1-F）");
        }

        return new ActionOutcome
        {
            Op = op, Ok = false, Detail = userText, ModelDetail = modelDetail
        };
    }

    /// <summary>
    /// 工具名 → 撤销日志里的动作类型。
    /// create_goal → Create（撤销 = 软删）；delete_goal → SoftDelete（撤销 = 清墓碑）；
    /// 其余（update_goal / set_* / schedule / complete）→ Update（写回 before 快照）。
    /// </summary>
    private static ActionType ToActionType(string? op) => op?.Trim().ToLowerInvariant() switch
    {
        "create_goal" => ActionType.Create,
        "delete_goal" => ActionType.SoftDelete,
        _ => ActionType.Update
    };
}
