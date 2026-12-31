using System.Text.RegularExpressions;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Schedule;

namespace DayManager.SmokeTest;

/// <summary>
/// 2026-12-22 第一单 · Calendar 包（plan §2.5）：
///   A. 月历信息压缩：每格最多 2 条重点 + 日常 N + +N；优先级 ① 截止/目标 DDL → ② 定时 → ③ 无时间待办；
///      日常只计数不列标题、不进 +N；Done 不占格；空日留白。纯函数在 Core 的 CalendarAgenda。
///   B. 月历跟日界：GetMonthItemsAsync(first, lastExclusive, dayStartHour) 取 [first 日界, lastExclusive 日界)；
///      VM 归格 / 目标 Deadline 用 DayBoundary.Resolve(moment, _clock.StartHour)；今天高亮 / 初始月仍 _clock.Today。
///
/// 【怎么跑】
/// 由 lead 在 Program.cs 里调用 Fix20261222Calendar.Run(Check)（本文件自动编进 SmokeTest）。
/// 不依赖 App 类型：压缩规则测 Core 纯函数；日界取数用真 ItemRepository + 临时 SQLite 库；
/// App 侧接线（VM / 模板）用源码断言 + lead 真机截图。
/// </summary>
internal static class Fix20261222Calendar
{
    public static void Run(Action<string, bool, string?> check)
    {
        RunPureChecks(check);
        RunSourceChecks(check);

        // DB 检查是 async 的，而约定入口是同步 void Run(check)：在控制台（无同步上下文）里同步等待即可。
        try
        {
            RunDbChecksAsync(check).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            check("Calendar 跟日界：真临时库 GetMonthItemsAsync 执行异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ======================= A. 压缩纯函数 =======================

    private static void RunPureChecks(Action<string, bool, string?> check)
    {
        // 交报告：真的填了 23:59（23:59:00.000，不是「只给日期」的 23:59:59.999 哨兵）→ ⚑ 23:59 交报告。
        var dueReport = Local(2026, 12, 20, 23, 59);
        var meet = Local(2026, 12, 20, 9, 0);
        var buy = Local(2026, 12, 20, 23, 59, 59, 999);
        var daily1 = Local(2026, 12, 20, 11, 20);
        var daily2 = Local(2026, 12, 20, 23, 45);

        // 验收例子（设计稿 §10 / 交接单 §5.1）：20 日 = ⚑ 23:59 交报告 + 09:00 组会 + 日常 2 + 日期行 +1（买猫粮折叠）。
        var example = new[]
        {
            ItemEntry(CalendarEntryKind.Deadline, "交报告", CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, dueReport), MinuteOf(dueReport)),
            ItemEntry(CalendarEntryKind.Timed, "组会", CalendarText.ItemLabel("组会", ItemShape.Timed, meet, null), MinuteOf(meet)),
            ItemEntry(CalendarEntryKind.DayTask, "买猫粮", "买猫粮", MinuteOf(buy)),
            ItemEntry(CalendarEntryKind.Timed, "看操作系统", "看操作系统", MinuteOf(daily1), routine: true),
            ItemEntry(CalendarEntryKind.Timed, "提醒准备睡觉", "提醒准备睡觉", MinuteOf(daily2), routine: true),
        };
        var examplePlan = CalendarAgenda.Plan(example);
        check("Calendar 压缩（验收例）：20 日 = ⚑ 23:59 交报告 + 09:00 组会 + 日常 2 + +1（买猫粮折叠；日常不列标题、不进 +N）",
            examplePlan.Shown.Count == 2
            && examplePlan.Shown[0].Text == "⚑ 23:59 交报告"
            && examplePlan.Shown[1].Text == "09:00 组会"
            && examplePlan.MoreCount == 1 && examplePlan.HasMore
            && examplePlan.RoutineCount == 2 && examplePlan.RoutineText == "日常 2" && examplePlan.HasRoutine
            && !examplePlan.IsEmpty
            && examplePlan.Shown.All(x => !x.IsRoutine && x.Title != "买猫粮")
            && !examplePlan.Shown.Any(x => x.Title is "看操作系统" or "提醒准备睡觉"),
            $"shown=[{Texts(examplePlan)}] more={examplePlan.MoreCount} routine={examplePlan.RoutineCount}");

        // 截止文案的 23:59 两种含义：哨兵（只给日期，23:59:59.999）→ ⚑ 标题；真填 23:59 → ⚑ 23:59 标题。
        // （旧断言 ctEnd96=23:59:59.999 → ⚑ 交报告 仍成立；设计稿验收例子的 ⚑ 23:59 交报告 也成立。）
        var sentinel = Local(2026, 12, 20, 23, 59, 59, 999);
        var explicit2359 = Local(2026, 12, 20, 23, 59);
        var explicit1800 = Local(2026, 12, 20, 18, 0);
        check("CalendarText：只给日期（EndOfDay 哨兵 23:59:59.999）→ ⚑ 标题；真填 23:59 → ⚑ 23:59 标题；18:00 照旧；HasExplicitTime 区分哨兵",
            CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, sentinel) == "⚑ 交报告"
            && CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, explicit2359) == "⚑ 23:59 交报告"
            && CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, explicit1800) == "⚑ 18:00 交报告"
            && !CalendarText.HasExplicitTime(sentinel)
            && CalendarText.HasExplicitTime(explicit2359)
            && CalendarText.HasExplicitTime(explicit1800),
            $"sentinel={CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, sentinel)} explicit={CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, explicit2359)}");

        // 输入顺序不影响结果：反过来喂一遍，计划逐项一致（排序是纯函数自己算的）。
        var reversedPlan = CalendarAgenda.Plan(example.Reverse().ToArray());
        check("Calendar 压缩：结果与输入顺序无关（同一批条目倒序喂 → Shown / +N / 日常一致）",
            reversedPlan.Shown.Select(x => x.Text).SequenceEqual(examplePlan.Shown.Select(x => x.Text))
            && reversedPlan.MoreCount == examplePlan.MoreCount
            && reversedPlan.RoutineCount == examplePlan.RoutineCount,
            $"reversed shown=[{Texts(reversedPlan)}] more={reversedPlan.MoreCount} routine={reversedPlan.RoutineCount}");

        // 3 个截止 → 只显示 2 个 + +1（按时刻升序：18:00、20:00 显示，23:59 折叠）；乱序输入也一样。
        var threeDeadlines = new[]
        {
            ItemEntry(CalendarEntryKind.Deadline, "C 报告", "⚑ 23:59 C 报告", 23 * 60 + 59),
            ItemEntry(CalendarEntryKind.Deadline, "A 报告", "⚑ 18:00 A 报告", 18 * 60),
            ItemEntry(CalendarEntryKind.Deadline, "B 报告", "⚑ 20:00 B 报告", 20 * 60),
        };
        var threePlan = CalendarAgenda.Plan(threeDeadlines);
        check("Calendar 压缩：3 个截止 → 只显示时刻最早的 2 个（18:00、20:00）+ +1；隐藏的是 23:59 那条",
            threePlan.Shown.Count == 2
            && threePlan.Shown[0].Text == "⚑ 18:00 A 报告"
            && threePlan.Shown[1].Text == "⚑ 20:00 B 报告"
            && threePlan.MoreCount == 1 && threePlan.RoutineCount == 0
            && !threePlan.Shown.Any(x => x.Title == "C 报告"),
            $"shown=[{Texts(threePlan)}] more={threePlan.MoreCount}");

        // 1 截止 + 2 定时 + 日常 → 显示 截止 + 最早定时；晚的定时进 +1；日常不计数（RoutineCount 单独是 日常数）。
        var oneDeadlineTwoTimed = new[]
        {
            ItemEntry(CalendarEntryKind.Timed, "面谈", "14:00 面谈", 14 * 60),
            ItemEntry(CalendarEntryKind.Deadline, "交报告", "⚑ 23:59 交报告", 23 * 60 + 59),
            ItemEntry(CalendarEntryKind.Timed, "组会", "09:00 组会", 9 * 60),
            ItemEntry(CalendarEntryKind.Timed, "晨跑", "07:00 晨跑", 7 * 60, routine: true),
            ItemEntry(CalendarEntryKind.Timed, "睡前整理", "23:30 睡前整理", 23 * 60 + 30, routine: true),
            ItemEntry(CalendarEntryKind.Timed, "午间散步", "12:00 午间散步", 12 * 60, routine: true),
        };
        var odttPlan = CalendarAgenda.Plan(oneDeadlineTwoTimed);
        check("Calendar 压缩：1 截止 + 2 定时 + 3 日常 → 显示 截止 + 最早定时；+1 只数非日常没显示的（不是 4）；日常行 日常 3",
            odttPlan.Shown.Count == 2
            && odttPlan.Shown[0].Text == "⚑ 23:59 交报告"
            && odttPlan.Shown[1].Text == "09:00 组会"
            && odttPlan.MoreCount == 1 && odttPlan.RoutineCount == 3
            && odttPlan.RoutineText == "日常 3"
            && !odttPlan.Shown.Any(x => x.IsRoutine),
            $"shown=[{Texts(odttPlan)}] more={odttPlan.MoreCount} routine={odttPlan.RoutineCount}");

        // 优先级 ①→②→③：目标 DDL（①）和截止同档；定时（②）压过无时间待办（③），哪怕 DDL 的钟点最晚。
        var mixed = new[]
        {
            ItemEntry(CalendarEntryKind.DayTask, "买菜", "买菜", 23 * 60 + 59),
            ItemEntry(CalendarEntryKind.Timed, "组会", "09:00 组会", 9 * 60),
            GoalEntry("开题报告", Local(2026, 12, 20, 18, 0)),
            ItemEntry(CalendarEntryKind.Deadline, "交报告", "⚑ 23:59 交报告", 23 * 60 + 59),
        };
        var mixedPlan = CalendarAgenda.Plan(mixed);
        check("Calendar 优先级：① 截止/目标 DDL → ② 定时 → ③ 无时间待办；目标 DDL 属 ① 档、按时刻排在 23:59 截止之前",
            mixedPlan.Shown.Count == 2
            && mixedPlan.Shown[0].Text == "◇ 开题报告 · 18:00"
            && mixedPlan.Shown[1].Text == "⚑ 23:59 交报告"
            && mixedPlan.MoreCount == 2
            && !mixedPlan.Shown.Any(x => x.Title is "组会" or "买菜"),
            $"shown=[{Texts(mixedPlan)}] more={mixedPlan.MoreCount}");

        // ① 截止排第一，哪怕它的钟点比 ② 定时晚。
        var deadlineAfterTimed = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Timed, "组会", "09:00 组会", 9 * 60),
            ItemEntry(CalendarEntryKind.Deadline, "交报告", "⚑ 23:59 交报告", 23 * 60 + 59),
        });
        check("Calendar 优先级：截止（23:59）排在定时（09:00）之前——先看优先级、再比时刻",
            deadlineAfterTimed.Shown.Count == 2
            && deadlineAfterTimed.Shown[0].Text == "⚑ 23:59 交报告"
            && deadlineAfterTimed.Shown[1].Text == "09:00 组会"
            && deadlineAfterTimed.MoreCount == 0
            && deadlineAfterTimed.RoutineCount == 0,
            $"shown=[{Texts(deadlineAfterTimed)}]");

        // 同一优先级：按本地时刻升序；③ 无时间待办按标题（序数）；同一时刻事项在目标 DDL 之前；再按标题。
        var sameMinute = CalendarAgenda.Plan(new[]
        {
            GoalEntry("开题报告", Local(2026, 12, 20, 9, 0)),
            ItemEntry(CalendarEntryKind.Deadline, "交报告", "⚑ 09:00 交报告", 9 * 60),
        });
        var timedTitleTie = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Timed, "B 组会", "09:00 B 组会", 9 * 60),
            ItemEntry(CalendarEntryKind.Timed, "A 组会", "09:00 A 组会", 9 * 60),
        });
        var anytimeByTitle = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.DayTask, "B 无时间", "B 无时间", 23 * 60 + 59),
            ItemEntry(CalendarEntryKind.DayTask, "C 无时间", "C 无时间", 23 * 60 + 59),
            ItemEntry(CalendarEntryKind.DayTask, "A 无时间", "A 无时间", 23 * 60 + 59),
        });
        check("Calendar tie-break：同时刻事项在目标 DDL 前；同刻定时按标题；无时间待办按标题（A、B 显示，C 进 +1）",
            sameMinute.Shown.Count == 2 && sameMinute.Shown[0].Title == "交报告" && sameMinute.Shown[1].Title == "开题报告"
            && timedTitleTie.Shown.Count == 2 && timedTitleTie.Shown[0].Title == "A 组会" && timedTitleTie.Shown[1].Title == "B 组会"
            && anytimeByTitle.Shown.Count == 2 && anytimeByTitle.Shown[0].Title == "A 无时间" && anytimeByTitle.Shown[1].Title == "B 无时间"
            && anytimeByTitle.MoreCount == 1,
            $"sameMinute=[{Texts(sameMinute)}] timedTie=[{Texts(timedTitleTie)}] anytime=[{Texts(anytimeByTitle)}]");

        // 没有钟点的截止（minute=-1）在同档里排有时刻的后面。
        var noClockDeadline = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Deadline, "没时刻的截止", "⚑ 没时刻的截止", -1),
            ItemEntry(CalendarEntryKind.Deadline, "18:00 截止", "⚑ 18:00 截止", 18 * 60),
        });
        check("Calendar 排序：同档截止里，没时刻的（-1）排在 18:00 之后",
            noClockDeadline.Shown.Count == 2
            && noClockDeadline.Shown[0].Title == "18:00 截止"
            && noClockDeadline.Shown[1].Title == "没时刻的截止",
            $"shown=[{Texts(noClockDeadline)}]");

        // Done 不占格：Done 的截止不占 2 个重点名额，也不进 +N。
        var doneDeadline = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Deadline, "已交的报告", "⚑ 08:00 已交的报告", 8 * 60, done: true),
            ItemEntry(CalendarEntryKind.Timed, "组会", "09:00 组会", 9 * 60),
            ItemEntry(CalendarEntryKind.DayTask, "买菜", "买菜", 23 * 60 + 59),
        });
        check("Calendar Done：Done 的截止不占格、不占重点名额（不 +N）→ 显示 组会 + 买菜，+0",
            doneDeadline.Shown.Count == 2
            && doneDeadline.Shown[0].Text == "09:00 组会"
            && doneDeadline.Shown[1].Text == "买菜"
            && doneDeadline.MoreCount == 0
            && doneDeadline.Shown.All(x => x.Title != "已交的报告"),
            $"shown=[{Texts(doneDeadline)}] more={doneDeadline.MoreCount}");

        // Done 的日常不计入 日常 N。
        var doneRoutine = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Timed, "看操作系统", "11:20 看操作系统", 11 * 60 + 20, routine: true, done: true),
            ItemEntry(CalendarEntryKind.Timed, "背单词", "08:00 背单词", 8 * 60, routine: true),
            ItemEntry(CalendarEntryKind.Timed, "睡前整理", "23:30 睡前整理", 23 * 60 + 30, routine: true),
        });
        check("Calendar Done：Done 的日常不进 日常 N（3 条日常里 1 条已完成 → 日常 2；日常不列标题）",
            doneRoutine.Shown.Count == 0 && doneRoutine.MoreCount == 0
            && doneRoutine.RoutineCount == 2 && doneRoutine.RoutineText == "日常 2"
            && doneRoutine.HasRoutine && !doneRoutine.IsEmpty,
            $"shown={doneRoutine.Shown.Count} more={doneRoutine.MoreCount} routine={doneRoutine.RoutineCount}");

        // 全 Done → 空白格（不写「无安排」；VM 的 IsEmpty）。
        var allDone = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Deadline, "已交的报告", "⚑ 08:00 已交的报告", 8 * 60, done: true),
            ItemEntry(CalendarEntryKind.Timed, "已开的组会", "09:00 已开的组会", 9 * 60, done: true),
            ItemEntry(CalendarEntryKind.Timed, "看操作系统", "11:20 看操作系统", 11 * 60 + 20, routine: true, done: true),
        });
        var emptyPlan = CalendarAgenda.Plan(Array.Empty<CalendarAgendaEntry>());
        check("Calendar 空白日：全 Done → IsEmpty（无重点 / 无 +N / 无日常）；空输入 → CalendarDayPlan.Empty 且 IsEmpty",
            allDone.IsEmpty && allDone.Shown.Count == 0 && allDone.MoreCount == 0 && allDone.RoutineCount == 0
            && !allDone.HasMore && !allDone.HasRoutine && allDone.RoutineText == "日常 0"
            && emptyPlan.IsEmpty && emptyPlan.Shown.Count == 0 && CalendarDayPlan.Empty.IsEmpty,
            $"allDone empty={allDone.IsEmpty} shown={allDone.Shown.Count} more={allDone.MoreCount} routine={allDone.RoutineCount}");

        // 2 条整 + 无日常 → 正好放满、不出现 +N 也不出现日常行。
        var exactlyTwo = CalendarAgenda.Plan(new[]
        {
            ItemEntry(CalendarEntryKind.Timed, "组会", "09:00 组会", 9 * 60),
            ItemEntry(CalendarEntryKind.DayTask, "买菜", "买菜", 23 * 60 + 59),
        });
        check("Calendar 压缩：正好 2 条重点 → 全显示、More=0、无日常（HasRoutine=false）",
            exactlyTwo.Shown.Count == 2 && exactlyTwo.MoreCount == 0
            && !exactlyTwo.HasMore && !exactlyTwo.HasRoutine && exactlyTwo.RoutineCount == 0 && !exactlyTwo.IsEmpty,
            $"shown=[{Texts(exactlyTwo)}] more={exactlyTwo.MoreCount}");

        // 日常识别：CompletionMode=PerOccurrence 或 RRule 非空（空白 RRule 不算）。
        check("Calendar 日常识别：PerOccurrence 或 RRule 非空 → 日常；Once/空白 RRule/ByChildren 不算；Item 便捷重载一致",
            CalendarAgenda.IsRoutine(CompletionMode.PerOccurrence, null)
            && CalendarAgenda.IsRoutine(CompletionMode.Once, "FREQ=DAILY")
            && CalendarAgenda.IsRoutine(CompletionMode.Once, "FREQ=WEEKLY;BYDAY=MO,WE")
            && CalendarAgenda.IsRoutine(CompletionMode.PerOccurrence, "FREQ=DAILY")
            && !CalendarAgenda.IsRoutine(CompletionMode.Once, null)
            && !CalendarAgenda.IsRoutine(CompletionMode.Once, "")
            && !CalendarAgenda.IsRoutine(CompletionMode.Once, "   ")
            && !CalendarAgenda.IsRoutine(CompletionMode.ByChildren, null)
            && CalendarAgenda.IsRoutine(new Item { CompletionMode = CompletionMode.PerOccurrence })
            && CalendarAgenda.IsRoutine(new Item { RRule = "FREQ=MONTHLY" })
            && !CalendarAgenda.IsRoutine(new Item { CompletionMode = CompletionMode.Once, RRule = " " })
            && !CalendarAgenda.IsRoutine(new Item()),
            "IsRoutine 判定与预期不符");

        // 优先级映射是显式写死的，不是拿 CalendarEntryKind 的数值比大小（Deadline=2/Timed=0/GoalDeadline=3 的历史顺序会反）。
        check("Calendar 优先级映射：Deadline/GoalDeadline → ①，Timed → ②，DayTask → ③；不依赖 CalendarEntryKind 数值顺序",
            CalendarAgenda.PriorityOf(CalendarEntryKind.Deadline) == CalendarAgendaPriority.Deadline
            && CalendarAgenda.PriorityOf(CalendarEntryKind.GoalDeadline) == CalendarAgendaPriority.Deadline
            && CalendarAgenda.PriorityOf(CalendarEntryKind.Timed) == CalendarAgendaPriority.Timed
            && CalendarAgenda.PriorityOf(CalendarEntryKind.DayTask) == CalendarAgendaPriority.Anytime
            && (int)CalendarAgendaPriority.Deadline < (int)CalendarAgendaPriority.Timed
            && (int)CalendarAgendaPriority.Timed < (int)CalendarAgendaPriority.Anytime
            // Deadline 的 Kind 数值(2) 比 Timed(0) 大，但优先级必须更靠前——证明没有直接拿 Kind 数值排序。
            && (int)CalendarEntryKind.Deadline > (int)CalendarEntryKind.Timed
            && CalendarAgenda.MaxFocusEntries == 2,
            "PriorityOf / MaxFocusEntries 与预期不符");

        // 目标 DDL 的文案规则沿用 CalendarText（◇ 名称 · HH:mm，带 23:59）；这里顺带钉住「目标在 ① 档、日常不误伤目标」。
        var goalPlan = CalendarAgenda.Plan(new[]
        {
            GoalEntry("开题报告", Local(2026, 12, 20, 23, 59, 59, 999)),
            ItemEntry(CalendarEntryKind.Timed, "组会", "09:00 组会", 9 * 60),
            ItemEntry(CalendarEntryKind.Timed, "看操作系统", "11:20 看操作系统", 11 * 60 + 20, routine: true),
        });
        check("Calendar 目标 DDL：◇ 名称 · 23:59 属 ① 档排第一；日常不进重点也不推走目标",
            goalPlan.Shown.Count == 2
            && goalPlan.Shown[0].Text == "◇ 开题报告 · 23:59" && goalPlan.Shown[0].IsGoalDeadline
            && goalPlan.Shown[1].Text == "09:00 组会"
            && goalPlan.MoreCount == 0 && goalPlan.RoutineCount == 1,
            $"shown=[{Texts(goalPlan)}] more={goalPlan.MoreCount} routine={goalPlan.RoutineCount}");
    }

    // ======================= B. 跟日界（真临时库） =======================

    private static async Task RunDbChecksAsync(Action<string, bool, string?> check)
    {
        var dbPath = ResolveDbPath();
        try
        {
            var factory = new global::TestFactory(dbPath);
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
            }

            var repo = new ItemRepository(factory);

            // ---- 夹具：2026-12 前后，日界 4 点会改变归属的时刻 ----
            // 注意：数据库/边界都用「本地时刻」（Local(...) 走本机时区），和 DayBoundary 的本地口径一致。
            var a = await repo.AddAsync("月历-1222-0100-定时", startAt: Local(2026, 12, 22, 1, 0), shape: ItemShape.Timed);           // 12-22 01:00 → 12-21
            var b = await repo.AddAsync("月历-1201-0200-定时", startAt: Local(2026, 12, 1, 2, 0), shape: ItemShape.Timed);          // 12-01 02:00 → 11-30
            var c = await repo.AddAsync("月历-1231-0200-定时", startAt: Local(2026, 12, 31, 2, 0), shape: ItemShape.Timed);        // 12-31 02:00 → 12-30
            var d = await repo.AddAsync("月历-0101-0200-定时", startAt: Local(2027, 1, 1, 2, 0), shape: ItemShape.Timed);           // 01-01 02:00 → 12-31
            var e = await repo.AddAsync("月历-1201-0400-定时", startAt: Local(2026, 12, 1, 4, 0), shape: ItemShape.Timed);          // 12-01 04:00 → 12-01（左闭）
            var f = await repo.AddAsync("月历-1201-0359-定时", startAt: Local(2026, 12, 1, 3, 59), shape: ItemShape.Timed);         // 12-01 03:59 → 11-30
            var g = await repo.AddAsync("月历-1201-0000-定时", startAt: Local(2026, 12, 1, 0, 0), shape: ItemShape.Timed);          // 12-01 00:00 → 11-30（hour 4）/ 12-01（hour 0）
            var h = await repo.AddAsync("月历-1222-0100-定日", startAt: null, dueAt: Local(2026, 12, 22, 1, 0), shape: ItemShape.DayTask);       // 无 StartAt，按 DueAt → 12-21
            var i = await repo.AddAsync("月历-0101-0200-截止", startAt: null, dueAt: Local(2027, 1, 1, 2, 0), shape: ItemShape.DeadlineOnly);   // 目标月：截止按 DueAt → 12-31
            var j = await repo.AddAsync("月历-0101-0400-定时", startAt: Local(2027, 1, 1, 4, 0), shape: ItemShape.Timed);           // 01-01 04:00 → 01-01（右开：12 月不含）
            var k = await repo.AddAsync("月历-1222-0900-已完成", startAt: Local(2026, 12, 22, 9, 0), shape: ItemShape.Timed);       // Done：repo 仍返回，格子由纯函数压掉
            await repo.ToggleDoneAsync(k.Id);
            // 跳过 / 放弃仍不显示（查询层排除；与第二刀旧断言一致，这里在新范围下再钉一次）。
            var skip = await repo.AddAsync("月历-1222-跳过", startAt: Local(2026, 12, 22, 10, 0), shape: ItemShape.Timed);
            await repo.SetStatusAsync(skip.Id, ItemStatus.Skipped, "今天有事");
            var aban = await repo.AddAsync("月历-1222-放弃", startAt: Local(2026, 12, 22, 11, 0), shape: ItemShape.Timed);
            await repo.SetStatusAsync(aban.Id, ItemStatus.Abandoned);

            var decFirst = new DateOnly(2026, 12, 1);
            var decEnd = new DateOnly(2027, 1, 1);
            var novFirst = new DateOnly(2026, 11, 1);
            var novEnd = new DateOnly(2026, 12, 1);
            var janFirst = new DateOnly(2027, 1, 1);
            var janEnd = new DateOnly(2027, 2, 1);

            // ---- hour=4：12 月视图 ----
            var dec4 = await repo.GetMonthItemsAsync(decFirst, decEnd, 4);
            check("Calendar 取数 hour=4 · 12 月：含 12-22 01:00、12-31 02:00、01-01 02:00、12-01 04:00、Done；不含 12-01 02:00/03:59/00:00、01-01 04:00、跳过/放弃",
                SameSet(dec4, a, c, d, e, h, i, k),
                $"dec4=[{Titles(dec4)}]");

            // ---- hour=4：11 月视图（承接 12-01 凌晨属于 11-30 的条目）----
            var nov4 = await repo.GetMonthItemsAsync(novFirst, novEnd, 4);
            check("Calendar 取数 hour=4 · 11 月：含 12-01 02:00、12-01 03:59、12-01 00:00（都属 11-30）；不含 12-01 04:00 及 12 月其它条目",
                SameSet(nov4, b, f, g),
                $"nov4=[{Titles(nov4)}]");

            // ---- hour=4：1 月视图（01-01 04:00 起才算 1 月；01-01 02:00 属 12-31 不进）----
            var jan4 = await repo.GetMonthItemsAsync(janFirst, janEnd, 4);
            check("Calendar 取数 hour=4 · 1 月：只含 01-01 04:00；01-01 02:00 属 12-31 不进 1 月（不漏也不重复）",
                SameSet(jan4, j),
                $"jan4=[{Titles(jan4)}]");

            // ---- hour=0：回到自然日（旧口径）----
            var dec0 = await repo.GetMonthItemsAsync(decFirst, decEnd, 0);
            var nov0 = await repo.GetMonthItemsAsync(novFirst, novEnd, 0);
            var jan0 = await repo.GetMonthItemsAsync(janFirst, janEnd, 0);
            check("Calendar 取数 hour=0 · 12 月：按自然日 → 含 12-22 01:00、12-01 02:00、12-31 02:00、12-01 00:00/03:59/04:00、Done；不含 01-01 02:00/04:00",
                SameSet(dec0, a, b, c, e, f, g, h, k),
                $"dec0=[{Titles(dec0)}]");
            check("Calendar 取数 hour=0：11 月无条目（12-01 02:00 归 12-01）；1 月含 01-01 02:00 与 01-01 04:00（按自然日）",
                nov0.Count == 0 && SameSet(jan0, d, i, j),
                $"nov0=[{Titles(nov0)}] jan0=[{Titles(jan0)}]");

            // ---- 旧两参调用兼容：默认 dayStartHour=0，与显式 hour=0 完全一致 ----
            var decLegacy = await repo.GetMonthItemsAsync(decFirst, decEnd);
            check("Calendar 取数：旧两参调用 GetMonthItemsAsync(first, lastExclusive) 仍编译、等价 dayStartHour=0（自然日）",
                SameSet(decLegacy, a, b, c, e, f, g, h, k),
                $"decLegacy=[{Titles(decLegacy)}]");

            // ---- 归格（VM 用 DayBoundary.Resolve(moment, hour)）：与取数同一把尺子 ----
            var resolveOk = DayBoundary.Resolve(a.StartAt!.Value, 4) == new DateOnly(2026, 12, 21)
                && DayBoundary.Resolve(b.StartAt!.Value, 4) == new DateOnly(2026, 11, 30)
                && DayBoundary.Resolve(c.StartAt!.Value, 4) == new DateOnly(2026, 12, 30)
                && DayBoundary.Resolve(d.StartAt!.Value, 4) == new DateOnly(2026, 12, 31)
                && DayBoundary.Resolve(e.StartAt!.Value, 4) == new DateOnly(2026, 12, 1)
                && DayBoundary.Resolve(f.StartAt!.Value, 4) == new DateOnly(2026, 11, 30)
                && DayBoundary.Resolve(g.StartAt!.Value, 4) == new DateOnly(2026, 11, 30)
                && DayBoundary.Resolve(j.StartAt!.Value, 4) == new DateOnly(2027, 1, 1)
                && DayBoundary.Resolve(h.DueAt!.Value, 4) == new DateOnly(2026, 12, 21)
                && DayBoundary.Resolve(i.DueAt!.Value, 4) == new DateOnly(2026, 12, 31)
                // hour=0 自然日
                && DayBoundary.Resolve(a.StartAt!.Value, 0) == new DateOnly(2026, 12, 22)
                && DayBoundary.Resolve(b.StartAt!.Value, 0) == new DateOnly(2026, 12, 1)
                && DayBoundary.Resolve(d.StartAt!.Value, 0) == new DateOnly(2027, 1, 1)
                && DayBoundary.Resolve(g.StartAt!.Value, 0) == new DateOnly(2026, 12, 1);
            check("Calendar 跟日界归格：hour=4 时 12-22 01:00→12-21 格、12-01 02:00→11-30 格、12-31 02:00→12-30 格、01-01 02:00→12-31 格；hour=0 按自然日",
                resolveOk,
                $"a4={DayBoundary.Resolve(a.StartAt!.Value, 4):MM-dd} b4={DayBoundary.Resolve(b.StartAt!.Value, 4):MM-dd} c4={DayBoundary.Resolve(c.StartAt!.Value, 4):MM-dd} d4={DayBoundary.Resolve(d.StartAt!.Value, 4):MM-dd}");

            // ---- 取到的每一条，按 Resolve 归格后都落在本月 [firstDay, lastDayExclusive) 内（取数区间与归格不会打架）----
            var decDays = dec4.Select(x => x.StartAt ?? x.DueAt).Where(m => m is not null)
                .Select(m => DayBoundary.Resolve(m!.Value, 4)).ToList();
            var janDays = jan4.Select(x => x.StartAt ?? x.DueAt).Where(m => m is not null)
                .Select(m => DayBoundary.Resolve(m!.Value, 4)).ToList();
            check("Calendar 取数 ↔ 归格一致：hour=4 的 12 月结果全部落在 12-01..12-31 格；1 月结果全落在 1 月格（无月外条目混入）",
                decDays.Count == 7 && decDays.All(x => x >= decFirst && x < decEnd)
                && decDays.Contains(new DateOnly(2026, 12, 21)) && decDays.Contains(new DateOnly(2026, 12, 31))
                && janDays.Count == 1 && janDays.All(x => x >= janFirst && x < janEnd),
                $"decDays=[{string.Join(",", decDays.Select(x => x.ToString("MM-dd")).OrderBy(x => x))}] janDays=[{string.Join(",", janDays.Select(x => x.ToString("MM-dd")))}]");

            // ---- 目标 Deadline 的归格用的是同一个 Resolve（VM 层源码断言在 RunSourceChecks；这里钉住口径）----
            // 目标 DDL 12-31 02:00（hour 4）→ 12-30 格（属于 12 月）；01-01 02:00 → 12-31 格（属于 12 月）；01-01 04:00 → 1 月，不进 12 月。
            var g1 = DayBoundary.Resolve(Local(2026, 12, 31, 2, 0), 4);
            var g2 = DayBoundary.Resolve(Local(2027, 1, 1, 2, 0), 4);
            var g3 = DayBoundary.Resolve(Local(2027, 1, 1, 4, 0), 4);
            check("Calendar 目标 DDL 归格口径：hour=4 时 12-31 02:00→12-30、01-01 02:00→12-31（都在 12 月视图）；01-01 04:00→01-01（不进 12 月）",
                g1 == new DateOnly(2026, 12, 30) && g2 == new DateOnly(2026, 12, 31) && g3 == new DateOnly(2027, 1, 1)
                && g1 >= decFirst && g1 < decEnd && g2 >= decFirst && g2 < decEnd && !(g3 >= decFirst && g3 < decEnd),
                $"g1={g1:MM-dd} g2={g2:MM-dd} g3={g3:MM-dd}");

            // ---- 已完成的仍由 repo 返回（由 VM 的 CalendarAgenda.Plan 压掉），旧断言「完成的仍显示」不回归 ----
            check("Calendar 取数：Done 仍由 GetMonthItemsAsync 返回（k 在 12 月 hour=4 结果里），「已完成不占格」由 CalendarAgenda.Plan 统一过滤",
                dec4.Any(x => x.Id == k.Id && x.Status == ItemStatus.Done)
                && dec4.All(x => x.Id != skip.Id && x.Id != aban.Id),
                $"dec4=[{Titles(dec4)}]");
        }
        finally
        {
            // 连接池默认会留着 SQLite 文件句柄（Windows 上删不掉）；先清池再删临时库。
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { File.Delete(dbPath); } catch { }
            try { File.Delete(dbPath + "-wal"); } catch { }
            try { File.Delete(dbPath + "-shm"); } catch { }
        }
    }

    // ======================= C. App 接线（源码断言） =======================

    private static void RunSourceChecks(Action<string, bool, string?> check)
    {
        var src = FindSrc();
        string Read(params string[] parts)
        {
            var root = src;
            if (root is null)
            {
                return "";
            }

            return File.ReadAllText(Path.Combine(new[] { root }.Concat(parts).ToArray()));
        }

        var calVm = Read("DayManager.App", "Modules", "Schedule", "MainViewModel.Calendar.cs");
        var calModels = Read("DayManager.App", "Modules", "Schedule", "CalendarViewModels.cs");
        var mainXaml = Read("DayManager.App", "Modules", "Schedule", "MainPage.xaml");
        var agenda = Read("DayManager.Core", "Modules", "Schedule", "CalendarAgenda.cs");
        var repoCal = Read("DayManager.Data", "Modules", "Schedule", "ItemRepository.Calendar.cs");

        check("Calendar VM 接线：取数带 _clock.StartHour；归格 DayBoundary.Resolve(moment, dayStartHour)、目标 DDL 用 DayBoundary.Resolve(deadline, dayStartHour)；不再 LocalDayOf/自然日",
            calVm.Contains("var dayStartHour = _clock.StartHour;", StringComparison.Ordinal)
            && calVm.Contains("_calendarItems.GetMonthItemsAsync(firstDay, lastDayExclusive, dayStartHour)", StringComparison.Ordinal)
            && calVm.Contains("DayBoundary.Resolve(moment, dayStartHour)", StringComparison.Ordinal)
            && calVm.Contains("DayBoundary.Resolve(deadline, dayStartHour)", StringComparison.Ordinal)
            && !calVm.Contains("LocalDayOf(", StringComparison.Ordinal)
            && !calVm.Contains("DateOnly.FromDateTime", StringComparison.Ordinal)
            && !calVm.Contains("DateTime.Now", StringComparison.Ordinal),
            src is null ? "找不到 src" : "");

        check("Calendar VM 今天：高亮 / 初始月 / 月历「今天」/ 重建 today 仍全部用 _clock.Today（没被改回自然日）",
            Regex.Matches(calVm, @"_clock\.Today").Count >= 4
            && calVm.Contains("CalendarMonth = new DateOnly(today.Year, today.Month, 1);", StringComparison.Ordinal)
            && calVm.Contains("rebuilt.Add(new CalendarDayViewModel(d, today, entries))", StringComparison.Ordinal),
            $"clock.Today 出现 {Regex.Matches(calVm, @"_clock\.Today").Count} 次");

        check("Calendar VM 目标 DDL：仅 Active 目标、按 Deadline 归格且限当月 [firstDay, lastDayExclusive)；目标读取失败仍降级不影响事项",
            calVm.Contains("goal.Status != ProjectStatus.Active || goal.Deadline is not { } deadline", StringComparison.Ordinal)
            && calVm.Contains("day < firstDay || day >= lastDayExclusive", StringComparison.Ordinal)
            && calVm.Contains("CalendarEntryViewModel.FromGoal(goal.Id, goal.Name, deadline)", StringComparison.Ordinal)
            && calVm.Contains("_goals.GetAllAsync()", StringComparison.Ordinal)
            && calVm.Contains("CrashLogger.Write(\"月历读取目标 DDL\", ex)", StringComparison.Ordinal),
            src is null ? "找不到 src" : "");

        check("Calendar 压缩接线：CalendarDayViewModel 走 CalendarAgenda.Plan；MoreCount/RoutineCount/RoutineText/HasRoutine 均来自计划；日常用 CalendarAgenda.IsRoutine(item)",
            calModels.Contains("CalendarAgenda.Plan(", StringComparison.Ordinal)
            && calModels.Contains("MoreCount = plan.MoreCount;", StringComparison.Ordinal)
            && calModels.Contains("RoutineCount = plan.RoutineCount;", StringComparison.Ordinal)
            && calModels.Contains("Entries = plan.Shown.Select(", StringComparison.Ordinal)
            && calModels.Contains("public string RoutineText => $\"日常 {RoutineCount}\";", StringComparison.Ordinal)
            && calModels.Contains("public bool HasRoutine => RoutineCount > 0;", StringComparison.Ordinal)
            && calModels.Contains("public Color RoutineTextColor => AppColors.Muted;", StringComparison.Ordinal)
            && calModels.Contains("CalendarAgenda.IsRoutine(item)", StringComparison.Ordinal)
            && !calModels.Contains("entries.Count - MaxEntries", StringComparison.Ordinal)
            && !calModels.Contains("entries.Take(MaxEntries)", StringComparison.Ordinal),
            src is null ? "找不到 src" : "");

        // 月历日模板：日常行在条目行之后，绑 RoutineText / HasRoutine / RoutineTextColor；+N 仍在日期行；旧关键词保持。
        var dayTplAt = mainXaml.IndexOf("<DataTemplate x:Key=\"CalendarDayTemplate\"", StringComparison.Ordinal);
        var dayTplEnd = dayTplAt >= 0 ? mainXaml.IndexOf("</DataTemplate>", dayTplAt, StringComparison.Ordinal) : -1;
        var dayTpl = dayTplAt >= 0 && dayTplEnd > dayTplAt ? mainXaml[dayTplAt..dayTplEnd] : "";
        var entriesAt = dayTpl.IndexOf("BindableLayout.ItemsSource=\"{Binding Entries}\"", StringComparison.Ordinal);
        var routineAt = dayTpl.IndexOf("Text=\"{Binding RoutineText}\"", StringComparison.Ordinal);
        check("Calendar 模板：CalendarDayTemplate 加「日常 N」小灰字行（RoutineText / HasRoutine / RoutineTextColor），位于条目行之后；空白日不写「无安排」",
            dayTpl.Length > 0 && entriesAt > 0 && routineAt > entriesAt
            && dayTpl.Contains("Text=\"{Binding RoutineText}\"", StringComparison.Ordinal)
            && dayTpl.Contains("IsVisible=\"{Binding HasRoutine}\"", StringComparison.Ordinal)
            && dayTpl.Contains("TextColor=\"{Binding RoutineTextColor}\"", StringComparison.Ordinal)
            && dayTpl.Contains("Grid.Row=\"2\"", StringComparison.Ordinal)
            && !dayTpl.Contains("无安排", StringComparison.Ordinal)
            && !mainXaml.Contains("Text=\"无安排\"", StringComparison.Ordinal),
            dayTpl.Length == 0 ? "找不到 CalendarDayTemplate" : "");

        check("Calendar 模板：旧关键词保持（今天清单/月历/MonthTitle/CalendarDays/MoreText/OpenCalendarDayCommand/OpenCalendarEntryCommand）；+N 仍在日期行（MoreText 在 RoutineText 之前）",
            mainXaml.Contains("今天清单", StringComparison.Ordinal) && mainXaml.Contains("月历", StringComparison.Ordinal)
            && mainXaml.Contains("MonthTitle", StringComparison.Ordinal) && mainXaml.Contains("CalendarDays", StringComparison.Ordinal)
            && mainXaml.Contains("MoreText", StringComparison.Ordinal)
            && mainXaml.Contains("OpenCalendarDayCommand", StringComparison.Ordinal)
            && mainXaml.Contains("OpenCalendarEntryCommand", StringComparison.Ordinal)
            && dayTpl.IndexOf("Text=\"{Binding MoreText}\"", StringComparison.Ordinal) is var moreAt && moreAt > 0 && moreAt < routineAt
            && dayTpl.Contains("CalendarEntryTemplate", StringComparison.Ordinal),
            dayTpl.Length == 0 ? "找不到 CalendarDayTemplate" : "");

        check("Calendar 取数源码：GetMonthItemsAsync 签名带可选 int dayStartHour = 0（旧两参调用兼容）；区间用 DayBoundary.RangeOf 日界时刻；不再 DateHelper.StartOfDay",
            repoCal.Contains("int dayStartHour = 0,", StringComparison.Ordinal)
            && repoCal.Contains("DayBoundary.RangeOf(firstDay, dayStartHour).Start", StringComparison.Ordinal)
            && repoCal.Contains("DayBoundary.RangeOf(lastDayExclusive, dayStartHour).Start", StringComparison.Ordinal)
            && !repoCal.Contains("DateHelper.StartOfDay", StringComparison.Ordinal),
            src is null ? "找不到 src" : "");

        check("Calendar Core 纯函数存在且显式映射优先级：CalendarAgenda.Plan / CompareForDisplay / IsRoutine；Deadline+GoalDeadline 都归 ①（不靠 enum 数值）",
            agenda.Contains("public static CalendarDayPlan Plan(", StringComparison.Ordinal)
            && agenda.Contains("public static int CompareForDisplay(", StringComparison.Ordinal)
            && agenda.Contains("public static bool IsRoutine(", StringComparison.Ordinal)
            && agenda.Contains("CalendarEntryKind.Deadline or CalendarEntryKind.GoalDeadline => CalendarAgendaPriority.Deadline", StringComparison.Ordinal)
            && agenda.Contains("CalendarEntryKind.Timed => CalendarAgendaPriority.Timed", StringComparison.Ordinal)
            && agenda.Contains("if (entry.IsDone)", StringComparison.Ordinal)
            && agenda.Contains("if (entry.IsRoutine)", StringComparison.Ordinal),
            src is null ? "找不到 src" : "");
    }

    // ======================= 小工具 =======================

    /// <summary>
    /// 给跨日界取数测试挑一个真的可写的临时库路径。
    /// 默认照 smoke 惯例放系统临时目录；如果当前跑测试的子进程没有写 %TEMP% 的权限
    /// （本机 DSH 沙箱会拒子进程写 Temp），退回包内的 scratch/fix-calendar/tmp（跑完即删）。
    /// </summary>
    private static string ResolveDbPath()
    {
        var candidates = new List<string> { Path.GetTempPath() };
        var src = FindSrc();
        if (src is not null && Path.GetDirectoryName(src) is { } root)
        {
            candidates.Add(Path.Combine(root, "scratch", "fix-calendar", "tmp"));
        }

        foreach (var dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, $".dm-cal-write-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return Path.Combine(dir, $"dm-smoke-fix-calendar-{Guid.NewGuid():N}.db");
            }
            catch
            {
                // 换下一个候选目录；都不可写就退回系统临时目录，让异常照常报出来。
            }
        }

        return Path.Combine(Path.GetTempPath(), $"dm-smoke-fix-calendar-{Guid.NewGuid():N}.db");
    }

    /// <summary>本地墙上时间（走本机时区，和 DayBoundary / CalendarText.Clock 的本地口径一致）。</summary>
    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute, int second = 0, int millisecond = 0) =>
        new(new DateTime(year, month, day, hour, minute, second, millisecond, DateTimeKind.Local));

    private static int MinuteOf(DateTimeOffset moment)
    {
        var local = moment.ToLocalTime();
        return local.Hour * 60 + local.Minute;
    }

    private static CalendarAgendaEntry ItemEntry(
        CalendarEntryKind kind, string title, string text, int minute,
        bool routine = false, bool done = false, Guid? id = null, int sortOrder = 0)
        => new()
        {
            Kind = kind,
            Text = text,
            Title = title,
            MinuteOfDay = minute,
            IsRoutine = routine,
            IsDone = done,
            SortOrder = sortOrder,
            ItemId = id ?? Guid.NewGuid()
        };

    private static CalendarAgendaEntry GoalEntry(string name, DateTimeOffset deadline)
        => new()
        {
            Kind = CalendarEntryKind.GoalDeadline,
            Text = CalendarText.GoalLabel(name, deadline),
            Title = name,
            MinuteOfDay = MinuteOf(deadline),
            GoalId = Guid.NewGuid()
        };

    private static string Texts(CalendarDayPlan plan) => string.Join(" | ", plan.Shown.Select(x => x.Text));

    private static string Titles(IEnumerable<Item> items) =>
        string.Join(" | ", items.Select(x => x.Title).OrderBy(x => x, StringComparer.Ordinal));

    private static bool SameSet(IEnumerable<Item> actual, params Item[] expected)
    {
        var ids = actual.Select(x => x.Id).ToHashSet();
        return ids.Count == expected.Length && expected.All(x => ids.Contains(x.Id));
    }

    private static string? FindSrc()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var src = Path.Combine(dir.FullName, "src");
                if (Directory.Exists(Path.Combine(src, "DayManager.App")))
                {
                    return src;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }
}
