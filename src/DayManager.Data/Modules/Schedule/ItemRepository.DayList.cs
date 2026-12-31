using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;

namespace DayManager.Data.Modules.Schedule;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.DayList.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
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
    /// <param name="dayStartHour">日界（0–6）。"今天"由它算，不再写死日历日。</param>
    public Task<List<Item>> GetTodayListAsync(
        DateOnly? day = null, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
    {
        return GetDayListAsync(
            day ?? DayBoundary.Resolve(DateTimeOffset.Now, dayStartHour), dayStartHour, ct);
    }

    /// <summary>取指定日期的清单。翻到任意一天（过去或未来）都走这里。</summary>
    public async Task<List<Item>> GetDayListAsync(
        DateOnly day, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);

        // 【2026-12-05：清单的"这一天"也按日界切】
        // 以前是日历日 00:00–24:00。日界 4 点时，5 号 00:10 完成的事
        // 属于 4 号，但按日历日范围它会从 4 号的清单里消失、出现在 5 号——
        // 这正是"同一个动作两个归属"最明显的一处。
        var (dayStart, dayEnd) = DayBoundary.RangeOf(day, hour);

        // 【2026-12-05：今天由日界算，不再写死日历日】
        // 日界 4 点时，5 号 01:00 的"今天"仍是 4 号——清单、逾期滚入、
        // 以及下面 IsHiddenOn 的跳过判定必须用同一个答案，否则会出现
        // "翻的是昨天、逾期却按今天滚"这种两套口径。
        var today = DayBoundary.Resolve(DateTimeOffset.Now, hour);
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
            .Where(x => !IsHiddenOn(x, day, hour))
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
    public async Task<List<Item>> GetDayReviewAsync(
        DateOnly day, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
    {
        // 回顾和清单用同一个日界，否则"AI 说的那天"和"界面上那天"会是两份事实。
        var (dayStart, dayEnd) = DayBoundary.RangeOf(day, dayStartHour);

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
    public async Task<List<Item>> GetSkippedOnAsync(
        DateOnly day, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
    {
        var (dayStart, dayEnd) = DayBoundary.RangeOf(day, dayStartHour);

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
    public async Task<List<Item>> GetFloatingDeadlinesAsync(
        DateOnly today, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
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
            // 今天跳过的先收起（明天自动回「以后」），口径由 ItemPresence 一处决定。
            .Where(x => ItemPresence.IsFloatingDeadline(x, today, dayStartHour))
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
    private static bool IsHiddenOn(Item x, DateOnly day, int dayStartHour)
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
        // 【为什么按日界算而不是按日历日】日界 4 点时，01:00 跳过的事属于前一天；
        // 按日历日算的话，熬夜的人会看到"昨天跳过的东西今天又回来了"。
        return DayBoundary.Resolve(x.SkippedAt.Value, dayStartHour) >= day;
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
    public async Task<DayStats> GetDayStatsAsync(
        DateOnly day, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);
        var items = await GetDayListAsync(day, hour, ct);

        // 【为什么"跳过几条"要另外查一次，不能用 items 数】
        // GetDayListAsync 已经把当天跳过的过滤掉了——它们不在清单里。
        // 但"今天跳过了 3 件"是要显示给用户看的：
        // 不说的话，他会以为那几件事凭空消失了，或者以为自己忘了做。
        // 所以这一条单独查，条件就是"跳过时刻落在这一天"。
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var (dayStart, dayEnd) = DayBoundary.RangeOf(day, hour);

        var skippedToday = await db.Items.CountAsync(x =>
            x.Status == ItemStatus.Skipped
            && x.SkippedAt != null
            && x.SkippedAt >= dayStart
            && x.SkippedAt < dayEnd
            // 和清单同一个口径：容器、提醒本就不进清单，也不该算进"跳过 N 件"。
            && x.CompletionMode != CompletionMode.ByChildren
            && x.VerdictMode != VerdictMode.Never, ct);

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

        // 【为什么最后还要按 ItemAxes 过一遍】
        // 上面两条查询已经按"清单口径 / 今天放弃"筛过一次了，但完成率的分母
        // 是一条**独立的产品口径**（设计定稿 A2），不该由这两个查询顺带决定。
        // 让它走 CountsInDailyRate，口径就只有一个出处：
        // 以后规则再变（比如期限项要不要算），改 Core 一处，界面/AI/统计同时跟上。
        var counted = items.Where(x => ItemAxes.CountsInDailyRate(x, day, hour)).ToList();

        return new DayStats
        {
            // 分母 = 该计入的清单条目 + 今天放弃的。
            //   当天跳过的已经被 IsHiddenOn 过滤掉了，天然不进分母；
            //   而"昨天跳过、今天回来"的那些**要**计入——它们今天是真的要做。
            Total = counted.Count + abandonedToday,
            Done = counted.Count(x => x.Status == ItemStatus.Done),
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
}
