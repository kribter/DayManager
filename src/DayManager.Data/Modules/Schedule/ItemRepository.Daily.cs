using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;

namespace DayManager.Data.Modules.Schedule;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Daily.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
    /// <summary>
    /// 把一条记录加到指定的某一天。
    ///
    /// 【为什么单独加这个方法，而不是让界面层自己拼时间】
    /// "某一天的最后一刻"该算成几点几分，这类换算一旦在界面层重复一遍，
    /// 就会出现两处算法不一致的情况：一处按零点算，一处按 23:59 算。
    /// 表现出来的是"在明天加的任务，今天也算逾期"——日期对了，判断错了，极难查。
    /// 换算的答案只保留在 DateHelper 一处，这里只是把它用在"新增"这件事上。
    ///
    /// 给了具体几点时，这条的截止时间留空：已经有开始时间就不需要再挂一个截止，
    /// 两个都在反而说不清它到底算"到点要做"还是"当天要做完"。
    /// </summary>
    public async Task<Item> AddToDayAsync(string title, DateOnly day, TimeSpan? startTime = null,
        TimeSpan? endTime = null, CancellationToken ct = default, CompletionMode? completionMode = null,
        VerdictMode? verdictMode = null, Guid? parentTaskId = null, string? rrule = null)
    {
        DateTimeOffset? startAt = startTime is null
            ? null
            : DateHelper.StartOfDay(day).Add(startTime.Value);

        DateTimeOffset? endAt = endTime is null
            ? null
            : DateHelper.StartOfDay(day).Add(endTime.Value);

        DateTimeOffset? dueAt = startAt is null ? DateHelper.EndOfDay(day) : null;

        // 有钟点 = 定点，没钟点 = 定日。形态在这里写死，不再让下游靠 StartAt 猜。
        return await AddAsync(title, startAt, dueAt, null, ct,
            shape: startAt is null ? ItemShape.DayTask : ItemShape.Timed,
            completionMode: completionMode, verdictMode: verdictMode, parentTaskId: parentTaskId,
            rrule: rrule, endAt: endAt);
    }

    /// <summary>
    /// 新建一个阶段性目标（容器）下的一条子任务。② 可递归的落地入口：
    /// 容器本身也是 Item，所以它自己也可以作为 parentTaskId 再挂一层。
    /// 容器自己写 CompletionMode=ByChildren，不进今日清单、不进完成率分母。
    /// </summary>
    public Task<Item> AddContainerAsync(string title, DateOnly? dueDay = null,
        Guid? parentTaskId = null, Guid? projectId = null, CancellationToken ct = default)
    {
        // 形态一律写定日：容器本来就不进清单（ItemAxes.EntersDayList 过滤），
        // Shape 对它没有意义，早先按「有没有截止日」在 Unanchored / DayTask 之间挑，
        // 只是又多写一个库里 0 条的空转取值。11-22 收分类时停止写入 Unanchored，
        // 枚举值留着兼容历史，不物理删。
        return AddAsync(title, null, dueDay is { } d ? DateHelper.EndOfDay(d) : null,
            projectId, ct,
            shape: ItemShape.DayTask,
            completionMode: CompletionMode.ByChildren,
            parentTaskId: parentTaskId,
            keepNoDueAt: dueDay is null);
    }

    /// <summary>
    /// 给「每天」的记录补出今天这一条。
    ///
    /// 【为什么需要它】
    /// 界面 11-22 就给了「每天」这个新建入口，但当时只写进了当天那一条，
    /// 后面没有任何东西让它延续——用户第二天打开，发现「背单词」不见了。
    /// 一个点得出来、却不兑现的入口，比没有这个入口更糟。
    ///
    /// 【为什么是"只补今天"，而不是按 RRULE 展开未来】
    /// 展开未来要处理任选规则、例外日期、跨时区，那是 Ical.Net 那一整套；
    /// 而这里要的只有一件事：昨天有的，今天还在。
    /// 「每天各算一次」的口径也正好只需要今天这一条——漏了不滚、不欠账。
    ///
    /// 【为什么用 RecurrenceParentId 串成链，而不是复制成互不相干的记录】
    /// 链上每条都是真实记录，各自有自己的完成状态和完成时间，
    /// "上周背了几天"才查得出来。
    /// 同时这个字段天然就是"这条已经长出过下一天"的标记——幂等靠它，
    /// 不需要再加一张表或者一个"已生成到某天"的游标。
    ///
    /// 【为什么只补一天，不补中间漏掉的日子】
    /// 每天各算一次意味着漏了就漏了：三天没打开软件，那三天就是没背。
    /// 补一串出来等于凭空造出三条"你没做的事"——正是这个软件要避免的欠账感。
    ///
    /// 【为什么可以反复调用】
    /// 已有人指向的记录直接跳过，所以一天里调多少次都只多出一条。
    /// </summary>
    public async Task<int> EnsureDailyInstancesAsync(DateOnly today, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 【跨进程串行化】App 和 Api 是两个进程、都会调这个方法，并发下「查 successorIds → 补」之间没有锁，
        // 两边都看不到对方的补，会分叉出两条「今天」的实例（用户会看到"勾完一条还有一条"）。
        // BEGIN IMMEDIATE 立即取 SQLite 写锁，后到的那次等在这里，进来再查时就能看到先到那次刚补的实例。
        // 关掉 EF 自动事务，避免和手写事务冲突（与 SoftDeleteAsync 同一套写法）。
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
        await db.Database.ExecuteSqlRawAsync("BEGIN IMMEDIATE;", ct);

        var dailies = await db.Items
            .Where(x => x.DeletedAt == null
                     && x.CompletionMode == CompletionMode.PerOccurrence
                     // 【为什么不补 VerdictMode.Never 的那些】
                     // 它们压根不进清单（见 ItemAxes.EntersDayList），
                     // 补出来只是每天多一条谁也看不见、也不参与任何统计的记录。
                     // 22:37 实测踩过一次："0点上床睡觉"和"背单词"一起被补了出来，
                     // 而前者就算摆在今天的清单里也不会显示。
                     && x.VerdictMode != VerdictMode.Never)
            .ToListAsync(ct);

        if (dailies.Count == 0)
        {
            await db.Database.ExecuteSqlRawAsync("COMMIT;", ct);
            return 0;
        }

        // 【墓碑也算「长过】——11-28 用户报「每天的任务怎么都删不掉」
        // 以前这里滤掉了 DeletedAt，于是删掉今天这条后，昨天那条被判成
        // "还没长出过后代" → 下次启动又补一条一模一样回来。
        // 真实库两条路径都复现了：11-27 23:03 删、23:45 复活；11-28 09:40 删（改成只做一次后再删）、23:31 复活。
        // 删除的语义是"这件事到此为止"，不是"今天先歇一天之后再续上"；
        // 所以判据只看有没有指向它的记录，不看那条记录是死是活。
        // 【必须 IgnoreQueryFilters】光删掉 where 里的 DeletedAt 不够——
        // Items 有全局过滤器，墓碑还是会被悄悄滤掉，第一次改就栽在这里（第 51 节 ⑤ 抓出来的）。
        var successorIds = (await db.Items
                .IgnoreQueryFilters()
                .Where(x => x.RecurrenceParentId != null)
                .Select(x => x.RecurrenceParentId!.Value)
                .ToListAsync(ct))
            .ToHashSet();

        var created = 0;

        foreach (var item in dailies)
        {
            // 这条属于哪一天：定日的记录 DueAt 就是"那天最后一刻"，
            // 只有定点型才需要看 StartAt。两个都没有的历史数据退到创建时间。
            var day = item.DueAt is { } due
                ? ItemPresence.LocalDay(due)
                : item.StartAt is { } start
                    ? ItemPresence.LocalDay(start)
                    : ItemPresence.LocalDay(item.CreatedAt);

            // 今天或未来建的：还没到需要延续的时候。
            if (day >= today)
            {
                continue;
            }

            // 链条已经往下长过一条了，别再长第二条。
            if (successorIds.Contains(item.Id))
            {
                continue;
            }

            // 重复规则：今天不命中就不补（"工作日"遇到周末不补，等下个命中日再补）。
            // 旧数据没写 RRule 的，默认当"每天"，保持老行为不变。
            if (!RepeatRule.Matches(string.IsNullOrWhiteSpace(item.RRule) ? "FREQ=DAILY" : item.RRule, today))
            {
                continue;
            }

            // 继承模板的时间：「每天 12-13 点」补出来的实例也是今天 12-13 点。
            //
            // 【为什么要沿链往回找一个真给了时间的那条（2026-12-05 用户报）】
            // 用户现象：「昨天设了时间的每日任务，到了今天 AI 就看不出来时间，需要再保存一遍」。
            // 原因不在"继承"本身，而在"从哪条继承"：以前只看**紧邻的前一条**。
            // 只要那条是"还没有时间"的时候生成出来的（比如时间是在它生成之后的夜里补上的，
            // 或者早先某天的实例就是无时间的历史数据），时间就断在这里，
            // 后面每天都要靠用户手动再保存一次才续得上。
            // 换成"沿 RecurrenceParentId 往上找最近一条有关键时刻的记录"，
            // 断一次也只断一天，而不是把后面的链全部带走。
            var schedule = await NearestConfiguredAncestorAsync(db, item, ct);

            DateTimeOffset? startAt = schedule?.StartAt is null
                ? null
                : DateHelper.StartOfDay(today).Add(schedule.StartAt.Value.ToLocalTime().TimeOfDay);
            DateTimeOffset? endAt = schedule?.EndAt is null
                ? null
                : DateHelper.StartOfDay(today).Add(schedule.EndAt.Value.ToLocalTime().TimeOfDay);

            db.Items.Add(new Item
            {
                Title = item.Title,
                Notes = item.Notes,
                Kind = item.Kind,

                // 有时间的每天，补出的实例是定点；没时间才是定日。
                // 「每天」这个性质由 CompletionMode 表达，不靠 Shape。
                Shape = startAt is null ? ItemShape.DayTask : ItemShape.Timed,
                CompletionMode = CompletionMode.PerOccurrence,
                RRule = item.RRule,
                VerdictMode = item.VerdictMode,

                StartAt = startAt,
                EndAt = endAt,
                DueAt = startAt is null ? DateHelper.EndOfDay(today) : null,
                TimeZoneId = item.TimeZoneId,

                // 归属、估时、最小启动步骤都跟着走：还是同一件事，只是换了一天。
                ProjectId = item.ProjectId,
                ParentTaskId = item.ParentTaskId,
                EstimateMinutes = item.EstimateMinutes,
                MinimalStep = item.MinimalStep,
                SortOrder = item.SortOrder,

                // 【2026-12-05 补】标签 / 优先级 / 提醒 / 时长以前没带，于是"每天"的事
                // 第二天就丢了标签和高优先级——AI 读不到，界面也看不出。
                // 取值跟时间一样优先用"最近一条配过的祖先"：爸爸可能是没配好之前生成的。
                Tags = item.Tags ?? schedule?.Tags,
                Priority = item.Priority != Priority.Normal
                    ? item.Priority
                    : schedule?.Priority ?? Priority.Normal,
                Reminders = item.Reminders,
                DurationMinutes = item.DurationMinutes,

                // 串成链：接在前一条后面，OriginalStart 记下它替代的是哪一次。
                RecurrenceParentId = item.Id,
                OriginalStart = item.DueAt ?? item.StartAt,

                Status = ItemStatus.Pending
            });

            created++;
        }

        if (created > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        await db.Database.ExecuteSqlRawAsync("COMMIT;", ct);
        return created;
    }

    /// <summary>
    /// 沿重复链往回找最近一条**配过东西**的记录（有时间 / 有标签 / 非普通优先级），
    /// 用来给新实例继承时刻与标签这些"系列属性"。
    ///
    /// 【为什么不能只看爸爸】见上面 EnsureDailyInstancesAsync 里的说明：
    /// 爸爸可能是在"还没配"的时候生成出来的，时间是之后才补上的。
    /// 那时如果只认爸爸，时间就断在这里，后面每天都要用户手动再保存一遍。
    ///
    /// 【为什么有上限】链可能是历史脏数据（甚至有环），
    /// 加个上限最多是"没找到"，不会让补实例卡死。
    /// </summary>
    private static async Task<Item?> NearestConfiguredAncestorAsync(
        AppDbContext db, Item item, CancellationToken ct)
    {
        const int MaxHops = 400;

        var current = item;

        for (var hop = 0; hop < MaxHops; hop++)
        {
            if (current.StartAt is not null
                || !string.IsNullOrWhiteSpace(current.Tags)
                || current.Priority != Priority.Normal)
            {
                return current;
            }

            if (current.RecurrenceParentId is not { } parentId)
            {
                return null;
            }

            var parent = await db.Items
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == parentId, ct);

            if (parent is null)
            {
                return null;
            }

            current = parent;
        }

        return null;
    }

    /// <summary>
    /// 把一条记录改成「每天」，或改回「只做一次」。
    ///
    /// 【为什么需要它】
    /// 新建时能选「每天」，**建完就改不了**——界面菜单没有这一项，AI 的动作里也没有。
    /// 于是"每天跑 5km"一旦被按天摊成 N 条一次性待办，就再也没办法把它们收回来：
    /// 每天叠一条同名、欠账天天滚，而且摊到哪天为止就在哪天集体消失。
    ///
    /// 【为什么改成每天时要顺手清旧账】
    /// 那 N 条里没做完的会作为"逾期欠账"每天滚进清单，和新的每天实例叠在一起
    /// （11-24 12:06 用户截图里「背单词」叠成两条，走的就是这个机制）。
    /// 只改形态不清旧账，等于换个形式继续乱。
    /// 清的范围卡得很窄：**同名、更早、还没做完、不是容器**；已完成的一条不碰。
    /// </summary>
    public async Task<int> SetDailyAsync(Guid id, bool daily, string? rrule = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FindAsync([id], ct);
        if (item is null)
        {
            return 0;
        }

        item.CompletionMode = daily ? CompletionMode.PerOccurrence : CompletionMode.Once;
        // 改成每天时写 RRule（不传默认 FREQ=DAILY）；改回单次就清掉。
        item.RRule = daily ? (string.IsNullOrWhiteSpace(rrule) ? "FREQ=DAILY" : rrule) : null;

        var cleared = 0;

        if (daily)
        {
            var now = DateTimeOffset.Now;
            var today = ItemPresence.LocalDay(now);

            var leftovers = await DailyLeftoversQuery(db, item.Title, today, id).ToListAsync(ct);

            foreach (var left in leftovers)
            {
                // 【清旧账也要停表】这些同名旧账里可能正有一条在走表（InProgress + RunningSince）。
                // 只置 DeletedAt 会留下开段和 RunningSince，被软删过滤器藏起来后永远收不到；
                // 先停表 + 闭段再落墓碑，终点与墓碑时刻用同一个 now。
                // 用户主动清旧账，不是系统猜的结算，不置 AutoStoppedAt。
                await StopTimerIfRunningAsync(db, left, now, ct);

                // 软删而不是物理删：万一误伤同名但不同的事，还能从库里捞回来。
                left.DeletedAt = now;
                cleared++;
            }
        }

        await db.SaveChangesAsync(ct);
        return cleared;
    }

    /// <summary>改成每天之前先问一句会清掉几条（界面确认弹窗要显示这个数字）。</summary>
    public async Task<int> CountDailyLeftoversAsync(string title, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var today = ItemPresence.LocalDay(DateTimeOffset.Now);
        return await DailyLeftoversQuery(db, title, today, Guid.Empty).CountAsync(ct);
    }

    /// <summary>
    /// 「同一件事更早没做完的残渣」：同名、今天之前到期、未完成、不是容器。
    ///
    /// 【为什么用标题匹配】
    /// 没有更强的归属可用——这些记录是当初一次性摊出来的，
    /// 除了标题没有任何字段能说明它们属于同一件事（那时还没给它们 project）。
    /// 按标题有误伤同名另一件事的可能，但代价只是软删（能恢复），
    /// 比留着它们天天滚成逾期欠账要轻。
    /// </summary>
    private static IQueryable<Item> DailyLeftoversQuery(
        AppDbContext db, string title, DateOnly today, Guid excludeId)
    {
        var dayStart = DateHelper.StartOfDay(today);

        return db.Items.Where(x =>
            x.DeletedAt == null
            && x.Id != excludeId
            && x.Title == title
            && x.CompletionMode != CompletionMode.ByChildren
            && x.Status != ItemStatus.Done
            && x.Status != ItemStatus.Abandoned
            && x.DueAt != null
            && x.DueAt < dayStart);
    }

    /// <summary>
    /// 新建一条「只有截止日的事」—— 第三种形态的专用入口。
    ///
    /// 【为什么不再转调 AddToDayAsync】
    /// 11-21 的事故根就在这里：旧版两个入口落库长得一模一样，
    /// 形态只能靠推断，于是常驻带把 18 条定日待办全收了进去。
    /// 现在这里显式写 Shape = DeadlineOnly，两者在库里第一次能被区分。
    /// 数据仍然只是 StartAt 空 + DueAt = 截止日最后一刻（三条完成语义靠时间轴滑动），
    /// 差别在那一列声明，不是新状态机。
    ///
    /// 【为什么不摊派、不给具体钟点】
    /// 给了 StartAt 就变成定点日程；摊到各天就变成一串定日待办。
    /// 两者都会把「最晚这天，中间哪天做都行」讲成「那天才需要面对」。
    /// </summary>
    public Task<Item> AddDeadlineAsync(string title, DateOnly deadline, CancellationToken ct = default)
    {
        return AddAsync(title, null, DateHelper.EndOfDay(deadline), null, ct,
            shape: ItemShape.DeadlineOnly);
    }

    /// <summary>
    /// 新建一条记录。
    ///
    /// 【为什么没给时间时默认截止到"今天结束"】
    /// 因为用户调研得到的结论是：没有具体时间的待办会被无限期推迟。
    /// 默认挂到今天，至少它会待在今天的清单上，
    /// 今晚回顾时你不得不面对它：要么做，要么明确改期，要么删掉——不能装看不见。
    ///
    /// 【shape / completionMode / verdictMode / parentTaskId 为什么都是可选末尾参数】
    /// 冒烟和老调用方大量用位置参数 AddAsync("x", null, now)，签名不能动。
    /// 但所有「正经入口」都必须显式传 shape：不传时按时间兜底推断，
    /// 只用于测试夹具和历史兼容，生产路径别依赖这个兜底。
    /// </summary>
    public async Task<Item> AddAsync(string title, DateTimeOffset? startAt = null, DateTimeOffset? dueAt = null,
        Guid? projectId = null, CancellationToken ct = default,
        ItemShape? shape = null, CompletionMode? completionMode = null,
        VerdictMode? verdictMode = null, Guid? parentTaskId = null,
        bool keepNoDueAt = false, string? rrule = null, DateTimeOffset? endAt = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("标题不能为空", nameof(title));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = new Item
        {
            Title = title.Trim(),
            StartAt = startAt,
            EndAt = endAt,
            // 没指定任何时间时，默认截止到今晚最后一刻，保证它一定出现在今天的清单里。
            // keepNoDueAt 只对容器开：容器不进清单，不该被这个兜底硬塞一个今天的截止日，
            // 否则「无锚的阶段性目标」在数据上看起来像一条今天到期的事。
            DueAt = dueAt ?? (startAt == null && !keepNoDueAt ? EndOfToday() : null),

            // 兜底推断只按时间字段，且只服务没传 shape 的老调用。
            Shape = shape ?? (startAt is not null ? ItemShape.Timed : ItemShape.DayTask),
            CompletionMode = completionMode ?? CompletionMode.Once,
            VerdictMode = verdictMode ?? VerdictMode.Judged,
            ParentTaskId = parentTaskId,
            RRule = rrule,

            // 挂到某个大任务下面。在大任务详情页里加子任务时传过来。
            //
            // 【为什么字符串 project（AI 拆解时用名字）和这里的 projectId 要分开】
            // AI 拆一件大事时还没见到项目实体，只能说"这八条都属于『开题报告』"；
            // 而人在详情页里加的时候，这一页打开的就是那个项目，id 是已知的。
            // 两条路最终写的是同一个字段，只是入口不同。
            ProjectId = projectId,

            // 记录创建时的时区，将来做重复日程跨时区展开时要用到。
            // TimeZoneInfo.Local.Id 在 Windows 上给的是中文 Windows 时区名（如 "China Standard Time"），
            // 严格来说应该转成 IANA 格式（"Asia/Shanghai"）。M1 阶段先原样存，
            // 等做重复日程（它会用到 Ical.Net，需要 IANA）时再统一转换。
            TimeZoneId = TimeZoneInfo.Local.Id
        };

        db.Items.Add(item);
        await db.SaveChangesAsync(ct);
        return item;
    }
}
