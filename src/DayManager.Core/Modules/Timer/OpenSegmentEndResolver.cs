using DayManager.Core.Entities;

namespace DayManager.Core.Modules.Timer;

/// <summary>
/// 一段「还没有 EndAt」的计时段，右端到底该停在哪里。
///
/// 【为什么不能一律补成「现在」（2026-12-18 bug）】
/// 12-14 22:23:53 启动了「看数据库1章/PPT」，3 秒后把它删了。
/// 删除只写了 DeletedAt，RunningSince 没清、work_segments 里的开段也没闭；
/// 而软删全局过滤器又让所有清理查询都看不见它。
/// 读路径于是把这条早已删除的段一路补到「现在」：
/// 从 12-15 起每天的时长都从 00:00 起算，12-18 21:38 时间页成了 21 小时 41 分，
/// 晚间总结 / AI 的「任务计时」成了 1290 分钟，画像也被当成一直在做事。
///
/// 所以「EndAt == null」并不等于「此刻正在走」：
///   - 只有任务还活着、而且 RunningSince 还在，才该补到现在；
///   - 已删的停在删除那一刻，不是现在；
///   - 活着但已停（暂停 / 完成 / 放弃 / 跳过）却残留的开段，停在它最后一次结束的地方；
///   - 找不到归属任务的孤儿段按 0 长处理。
/// 哪怕清理没跑到、或被别的路径绕写，读出来的数也不会再无限膨胀。
///
/// 【为什么是纯函数、放 Core】
/// 同一套判定要同时给 WorkSegmentRepository、ProfileRepository 和以后别的读数方用。
/// 各写一份的话，迟早又出现「时间页 21 小时、画像说没事」这种同一份数据两个答案。
/// 纯函数也方便离线冒烟逐条断言边界（已删、已停、时钟回拨、归属缺失）。
/// </summary>
public static class OpenSegmentEndResolver
{
    /// <summary>
    /// 算一个计时段的右端点（结束时刻）。开段才做判定，已闭段原样返回。
    /// </summary>
    /// <param name="startAt">这一段计时的起点（WorkSegment.StartAt）。</param>
    /// <param name="endAt">库里存的结束时刻。有值表示已闭段，直接原样返回。</param>
    /// <param name="item">
    /// 这一段归属的任务，必须用 <c>IgnoreQueryFilters()</c> 取——已删任务恰恰是最需要判定的一类，
    /// 带软删过滤器会把它当成「归属缺失」，同样算错。找不到传 null。
    /// </param>
    /// <param name="now">同一个批次共用的「现在」，由调用方取一次传进来。</param>
    public static DateTimeOffset ResolveEnd(
        DateTimeOffset startAt,
        DateTimeOffset? endAt,
        Item? item,
        DateTimeOffset now)
    {
        // 已经闭了的段：原样返回。读路径只给开段补右端，不改写既有数据。
        if (endAt is not null)
        {
            return endAt.Value;
        }

        // 归属任务找不到（被物理删除 / 数据缺口）。
        // 不知道它什么时候结束，宁可当 0 长，也不能记到「现在」。
        if (item is null)
        {
            return startAt;
        }

        // 已删：停在删除那一刻，不是现在。
        // 删除时刻可能早于段的起点（时钟回拨、或段是后来补写的），
        // 取 max 保证不出现倒挂区间（StartAt > EndAt）。
        // 这一条必须排在 RunningSince 前面：12-14 那条脏数据正是
        // 「已删 + RunningSince 仍有值」，要按已删处理，停在 DeletedAt。
        if (item.DeletedAt is { } deletedAt)
        {
            return Max(startAt, deletedAt);
        }

        // 活着且表还在走（RunningSince 非空）：这才是唯一该补到「现在」的情况。
        // now 早于 StartAt（时钟回拨 / 跨设备偏移）时退回 StartAt，按 0 长算。
        if (item.RunningSince is not null)
        {
            return Max(startAt, now);
        }

        // 活着但表已经停了（暂停 / 完成 / 放弃 / 跳过），段却没闭。
        // 它停下的时刻：完成用 CompletedAt；其它状态用 UpdatedAt——
        // 暂停、放弃、跳过都会刷新 UpdatedAt，它就是最后一次状态变更（停表）的时刻。
        // 统一 clamp 到 [StartAt, now]，三个边界都收住：
        //   - UpdatedAt 早于 StartAt（脏数据 / 只改过别的字段）→ StartAt；
        //   - 停表时刻晚于 now（时钟回拨 / 被改到未来）→ now；
        //   - now 本身早于 StartAt → StartAt（0 长，不产生负区间）。
        var stoppedAt = item.CompletedAt ?? item.UpdatedAt;
        return Max(startAt, Min(stoppedAt, now));
    }

    /// <summary>
    /// 给一批计时段里的开段补上右端，已闭段不动。
    ///
    /// 【为什么批量】
    /// 调用方（时间账、画像）一次会取回来几十上百段。逐段查归属任务是 N+1；
    /// 这里只接收已经批量取好的字典，判定规则仍然是上面那一个 <see cref="ResolveEnd"/>。
    ///
    /// 【只改内存里的实体，不写库】
    /// 调用方拿的是已经脱离（或被 AsNoTracking 标记）的读快照；
    /// 补出来的 EndAt 只是「这次读数时怎么理解这个开段」，不是要落库的事实。
    /// 库里开段该由清理 / 停表写路径去收尾。
    /// </summary>
    public static void ResolveOpenEnds(
        IReadOnlyList<WorkSegment> segments,
        IReadOnlyDictionary<Guid, Item> itemsById,
        DateTimeOffset now)
    {
        foreach (var segment in segments)
        {
            if (segment.EndAt is not null)
            {
                continue;
            }

            itemsById.TryGetValue(segment.ItemId, out var item);
            segment.EndAt = ResolveEnd(segment.StartAt, null, item, now);
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;
}
