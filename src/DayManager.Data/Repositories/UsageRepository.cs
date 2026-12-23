using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Planning;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Repositories;

/// <summary>
/// 设备使用时长的读写与统计。
///
/// 【为什么统计在仓储里做，不把原始数据捞出来在界面上算】
/// 一年的会话有几万条，全捞进内存再分组，界面每刷新一次就要算一遍。
/// 让数据库做分组求和，只把几行结果传回来——SQL 的 GROUP BY 就是干这个的。
/// </summary>
public class UsageRepository
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    /// <summary>
    /// 任务计时段。**时间账的另一半分母**。
    ///
    /// 【为什么设备使用统计要去读它】
    /// 只算坐在屏幕前的时间，分母天然偏小：
    /// 你在纸上做题、看纸质书、出门办事的两小时，在这张表里等于不存在，
    /// 于是"娱乐占多少"被系统性高估，AI 会说出"你今天都在玩"这种冤枉人的话。
    /// 两路数据必须合起来看，合的地方就是这里——只此一处，
    /// 分开各算一遍迟早出现"时间页说 3 小时、AI 说 2 小时"这种对不上的情况。
    /// </summary>
    private readonly WorkSegmentRepository _work;

    public UsageRepository(IDbContextFactory<AppDbContext> factory, WorkSegmentRepository work)
    {
        _factory = factory;
        _work = work;
    }

    /// <summary>当前正在用的应用（最近一次采样的应用名 + 窗口标题）。「此刻在干什么」喂给 AI 用。</summary>
    public sealed record CurrentUsage(string? AppName, string? WindowTitle);

    /// <summary>取最近一次采样，当作「此刻在干什么」里的前台软件。</summary>
    public async Task<CurrentUsage?> GetCurrentAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var latest = await db.UsageSessions
            .Where(x => x.DeletedAt == null)
            .OrderByDescending(x => x.EndAt)
            .FirstOrDefaultAsync(ct);

        return latest is null ? null : new CurrentUsage(latest.AppName, latest.WindowTitle);
    }

    /// <summary>
    /// 开始一段会话。采集器发现"前台换了个应用"时调用。
    /// </summary>
    public async Task<UsageSession> StartAsync(
        DevicePlatform platform,
        string appId,
        string? appName,
        string? windowTitle,
        bool isEntertainment,
        DateTimeOffset at,
        string? deviceId = null,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var session = new UsageSession
        {
            Platform = platform,
            AppId = appId,
            AppName = appName,
            WindowTitle = windowTitle,
            IsEntertainment = isEntertainment,
            StartAt = at,
            EndAt = at,
            DurationSeconds = 0,
            DeviceId = deviceId
        };

        db.UsageSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session;
    }

    /// <summary>
    /// 把一段会话的结束时间推到此刻。**不动 DurationSeconds**。
    ///
    /// 【为什么每次采样都推 EndAt，而不是只在结束时写一次】
    /// 程序被关掉、电脑被合上的那一刻，是没有机会写"结束"的。
    /// 如果只在正常切换时才写，最后一段会话就会停在几小时前——
    /// 下次开机看到"昨天用了 14 小时"，而这个数把关机的时间也算成了使用。
    /// 每次采样都推一下，关机时它停在最后一次采样，误差只有几秒。
    ///
    /// 【为什么这里不再顺手算 DurationSeconds = EndAt - StartAt】
    /// 那样算出来的是"墙上的钟走了多久"，不是"人真的用了多久"。
    /// 中间去吃饭的十分钟、合盖睡眠的八小时都会被算进去。
    /// 时长只由 AddActiveSecondsAsync 逐次累加，这个数才是干净的。
    /// </summary>
    public async Task ExtendAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var session = await db.UsageSessions.FirstOrDefaultAsync(x => x.Id == sessionId, ct);
        if (session is null)
        {
            return;
        }

        session.EndAt = at;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 给一段会话累加"确实在用"的秒数。
    ///
    /// 【为什么不直接用 EndAt - StartAt 算时长】
    /// 那是墙上的钟走了多久，不是人真的用了多久。
    /// 人离开十分钟再回来用同一个软件，按时间差算就多出十分钟，
    /// 一天下来"用了 9 小时"里可能有两个小时是在吃饭。
    /// 而这份数据是干预引擎和 AI 排期的唯一输入——数字虚高，
    /// 后面的每一句劝告都建立在谎话上。
    /// 所以采集器每次采样只把**这一次采样间隔**加进去，空档自然不算。
    /// </summary>
    public async Task AddActiveSecondsAsync(
        Guid sessionId,
        int seconds,
        DateTimeOffset at,
        string? windowTitle = null,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var session = await db.UsageSessions.FirstOrDefaultAsync(x => x.Id == sessionId, ct);
        if (session is null)
        {
            return;
        }

        // EndAt 一直往前推：程序被强杀时没有机会写"结束"，
        // 结束时间停在哪里，这段就记到哪里，误差最多一个采样间隔。
        session.EndAt = at;

        if (seconds > 0)
        {
            session.DurationSeconds += seconds;
        }

        // 窗口标题跟着刷新：同一个应用里换了文件/页面，取最新的那个才有参考价值。
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            session.WindowTitle = windowTitle;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 结束一段会话（前台切走了，或者人离开了）。
    /// </summary>
    public async Task EndAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
    {
        await ExtendAsync(sessionId, at, ct);
    }

    /// <summary>
    /// 把上次没有正常结束的会话收尾。程序启动时调用。
    ///
    /// 【为什么需要它】
    /// 上次可能是崩溃、被任务管理器杀掉、或者直接关机。
    /// 这些情况下内存里"当前会话"的 id 一起消失了，
    /// 那条记录的 EndAt 停在关机前的最后一次采样——这已经是对的（见 ExtendAsync），
    /// 这里只是把它标记清楚，避免以后误认为"还开着"。
    /// </summary>
    public async Task<int> CloseOrphansAsync(DateTimeOffset startedAt, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        // 只有"结束时间早于本次启动很久"的才算孤儿；
        // 刚刚还在写的那一条不算（可能是上一次进程还没完全退出）。
        var cutoff = startedAt.AddMinutes(-5);

        var orphans = await db.UsageSessions
            .Where(x => x.EndAt < cutoff && x.DurationSeconds > 0)
            .OrderByDescending(x => x.EndAt)
            .Take(50)
            .ToListAsync(ct);

        // 时长已经在每次采样时算好了，这里没有要改的数据。
        // 保留返回条数是为了让调用方能记日志——排查"为什么昨天的时长不对"时要看它。
        return orphans.Count;
    }

    /// <summary>
    /// 到现在为止，他一口气在电脑前坐了多久（分钟）。起身提醒用。
    ///
    /// 【怎么算"一口气"】从最近一条会话往前数，会话之间的空档不超过 breakMinutes
    /// 就算连着；一超过就停——那说明他中间离开过（或者睡了），不该继续累计。
    /// 采集器本来就把空闲切开成多段会话，所以这里只是把它们按"有没有真的离开"接起来。
    /// </summary>
    public async Task<int> GetContinuousForegroundMinutesAsync(
        DateTimeOffset now,
        int breakMinutes = 5,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        // 只取最近 12 小时：连续坐超过 12 小时的记录没有意义（那不是"坐太久"，是忘关电脑）。
        var since = now.AddHours(-12);

        var sessions = await db.UsageSessions
            .Where(x => x.EndAt >= since)
            .OrderByDescending(x => x.EndAt)
            .Take(600)
            .ToListAsync(ct);

        if (sessions.Count == 0)
        {
            return 0;
        }

        var total = 0.0;
        var expectedEnd = now;

        foreach (var s in sessions)
        {
            // 和"上一段"的间隔太大 → 中间离开过，连续段到此为止。
            if (expectedEnd - s.EndAt > TimeSpan.FromMinutes(breakMinutes))
            {
                break;
            }

            total += Math.Max(0, (s.EndAt - s.StartAt).TotalMinutes);
            expectedEnd = s.StartAt;
        }

        return (int)total;
    }

    /// <summary>
    /// 最后一次"他人在电脑前"的时刻。忘停保护拿它当独立证据。
    ///
    /// 【为什么这个数能代表"人在"】
    /// EndAt 只在**真的给他记了时间**的时候才往后推（空闲超过阈值就不再推，
    /// 见 WindowsUsageTracker 的采样逻辑）。所以这一列的最大值
    /// 就是"他最后一次确实在用这台电脑"的时刻，而不是"最后一次开机"。
    ///
    /// 【为什么返回可空】
    /// 新库、采集关掉、平台不支持时一条数据都没有。这种情况下调用方
    /// 不能把"没有数据"当成"人不在了"以外的结论。
    /// </summary>
    public async Task<DateTimeOffset?> GetLastActivityAtAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.UsageSessions
            .OrderByDescending(x => x.EndAt)
            .Select(x => (DateTimeOffset?)x.EndAt)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// 某一天里，每个应用各用了多久（秒）。按用得多的排前面。
    ///
    /// 【为什么直接转给 GetRangeAsync】
    /// 日/周/月/年四个跨度要的其实是同一件事，只是区间不同。
    /// 分成两套算法的话，迟早会出现"日视图的数字和周视图里那天的数字对不上"——
    /// 那时候没人能一眼看出是哪一套算错了。算的地方只留一处。
    /// </summary>
    public async Task<List<AppUsage>> GetAppTotalsAsync(DateOnly day, CancellationToken ct = default)
    {
        var range = await GetRangeAsync(day, day.AddDays(1), ct);
        return range.Apps.ToList();
    }

    /// <summary>
    /// 某一天的总时长、娱乐时长，以及第一个/最后一个会话的时间。
    /// 后面两个是给"作息推断"用的：末次活跃可以近似当作入睡时间。
    /// </summary>
    public async Task<DayUsageSummary> GetDaySummaryAsync(DateOnly day, CancellationToken ct = default)
    {
        var range = await GetRangeAsync(day, day.AddDays(1), ct);

        return new DayUsageSummary(
            range.TotalSeconds,
            range.EntertainmentSeconds,
            range.WorkSeconds,
            range.AccountedSeconds,
            range.FirstAt,
            range.LastAt,
            range.SessionCount);
    }

    /// <summary>
    /// 一段自然日区间（含头不含尾）里的全部使用统计：总量、按天、按应用。
    ///
    /// 【为什么日/周/月/年都走这一个方法】
    /// 四个跨度要的其实是同一件事，只是区间不同。
    /// 各写一套的话，迟早出现"日视图说今天 3 小时、周视图里今天只有 2.5 小时"，
    /// 而那时没人能一眼看出是哪一套算错了。
    ///
    /// 【为什么只查一次库，分组都在内存里做】
    /// 区间最长是一年，会话条数量级在几千到几万，投影只取六个字段，
    /// 一次查完再分组，比按天/按应用/按小时查三遍要快，也不会出现三次结果互相矛盾。
    /// 真正的瓶颈从来不是这点内存，而是"数字对不上"带来的不信任。
    ///
    /// 【2026-12-23 时间页轻做】这个按自然日的重载保持原语义不动（日结 / 旧调用方 / 旧测试都还用它）。
    /// 新时间页的「今天 / 这周」要按日界（`day.start_hour`）切，走下面按具体时刻取数的重载。
    /// 两者共用同一段并集 / 分类 / 排行口径（GetRangeCoreAsync），不复制第二套算法。
    /// </summary>
    public async Task<UsageRange> GetRangeAsync(DateOnly from, DateOnly toExclusive, CancellationToken ct = default)
    {
        if (toExclusive <= from)
        {
            toExclusive = from.AddDays(1);
        }

        var start = DayRange(from).Start;
        var end = DayRange(toExclusive).Start;

        return await GetRangeCoreAsync(start, end, includeNaturalDaySlices: true, ct);
    }

    /// <summary>
    /// 按**具体时刻区间** [from, toExclusive) 取数：时间页「今天 / 这周」按日界取数用。
    ///
    /// 【为什么不直接复用 DateOnly 重载】
    /// 那个重载把日期换成自然日 0 点；而用户把日界设成 4 点时，
    /// 「今天」是 04:00 → 现在，凌晨 0–4 点仍属于前一天。
    /// 这里由调用方用 <see cref="DayClock.RangeOf"/> 算好起止时刻传进来，
    /// 并集 / 规则优先 / 快照兜底这些口径仍与自然日重载同一份代码。
    ///
    /// 【Days 为什么是空的】
    /// UsageRange.Days 是按自然日切片的（给旧日/周/月/年视图用）。
    /// 跨日界的区间按自然日切没有意义，时间页也只读 AccountedSeconds / WorkSeconds / Apps；
    /// 需要按自然日分天时继续走 DateOnly 重载。
    /// </summary>
    public async Task<UsageRange> GetRangeAsync(DateTimeOffset from, DateTimeOffset toExclusive, CancellationToken ct = default)
    {
        if (toExclusive <= from)
        {
            return UsageRange.Empty;
        }

        return await GetRangeCoreAsync(from, toExclusive, includeNaturalDaySlices: false, ct);
    }

    /// <summary>GetRangeAsync 两个重载共用的核心：区间 [start, end) 的并集口径只写这一份。</summary>
    private async Task<UsageRange> GetRangeCoreAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeNaturalDaySlices,
        CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var rows = await db.UsageSessions
            .Where(x => x.StartAt >= start && x.StartAt < end && x.DurationSeconds > 0)
            .Select(x => new
            {
                x.AppId,
                x.AppName,
                x.StartAt,
                x.EndAt,
                x.DurationSeconds,
                x.IsEntertainment
            })
            .ToListAsync(ct);

        // 开段的右端已经由 WorkSegmentRepository 里的 OpenSegmentEndResolver 按归属任务判好：
        // 只有活着且 RunningSince 非空的那段才补到"现在"（他此刻可能正在纸上做题，
        // 那段正是要补进分母的部分）；已删 / 已停却残留的开段不会被拉长。
        var segments = await _work.GetOverlappingAsync(start, end, ct);

        // 【为什么两边都空才返回空】
        // 一整天没开电脑、但计了时的日子，在这张表里一行都没有，
        // 却确实是"有记录的一天"。只按设备记录判断的话，那天会凭空消失。
        if (rows.Count == 0 && segments.Count == 0)
        {
            return UsageRange.Empty;
        }

        /*
         * 【娱乐时长怎么判：手动标记的追认到全部历史，没标过的按当时那一算】
         *
         * 之前纯看会话表上那个 IsEntertainment 快照列，后果有两层：
         *   1. 你把 Chrome 标成"算娱乐"之前那几个小时一律不算——
         *      而人去标记一个应用，基本都是"刷了很久终于承认"的时候，
         *      最该被看见的恰恰是标记之前那段；
         *   2. 时间页每个应用那枚徽章走的是实时判定，明细写着娱乐、
         *      汇总却说"娱乐 5 分钟"，同一个页面自己打架，
         *      而 AI 做正反馈时读的也是这个错数。
         *
         * 于是这里改成：你自己手动标过的，按标记说话，且对全部历史生效。
         * 但**没手动标过的**，仍然沿用记录那一刻的结论。这一半为什么要留着：
         * 内置名单是会补的（下个月把某个新游戏加进去），那是系统在改认知，
         * 不该回过头去改写你过去几天的记录——否则"上周娱乐 30 分钟"这个数字
         * 会因为一次版本更新自己变大，历史就不再是历史了。
         *
         * 代价要写明白：手动标记因此丢掉了时间维度。某应用上半年确实是工具、
         * 下半年才变成摸鱼，一旦标成娱乐，历史会被一并算进来。
         * 要保住这个维度得给规则加"生效时间"，那是高一档的工作量，
         * 对现在这个单人自用的阶段不值。
         */
        var kinds = (await db.AppRules.AsNoTracking()
                .Where(x => x.DeletedAt == null)
                .Select(x => new { x.AppId, x.Kind })
                .ToListAsync(ct))
            .ToDictionary(x => x.AppId, x => x.Kind, StringComparer.OrdinalIgnoreCase);

        // 【2026-12-05：三态 + "汇总读快照"两条一起修】
        //  - 以前这里把"用户标成中性"当成"没标记"，于是显式的「不算」又被内置名单翻回来。
        //    现在规则表里有的**一律以它为答案**（Neutral 就是不娱乐）。
        //  - 没规则的仍然以**会话当时的快照**为准：内置名单以后补了新应用，
        //    不该回头改写你过去几天的记录（历史不追溯）。
        //    快照之所以以前是错的，是因为采集链路当时没问内置名单；
        //    现在采集时也走 Classify 了（WindowsUsageTracker），从新数据开始就是对的。
        // 统一口径的落点在展示侧：时间页环图/徽章改成读同一个「算不算」结果，
        // 这样顶部、环图、AI 三处天然一致，不需要它们各自再问一次名单。
        bool IsFun(string appId, bool recordedAsFun)
        {
            // 手动表过态的：他说了算，不分标记前后（含"不算"）。
            if (kinds.TryGetValue(appId, out var marked))
            {
                return marked == AppKind.Entertainment;
            }

            // 没表过态的：以这条会话当时记下来的为准。
            return recordedAsFun;
        }

        /*
         * 【时间账 = 屏幕前 ∪ 计了时的，重叠只算一次】
         *
         * 两路数据说的是同一段时间的两个侧面：
         * 一路来自"前台在用什么"，一路来自"他按下了启动"。
         * 在电脑上边做事边计时的时候，同一个钟头两路都会记下——
         * 直接相加就是把它数了两遍，分母虚高，娱乐占比低得离谱，
         * AI 反而不开口了。所以必须求并集。
         *
         * 【设备这一路有个已知的近似】
         * 一条会话存了两套时间：净活跃秒数（DurationSeconds）和起止时刻。
         * 做区间并集只能用后者——秒数没有位置信息，拼不进区间里。
         * 偏差来自会话内部不足三分钟的小空档（超过三分钟采集器会直接切段），
         * 方向是偏大：分母偏大、娱乐占比偏低。宁可少责备，不要冤枉人。
         */
        var deviceIntervals = rows
            .Select(r => IntervalUnion.Clip(new TimeInterval(r.StartAt, r.EndAt), start, end))
            .Where(x => x is not null)
            .Select(x => x!.Value);

        var workIntervals = segments
            .Select(s => IntervalUnion.Clip(
                // 【防御式兜底，绝不回退到 now（2026-12-18 bug）】
                // 正常情况下上游已经把开段的 EndAt 解析好了（已删 → DeletedAt、
                // 已停 → CompletedAt/UpdatedAt、归属缺失 → StartAt、只有真在走才补 now）。
                // 万一上游漏解析，这里宁可把这段当 0 长（EndAt = StartAt），
                // 也不能再把它算到"现在"——那正是时间页被撑成 21 小时 / 1290 分钟的那条路。
                new TimeInterval(s.StartAt, s.EndAt ?? s.StartAt), start, end))
            .Where(x => x is not null)
            .Select(x => x!.Value)
            .ToList();

        var all = deviceIntervals.Concat(workIntervals).ToList();
        var accountedSeconds = IntervalUnion.TotalSeconds(all);
        var workSeconds = IntervalUnion.TotalSeconds(workIntervals);

        // 按自然日切片只有 DateOnly 重载要（旧日/周/月/年视图）；按日界取数时不给 Days，
        // 少算一遍自然日分组，也避免调用方误把自然日切片当成"按日界的一天"。
        var accountedByDay = includeNaturalDaySlices
            ? IntervalUnion.SecondsByDay(all)
            : new Dictionary<DateOnly, int>();

        // 【设备那一路为空时，首末时刻退回计时段】
        // 上面「两边都空才返回空」放行的正是"一整天没开电脑、只按了计时"的日子：
        // 这时 rows 是空的，原来的 rows.Min / rows.Max 会直接抛 "Sequence contains no elements"，
        // F4 读防御里"只造一条开段、不造设备会话"的回归就会撞上。
        // 没有设备会话时，第一段/最后一段计时的起止就是这天的首末活跃时刻；
        // 连有效计时区间都没有（例如开段被解析成 0 长后裁掉）就留 null。
        // rows 非空时口径与原来完全一致（首末仍只取设备会话）。
        var firstAt = rows.Count > 0
            ? rows.Min(x => x.StartAt).ToLocalTime()
            : workIntervals.Count > 0
                ? workIntervals.Min(x => x.Start).ToLocalTime()
                : (DateTimeOffset?)null;
        var lastAt = rows.Count > 0
            ? rows.Max(x => x.EndAt).ToLocalTime()
            : workIntervals.Count > 0
                ? workIntervals.Max(x => x.End).ToLocalTime()
                : (DateTimeOffset?)null;

        var days = new List<UsageSlice>();
        if (includeNaturalDaySlices)
        {
            // 【分组前必须先转本地时间】库里是 UTC 毫秒，读回来偏移是 0。
            // 不转的话，晚上 8 点以后的使用会被算到"第二天"——跨天统计全错位。
            var usageByDay = rows
                .GroupBy(r => DateOnly.FromDateTime(r.StartAt.ToLocalTime().DateTime))
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Total: g.Sum(x => x.DurationSeconds),
                        Fun: g.Where(x => IsFun(x.AppId, x.IsEntertainment)).Sum(x => x.DurationSeconds),
                        Count: g.Count()));

            // 天数取两边的并集（理由见上面那段"两边都空才返回空"）。
            days = usageByDay.Keys
                .Concat(accountedByDay.Keys)
                .Distinct()
                .OrderBy(x => x)
                .Select(d => new UsageSlice(
                    d,
                    usageByDay.TryGetValue(d, out var u) ? u.Total : 0,
                    usageByDay.TryGetValue(d, out var u2) ? u2.Fun : 0,
                    usageByDay.TryGetValue(d, out var u3) ? u3.Count : 0,
                    accountedByDay.GetValueOrDefault(d)))
                .ToList();
        }

        // 【为什么按 AppId 分组，显示名却取最近一次的那个】
        // 同一个软件改过名字、或者取不到名字时退化成进程名，按名字分组会把它拆成两行；
        // 而 AppId 是稳定的身份。展示名取最近的，才贴近用户现在的认知。
        var apps = rows
            .GroupBy(r => r.AppId)
            .Select(g =>
            {
                var latestName = g.OrderByDescending(x => x.EndAt).Select(x => x.AppName).FirstOrDefault();
                return new AppUsage(
                    g.Key,
                    string.IsNullOrWhiteSpace(latestName) ? g.Key : latestName!,
                    g.Sum(x => x.DurationSeconds),
                    g.Any(x => IsFun(x.AppId, x.IsEntertainment)));
            })
            .OrderByDescending(x => x.Seconds)
            .ToList();

        return new UsageRange(
            TotalSeconds: rows.Sum(x => x.DurationSeconds),
            EntertainmentSeconds: rows.Where(x => IsFun(x.AppId, x.IsEntertainment)).Sum(x => x.DurationSeconds),
            WorkSeconds: workSeconds,
            AccountedSeconds: accountedSeconds,
            SessionCount: rows.Count,
            // 同样是 UTC 转本地：末次活跃要当成"几点睡的"，差 8 小时就是另一个故事了。
            FirstAt: firstAt,
            LastAt: lastAt,
            Days: days,
            Apps: apps);
    }

    /// <summary>
    /// 某一天里每个小时各用了多少秒（24 个数字，下标就是小时）。
    /// 时间页画"什么时候最有效率"的柱状图要用。
    /// </summary>
    public async Task<int[]> GetHourlyAsync(DateOnly day, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var (start, end) = DayRange(day);
        var result = new int[24];

        // 【为什么要拉回来在内存里摊，而不是让数据库按小时分组】
        // 一段会话会横跨好几个小时（比如从 10:50 用到 11:30），
        // 它不属于任何一个小时，必须按落在每个小时里的**比例**拆开。
        // 这种"把区间切分到时间桶里"的算法 SQL 写不出来，硬写会非常难读，
        // 而一天的数据量只有几十条，在内存里算反而更快也更清楚。
        var sessions = await db.UsageSessions
            .Where(x => x.StartAt >= start && x.StartAt < end && x.DurationSeconds > 0)
            .ToListAsync(ct);

        // 【桶必须按"本地的几点"分，不是按 UTC 的几点】
        // 库里时间统一存成 UTC 毫秒，读回来的偏移量是 0。
        // 这里如果直接取 .Hour，十一点看的东西会被记到凌晨三点那个柱子上——
        // 而"几点最有效率"这张图正是要回答作息问题的，错位就等于全错。
        var dayStart = day.ToDateTime(TimeOnly.MinValue);
        var dayEnd = dayStart.AddDays(1);

        foreach (var s in sessions)
        {
            var cursor = s.StartAt.ToLocalTime().DateTime;
            if (cursor < dayStart)
            {
                cursor = dayStart;
            }

            var stop = s.EndAt.ToLocalTime().DateTime;
            if (stop > dayEnd)
            {
                stop = dayEnd;
            }

            while (cursor < stop)
            {
                // 当前小时还剩多少
                var hourEnd = new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0).AddHours(1);
                var sliceEnd = stop < hourEnd ? stop : hourEnd;

                result[cursor.Hour] += (int)(sliceEnd - cursor).TotalSeconds;
                cursor = sliceEnd;
            }
        }

        return result;
    }

    /// <summary>
    /// 删除某一天的全部会话（测试用，以及"清空我的使用记录"这种隐私需求）。
    /// 软删：墓碑留着，同步时别的设备才能收到"这些删了"。
    /// </summary>
    public async Task<int> DeleteDayAsync(DateOnly day, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var (start, end) = DayRange(day);
        var rows = await db.UsageSessions
            .Where(x => x.StartAt >= start && x.StartAt < end)
            .ToListAsync(ct);

        var now = DateTimeOffset.Now;
        foreach (var r in rows)
        {
            r.DeletedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    private static (DateTimeOffset Start, DateTimeOffset End) DayRange(DateOnly day)
    {
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.Local.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue)));
        return (start, start.AddDays(1));
    }
}

/// <summary>一个应用在一天里用了多久。</summary>
public record AppUsage(string AppId, string DisplayName, int Seconds, bool IsEntertainment);

/// <summary>
/// 一天（或某个时间桶）里的使用情况。
///
/// TotalSeconds 只是"坐在屏幕前的秒数"；
/// 要看"这一天有多少时间是有着落的"得用 AccountedSeconds——
/// 它把没开电脑但计了时的那部分也算了进来（见 UsageRepository.GetRangeAsync）。
/// </summary>
public record UsageSlice(
    DateOnly Day,
    int TotalSeconds,
    int EntertainmentSeconds,
    int SessionCount,
    int AccountedSeconds);

/// <summary>
/// 一段时间里的全部统计。时间页的四张图都从这一份数据里出。
///
/// 【TotalSeconds 和 AccountedSeconds 有什么区别】
///   TotalSeconds      —— 设备前的净使用时长。它回答"坐在屏幕前多久"。
///   AccountedSeconds  —— 再加上"没开电脑但计了时的"那部分，重叠只算一次。
///                        它回答"这一天有多少时间是有着落的"。
/// 判断"他是不是在逃避"要看后者：只看前者的话，
/// 他做纸上练习的两小时在统计里等于不存在，娱乐占比必然被高估。
/// </summary>
public record UsageRange(
    int TotalSeconds,
    int EntertainmentSeconds,
    int WorkSeconds,
    int AccountedSeconds,
    int SessionCount,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    IReadOnlyList<UsageSlice> Days,
    IReadOnlyList<AppUsage> Apps)
{
    public static UsageRange Empty { get; } = new(
        0, 0, 0, 0, 0, null, null, Array.Empty<UsageSlice>(), Array.Empty<AppUsage>());
}

/// <summary>
/// 一天的汇总。
///
/// 【为什么分成三个时长，而不是只给一个"总计"】
/// 只给一个总数，读它的人（AI）无从判断这个数覆盖了他一天的多少，
/// 于是会拿娱乐时长去除以它、得出"他今天一半时间在玩"这种结论。
/// 把"屏幕前"和"计了时的"分开给，盲区就是明摆着的：
/// 两个都不覆盖的时间（吃饭、睡觉、出门）系统本来就看不见。
/// </summary>
public record DayUsageSummary(
    int TotalSeconds,
    int EntertainmentSeconds,
    int WorkSeconds,
    int AccountedSeconds,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    int SessionCount);

/// <summary>
/// 时间页的两个档位（2026-12-23 轻做）。
///
/// 旧的日 / 周 / 月 / 年四档和翻页都拿掉了：这轮只回答"今天 / 这周我的时间去哪了"。
/// 枚举放在 Data 里，是因为取数区间（<see cref="UsageReport.PeriodRange"/>）和页面共享同一个概念，
/// 纯函数也能被冒烟直接真跑，不必只靠读 App 源码。
/// </summary>
public enum UsageSpan
{
    Today,
    Week
}

/// <summary>
/// 时间页的纯计算与文案口径（不碰库、不看系统时钟）。
///
/// 【为什么放在 Data 而不是 ViewModel】
/// 「今天从日界几点起」「三段怎么拆」「排行怎么合并零头」「哪句文案什么时候出现」
/// 都是最容易写错、又最该被行为断言覆盖的部分。
/// ViewModel 只负责把它们的结果绑到界面；冒烟可以对这里的纯函数逐条真跑。
/// </summary>
public static class UsageReport
{
    /// <summary>不到 1 分钟的窗口算"零头"，不单列，合进「其余」行。</summary>
    public const int ShortAppThresholdSeconds = 60;

    /// <summary>应用排行单列前 5 名；第 6 名起并入「其余」。</summary>
    public const int TopAppCount = 5;

    /// <summary>一周之首 = 周一（中国习惯；周末属于刚过去的那一周）。</summary>
    public static DateOnly WeekStart(DateOnly day)
    {
        // DayOfWeek 里周日是 0，要先挪成"周一 = 0"再回退。
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }

    /// <summary>
    /// 时间页某一档要取数的时刻区间 [Start, End)：End 永远是"现在"。
    ///
    /// 【今天】从今天（按日界归天）的日界时刻到现在；凌晨 4 点前打开，"今天"还是前一天。
    /// 【这周】从本周一（先按日界归天）的 04:00 到现在；周一 4 点前还算上周。
    ///   所以这里不是"最近 7 天"，也不是自然周一的 00:00。
    /// 两个档位都只指"当前"，没有翻历史——每次刷新用新的 now 现算，跨日界 / 跨周一自动跟上。
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End) PeriodRange(
        UsageSpan span, DayClock clock, DateTimeOffset now)
    {
        var today = clock.Resolve(now);
        var firstDay = span == UsageSpan.Week ? WeekStart(today) : today;
        return (clock.RangeOf(firstDay).Start, now);
    }

    public static string WeekdayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };

    /// <summary>
    /// 总时长卡副行：今天 = 「12 月 23 日 周三」（实际日期 + 周几，不是"今天"两个字）；
    /// 这周 = 「本周 · 12 月 21 日至今」（周一的月日）。
    /// 日期取"按日界归天后的今天"，不是自然日。
    /// </summary>
    public static string BuildSubtitle(UsageSpan span, DayClock clock, DateTimeOffset now)
    {
        var today = clock.Resolve(now);
        if (span == UsageSpan.Week)
        {
            var monday = WeekStart(today);
            return $"本周 · {monday.Month} 月 {monday.Day} 日至今";
        }

        return $"{today.Month} 月 {today.Day} 日 {WeekdayName(today.DayOfWeek)}";
    }

    /// <summary>
    /// 这个应用现在算什么。规则表里有的以用户标记为准，否则按记录时快照（IsEntertainment）。
    ///
    /// 【口径必须和 UsageRepository 的 IsFun 一致】
    /// 汇总的娱乐时长、应用行尾的分类标记、归类浮层的选中态读的是同一套判断；
    /// 两处各写一遍就会出现"分类说娱乐、徽章说其他"。
    /// </summary>
    public static AppKind ResolveKind(AppUsage app, IReadOnlyDictionary<string, AppKind> rules)
    {
        if (rules.TryGetValue(app.AppId, out var marked))
        {
            return marked;
        }

        return app.IsEntertainment ? AppKind.Entertainment : AppKind.Neutral;
    }

    /// <summary>
    /// 把「总时长」拆成工作 / 娱乐 / 其他三段（旧的三段拆法，2026-12-23 照搬）。
    ///
    /// 工作 = max(任务计时, 标成工作的应用)；
    /// 娱乐 = max(按记录算的娱乐时长, 标成娱乐的应用)，且不超过「总时长 − 工作」；
    /// 其他 = 余下；三者相加 = AccountedSeconds（有计时时它算进工作）。
    ///
    /// 【为什么两路取 max 而不是相加】
    /// 边开着编辑器边计时，同一分钟两路都会记；相加就重复计了。
    /// 【为什么娱乐要再截一次】
    /// 两套口径各自取 max 后可能超过总时长，截掉后 other 才是"余下"，三段才加得回来。
    /// </summary>
    public static UsageCategorySplit SplitCategories(
        UsageRange range, IReadOnlyDictionary<string, AppKind> rules)
    {
        var workApps = 0;
        var entertainmentApps = 0;
        foreach (var app in range.Apps)
        {
            switch (ResolveKind(app, rules))
            {
                case AppKind.Work:
                    workApps += app.Seconds;
                    break;
                case AppKind.Entertainment:
                    entertainmentApps += app.Seconds;
                    break;
            }
        }

        var work = Math.Max(range.WorkSeconds, workApps);
        var entertainment = Math.Max(range.EntertainmentSeconds, entertainmentApps);
        entertainment = Math.Min(entertainment, Math.Max(0, range.AccountedSeconds - work));
        var other = Math.Max(0, range.AccountedSeconds - work - entertainment);

        return new UsageCategorySplit(work, entertainment, other);
    }

    /// <summary>
    /// 把秒数说成人话（沿用旧 FormatDuration 口径）。
    ///
    /// 0 / 负 → 「0 分钟」；不足 1 分钟 → 「不到 1 分钟」；不到 1 小时 → 「42 分钟」；
    /// 整小时 → 「3 小时」；否则 → 「3 小时 12 分」。
    /// </summary>
    public static string FormatDuration(int seconds)
    {
        if (seconds <= 0)
        {
            return "0 分钟";
        }

        var totalMinutes = seconds / 60;
        if (totalMinutes < 1)
        {
            return "不到 1 分钟";
        }

        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours == 0)
        {
            return $"{minutes} 分钟";
        }

        return minutes == 0 ? $"{hours} 小时" : $"{hours} 小时 {minutes} 分";
    }

    /// <summary>
    /// 分类行的占比文案：整数百分比，向下取整（旧娱乐占比就这么算）；
    /// 有记录但不足 1% 时写「不到 1%」，不把十分钟说成 0%。
    /// </summary>
    public static string FormatPercent(int partSeconds, int totalSeconds)
    {
        if (partSeconds <= 0 || totalSeconds <= 0)
        {
            return "0%";
        }

        // 用 long 算乘法，避免大数溢出 int。
        var percent = partSeconds * 100L / totalSeconds;
        return percent < 1 ? "不到 1%" : $"{percent}%";
    }

    /// <summary>
    /// 总时长卡里的「其中任务计时 X 分」：仅当任务计时 &gt; 0 且 ≠ 总时长时才写。
    ///
    /// 【为什么相等时不写】
    /// 相等时两个数字一模一样（"20 小时 9 分 · 任务计时 20 小时 9 分"），
    /// 说两遍只会让人以为页面算错了；"其中"也点明它是总时长的一部分。
    /// </summary>
    public static string BuildTaskTimeNote(UsageRange range)
    {
        if (range.WorkSeconds <= 0 || range.WorkSeconds == range.AccountedSeconds)
        {
            return string.Empty;
        }

        return $"其中任务计时 {FormatDuration(range.WorkSeconds)}";
    }

    /// <summary>
    /// 应用排行：只算屏幕前的应用时长（任务计时没有"应用"）。
    ///
    /// 【2026-12-23 轻做规则】
    /// - 按用时降序，前 5 名各一行（序号 + 名字 + 时长 + 细条 + 工作/娱乐标记，其他不标）；
    /// - 其余（第 6 名起 + 不到 1 分钟的零头）合并成一行「其余 N 个应用 · X 分钟」；
    ///   零碎时间不凭空消失；**全部应用都不到 1 分钟时，也照样出这一行**（旧实现会整块消失）；
    /// - 细条按第 1 名归一（表达"谁占大头"，不是占总时长百分比），不是按总时长。
    /// </summary>
    public static IReadOnlyList<AppRankRow> BuildRanking(
        UsageRange range,
        IReadOnlyDictionary<string, AppKind> rules,
        int topCount = TopAppCount)
    {
        if (topCount < 0)
        {
            topCount = 0;
        }

        // 先按用时降序排一遍：后面「前 5 个是前缀、其余是后面的全部」这个前提才成立。
        var ordered = range.Apps.OrderByDescending(a => a.Seconds).ToList();
        var visible = ordered.Where(a => a.Seconds >= ShortAppThresholdSeconds).ToList();
        var top = visible.Take(topCount).ToList();

        // 其余 = 前 5 个之外的全部应用（第 6 名起的 + 不到 1 分钟的零头）。
        // ordered 已按时长降序，且 top 是它的前缀，直接 Skip(top.Count) 即可；
        // top 为空（所有应用都不到 1 分钟）时 rest 就是全部应用——不能被当成"没有排行"。
        var rest = ordered.Skip(top.Count).ToList();

        var rows = new List<AppRankRow>();
        if (ordered.Count == 0)
        {
            return rows;
        }

        var max = ordered[0].Seconds;

        for (var i = 0; i < top.Count; i++)
        {
            var app = top[i];
            rows.Add(new AppRankRow(
                app.AppId,
                app.DisplayName,
                app.Seconds,
                max <= 0 ? 0 : (double)app.Seconds / max,
                ResolveKind(app, rules),
                i + 1,
                IsRest: false,
                FormatDuration(app.Seconds)));
        }

        if (rest.Count > 0)
        {
            var restSeconds = rest.Sum(x => x.Seconds);
            rows.Add(new AppRankRow(
                // 这一行是汇总，不对应任何进程，所以 AppId 留空、没有序号、没有徽章和细条。
                string.Empty,
                $"其余 {rest.Count} 个应用 · {FormatDuration(restSeconds)}",
                restSeconds,
                0,
                AppKind.Neutral,
                0,
                IsRest: true,
                string.Empty));
        }

        return rows;
    }
}

/// <summary>分类卡三段（秒）。三者相加 = 总时长；占比 = 该段 / 总时长。</summary>
public record UsageCategorySplit(int WorkSeconds, int EntertainmentSeconds, int OtherSeconds)
{
    public int TotalSeconds => WorkSeconds + EntertainmentSeconds + OtherSeconds;
}

/// <summary>
/// 应用排行里的一行（纯数据，颜色 / 徽章样式在 App 侧映射）。
/// Ratio 按第 1 名归一；汇总行没有序号、时长列、徽章和细条（IsRest = true）。
/// </summary>
public record AppRankRow(
    string AppId,
    string Name,
    int Seconds,
    double Ratio,
    AppKind Kind,
    int Rank,
    bool IsRest,
    string DurationText)
{
    public bool HasDuration => !IsRest;

    public string BadgeText => IsRest
        ? string.Empty
        : Kind switch
        {
            AppKind.Work => "工作",
            AppKind.Entertainment => "娱乐",
            _ => string.Empty
        };

    public bool HasBadge => BadgeText.Length > 0;
}
