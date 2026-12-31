using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Modules.Schedule;

/// <summary>
/// ItemTools 的一部分（set_status / delete_item）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemTools
{
    private async Task<(ActionOutcome, Item?)> SetStatusAsync(AiAction action, CancellationToken ct)
    {
        const string op = "set_status";

        if (action.Id is null)
        {
            return (Fail(op, "没给是哪一条。"), null);
        }

        var status = ParseStatus(action.Status);
        if (status is null)
        {
            return (Fail(op,
                $"状态「{action.Status}」不认识。只能用：pending / in_progress / done / skipped / abandoned。"), null);
        }

        // 【2026-12-23 接回计时】in_progress = 开始计时（12-22 Q1 的「只改状态」回退）：走 EnsureCounting
        // （Pending → InProgress + StartedAt/RunningSince + 开一段；暂停中 → 继续；已在计时原样返回不重复开段；
        // Done/Skipped/Abandoned 返回 null 不复活）。界面「开始计时」、10′、日程前提醒与这里同一口径。
        // 其他状态照旧走 SetStatusAsync（Reason 只在 skipped 时有意义；仓储内部按状态决定是否记）。
        if (status.Value == ItemStatus.InProgress)
        {
            var counted = await _items.EnsureCountingAsync(action.Id.Value, ct);
            if (counted is null)
            {
                // 返回 null 有两种可能：记录不存在（或已软删），或原状态是 Done/Skipped/Abandoned。
                // 一句话同时说清两种，用户看得懂、模型也知道不能靠重试改回进行中。
                return (Fail(op, "找不到这条，或者它已经完成 / 跳过 / 放弃了，不能改回进行中。"), null);
            }

            return (Ok(op, counted.Id, counted.Title, $"改成 {StatusName(status.Value)}"), counted);
        }

        var updated = await _items.SetStatusAsync(action.Id.Value, status.Value, action.Reason, ct);
        if (updated is null)
        {
            return (Fail(op, $"找不到这条记录（{action.Id}），可能已经被删了。"), null);
        }

        return (Ok(op, updated.Id, updated.Title, $"改成 {StatusName(status.Value)}"), updated);
    }

    private async Task<(ActionOutcome, Item?)> DeleteAsync(AiAction action, CancellationToken ct)
    {
        const string op = "delete_item";

        if (action.Id is null)
        {
            return (Fail(op, "没给是哪一条。"), null);
        }

        var target = await FindAsync(action.Id.Value, ct);
        if (target is null)
        {
            return (Fail(op, $"找不到这条记录（{action.Id}）。"), null);
        }

        await _items.SoftDeleteAsync(action.Id.Value, ct);

        // 软删之后再取一次，让快照里带上墓碑（DeletedAt），
        // 这样撤销"删除"才知道该把墓碑清掉。
        // IgnoreQueryFilters 是必须的：默认查询会过滤掉已软删的行，取到 null。
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var deleted = await db.Items.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == action.Id.Value, ct);
        return (Ok(op, target.Id, target.Title, "已删除（可撤销）"), deleted);
    }
}
