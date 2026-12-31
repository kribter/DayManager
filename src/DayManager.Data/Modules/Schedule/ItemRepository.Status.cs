using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Modules.Time;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Common;

namespace DayManager.Data.Modules.Schedule;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Status.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
    /// <summary>
    /// 只把状态从「待办」标成「进行中」——不开计时、不碰任何计时字段。
    ///
    /// 【为什么不能直接复用 SetStatusAsync(InProgress)】
    /// SetStatusAsync 的 InProgress 分支会同时写 StartedAt / RunningSince 并开一条 WorkSegment。
    /// 但「到点提醒上按开始」只是把这件事标成进行中（计时已收起，见 2026-12-19 第一刀），
    /// 不是真的按下计时器：若走旧入口，用户之后勾完成会把这段隐形计时段算进 ActualMinutes。
    ///
    /// 【为什么只允许 Pending → InProgress】
    /// 通知是旧的、用户可能早就在界面里把这件事做完 / 放弃 / 跳过了；
    /// 一条旧通知上的「开始」不能把 Done / Abandoned / Skipped 的条目复活成进行中。
    /// 已经是 InProgress 的直接原样返回（幂等），不重复写库。
    ///
    /// 【不碰什么】RunningSince / StartedAt / CompletedAt / ActualMinutes / AutoStoppedAt /
    /// WorkSegment 一律不写；软删的条目被全局过滤器挡掉，同样返回 null。
    /// </summary>
    public async Task<Item?> MarkInProgressOnlyAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        // 幂等：已经进行中，原样返回（不 SaveChanges，不碰 UpdatedAt / Version）。
        if (item.Status == ItemStatus.InProgress)
        {
            return item;
        }

        // 只放行 Pending；Done / Abandoned / Skipped 一律不复活。
        if (item.Status != ItemStatus.Pending)
        {
            return null;
        }

        item.Status = ItemStatus.InProgress;

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 改变一条记录的状态。这里是"启动延迟"指标的守门人。
    ///
    /// 【为什么要用 ??= 而不是 = 给 StartedAt 赋值】
    /// ??= 的意思是"只在它还是空的时候赋值"。首次开始时间一旦产生就不可修改，
    /// 手滑点两次也不会把启动延迟刷新成错误值。
    ///
    /// 【为什么跳过要单独收一个理由参数】
    /// "状态变成跳过"和"记下为什么跳过"必须同时发生，一起提交，要么都成，要么都不成。
    /// </summary>
    /// <param name="skipReason">跳过的原因，只在设为"跳过"时生效。</param>
    public async Task<Item?> SetStatusAsync(Guid id, ItemStatus status, string? skipReason = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        var now = DateTimeOffset.Now;

        switch (status)
        {
            case ItemStatus.InProgress:
                item.Status = ItemStatus.InProgress;
                // StartedAt 只写一次（首次开始，供启动延迟指标）；RunningSince 是"当前这段"的起点。
                item.StartedAt ??= now;
                item.RunningSince ??= now;
                await OpenSegmentAsync(db, id, now, ct);
                break;

            case ItemStatus.Done:
                item.Status = ItemStatus.Done;
                // 没经过"开始"就直接勾完成的情况很常见，StartedAt 补 now（启动延迟有个值）。
                item.StartedAt ??= now;
                item.CompletedAt = now;
                // 把当前这一段（RunningSince → CompletedAt）结进 ActualMinutes。
                // 用 RunningSince 而不是 StartedAt：StartedAt 是首次开始、全程只写一次，
                // 用它结算会在"暂停/继续/取消再完成"时重复累加。
                var doneTotal = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, item.CompletedAt.Value);
                item.ActualMinutes = Elapsed.OrNullIfZero(doneTotal);
                item.RunningSince = null;
                await CloseSegmentsAsync(db, id, now, ct);
                break;

            case ItemStatus.Pending:
                item.Status = ItemStatus.Pending;
                // SkippedAt 保留：记录"最近一次跳过"。StartedAt 保留：首次开始是事实。
                // 只清 RunningSince（表停走），否则"完成→改回待办→再完成"会重复累加。
                item.CompletedAt = null;
                item.AbandonedAt = null;
                item.RunningSince = null;
                await CloseSegmentsAsync(db, id, now, ct);
                break;

            case ItemStatus.Skipped:
                item.Status = ItemStatus.Skipped;
                item.SkippedAt = now;
                item.SkipCount++;
                item.SkipReason = string.IsNullOrWhiteSpace(skipReason) ? null : skipReason.Trim();
                item.CompletedAt = null;
                item.AbandonedAt = null;
                // 跳过 = 今天不做了：先把当前这段结清进 ActualMinutes，再停表。
                if (item.RunningSince is not null)
                {
                    var skippedBanked = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, now);
                    item.ActualMinutes = Elapsed.OrNullIfZero(skippedBanked);
                }
                item.RunningSince = null;
                await CloseSegmentsAsync(db, id, now, ct);
                break;

            case ItemStatus.Abandoned:
                item.Status = ItemStatus.Abandoned;
                item.CompletedAt = null;
                // 放弃时清掉"这次跳过"的痕迹：它已经不是"今天不做"，而是"不做了"。
                // SkipCount 保留——那些次跳过是真实发生过的历史。
                item.SkippedAt = null;
                item.SkipReason = null;
                item.AbandonedAt = now;
                item.RunningSince = null;
                await CloseSegmentsAsync(db, id, now, ct);
                break;
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 按下计时器：给这条任务开一段计时。
    ///
    /// 【为什么已经有 ActualMinutes 还要另开一段】
    /// ActualMinutes 最后只留一个总数，看不出那些分钟落在几点。
    /// 而时间账要拿"他在做事的时段"和"电脑前待着的时段"做并集，
    /// 没有起止时刻就做不成——这正是 WorkSegment 存在的理由。
    ///
    /// 【为什么已经在走就直接返回，而不是再开一段】
    /// 一条任务同一时刻只可能有一个计时器在走。
    /// 重复开会留下两段重叠的区间，并集时互相吃掉，
    /// 表面看只是数字不对，实质是"同一段时间被记了两次"这个错误被藏起来了。
    /// </summary>
    private static async Task OpenSegmentAsync(
        AppDbContext db, Guid itemId, DateTimeOffset at, CancellationToken ct)
    {
        var running = await db.WorkSegments
            .AnyAsync(x => x.ItemId == itemId && x.EndAt == null, ct);

        if (running)
        {
            return;
        }

        db.WorkSegments.Add(new WorkSegment { ItemId = itemId, StartAt = at });
    }

    /// <summary>
    /// 停表：把这条任务所有还在走的段收尾。
    ///
    /// 【为什么收"所有"而不是"最后一条"】
    /// 正常只有一段在走。但被强杀、走了异常路径都可能留下不止一段，
    /// 只收最后一条就会永远剩一条没有结束时刻的段——
    /// 它的右端被当成"现在"，于是每查一次就多算一截，分母越滚越大。
    /// 一律收干净，代价只是多一次查询。
    ///
    /// 【为什么加 IgnoreQueryFilters】
    /// WorkSegment 和 Item 一样带软删全局过滤器（AppDbContext.ConfigureWorkSegment）。
    /// 这里要收的是"所有 EndAt == null 的段"，不能因为某条段恰好带着 DeletedAt 就漏收；
    /// 而且 ActionLogRepository 的撤销、启动清扫都复用这一处，统一在这里兜住。
    /// 当前没有正常路径会软删计时段，但兜底逻辑不该依赖这个假设。
    /// </summary>
    internal static async Task CloseSegmentsAsync(
        AppDbContext db, Guid itemId, DateTimeOffset at, CancellationToken ct)
    {
        var open = await db.WorkSegments
            .IgnoreQueryFilters()
            .Where(x => x.ItemId == itemId && x.EndAt == null)
            .ToListAsync(ct);

        foreach (var segment in open)
        {
            // 时钟被往回拨过时 at 可能早于开始时刻，写进去就是一段倒挂的区间。
            // 并集会把它丢掉（见 TimeInterval.IsEmpty），
            // 但留一条永远闭不上的段更糟，所以照写。
            segment.EndAt = at;
        }
    }
}
