using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Repositories;

/// <summary>
/// 日程的读写封装。
///
/// 【为什么单独抽一层 Repository，而不是在界面代码里直接写 db.Items.Where(...)】
/// 三个理由，每一个在后面都会兑现：
///   1. 两端共用。手机和电脑要显示同样的"今日清单"，判定逻辑必须有唯一一处定义，
///      否则迟早出现"手机上显示了，电脑上没显示"这种最难查的问题。
///   2. 服务端也要用。M2 做同步时，API 接口会直接调用这里的方法，不重写一遍逻辑。
///   3. 状态流转的规则在这里集中保证。像"StartedAt 只能写一次"这种事，
///      如果散落在各个按钮的事件里，迟早有某个地方漏掉，而漏掉是静默的——数据错了你看不出来。
/// </summary>
public class ItemRepository
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public ItemRepository(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <summary>
    /// 取某一天的清单（默认今天）。
    ///
    /// 【"某一天该显示什么"是这个软件最重要的判断题之一】
    /// 一共四类，每一类都对应一个明确的产品考虑：
    ///
    ///   ① 这一天有具体时间的日程（StartAt 落在这一天）
    ///      —— 不论完成与否都显示。完成了也要显示，因为"那一天做到了什么"是正反馈的来源，
    ///         用户要是打开软件发现自己做过的事凭空消失了，挫败感会很重。
    ///
    ///   ② 截止时间在这一天到期、但还没做完的待办
    ///      —— 今天还会额外带上逾期的旧账（见 ②补），不多叙述。
    ///
    ///   ②补 逾期自动滚到今天
    ///      —— 这条最关键。如果逾期的任务不自动滚到今天，
    ///         它就永远停在过去某一天里，再也不会出现在你眼前。
    ///         那样软件的净效果是"帮你遗忘"，恰好放大了用户说的"想着等下再做然后就拖掉"。
    ///         所以逾期必须自动带进当天，这是对抗拖延的结构性保证。
    ///
    ///         【为什么这一条只作用于"今天和过去"，不作用于未来】
    ///         翻到后天去看的日子，用户想看的是"那天有什么安排"，
    ///         而不是"我欠了多少旧账"。如果每一天的画面都挂着同一串没做完的事，
    ///         翻页就失去了意义——三天都长一个样，而且很快就学会了忽略它们。
    ///         旧账有它唯一正确的归宿：今天。
    ///
    ///   ③ 在这一天被标记为完成的记录（CompletedAt 落在这一天）
    ///      —— 这一条是为了补一个洞：② 的筛选条件里有"未完成"，
    ///         于是"今天到期、今天做完"的记录一勾完成就从清单里消失了。
    ///         消失恰恰违背 ① 里定的原则（做完了也要看得见），
    ///         并在回顾时表现为"我明明做了很多，日子却是空的"。
    ///
    ///   ④ 既没有开始时间也没有截止时间的零散待办
    ///      —— 用户还没决定什么时候做。这类不能被藏着，否则等于没有。
    ///         但【只有今天才显示】：它们的含义是"还没决定哪天做"，
    ///         今天才需要面对它们；如果连翻到明天、后天都能看到同一串，
    ///         那就变成每天重复出现的噪音，反而让人学会忽略它。
    ///
    /// 四类都不包含"已取消"，因为那是用户主动决定不做了。
    ///
    /// 【为什么要 GroupBy(Id) 去重】
    /// 同一条记录可能同时满足好几类（比如"今天开始、今天完成"既属于 ① 也属于 ③），
    /// 而 Concat 翻译成 SQL 是 UNION ALL——它不去重，会原样返回两行。
    /// 同一条任务在同一天里显示两次，是最难解释的那类 bug：数据没错，界面看着像错。
    /// 清单的量级是几十条，查回来按 Id 去重是最省事也最可靠的做法。
    /// </summary>
    public Task<List<Item>> GetTodayListAsync(DateOnly? day = null, CancellationToken ct = default)
    {
        return GetDayListAsync(day ?? DateOnly.FromDateTime(DateTime.Now), ct);
    }

    /// <summary>取指定日期的清单。翻到任意一天（过去或未来）都走这里。</summary>
    public async Task<List<Item>> GetDayListAsync(DateOnly day, CancellationToken ct = default)
    {
        var dayStart = DateHelper.StartOfDay(day);
        var dayEnd = dayStart.AddDays(1);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var isFuture = day > today;
        var isToday = day == today;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 【为什么这里写成四条查询再拼接，而不是一个带 || 的大 Where】
        // 这不是为了好看，是被逼的：上面那几种条件一组合，
        // EF Core 就无法把它翻译成 SQL，运行时会直接抛
        // "could not be translated" —— 注意它是运行时错误，编译完全不报错。
        // 这类问题只有真的跑一遍才会暴露，光看代码是看不出来的。
        // 拆成各自简单的条件后，每个都能翻译成一条干净的 SQL，
        // 再由 Concat 在数据库里用 UNION ALL 拼起来（不会把数据拉到内存再合并）。

        // ① 这一天有具体时间的日程（当天发生的事，做没做都要看到）
        var scheduledThatDay = db.Items.Where(x =>
            x.StartAt >= dayStart
            && x.StartAt < dayEnd
            && x.Status != ItemStatus.Abandoned);

        // ② 截止在这一天但还没做完的待办。
        //    今天和过去的日子要把逾期的旧账一起带上（否则欠账会永远停在过去某天），
        //    未来的日子只显示"那天到期"的东西——未来是给人排计划的，不是给人看账单的。
        //
        //    【每次各算一次的不滚欠账】
        //    PerOccurrence（每日任务）漏做的那次当天封账：只在它自己那一天出现，
        //    过了那天不再滚进今天。否则每天漏一次、往后每天多一条，
        //    正好堆出「完不成 → 挫败 → 开摆」。这条是口径，不是新状态机：
        //    RRule 那套「每天真的生成一次实例」仍留白，本轮只保证不欠账、不翻旧账。
        var due = isFuture
            ? db.Items.Where(x =>
                x.StartAt == null
                && x.DueAt >= dayStart
                && x.DueAt < dayEnd
                && x.Status != ItemStatus.Done
                && x.Status != ItemStatus.Abandoned)
            : db.Items.Where(x =>
                x.StartAt == null
                && x.DueAt != null
                && x.DueAt < dayEnd
                && x.Status != ItemStatus.Done
                && x.Status != ItemStatus.Abandoned
                && (x.CompletionMode != CompletionMode.PerOccurrence
                    || x.DueAt >= dayStart));

        // ③ 在这一天被做完的记录（做完也不从这一天的画面上消失）
        var completedThatDay = db.Items.Where(x =>
            x.CompletedAt != null
            && x.CompletedAt >= dayStart
            && x.CompletedAt < dayEnd
            && x.Status != ItemStatus.Abandoned);

        // ④ 什么时间都没定的零散待办（只在今天出现，理由见上面的说明）
        //
        //    【为什么要把"属于大任务的"排除掉】
        //    这一条本意是兜住用户在日程页随手加、没定日期的那一两件事，
        //    免得它们被无限期推迟。
        //    但大任务下面的子任务是**项目结构**：他建它们是先把事摆开，
        //    不代表今天要做。放它们进来会有两个后果——
        //    今天清单被一堆没打算今天做的条目塞满；
        //    而且一条从没定过日期的子任务，副标题会是一片空白，
        //    用户只会觉得"我明明没安排，它怎么排到今天了"。
        //    真要今天做，就在日程页给它定日子，而不是靠"没有日期"被默认收进来。
        var unscheduled = isToday
            ? db.Items.Where(x =>
                x.StartAt == null
                && x.DueAt == null
                && x.ProjectId == null
                && x.ParentTaskId == null
                && x.Status != ItemStatus.Done
                && x.Status != ItemStatus.Abandoned)
            : db.Items.Where(x => false);

        // ⑤ 前一天被跳过的，这一天该自己回来。
        //
        //    【为什么必须有这一条】
        //    "今天先跳过（明天再来）"是一个承诺。兑现它的方式，是让它在明天的清单上出现。
        //    但上面四条规则没有一条兜得住它：它不在明天开始（StartAt 还是今天），
        //    不是明天到期，没做完，也不是"只在今天显示"的零散待办。
        //    结果是：今天点了跳过，明天翻过去一看——空的。
        //    用户不会知道是查询规则漏了一条，只会觉得"它消失了"，然后不再相信这个按钮。
        //
        //    【为什么只看"前一天"，而不是所有被跳过的】
        //    跳过是你对**明天**的承诺，不是对后天、大后天的。
        //    要是它赖在往后每一天的清单里，翻页就又变成"每天挂着同一串没做完的事"——
        //    那正是②里"未来不显示逾期旧账"要避免的东西。
        //    明天要是还没做，它就退回成普通逾期欠账，按②和④回到**今天**的清单上催你。
        var skippedBack = db.Items.Where(x =>
            x.Status == ItemStatus.Skipped
            && x.SkippedAt != null
            && x.SkippedAt >= dayStart.AddDays(-1)
            && x.SkippedAt < dayStart
            //
            // 【「每天」的不走这条路 —— 11-24 12:06 的真 bug】
            // 昨天那条 PerOccurrence 被点了跳过，今天它被这条"该自己回来"搬了回来；
            // 而 Today 本来就有一条新实例（EnsureDailyInstancesAsync 生成的），
            // 于是同一天出现两条"背单词"，其中一条还顶着「逾期 1 天」。
            //
            // 口径上也不该回来：「每天各算一次」里，跳过只对那一天有效——
            // 昨天跳过＝昨天没背，那天已经封账了，明天是新的一条，不是把旧的搬过来。
            // 上面 ② 早就按这个口径排除了 PerOccurrence，⑤ 当时漏了同一句。
            //
            && x.CompletionMode != CompletionMode.PerOccurrence);

        var items = await scheduledThatDay
            .Concat(due)
            .Concat(completedThatDay)
            .Concat(unscheduled)
            .Concat(skippedBack)
            .ToListAsync(ct);

        // 【为什么不用 EF 直接 OrderBy，而是查回来再排序】
        // 排序键是"StartAt 优先、没有就 DueAt、再没有就 CreatedAt"这样的优先级组合，
        // 写成 SQL 会是一串难读的 CASE 表达式。
        // 而今日清单的数量级是几十条，在内存里排既清晰又快。
        // 这里的取舍是：可读性优先，性能留到数据量真的大了再优化。
        return items
            // 先用 GroupBy 去掉 UNION ALL 带来的重复行，否则同一条任务会显示两次
            .GroupBy(x => x.Id)
            .Select(g => g.First())
            // 三根轴读出来的准入判据，和「跳过」的判定一起放内存做：
            // 容器（ByChildren）没有完成按钮、进度由叶子汇总，不能进今天清单，
            // 否则父子两条同时出现、完成率分母把同一件事算两次；
            // 守住类（Never）压根不判成败，也不该占一格。
            // 分母就是这份清单（GetDayStatsAsync），所以这一处同时管住了分母。
            .Where(x => ItemAxes.EntersDayList(x))
            // "跳过"的判定放在内存里做：
            // 它需要拿 SkippedAt 和"这一天"比较，写成自定义方法 EF 翻译不了，
            // 而一天的清单是几十条，内存过滤的代价可以忽略。
            .Where(x => !IsHiddenOn(x, day))
            .OrderBy(x => x.StartAt != null ? 0 : x.DueAt != null ? 1 : 2)
            .ThenBy(x => x.StartAt ?? x.DueAt ?? x.CreatedAt)
            .ThenBy(x => x.SortOrder)
            .ToList();
    }

    /// <summary>
    /// 回顾用：取「那一天实际发生了什么」，给 AI 拼过去几天的背景。
    ///
    /// 【为什么不直接用 GetDayListAsync】
    /// 那个方法是**界面翻页**的口径：今天和过去的日子会把所有逾期未完成的
    /// 旧账一并带上（② 的条件是 DueAt &lt; 那天结束，没有下界）。
    /// 单看一天没问题，但把连续 7 天逐日拼进提示词时，同一条欠账会出现 7 次——
    /// 模型会当成 7 件同名的事，或者觉得这人欠了一堆账，而它其实只有一条，
    /// 且已经并进【今天的清单】了。
    ///
    /// 回顾要的是「那天发生过什么」，不是「那天界面上挂着什么」，所以只取两类：
    ///   ① 有具体钟点落在那一天的日程（做没做完都算，那是那天真安排过的事）
    ///   ② 在那天被做完的记录（哪怕它是更早创建的待办，做完发生在那天）
    /// 逾期未完成的旧账、没定时间的零散待办、跳过回来的，一律不在这里重复列。
    /// 它们的归宿是今天，那段本来就会喂给模型。
    ///
    /// 【为什么要 Concat 再 GroupBy】
    /// 同一条可能同时满足 ① 和 ②（当天排、当天做完），UNION ALL 不去重；
    /// 和 GetDayListAsync 保持同一套写法，口径好对照。
    /// </summary>
    public async Task<List<Item>> GetDayReviewAsync(DateOnly day, CancellationToken ct = default)
    {
        var dayStart = DateHelper.StartOfDay(day);
        var dayEnd = dayStart.AddDays(1);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var scheduledThatDay = db.Items.Where(x =>
            x.StartAt >= dayStart
            && x.StartAt < dayEnd
            && x.Status != ItemStatus.Abandoned);

        var completedThatDay = db.Items.Where(x =>
            x.CompletedAt >= dayStart
            && x.CompletedAt < dayEnd
            && x.Status != ItemStatus.Abandoned);

        var items = await scheduledThatDay
            .Concat(completedThatDay)
            .ToListAsync(ct);

        return items
            .GroupBy(x => x.Id)
            .Select(g => g.First())
            .OrderBy(x => x.StartAt ?? x.CompletedAt ?? x.CreatedAt)
            .ThenBy(x => x.SortOrder)
            .ToList();
    }

    /// <summary>
    /// 这一天被跳过的事。
    ///
    /// 【为什么要有这个查询——跳过的行以前在界面上是彻底消失的】
    /// 跳过靠"藏起来"实现（见 IsHiddenOn）：那天它不在今日清单里。
    /// 于是用户点完"跳过"，那一行当场消失，之后再也找不到——
    /// 既看不到自己跳过什么了，也没法反悔（想点回来都点不到）。
    /// 单独列一段"今天跳过的事"，跳过的结果才看得见。
    ///
    /// 【为什么按 SkippedAt 落在这一天来查，而不是按 Status】
    /// 状态只有一个值，昨天跳过的到今天仍然是 Skipped；
    /// 只有 SkippedAt 能回答"这是哪一天跳过的"。这也是 IsHiddenOn 的同一套口径。
    /// </summary>
    public async Task<List<Item>> GetSkippedOnAsync(DateOnly day, CancellationToken ct = default)
    {
        var dayStart = DateHelper.StartOfDay(day);
        var dayEnd = dayStart.AddDays(1);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Items
            .Where(x =>
                x.Status == ItemStatus.Skipped
                && x.SkippedAt != null
                && x.SkippedAt >= dayStart
                && x.SkippedAt < dayEnd)
            .OrderBy(x => x.SkippedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 「一直悬着、还没到截止日的事」—— 常驻带的取数。
    ///
    /// 【为什么单独开一个查询，而不是并进 GetDayListAsync】
    /// 完成率的分母就是 GetDayListAsync 的结果（见 GetDayStatsAsync）。
    /// 常驻项一旦混进那份清单，就会天天被算成「今天又没做完的一件」，
    /// 正是 5.2 里最要避免的「天天出现天天没做，三天后一串欠账」。
    /// 分开查，分母一行都不用改，天然不含它们；界面也能干净地分两带。
    ///
    /// 【为什么粗筛第一句必须是 Shape】
    /// 11-21 的 18 条误判就出在这里：旧版粗筛「StartAt 空 + DueAt 在未来」，
    /// 把一批按天摊出来的定日待办全收了进来。现在只读 Shape == DeadlineOnly，
    /// 那是创建时写死的声明；历史数据回填后没有一条是定段，带子直接空。
    /// 判定本身仍在 Core 里只有一处，界面、统计、AI、冒烟共用。
    ///
    /// 【为什么不带 day 参数，只认「今天」】
    /// 常驻带说的是「每天打开软件，今天这一栏都看得见」，
    /// 不是「翻到未来每个日期都要重复列一遍」——那又会变成每天挂同一串。
    /// 翻到某一天看的是那天该做完什么，仍走 GetDayListAsync。
    /// </summary>
    public async Task<List<Item>> GetFloatingDeadlinesAsync(DateOnly today, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 粗筛：Shape 是 EF 能直接翻成 SQL 的列条件，也是这次修误判的关键。
        // 到没到期、做没做完这些边界仍交给 ItemPresence 精筛，别抄第二遍。
        var candidates = await db.Items
            .Where(x =>
                x.Shape == ItemShape.DeadlineOnly
                && x.DueAt != null
                && x.Status != ItemStatus.Done
                && x.Status != ItemStatus.Abandoned)
            .ToListAsync(ct);

        return candidates
            .Where(x => ItemPresence.IsFloatingDeadline(x, today))
            // 越近的越靠前：先看见快到期的，不是按创建先后埋在一堆里。
            .OrderBy(x => x.DueAt)
            .ThenBy(x => x.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// 阶段性目标（容器）清单。它们不进今日清单，但 AI 必须看得见：
    /// 「软件里所有信息 AI 都能看到」是硬口径，容器被 EntersDayList 过滤掉之后，
    /// 少了这一路查询，模型就会以为用户从没建过这个阶段。
    /// 只列还在进行的（做完 / 放弃的容器不占视野）。
    /// </summary>
    public async Task<List<Item>> GetStagesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Items
            .Where(x => x.CompletionMode == CompletionMode.ByChildren
                        && x.Status != ItemStatus.Done
                        && x.Status != ItemStatus.Abandoned)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 这一条在这一天该不该被藏起来。
    ///
    /// 【两个"不做"的状态，行为完全相反】
    ///   放弃（Abandoned）→ 永远藏起来。那是用户承认不做了。
    ///   跳过（Skipped）  → 只在"跳过发生的那一天"藏起来，之后自动回来。
    ///
    /// 【为什么跳过的判定要拿时间和这一天比，而不是看状态就完事】
    /// 因为"跳过"只对那一天有效，而数据库里状态只有一个值。
    /// 今天跳过了，明天打开软件时，它应该是"还没做"，而不是"被跳过了"。
    /// 判定写成"跳过时刻 ≥ 这一天零点才算跳过态"之后，
    /// "明天照常回来"就是查出来的结果，不需要每天跑一个任务去把状态改回来——
    /// 少一个后台任务，就少一类"它今天没跑起来"的故障。
    ///
    /// 【为什么 SkippedAt 为空时算作不藏】
    /// 正常流程下 Skipped 状态一定配着 SkippedAt，
    /// 但万一数据不完整（同步、手工改库），藏起来就是静默丢失——
    /// 用户会以为任务凭空消失了。宁可多显示一条，也不能让它消失。
    /// </summary>
    private static bool IsHiddenOn(Item x, DateOnly day)
    {
        if (x.Status == ItemStatus.Abandoned)
        {
            return true;
        }

        if (x.Status != ItemStatus.Skipped || x.SkippedAt == null)
        {
            return false;
        }

        // 跳过发生在这天或之后 → 这一天它被跳过了，藏起来。
        // 跳过发生在更早的日子 → 那是以前的事，今天照常出现。
        return DateOnly.FromDateTime(x.SkippedAt.Value.LocalDateTime) >= day;
    }

    /// <summary>
    /// 这一天的统计。
    ///
    /// 【完成率的分母为什么这么算】
    /// 需求 2.2 定的口径：分母 = 已完成 + 未开始 + 进行中 + 已放弃，**跳过不计入**。
    /// 因为"跳过"是用户明确决定"今天不做它"，那天它就不该算数；
    /// 硬算进去只会让完成率无故变低，而低完成率恰恰是挫败感的来源——
    /// 我们是在对抗挫败，不是在制造它。
    /// 放弃必须计入分母：那是真的没做，藏起来就是自欺。
    /// </summary>
    public async Task<DayStats> GetDayStatsAsync(DateOnly day, CancellationToken ct = default)
    {
        var items = await GetDayListAsync(day, ct);

        // 【为什么"跳过几条"要另外查一次，不能用 items 数】
        // GetDayListAsync 已经把当天跳过的过滤掉了——它们不在清单里。
        // 但"今天跳过了 3 件"是要显示给用户看的：
        // 不说的话，他会以为那几件事凭空消失了，或者以为自己忘了做。
        // 所以这一条单独查，条件就是"跳过时刻落在这一天"。
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var dayStart = DateHelper.StartOfDay(day);
        var dayEnd = dayStart.AddDays(1);

        var skippedToday = await db.Items.CountAsync(x =>
            x.Status == ItemStatus.Skipped
            && x.SkippedAt != null
            && x.SkippedAt >= dayStart
            && x.SkippedAt < dayEnd
            // 和清单同一个口径：容器、提醒本就不进清单，也不该算进"跳过 N 件"。
            && x.CompletionMode != CompletionMode.ByChildren
            && x.VerdictMode != VerdictMode.Never, ct);

        var done = items.Count(x => x.Status == ItemStatus.Done);

        // 放弃的条目从清单消失了（GetDayListAsync 排除 Abandoned），但要计入分母——那是真的没做。
        // 设计定稿：分母 = 今天该做的 + 今天放弃的；放弃算"没做成"，不该从分母里藏起来。
        // 但只算"今天该做、却放弃"的：DueAt 在今天/过去（会滚进今天），或 StartAt 在今天（定点）。
        // 常驻项（DeadlineOnly，DueAt 在未来）放弃、容器（ByChildren）、提醒（Never）都不算。
        var abandonedToday = await db.Items.CountAsync(x =>
            x.Status == ItemStatus.Abandoned
            && x.AbandonedAt != null
            && x.AbandonedAt >= dayStart
            && x.AbandonedAt < dayEnd
            && x.CompletionMode != CompletionMode.ByChildren
            && x.VerdictMode != VerdictMode.Never
            && ((x.DueAt != null && x.DueAt < dayEnd)
                || (x.StartAt != null && x.StartAt >= dayStart && x.StartAt < dayEnd)), ct);

        return new DayStats
        {
            // 分母：清单里的 + 今天放弃的。
            //   当天跳过的已经被 IsHiddenOn 过滤掉了，天然不进分母（口径见需求 2.2）；
            //   而"昨天跳过、今天回来"的那些**要**计入——它们今天是真的要做。
            //   这两句不写清楚，改查询规则的人很容易把后面这一类也一起排除掉，
            //   于是完成率会凭空变好，而实际上事情一件没做。
            Total = items.Count + abandonedToday,
            Done = done,
            SkippedToday = skippedToday,
            TotalMinutes = items.Sum(x => x.EstimateMinutes ?? 0)
        };
    }

    /// <summary>某一天完成情况的快照。</summary>
    public sealed record DayStats
    {
        /// <summary>计入统计的条数（不含当天跳过的）。</summary>
        public int Total { get; init; }

        /// <summary>已完成的条数。</summary>
        public int Done { get; init; }

        /// <summary>这一天被跳过的条数（不进分母，但要让用户看见）。</summary>
        public int SkippedToday { get; init; }

        /// <summary>这一天的预计总用时。</summary>
        public int TotalMinutes { get; init; }

        /// <summary>完成率。没有要做的时为 0，不显示成 100% —— 空一天不是满分。</summary>
        public double CompletionRatio => Total == 0 ? 0 : (double)Done / Total;
    }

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
            DateTimeOffset? startAt = item.StartAt is null
                ? null
                : DateHelper.StartOfDay(today).Add(item.StartAt.Value.ToLocalTime().TimeOfDay);
            DateTimeOffset? endAt = item.EndAt is null
                ? null
                : DateHelper.StartOfDay(today).Add(item.EndAt.Value.ToLocalTime().TimeOfDay);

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
    /// </summary>
    private static async Task CloseSegmentsAsync(
        AppDbContext db, Guid itemId, DateTimeOffset at, CancellationToken ct)
    {
        var open = await db.WorkSegments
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
    /// 改期：把一条记录挪到另一天（可以给具体几点，也可以只给日期）。
    ///
    /// 【为什么单独做一个方法，而不是让调用方自己改 StartAt / DueAt】
    /// "改期"看起来只是改两个字段，但它藏着一个规则：
    /// **给了具体几点就清掉截止时间，只给日期就清掉开始时间。**
    /// 两个都在的时候，这条记录到底算"到点要做"还是"当天要做完"是说不清的，
    /// 而 AI 在改期时最容易犯的错就是只改一个、留下另一个变成互相矛盾的脏数据。
    /// 规则收在这里，AI 那边只需要说"挪到哪天、几点"。
    /// </summary>
    public async Task<Item?> RescheduleAsync(Guid id, DateOnly day, TimeSpan? time = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        if (time is null)
        {
            // 只给日期：它是"那天要做完"，给一个截止时刻，不留具体开始时间。
            // Shape 也要跟着改成定日——否则一条「只有截止日」的事被改到某天后，形态还是旧的。
            item.StartAt = null;
            item.DueAt = DateHelper.EndOfDay(day);
            item.Shape = ItemShape.DayTask;
        }
        else
        {
            // 给了几点：它是"那天那个时刻开始"，不再需要截止时间，形态改成定点。
            item.StartAt = DateHelper.StartOfDay(day).Add(time.Value);
            item.DueAt = null;
            item.Shape = ItemShape.Timed;
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 把一条改成「只有截止日」（待办 → 期限）。
    /// 改形态里的"日期三态自然流动"：待办/定点改成"只剩截止日"后，不再属于某一天。
    /// </summary>
    public async Task<Item?> SetDeadlineAsync(Guid id, DateOnly deadline, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.StartAt = null;
        item.DueAt = DateHelper.EndOfDay(deadline);
        item.Shape = ItemShape.DeadlineOnly;

        await db.SaveChangesAsync(ct);
        return item;
    }

    public async Task<Item?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("标题不能为空", nameof(title));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Title = title.Trim();
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>标 / 取消「重要」星标。只一个可选的重要档，不做三档（设计定稿 2.6）。</summary>
    public async Task<Item?> SetPriorityAsync(Guid id, Priority priority, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Priority = priority;
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>详情页一次更新标题 / note / 预计用时 / 重要星标。</summary>
    public async Task<Item?> UpdateDetailsAsync(
        Guid id, string title, string? notes, int? estimateMinutes, Priority priority, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Title = title.Trim();
        item.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        item.EstimateMinutes = estimateMinutes;
        item.Priority = priority;
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>改日期 + 开始/结束时间（有开始时间=定点，无=定日）。</summary>
    /// <summary>
    /// 详情页保存「形态 + 日期 + 时间」。
    /// 形态（shape）和是否每天（daily）决定语义；时间（start/end）独立可填——
    /// 任何形态都能带时间：一次带时间=定点、截止日带时间=截止到几点、每天带时间=每天几点。
    /// </summary>
    public async Task<Item?> SaveScheduleAsync(
        Guid id, DateOnly day, TimeSpan? startTime, TimeSpan? endTime,
        ItemShape shape, bool daily, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        DateTimeOffset? startAt = startTime is null
            ? null
            : DateHelper.StartOfDay(day).Add(startTime.Value);
        DateTimeOffset? endAt = endTime is null
            ? null
            : DateHelper.StartOfDay(day).Add(endTime.Value);

        item.StartAt = startAt;
        item.EndAt = endAt;
        item.Shape = shape;

        if (daily)
        {
            item.CompletionMode = CompletionMode.PerOccurrence;
            item.RRule = "FREQ=DAILY";
        }
        else
        {
            item.CompletionMode = CompletionMode.Once;
            item.RRule = null;
        }

        if (shape == ItemShape.DeadlineOnly)
        {
            // 截止日：DueAt = 截止日 + 结束时间（没填时间就当天 23:59）。
            item.DueAt = endAt ?? DateHelper.EndOfDay(day);
        }
        else
        {
            // 一次/每天：无时间 DueAt=当天 23:59；有时间 DueAt=null（靠 StartAt 定点）。
            item.DueAt = startAt is null ? DateHelper.EndOfDay(day) : null;
        }

        await db.SaveChangesAsync(ct);
        return item;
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

    // ---------- 日期换算的小工具 ----------

    /// <summary>今天最后一刻（23:59:59.999），用作默认的截止时间。</summary>
    private static DateTimeOffset EndOfToday()
    {
        return DateHelper.EndOfDay(DateOnly.FromDateTime(DateTime.Now));
    }
}
