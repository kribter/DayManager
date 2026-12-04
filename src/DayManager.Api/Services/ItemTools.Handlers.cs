using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Data.Repositories;
using DayManager.Data.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Services;

/// <summary>
/// ItemTools 的一部分（改状态 / 改期 / 改名 / 删除四个动作）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemTools
{
    private async Task<(ActionOutcome, Item?)> SetStatusAsync(AiAction action, CancellationToken ct)
    {
        if (action.Id is null)
        {
            return (Fail("set_status", "没给是哪一条。"), null);
        }

        var status = ParseStatus(action.Status);
        if (status is null)
        {
            return (Fail("set_status",
                $"状态「{action.Status}」不认识。只能用：pending / in_progress / done / skipped / abandoned。"), null);
        }

        var updated = await _items.SetStatusAsync(action.Id.Value, status.Value, action.Reason, ct);
        if (updated is null)
        {
            return (Fail("set_status", $"找不到这条记录（{action.Id}），可能已经被删了。"), null);
        }

        return (Ok("set_status", updated.Id, updated.Title, $"改成 {StatusName(status.Value)}"), updated);
    }

    private async Task<(ActionOutcome, Item?)> RescheduleAsync(AiAction action, CancellationToken ct)
    {
        if (action.Id is null)
        {
            return (Fail("reschedule", "没给是哪一条。"), null);
        }

        var day = ParseDate(action.Date);
        if (day is null)
        {
            return (Fail("reschedule", $"日期「{action.Date}」看不懂，要写成 yyyy-MM-dd。"), null);
        }

        var updated = await _items.RescheduleAsync(action.Id.Value, day.Value, ParseTime(action.Time), ct);
        if (updated is null)
        {
            return (Fail("reschedule", $"找不到这条记录（{action.Id}）。"), null);
        }

        return (Ok("reschedule", updated.Id, updated.Title, $"挪到 {day:MM-dd}"), updated);
    }

    private async Task<(ActionOutcome, Item?)> RenameAsync(AiAction action, CancellationToken ct)
    {
        if (action.Id is null || string.IsNullOrWhiteSpace(action.Title))
        {
            return (Fail("rename", "要给出是哪一条，以及改成什么。"), null);
        }

        var updated = await _items.RenameAsync(action.Id.Value, action.Title, ct);
        if (updated is null)
        {
            return (Fail("rename", $"找不到这条记录（{action.Id}）。"), null);
        }

        // 改标题时顺带能补/改备注：他常常是"标题太长了"要求重写，
        // 那一长串材料就该落到备注里，而不是丢掉。
        if (!string.IsNullOrWhiteSpace(action.Notes))
        {
            var notes = action.Notes.Trim();
            updated = await _items.UpdateDetailsAsync(
                updated.Id,
                updated.Title,
                notes.Length > 4000 ? notes[..4000] : notes,
                updated.EstimateMinutes,
                updated.Priority,
                ct) ?? updated;
        }

        return (Ok("rename", updated.Id, updated.Title, "改了标题"), updated);
    }

    private async Task<(ActionOutcome, Item?)> DeleteAsync(AiAction action, CancellationToken ct)
    {
        if (action.Id is null)
        {
            return (Fail("delete", "没给是哪一条。"), null);
        }

        var target = await FindAsync(action.Id.Value, ct);
        if (target is null)
        {
            return (Fail("delete", $"找不到这条记录（{action.Id}）。"), null);
        }

        await _items.SoftDeleteAsync(action.Id.Value, ct);

        // 软删之后再取一次，让快照里带上墓碑（IsDeleted=true），
        // 这样撤销"删除"才知道该把墓碑清掉。
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var deleted = await db.Items.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == action.Id.Value, ct);
            return (Ok("delete", target.Id, target.Title, "已删除（可撤销）"), deleted);
        }
    }

}
