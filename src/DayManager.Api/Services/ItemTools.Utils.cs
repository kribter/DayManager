using System.Globalization;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Services;

/// <summary>
/// ItemTools 的一部分（找记录、日期与口语时间的解析、优先级 / 重复的口径、结果拼装）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemTools
{
    private async Task<Item?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
    }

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

    /// <summary>
    /// 解析具体时刻。认得的标准写法以外的，能接住的尽量接住。
    ///
    /// 【为什么这里要收这么多种写法】
    /// 模型被要求输出 HH:mm，但它不是机器：单数字的 "9:30"、带秒的 "15:00:00"、
    /// 偶尔还会照着用户的原话写 "下午三点"。
    /// 每漏掉一种，后果都是同一件最糟的事：
    /// 用户明确说了几点，建出来的那条却没有时间，而且没有任何报错。
    /// 静默丢字段是这个软件里最难发现、也最难信任回来的一类错误，
    /// 宁可在这里多写几行把它接住。
    ///
    /// 现在调用方（create_item / update_item）对解析失败的处理是**明确报错**，
    /// 不再静默降级成"不带时刻"；这里只负责尽量把合理的写法认出来。
    /// </summary>
    private static TimeSpan? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var raw = text.Trim();

        // 先用明确格式，避免把 "10-27" 这类东西也糊里胡嗦解析成时间。
        if (TimeSpan.TryParseExact(raw, new[] { "HH:mm", "H:mm", "HH:mm:ss", "H:mm:ss" },
                CultureInfo.InvariantCulture, out var exact))
        {
            return exact >= TimeSpan.Zero && exact < TimeSpan.FromDays(1) ? exact : null;
        }

        if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var loose))
        {
            // 只接受一天内的时刻：TimeSpan.Parse("9") 会把纯数字当成 9 天，
            // "25:00" 也会解析成 25 小时；这些都不是钟点，当成看不懂。
            if (loose >= TimeSpan.Zero && loose < TimeSpan.FromDays(1))
            {
                return loose;
            }
        }

        // 最后试中文口语："下午三点" "晚上十点半" "3点15"。
        return ParseSpokenTime(raw);
    }

    /// <summary>
    /// 中文口语时刻 → TimeSpan。认不全也没关系，认不出来返回 null，
    /// 由调用方明确报「时间看不懂」让模型重给（不再静默建成不带时刻的待办）。
    /// </summary>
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

        // 分钟：只有紧跟在"点"后面的那几个字才算，避免把句子后半段的数字也吃进来。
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

        // 下午/晚上/傍晚/夜里 +12。上午/早上/凌晨保持原样。
        // 已经大于 12 的说明它自己带了 24 小时制的数（"下午15点"），不再加。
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

    /// <summary>口语里表示时段的词，以及对应的小时偏移。</summary>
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

    private static ItemStatus? ParseStatus(string? text)
    {
        return text?.Trim().ToLowerInvariant() switch
        {
            "pending" => ItemStatus.Pending,
            "in_progress" => ItemStatus.InProgress,
            "inprogress" => ItemStatus.InProgress,
            "done" => ItemStatus.Done,
            "skipped" => ItemStatus.Skipped,
            "abandoned" => ItemStatus.Abandoned,
            _ => null
        };
    }

    private static string StatusName(ItemStatus status) => status.ToDisplayName();

    /// <summary>
    /// 优先级口径：只有 high（高 / important / 重要）是 High；
    /// normal / 普通 / 一般 / low / 低 统一落回 Normal（这一刀只有"重要星标"两档）。
    /// 其他写法返回 false，由调用方明确报错，不猜。
    /// </summary>
    private static bool TryParsePriority(string? text, out Priority priority)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "high":
            case "高":
            case "important":
            case "重要":
                priority = Priority.High;
                return true;

            case "normal":
            case "普通":
            case "一般":
            case "low":
            case "低":
                priority = Priority.Normal;
                return true;

            default:
                priority = Priority.Normal;
                return false;
        }
    }

    /// <summary>
    /// 解析 repeat。返回 false = 不认识；rrule 为 null 表示明确"不重复"
    /// （none / once / 不重复 / 单次）。空串不在这里处理：调用方把它当成"没给"。
    /// </summary>
    private static bool TryParseRepeat(string? text, out string? rrule)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "none":
            case "once":
            case "不重复":
            case "单次":
                rrule = null;
                return true;

            case "daily":
            case "每天":
                rrule = RepeatRule.Daily;
                return true;

            case "workdays":
            case "工作日":
                rrule = RepeatRule.Workdays;
                return true;

            case "weekend":
            case "周末":
                rrule = RepeatRule.Weekend;
                return true;

            default:
                rrule = null;
                return false;
        }
    }

    /// <summary>给回喂模型的 Detail 用的重复中文名（和界面上的叫法一致）。</summary>
    private static string RepeatLabel(string rrule) => rrule switch
    {
        RepeatRule.Daily => "每天",
        RepeatRule.Workdays => "工作日",
        RepeatRule.Weekend => "周末",
        _ => "重复"
    };

    private static ActionOutcome Ok(string op, Guid id, string title, string detail) => new()
    {
        Op = op, Ok = true, Id = id, Title = title, Detail = detail
    };

    private static ActionOutcome Fail(string op, string detail) => new()
    {
        Op = op, Ok = false, Detail = detail
    };

    /// <summary>
    /// 工具名 → 撤销日志里的动作类型。
    /// create_item → Create（撤销 = 删掉它）；set_status → StatusChange；
    /// delete_item → SoftDelete（撤销 = 清墓碑）；其余（update_item）→ Update（写回 before 快照）。
    /// </summary>
    private static ActionType ToActionType(string? op) => op?.Trim().ToLowerInvariant() switch
    {
        "create_item" => ActionType.Create,
        "set_status" => ActionType.StatusChange,
        "delete_item" => ActionType.SoftDelete,
        _ => ActionType.Update
    };
}
