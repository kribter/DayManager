using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Modules.Timer;

namespace DayManager.Data.Modules.Schedule;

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
    /// 如果这条任务正在走表：把这一段结算到 <paramref name="at"/>、清掉 RunningSince，
    /// 并把这条任务所有还开着的计时段在同一个终点收尾。没在走表时直接返回、不碰任何东西。
    ///
    /// 【为什么删除 / 清旧账 / 撤销新建之前必须调它】
    /// RunningSince 不清、开段不闭，软删之后这条任务就被全局软删过滤器藏起来：
    /// 清理看不到它，而时间账读开段时又把右端补成"现在"——
    /// 12-14 那条启动 3 秒后删掉的任务，就是这么留下 20 小时"计时"的（12-18 bug）。
    /// 统一走这一处，才能保证没有哪条删路径只写了 DeletedAt 却忘了停表。
    ///
    /// 【为什么不置 AutoStoppedAt】
    /// 那个痕迹只留给"系统猜出来的结算"（忘停保护、崩溃后的启动清理）。
    /// 删除、清旧账、撤销新建都是用户主动的动作，右端（now / DeletedAt）是明确知道的，
    /// 不是猜的；写上去反而会让历史记录自相矛盾。
    ///
    /// 【终点为什么要 clamp 到 RunningSince】
    /// 时钟被往回调过、或墓碑时刻早于这一段起点时，直接写会得到倒挂区间。
    /// 宁可按起点收（这一段不额外记账），也不留下负时长。
    /// </summary>
    internal static async Task StopTimerIfRunningAsync(
        AppDbContext db, Item item, DateTimeOffset at, CancellationToken ct = default)
    {
        if (item.RunningSince is not { } runningSince)
        {
            return;
        }

        var stop = at < runningSince ? runningSince : at;

        var banked = Elapsed.TotalMinutes(item.ActualMinutes, runningSince, stop);
        item.ActualMinutes = Elapsed.OrNullIfZero(banked);
        item.RunningSince = null;

        await CloseSegmentsAsync(db, item.Id, stop, ct);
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

        // 【必须 IgnoreQueryFilters】被软删但还留着 RunningSince 的任务，正常退出时也要收干净；
        // 全局软删过滤器会把它藏起来，留到下次启动甚至永远留着（12-18 bug 的根因之一）。
        var running = await db.Items
            .IgnoreQueryFilters()
            .Where(x => x.RunningSince != null)
            .ToListAsync(ct);

        foreach (var item in running)
        {
            // 已删任务的实际终点不可能晚于被删的时刻：取 min(正常终点, DeletedAt)。
            // 活项没有 DeletedAt，就还是原来的正常终点。
            var stop = at;
            if (item.DeletedAt is { } deletedAt && deletedAt < stop)
            {
                stop = deletedAt;
            }

            if (stop < item.RunningSince!.Value)
            {
                stop = item.RunningSince.Value;
            }

            var banked = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, stop);
            item.ActualMinutes = Elapsed.OrNullIfZero(banked);
            item.RunningSince = null;

            // 退出结算是他自己关的程序，不留"自动停"痕迹；已删项同样不置：
            // 墓碑时刻已经是明确的终点，不是猜出来的结算。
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

        // 【必须 IgnoreQueryFilters】同 SettleRunningAsync：已删但还留着 RunningSince 的
        // 任务也在收拾范围内（只看 RunningSince 是否早于 cutoff，不因已删而放宽）。
        // 刚删几秒的孤儿交给 F3 的 SweepOrphanTimersAsync，不在启动清理这里抢。
        var stale = await db.Items
            .IgnoreQueryFilters()
            .Where(x => x.RunningSince != null && x.RunningSince < cutoff)
            .ToListAsync(ct);

        foreach (var item in stale)
        {
            var stop = lastActivityAt is { } last && last < processStart ? last : processStart;

            // 已删任务取 min(正常终点, DeletedAt)：它被删之后的时间不属于它。
            // 既不能晚于 DeletedAt，也不能晚于正常终点。
            if (item.DeletedAt is { } deletedAt && deletedAt < stop)
            {
                stop = deletedAt;
            }

            // 也绝不早于这一段自己的起点：中间他可能一直在纸上做事、电脑没动静，
            // 那种情况下"没有活动"不代表没在做，宁可按起点算（也就是不额外记账）。
            if (stop < item.RunningSince!.Value)
            {
                stop = item.RunningSince.Value;
            }

            var banked = Elapsed.TotalMinutes(item.ActualMinutes, item.RunningSince, stop);
            item.ActualMinutes = Elapsed.OrNullIfZero(banked);
            item.RunningSince = null;

            // 猜出来的结算才留痕迹——他自己看的时候要知道这段不精确。
            // 已删项不置：它的右端来自明确的删除时刻 DeletedAt，不是猜的；
            // 墓碑本来也不在界面上显示，留痕只会和"用户主动删除"的语义打架。
            if (item.DeletedAt is null)
            {
                item.AutoStoppedAt = stop;
            }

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
    /// 确保这条任务正在计时——「进行中 = 开始计时」的统一入口（2026-12-23 接回计时）。
    ///
    /// 【为什么所有「变成进行中」的入口都要走这里】
    /// 12-22 Q1 曾把「进行中」改成只改状态（MarkInProgressOnlyAsync），因为当时计时收起了；
    /// 12-23 把计时接回后，「进行中」恢复旧语义：进行中 = 开始过（表在走，或暂停过）。
    /// 点 `10′`、⋯ 菜单「开始计时」、日程前提醒的「开始」、AI 的 set_status in_progress、
    /// `/api/items/{id}/status` 都从这里进，口径只有一份，不会有的入口开表、有的只改状态。
    ///
    /// 【三种活状态分别做什么】
    ///   Pending                   → InProgress + StartedAt ??= now + RunningSince = now + 开一段；
    ///   InProgress 且表停着（暂停）→ 继续：重设 RunningSince = now + 开一段；
    ///   InProgress 且表在走        → 什么都不改（不写库、不重复开段）。
    /// 另外重新走表时把 AutoStoppedAt 清掉：那是「系统替我停的」痕迹，
    /// 人又按下了开始，这条痕迹就过期了（同 ToggleStartPauseAsync 的旧语义）。
    ///
    /// 【为什么已了结 / 跳过返回 null】
    /// 旧通知、旧菜单、AI 的动作可能晚到：Done / Skipped / Abandoned 的条目不能被复活。
    /// 返回 null 由调用方决定怎么说（AI 报错、接口 409、界面不刷新）。
    /// 找不到（含已软删，被全局过滤器挡掉）同样返回 null。
    ///
    /// 【不碰什么】ActualMinutes / CompletedAt / SkippedAt / AbandonedAt 一律不动；
    /// 已在走的分支连 SaveChanges 都不调（版本号 / UpdatedAt 都不变）。
    /// </summary>
    public async Task<Item?> EnsureCountingAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        // 已了结 / 跳过的条目不复活；只放行待办与进行中（含暂停）。
        if (item.Status is not (ItemStatus.Pending or ItemStatus.InProgress))
        {
            return null;
        }

        // 已在计时：原样返回，不写库、不开段——重复开段会把同一段时间记两次。
        if (item.Status == ItemStatus.InProgress && item.RunningSince is not null)
        {
            return item;
        }

        var now = DateTimeOffset.Now;

        item.Status = ItemStatus.InProgress;
        // StartedAt 只写一次（首次开始，供启动延迟指标）；暂停后继续时不覆盖。
        item.StartedAt ??= now;
        // RunningSince 是"当前这一段"的起点：Pending 首开、暂停后继续都重设它。
        item.RunningSince = now;
        // 重新走表了，「系统替我停的」痕迹过期（与 ToggleStartPauseAsync 一致）。
        item.AutoStoppedAt = null;

        await OpenSegmentAsync(db, id, now, ct);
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

    /// <summary>
    /// 启动兜底清扫：把任何残留的"孤儿计时"收干净。幂等。
    ///
    /// 【为什么要有这一层（F3）】
    /// F1 在删除等写路径上当场停表，F2 让退出/启动清理看得到墓碑；
    /// 但存量库（含手机快照、备份恢复）、强杀、或将来漏掉的写路径仍可能留下：
    ///   ① 已删任务还带着 RunningSince（12-14 那条就是）；
    ///   ② work_segments 里没有归属 / 归属已删 / 归属已停却还开着的段。
    /// 启动后扫一遍，有则收之、无则不动；重复调用第二次返回 0、不改任何行。
    ///
    /// 【为什么不复用 SettleStaleRunningAsync】
    /// 那个按"起点明显早于本次启动"筛选，刚删几秒的孤儿进不了它的范围；
    /// 这个按"是否已删 / 是否还开着"判定，不看时间窗，也不置 AutoStoppedAt。
    ///
    /// 【为什么全部 IgnoreQueryFilters】
    /// 要收拾的恰恰是被软删过滤器藏起来的那几行；普通查询根本看不到它们。
    ///
    /// 【为什么只在最后 SaveChanges 一次】
    /// 所有改动都在同一个 DbContext 里跟踪，一次 SaveChanges 由 EF 自动包成一个事务：
    /// 要么整次清扫都落库，要么都不落。中途不保存，也就不会出现
    /// "已跟踪实体再被查询出来、数据库旧值盖掉内存新值"的问题——
    /// 步骤 1 已收的段在步骤 2 的内存列表里 EndAt 已有值，会被直接跳过。
    ///
    /// 【返回值】
    /// 本次实际改动的行数（items + work_segments）。第二次调用应为 0。
    /// </summary>
    public async Task<int> SweepOrphanTimersAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 先把还开着的段整体取出来（跟踪查询）。放在步骤 1 之前取，
        // 这样步骤 1 收掉的段在下面循环里已经是同一个内存对象、EndAt 非空，
        // 不依赖"查询会返回已跟踪对象当前值"这种细节去防重复处理。
        var openSegments = await db.WorkSegments
            .IgnoreQueryFilters()
            .Where(x => x.EndAt == null)
            .ToListAsync(ct);

        // 步骤 1：已删但还带着 RunningSince 的任务 —— 停表、闭段、清 RunningSince。
        // 终点用 DeletedAt（helper 会 clamp 到不早于 RunningSince，即 max(RunningSince, DeletedAt)），
        // ActualMinutes 用 Elapsed 结；不置 AutoStoppedAt（删除是用户主动动作，不是猜的）。
        var orphanRunning = await db.Items
            .IgnoreQueryFilters()
            .Where(x => x.RunningSince != null && x.DeletedAt != null)
            .ToListAsync(ct);

        foreach (var item in orphanRunning)
        {
            await StopTimerIfRunningAsync(db, item, item.DeletedAt!.Value, ct);
        }

        // 步骤 2：剩下的开段按归属 item 判定（一次批量取归属，别 N+1）。
        if (openSegments.Count > 0)
        {
            var itemIds = openSegments.Select(x => x.ItemId).Distinct().ToList();
            var owners = await db.Items
                .IgnoreQueryFilters()
                .Where(x => itemIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, ct);

            foreach (var segment in openSegments)
            {
                // 步骤 1 已经替它收过尾了（同一个跟踪对象，EndAt 在内存里已有值）。
                if (segment.EndAt is not null)
                {
                    continue;
                }

                owners.TryGetValue(segment.ItemId, out var owner);

                if (owner is { DeletedAt: null, RunningSince: not null })
                {
                    // 活着的任务且表还在走 —— 这是真在计时，保留开段不动。
                    continue;
                }

                // 其余三种情况与读路径（F4）共用同一个纯函数，写回与读防御的口径只有一份：
                //   item 不存在          → EndAt = StartAt（0 长，不凭空记时间）；
                //   已删                 → EndAt = max(StartAt, DeletedAt)；
                //   活着但表已停         → EndAt = clamp(CompletedAt ?? UpdatedAt, StartAt, now)。
                // 已删且还带 RunningSince 的已在步骤 1 收掉，这里只剩 RunningSince 为空的残留。
                // 其中 now 早于 StartAt（时钟回拨）时按 StartAt 收成 0 长，不写倒挂区间。
                segment.EndAt = OpenSegmentEndResolver.ResolveEnd(segment.StartAt, null, owner, now);
            }
        }

        // 只数真正被改动的行（item + segment）；二次调用没有任何 Modified 项 → 返回 0、不写库。
        var changed = db.ChangeTracker.Entries<SyncEntityBase>()
            .Count(e => e.State == EntityState.Modified);

        if (changed > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return changed;
    }
}
