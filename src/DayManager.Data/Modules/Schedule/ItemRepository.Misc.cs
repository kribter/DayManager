using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;

namespace DayManager.Data.Modules.Schedule;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Misc.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
    /// <summary>按 id 取一条（含已完成的，不限哪一天）。委托的事件触发要用它查"那条做完了没"。</summary>
    public async Task<Item?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    }

    /// <summary>搜标题 + note，跨日期（所有未删的），按创建时间倒序。搜索功能用。</summary>
    public async Task<List<Item>> SearchAsync(string query, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var q = query.Trim();
        if (q.Length == 0)
        {
            return new List<Item>();
        }

        return await db.Items
            .Where(x => x.Title.Contains(q) || (x.Notes != null && x.Notes.Contains(q)))
            .OrderByDescending(x => x.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 按状态查一段日期里的记录，**包含界面上被藏起来的**（跳过 / 放弃）——2026-12-23 P2-6 旧账。
    ///
    /// 【为什么不能复用 GetDayListAsync】
    /// 界面清单的口径是「用户此刻能看到什么」：放弃的永远藏起来（IsHiddenOn），当天跳过的那天藏起来。
    /// 所以 query_items 按 status=skipped / abandoned 去筛 GetDayList 的结果，几乎永远是空。
    /// AI 要回答「我昨天跳过了什么 / 哪些事我放弃了」，得能看见这些被藏起来的记录。
    ///
    /// 【日期怎么算「属于这一天」】
    /// 任一时间字段落在这个范围就算：StartAt（定时）、DueAt（定日/截止）、SkippedAt（哪天跳的）、
    /// AbandonedAt（哪天放弃的）。一条「排在这天、但昨天就跳过了」的记录，按排期日查得到、
    /// 按跳过日也查得到；没有开始/截止时间的零散事被放弃时，靠 AbandonedAt 也能查到。
    /// 范围与界面同一套日界：[startDay 的日界时刻, endDay 次日的日界时刻)，见 DayBoundary.RangeOf。
    ///
    /// 软删的（DeletedAt 非空）由全局查询过滤器挡掉，和界面一样不出现。
    /// 关键词不在这里筛：调用方（RunQueryItemsAsync）拿到候选后沿用原来的内存过滤（不区分大小写）。
    /// 两个日期都为 null = 不限日期（关键词跨全部日期搜用）。
    /// </summary>
    public async Task<List<Item>> GetItemsByStatusIncludingHiddenAsync(
        ItemStatus status,
        DateOnly? startDay,
        DateOnly? endDay,
        int dayStartHour = DayBoundary.DefaultStartHour,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var query = db.Items.Where(x => x.Status == status);

        if (startDay is not null || endDay is not null)
        {
            var first = startDay ?? endDay!.Value;
            var last = endDay ?? startDay!.Value;
            if (last < first)
            {
                return new List<Item>();
            }

            var hour = DayBoundary.ClampSetting(dayStartHour);
            var start = DayBoundary.RangeOf(first, hour).Start;
            var end = DayBoundary.RangeOf(last, hour).End;

            query = query.Where(x =>
                (x.StartAt != null && x.StartAt >= start && x.StartAt < end)
                || (x.DueAt != null && x.DueAt >= start && x.DueAt < end)
                || (x.SkippedAt != null && x.SkippedAt >= start && x.SkippedAt < end)
                || (x.AbandonedAt != null && x.AbandonedAt >= start && x.AbandonedAt < end));
        }

        var items = await query.ToListAsync(ct);

        // 排序在内存里做：没有日期窗口（关键词跨全部日期搜）时按创建时间倒序（和 SearchAsync 一致）；
        // 有窗口时按「这条自己的时刻」正序，同一时刻再按人工排序号。
        return startDay is null && endDay is null
            ? items.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.SortOrder).ToList()
            : items.OrderBy(x => x.StartAt ?? x.DueAt ?? x.SkippedAt ?? x.AbandonedAt ?? x.CreatedAt)
                .ThenBy(x => x.SortOrder)
                .ToList();
    }

    /// <summary>
    /// 改「最小启动步骤」——两分钟能做完的第一步。
    ///
    /// 【为什么值得单独开一个方法，而不是让调用方自己改字段】
    /// 跟改标题一个道理：真正的规则是"空白就当成没有"和"不能超长"，
    /// 写在外面迟早有一处忘了去空白，存进去一个空格，
    /// 界面上就多出一行空的「第一步：」。
    ///
    /// 【为什么允许传 null 把它清掉】
    /// AI 拆解时给每条都填了第一步，但填得不好的情况也有
    /// （比如 AI 给的"第一步"其实还是整件事）。
    /// 那时用户要能把它去掉，而不是被迫天天看一句没用的话。
    /// </summary>
    public async Task<Item?> SetMinimalStepAsync(Guid id, string? value,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        item.MinimalStep = trimmed is { Length: > MaxMinimalStepLength }
            ? trimmed[..MaxMinimalStepLength]
            : trimmed;

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>「最小启动步骤」的长度上限，与 AppDbContext 里的 HasMaxLength 保持一致。</summary>
    private const int MaxMinimalStepLength = 500;

    /// <summary>
    /// 软删除。
    ///
    /// 【为什么不是真的 Remove】
    /// 见 SyncEntityBase.DeletedAt 的说明：真删掉的话，将来手机和电脑同步时，
    /// 另一台设备根本不知道"这条被删了"，会把它当成从来没存在过，于是又同步回来。
    /// 留下墓碑，删除这个动作才能被传播。
    /// </summary>
    public async Task SoftDeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 和 EnsureDailyInstancesAsync 一样取写锁：删链尾和补实例并发时，
        // 两边都读旧快照会竞态（删了模板却补出新实例、或反之）。
        // 关掉 EF 的自动事务，否则 SaveChanges 遇到多条 UPDATE 会再开一个事务，
        // 和手写 BEGIN IMMEDIATE 冲突（cannot start a transaction within a transaction）。
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
        await db.Database.ExecuteSqlRawAsync("BEGIN IMMEDIATE;", ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            await db.Database.ExecuteSqlRawAsync("COMMIT;", ct);
            return;
        }

        var now = DateTimeOffset.Now;

        // 【「每天」删的是整件事，不是这一天】——11-28 用户报「每日任务删不掉，重启又出现」
        // 只软删今天这一条的话，链上昨天那条仍是 PerOccurrence，
        // 下次启动 EnsureDailyInstancesAsync 会当它是模板再补一条（判据那边已修，这里是第二道闸）。
        // 同时把链上更早没做完的那些一起收掉，否则它们会以"历史欠账"的身份继续挂在过去的页面里。
        // 已完成 / 已放弃的保留：它们是发生过的事实，删掉会让时间页的统计凭空变少。
        var isChained = item.CompletionMode == CompletionMode.PerOccurrence
                        || item.RecurrenceParentId is not null;

        // 【只有删「最新那一环」才算结束这件事】
        // 删链尾（通常就是今天这条）= 不要这个每日任务了，连带把链上没做完的旧账一起收掉，
        // 免得用户翻历史页还看到一串「背单词 未完成」。
        // 删中间某天（它还有后代）= 只清理那一天，今天/明天照常延续——
        // 否则用户只想去掉上周三漏做的那一条，结果整个每天任务都没了。
        // 已完成的即使是链尾也不连带：那是在清理一条事实记录，不该因此停掉整件事。
        if (isChained && item.Status is not (ItemStatus.Done or ItemStatus.Abandoned))
        {
            // 墓碑也算后代：之前删过下一天，说明这条已经"交过棒"了，不是链尾。
            var hasSuccessor = await db.Items.IgnoreQueryFilters()
                .AnyAsync(x => x.RecurrenceParentId == item.Id, ct);

            if (!hasSuccessor)
            {
                var chainIds = await LoadDailyChainIdsAsync(db, id, ct);
                var open = await db.Items
                    .Where(x => chainIds.Contains(x.Id)
                                && x.DeletedAt == null
                                && x.Status != ItemStatus.Done
                                && x.Status != ItemStatus.Abandoned)
                    .ToListAsync(ct);

                foreach (var entry in open)
                {
                    // 【连带删也要停表】链上这些未完成项里可能正有一条在走表
                    // （比如昨天那条 InProgress 还没停）。先停表 + 闭段，再落墓碑：
                    // 只写 DeletedAt 会把它变成"已删但 RunningSince 还在"的孤儿——
                    // 被软删过滤器藏起来后，退出/启动清理都看不到它（12-18 bug）。
                    // 用户主动删链，不是系统猜的结算，所以不置 AutoStoppedAt；
                    // 终点与墓碑时刻用同一个 now。
                    await StopTimerIfRunningAsync(db, entry, now, ct);
                    entry.DeletedAt = now;
                }
            }
        }

        // 【删 Done/Abandoned 的链尾要摘掉父指针】
        // 墓碑还留着 RecurrenceParentId 的话，EnsureDaily 会以为 parent"已经有后继"、
        // 明天不再生成实例 → 整个每天任务停摆。只有"无后继的链尾"才摘（链中间保留链）。
        if (isChained
            && item.Status is ItemStatus.Done or ItemStatus.Abandoned
            && item.RecurrenceParentId is not null)
        {
            var hasSuccessor = await db.Items.IgnoreQueryFilters()
                .AnyAsync(x => x.RecurrenceParentId == item.Id, ct);

            if (!hasSuccessor)
            {
                item.RecurrenceParentId = null;
            }
        }

        // 当前这条无论什么状态都要消失——用户点的就是它。
        // 【先在 DeletedAt 之前停表】若它正在走表：结算 ActualMinutes（到 now）、清 RunningSince、
        // 把所有还开着的段在 now 收尾，然后再落墓碑。顺序反了或漏了任何一步，
        // 都会留下"已删 + RunningSince + 开段"的孤儿，时间账会把它一路补到"现在"。
        // 用户主动删除不是忘停，不置 AutoStoppedAt；终点用与墓碑相同的 now。
        await StopTimerIfRunningAsync(db, item, now, ct);
        item.DeletedAt ??= now;

        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync("COMMIT;", ct);
    }

    /// <summary>
    /// 沿 RecurrenceParentId 把同一条「每天」链上的记录全找出来（先向上找根，再向下收全体）。
    ///
    /// 【为什么要整条链】
    /// 每天一条、串成链：只删今天这条，昨天那条仍是 PerOccurrence，会被当成模板再补一条。
    /// 而删的若是中间某天，只往下收会漏掉更早的欠账，所以先找到根再往下走。
    /// </summary>
    private static async Task<List<Guid>> LoadDailyChainIdsAsync(
        AppDbContext db, Guid seedId, CancellationToken ct)
    {
        // 这个量级（几百条）一次拉 (Id, ParentId) 在内存里走图最省事；
        // 递归 CTE 要手写 SQL、还要自己防环，不值得为这点数据量上。
        // 【必须 IgnoreQueryFilters】链里若有墓碑（中间某天被删过），
        // 全局软删过滤器会把它从图里滤掉，向上找根/向下 BFS 都在断点停住，
        // 根（模板）和更早的未完成实例收不进来——删链尾就删不干净。
        var pairs = await db.Items
            .IgnoreQueryFilters()
            .Select(x => new { x.Id, x.RecurrenceParentId })
            .ToListAsync(ct);

        var byId = pairs.ToDictionary(x => x.Id);
        var children = pairs
            .Where(x => x.RecurrenceParentId is not null)
            .GroupBy(x => x.RecurrenceParentId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        // 向上找根：防环兜一手，理论上不该出现（每天只往后长一条）。
        var root = seedId;
        var guard = 0;
        while (byId.TryGetValue(root, out var node)
               && node.RecurrenceParentId is { } parent
               && guard++ < 1000)
        {
            root = parent;
        }

        // 从根向下 BFS 收全体。
        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current))
            {
                continue;
            }

            ids.Add(current);

            if (children.TryGetValue(current, out var kids))
            {
                foreach (var kid in kids)
                {
                    queue.Enqueue(kid);
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// 标题超过上限的存量记录（「标题存量清理」扫描用）。
    ///
    /// 【为什么在内存里筛 Length 而不写进 Where】
    /// 一个人用的库就几百条，读出来筛没有性能问题；而 `x.Title.Length > n`
    /// 要依赖 EF 把字符串长度翻译成 SQL 的 length()，不同提供程序行为不完全一致，
    /// 这种"存量扫描"失败一次就整块功能不可用。宁可整表读出来。
    /// </summary>
    public async Task<List<Item>> GetLongTitleItemsAsync(int maxLength, int limit = 30, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var rows = await db.Items.AsNoTracking()
            .OrderByDescending(x => x.UpdatedAt)
            .ToListAsync(ct);

        return rows
            .Where(x => x.Title.Trim().Length > maxLength)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// 最近若干天「完成任务的实际耗时」按天汇总（容量校准用）。
    ///
    /// 【口径】只数当天完成（CompletedAt 落在那天日界内）、且 ActualMinutes &gt; 0 的记录；
    /// 同一天完成的多条相加。不用屏幕使用记录——那里面含浏览网页、摸鱼，
    /// 拿来估"一天能做事多久"会系统性偏高。
    /// </summary>
    public async Task<List<(DateOnly Day, int Minutes)>> GetCompletedActualMinutesByDayAsync(
        DateOnly fromDay, DateOnly toDay, int dayStartHour, CancellationToken ct = default)
    {
        var (start, _) = DayBoundary.RangeOf(fromDay, dayStartHour);
        var (_, end) = DayBoundary.RangeOf(toDay, dayStartHour);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var done = await db.Items.AsNoTracking()
            .Where(x => x.Status == ItemStatus.Done
                        && x.CompletedAt != null
                        && x.CompletedAt >= start
                        && x.CompletedAt < end)
            .Select(x => new { x.CompletedAt, x.ActualMinutes })
            .ToListAsync(ct);

        return done
            .GroupBy(x => DayBoundary.Resolve(x.CompletedAt!.Value, dayStartHour))
            .Select(g => (g.Key, g.Sum(x => x.ActualMinutes ?? 0)))
            .OrderBy(x => x.Key)
            .ToList();
    }

    // ---------- 日期换算的小工具 ----------

    /// <summary>今天最后一刻（23:59:59.999），用作默认的截止时间。</summary>
    private static DateTimeOffset EndOfToday()
    {
        return DateHelper.EndOfDay(DateOnly.FromDateTime(DateTime.Now));
    }
}
