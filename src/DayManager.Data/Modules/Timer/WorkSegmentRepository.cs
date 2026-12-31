using DayManager.Core.Entities;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Data.Modules.Timer;

/// <summary>
/// 任务计时段的读取。写不在这里——见下面那条说明。
///
/// 【为什么写操作放在 ItemRepository，不在这里】
/// 开关一段计时和"改任务状态"必须是同一件事：
/// 按启动就要同时开段，暂停/完成就要同时闭段。
/// 分到两个仓储里，就得开两个 DbContext 写同一个 SQLite 文件，
/// 而 SQLite 在同一时刻只允许一个写者，这种写法迟早撞出 "database is locked"。
/// 所以写跟着状态走（在 ItemRepository 里，同一个上下文内完成），
/// 这里只负责读——读没有并发问题。
/// </summary>
public class WorkSegmentRepository
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    public WorkSegmentRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// 取与 [from, to) 有交集的所有计时段。
    ///
    /// 【为什么"还在走"的那一段也要算进来】
    /// 他此刻可能正在纸上做题，还没点完成。
    /// 那段正是这次要补进分母的部分——等到点完成才计入的话，
    /// 他看着时间页上的占比仍然是被冤枉的那个数。
    /// 库里它的 EndAt 是空，取回来之后交给 <see cref="OpenSegmentEndResolver"/> 判右端。
    ///
    /// 【为什么不能一律补成"现在"（2026-12-18 bug）】
    /// 开段不等于还在走：已删任务留下的开段（12-14「看数据库1章/PPT」）若补成"现在"，
    /// 时间页每天都会从 00:00 算到此刻。只有活着且 RunningSince 非空的任务才补 now；
    /// 已删停在 DeletedAt，已停却残留的停在 CompletedAt / UpdatedAt，归属缺失按 0 长。
    /// 判定统一在 <see cref="OpenSegmentEndResolver"/>，这里只负责批量取归属任务。
    /// </summary>
    public async Task<List<WorkSegment>> GetOverlappingAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        // 还没结束的段（EndAt == null）右端是无限的，不能被时间条件挡在外面。
        // 注意别写成 x.EndAt >= from——null 参与比较的结果是"不成立"，
        // 那一段会静默消失，而且从代码上看不出任何异常。
        // AsNoTracking：下面会往内存里的分段写解析出的 EndAt，读路径不该把任何东西写回库。
        var rows = await db.WorkSegments
            .AsNoTracking()
            .Where(x => x.StartAt < to && (x.EndAt == null || x.EndAt >= from))
            .ToListAsync(ct);

        // 同一批共用一个 now：既用于"还在走的段补到哪"，也用于"已停但残留的开段最多到哪"。
        var now = DateTimeOffset.Now;
        await ResolveOpenEndsAsync(db, rows, now, ct);

        return rows;
    }

    /// <summary>
    /// 取**开始时刻**落在 [from, to) 里的计时段。
    ///
    /// 【为什么日结要用这个，而不是上面的"有交集"（2026-12-05）】
    /// 定稿：跨零点的计时**按开始时刻归属**，不把一段切两半。
    /// 用"有交集"的话，一段 03:50–04:20 在日界 4 点时会同时落进两天：
    /// 前一天算 30 分钟、后一天也算 30 分钟，同一次工作被记了两遍。
    /// 按开始时刻取，它只属于 03:50 那一天。
    /// （时间页的"时长占比"仍用有交集——那是"这段时间我有没有在做事"，
    ///  和"这件事算哪天的成绩"是两回事。）
    /// </summary>
    public async Task<List<WorkSegment>> GetStartedInAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        // AsNoTracking：同 GetOverlappingAsync，解析出的 EndAt 只在内存里，不写回库。
        var rows = await db.WorkSegments
            .AsNoTracking()
            .Where(x => x.StartAt >= from && x.StartAt < to)
            .ToListAsync(ct);

        // 日结也会读这里：同样不能把已删 / 已停任务残留的开段补成"现在"。
        var now = DateTimeOffset.Now;
        await ResolveOpenEndsAsync(db, rows, now, ct);

        return rows;
    }

    /// <summary>
    /// 给取回来的段里的开段补右端。只在内存里改，**不 SaveChanges**（DbContext 随后释放）。
    ///
    /// 【为什么必须批量另取归属任务，且必须 IgnoreQueryFilters】
    /// 已删任务恰恰是最需要判定的那一类，带软删过滤器会查不到它，
    /// 于是被当成"归属缺失"（也按 0 长，但语义不对，还会把删除那一刻丢掉）。
    /// 又因为一次可能有几十上百个开段，必须在循环外一次查完，不能在循环里逐条查。
    /// </summary>
    private static async Task ResolveOpenEndsAsync(
        AppDbContext db,
        List<WorkSegment> rows,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var openItemIds = rows
            .Where(x => x.EndAt is null)
            .Select(x => x.ItemId)
            .Distinct()
            .ToList();

        if (openItemIds.Count == 0)
        {
            return;
        }

        var itemsById = await db.Items
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => openItemIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);

        OpenSegmentEndResolver.ResolveOpenEnds(rows, itemsById, now);
    }

    /// <summary>某一条任务分了几段做完。冒烟测试用它验证「启动→暂停」是否真接上了 work_segments 表。</summary>
    public async Task<int> CountSegmentsAsync(Guid itemId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.WorkSegments.CountAsync(x => x.ItemId == itemId, ct);
    }
}
