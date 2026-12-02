using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Repositories;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Timer.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
    /// <summary>
    /// 表还在走的全部条目（忘停保护要用）。
    ///
    /// 【为什么是一次全表扫而不是按天查】
    /// 忘停不认日期：昨天下午 3 点按下启动、人走了，今天早上才回来看见的也是同一条。
    /// 正在计时的条目在任何时刻都只有个位数（会同时开几条表的人不存在），
    /// 这个查询的代价可以忽略。
    /// </summary>
    public async Task<List<Item>> GetRunningAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Items
            .Where(x => x.RunningSince != null && x.DeletedAt == null)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 把所有还在走表的条目结算到某一时刻并停表。程序**正常退出**时用。
    ///
    /// 【为什么退出时必须结算，而不是"下次打开再说"】
    /// RunningSince 是"这一段的起点"，界面上的"已进行 N 分钟"是拿它和**现在**相减算的。
    /// 退出时不结算，这个起点就一直留在库里；第二天打开时，
    /// 那条卡片会显示"已进行 600 分钟"——因为那 600 分钟里程序根本没在跑。
    /// 忘停保护能把它从 600 分钟救回 240 分钟，但仍然不是真的。
    /// 退出这一刻是唯一准确的收尾机会：程序要走了，这段就到此为止。
    ///
    /// 【为什么不留 AutoStoppedAt 痕迹】
    /// 那不是"系统替他停的"——是他自己关的程序。痕迹只给猜出来的结算留。
    /// </summary>
    public async Task<int> SettleRunningAsync(DateTimeOffset at, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var running = await db.Items.Where(x => x.RunningSince != null).ToListAsync(ct);

        foreach (var item in running)
        {
            var stop = at < item.RunningSince!.Value ? item.RunningSince.Value : at;

            var banked = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, stop);
            item.ActualMinutes = Elapsed.OrNullIfZero(banked);
            item.RunningSince = null;

            await CloseSegmentsAsync(db, item.Id, stop, ct);
        }

        await db.SaveChangesAsync(ct);
        return running.Count;
    }

    /// <summary>
    /// 收拾上一次会话留下的"还在走"的表。启动时用。
    ///
    /// 【为什么正常退出已经结算了，还要这一层】
    /// 正常退出只是最常见的那条路。崩溃、任务管理器结束进程、断电、蓝屏——
    /// 这些都走不到 Destroying，RunningSince 就留在了上次的某个时刻。
    ///
    /// 【结算到什么时候】
    /// 不是"现在"（那会把关机的一整夜算成在做事），而是
    /// **他最后一次真的在电脑前的时刻**（采集数据里最后一条 EndAt），
    /// 且不晚于本次启动。例：昨晚 23:00 关机、今早 9:00 打开 → 结算到 23:00。
    /// 拿不到采集数据时才退回"本次启动时刻"。
    /// </summary>
    /// <param name="processStart">本次进程启动的时刻。</param>
    /// <param name="lastActivityAt">最后一次设备活动的时刻，可空。</param>
    public async Task<int> SettleStaleRunningAsync(
        DateTimeOffset processStart,
        DateTimeOffset? lastActivityAt,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 只认"起点明显早于本次启动"的。留 5 分钟余量：
        // 正常重启时上一次进程可能还没完全退出，那几秒的记录不该被当成孤儿。
        var cutoff = processStart.AddMinutes(-5);

        var stale = await db.Items
            .Where(x => x.RunningSince != null && x.RunningSince < cutoff)
            .ToListAsync(ct);

        foreach (var item in stale)
        {
            var stop = lastActivityAt is { } last && last < processStart ? last : processStart;

            // 也绝不早于这一段自己的起点：中间他可能一直在纸上做事、电脑没动静，
            // 那种情况下"没有活动"不代表没在做，宁可按起点算（也就是不额外记账）。
            if (stop < item.RunningSince!.Value)
            {
                stop = item.RunningSince.Value;
            }

            var banked = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, stop);
            item.ActualMinutes = Elapsed.OrNullIfZero(banked);
            item.RunningSince = null;

            // 这个是猜出来的结算，必须留痕迹——他自己看的时候要知道这段不精确。
            item.AutoStoppedAt = stop;

            await CloseSegmentsAsync(db, item.Id, stop, ct);
        }

        await db.SaveChangesAsync(ct);
        return stale.Count;
    }

    /// <summary>
    /// 系统替他停表（忘停保护）。
    ///
    /// 【为什么不复用 ToggleStartPauseAsync】
    /// 一个是"他按下暂停，结算到此刻"，一个是"表已经走了 4 小时没人管，
    /// 结算到 4 小时那一刻"——右端不是同一个时间。
    /// 用同一个方法的话，多出来的那 10 分钟（问他"还在做吗"却没回音的那段）
    /// 会被记成做事的时长，正是这次要防的那种污染。
    /// </summary>
    /// <param name="stoppedAt">停表的时刻（不是"现在"：是这一轮 4 小时的那个刻度）。</param>
    public async Task<Item?> AutoPauseAsync(Guid id, DateTimeOffset stoppedAt, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);

        // 表已经停了（他自己在我们判断之前就停了），什么都不做：
        // 这种情况下行还写着 AutoStoppedAt 就是假话。
        if (item is null || item.RunningSince is null)
        {
            return item;
        }

        var banked = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, stoppedAt);

        item.ActualMinutes = Elapsed.OrNullIfZero(banked);
        item.RunningSince = null;
        item.AutoStoppedAt = stoppedAt;

        await CloseSegmentsAsync(db, id, stoppedAt, ct);
        await db.SaveChangesAsync(ct);

        return item;
    }

    /// <summary>
    /// 启动 ↔ 暂停 来回切。
    ///
    /// 【暂停怎么表示：状态不动，只把 RunningSince 清空】
    /// 进行中用两个字段的组合表达两种子状态，两个都能说出来：
    ///   进行中 + RunningSince 有值  → 正在计时
    ///   进行中 + RunningSince 为空  → 暂停中（之前各段已经结进 ActualMinutes）
    /// 好处是"这件事已经开始了"这个事实不会因为暂停而丢失——
    /// 用一堆额外状态表达暂停的话，"曾经动过手"这条线索就被绕过去了。
    ///
    /// 【为什么借用 ActualMinutes 当累计器，而不是新加一列】
    /// 它本来就是"这条实际花了多久"，而暂停结清进去的那段正是已经花掉的时间，
    /// 语义严丝合缝。新加一列要每台机器跑一次迁移，换来的是同一个意思的第二列。
    ///
    /// 【为什么分钟取整会丢掉零头】
    /// 一次暂停丢不到一分钟。这不是精度问题，是取舍：
    /// 记秒得再加一列粒度更细的字段，而 AI 排程从来不用比分钟更细的时间。
    /// 丢掉的是零头，换来的是不用迁移。
    /// </summary>
    public async Task<Item?> ToggleStartPauseAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        // 已经了结的事不再开表。原样返回，界面那边本来也不给它显示这个按钮。
        if (item.Status is ItemStatus.Done or ItemStatus.Abandoned)
        {
            return item;
        }

        if (item.Status == ItemStatus.InProgress && item.RunningSince is not null)
        {
            // 暂停：把这一段结清，然后停表。
            var banked = Elapsed.TotalMinutes(
                item.ActualMinutes, item.RunningSince, DateTimeOffset.Now);

            item.ActualMinutes = Elapsed.OrNullIfZero(banked);
            item.RunningSince = null;

            await CloseSegmentsAsync(db, id, DateTimeOffset.Now, ct);
        }
        else
        {
            // 启动 / 继续：重新按表。StartedAt 只写一次（首次开始，供启动延迟指标），
            // RunningSince 是"当前这段"的起点——继续时重设它，不覆盖 StartedAt。
            item.Status = ItemStatus.InProgress;
            item.StartedAt ??= DateTimeOffset.Now;
            item.RunningSince = DateTimeOffset.Now;
            // 他自己重新按下启动了，「系统替我停的」这条痕迹就过期了。
            item.AutoStoppedAt = null;

            await OpenSegmentAsync(db, id, item.RunningSince.Value, ct);
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 勾完成 / 取消完成，并且把这一轮计时结算进 ActualMinutes。
    ///
    /// 【为什么不直接用 SetStatusAsync】
    /// SetStatusAsync 不知道"暂停累计"这回事，
    /// 用它写完成，ActualMinutes 会停在上次暂停时的数，
    /// 后面那一段干活的时间就蒸发了。这个字段是 AI 判断"你做事要花多久"的唯一依据，
    /// 少记一段，它下次排程还是照你的乐观估计来排。
    /// </summary>
    public async Task<Item?> ToggleDoneAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        var now = DateTimeOffset.Now;

        if (item.Status == ItemStatus.Done)
        {
            // 取消完成：摘掉"做完了"这个结论。
            // ActualMinutes 留着——那段历史依然是历史。只清 RunningSince（表停走）；
            // StartedAt 保留（首次开始是事实，启动延迟指标还要用它）。
            item.Status = ItemStatus.Pending;
            item.CompletedAt = null;
            item.RunningSince = null;
        }
        else
        {
            item.Status = ItemStatus.Done;
            item.StartedAt ??= now;
            item.CompletedAt = now;

            // 用 RunningSince 结算当前这段：StartedAt 是首次开始、全程只写一次，
            // 用它结算会在"取消再完成"时重复累加。没启动过就勾完成的，RunningSince 是空 → 不加时长。
            var total = Elapsed.TotalMinutes(
                item.ActualMinutes, item.RunningSince, item.CompletedAt.Value);

            item.ActualMinutes = Elapsed.OrNullIfZero(total);
            item.RunningSince = null;

            await CloseSegmentsAsync(db, id, now, ct);
        }

        await db.SaveChangesAsync(ct);
        return item;
    }
}
