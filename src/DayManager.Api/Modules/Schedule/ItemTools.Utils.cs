using DayManager.Api.Models;
using DayManager.Core.Common;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Modules.Schedule;

namespace DayManager.Api.Modules.Schedule;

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

    private static DateOnly? ParseDate(string? text) => SpokenDateTime.ParseDate(text);

    private static TimeSpan? ParseTime(string? text) => SpokenDateTime.ParseTime(text);

    private static ItemStatus? ParseStatus(string? text) => SpokenDateTime.ParseItemStatus(text);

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
