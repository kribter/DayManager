// 临时冒烟测试：验证 ItemRepository 的核心逻辑是否按预期工作。
// 刻意用一个独立的临时数据库文件，不碰用户真实的数据。

using DayPeriod = DayManager.App.Modules.Schedule.DayPeriod;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Api.Models;
using DayManager.Data;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using DayManager.SmokeTest;
// Api.Models 也有一个 ChatMessage（请求里的消息，Content 字段）；这里默认的 ChatMessage 是落库的对话记录（Text）。
using ChatMessage = DayManager.Core.Entities.ChatMessage;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Goals;
using DayManager.Api.Modules.Memory;
using DayManager.Api.Modules.Proactive;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Core.Modules.Achievements;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Goals;
using DayManager.Core.Modules.Memory;
using DayManager.Core.Modules.Proactive;
using DayManager.Core.Modules.Profile;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Settings;
using DayManager.Core.Modules.Time;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Common;
using DayManager.Data.Infrastructure;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Profile;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;
using DayManager.Data.Modules.Timer;

var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-{Guid.NewGuid():N}.db");
var factory = new TestFactory(dbFile);

await using (var db = factory.CreateDbContext())
{
    await db.Database.EnsureCreatedAsync();
}

var repo = new ItemRepository(factory);

var passed = 0;
var failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : "  -> " + detail)}");
    if (ok) passed++; else failed++;
}

/// <summary>
/// 找到仓库里的 src 目录。
///
/// 【为什么要往上找，而不是写死相对路径】
/// 这个程序有时从项目目录跑（dotnet run），有时直接跑编译出来的 exe，
/// 两种情况下"当前目录"的含义不一样。从自己所在的位置一层层往上找
/// 到带 src/DayManager.App 的那一层，两种都能对。
/// </summary>
string? FindSrcRoot()
{
    var start = new[]
    {
        AppContext.BaseDirectory,
        Directory.GetCurrentDirectory()
    };

    foreach (var root in start)
    {
        var dir = new DirectoryInfo(root);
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

/// <summary>
/// 读一个类的源码，**包括它拆出去的那些 partial 文件**。
///
/// 【为什么不能只读那一个文件】
/// 2026-12-02 把 ItemRepository / Program / 几个 ViewModel 拆成了分部类
/// （ItemRepository.DayList.cs 之类）。原先这些"源码断言"只读 xxx.cs 一个文件，
/// 拆完之后被移走的那段就看不见了，断言会莫名其妙地红——而代码其实好好的。
/// 约定：拆出来的文件名叫 `<类名>.<部分>.cs`，这里按前缀把同族一起读。
/// </summary>
string ReadSource(string root, string rel)
{
    var full = Path.Combine(root, rel);
    var dir = Path.GetDirectoryName(full);
    var stem = Path.GetFileNameWithoutExtension(full);
    var ext = Path.GetExtension(full);
    if (dir is null || !Directory.Exists(dir)) return string.Empty;

    var files = Directory.GetFiles(dir, stem + "*" + ext)
        .OrderBy(x => x, StringComparer.Ordinal)
        .ToArray();
    if (files.Length == 0) return string.Empty;

    var sb = new StringBuilder();
    foreach (var f in files)
    {
        sb.AppendLine(File.ReadAllText(f));
    }
    return sb.ToString();
}

var now = DateTimeOffset.Now;
var today9 = new DateTimeOffset(now.Date.AddHours(9), TimeZoneInfo.Local.GetUtcOffset(now.Date.AddHours(9)));
var tomorrow10 = new DateTimeOffset(now.Date.AddDays(1).AddHours(10),
    TimeZoneInfo.Local.GetUtcOffset(now.Date.AddDays(1).AddHours(10)));

Console.WriteLine("=== 1. 今日清单应该包含哪些记录 ===");

var a = await repo.AddAsync("今天上午做课件", today9);
var b = await repo.AddAsync("逾期三天的报告", null, now.AddDays(-3));
var c = await repo.AddAsync("没想好什么时候做的事");
var d = await repo.AddAsync("明天上午开会", tomorrow10);

var list = await repo.GetTodayListAsync();
var titles = list.Select(x => x.Title).ToList();
Console.WriteLine("  实际清单：" + string.Join(" / ", titles));

Check("今天有时间的日程在列", titles.Contains("今天上午做课件"));
Check("逾期待办自动滚到今天", titles.Contains("逾期三天的报告"));
Check("没指定时间的待办在列", titles.Contains("没想好什么时候做的事"));
Check("明天的日程不在今天出现", !titles.Contains("明天上午开会"));
Check("无时间的新记录默认截止到今天", c.DueAt?.ToLocalTime().Date == DateTime.Today,
    $"DueAt(本地)={c.DueAt?.ToLocalTime():yyyy-MM-dd HH:mm}");

Console.WriteLine();
Console.WriteLine("=== 2. 状态流转与启动延迟 ===");

var started = await repo.SetStatusAsync(b.Id, ItemStatus.InProgress);
Check("标记为进行中会写入 StartedAt", started?.StartedAt is not null);
var firstStartedAt = started!.StartedAt;

await Task.Delay(30);
// 两个原因需要在比较前做换算：
//   1. 同一个时刻有"本地写法"和"UTC 写法"，所以要转成同一个基准再比；
//   2. 数据库里存的是毫秒，内存里的时间精确到微秒，读出来会被截断，
//      所以要比 Unix 毫秒而不是比原始值。
// 这个"毫秒精度"是数值存储方式的固有代价，对日程软件毫无影响
// ——你不需要知道某件事是在第几纳秒开始的。
var restarted = await repo.SetStatusAsync(b.Id, ItemStatus.InProgress);
Check("重复点击开始时，首次 StartedAt 不被覆盖",
    restarted?.StartedAt?.ToUnixTimeMilliseconds() == firstStartedAt?.ToUnixTimeMilliseconds(),
    $"{firstStartedAt:HH:mm:ss.fff} vs {restarted?.StartedAt:HH:mm:ss.fff}（毫秒部分应一致）");

var done = await repo.SetStatusAsync(b.Id, ItemStatus.Done);
Check("完成时写入 CompletedAt", done?.CompletedAt is not null);

var undone = await repo.SetStatusAsync(b.Id, ItemStatus.Pending);
Check("改回待办会清空 CompletedAt", undone?.CompletedAt is null);
Check("改回待办仍保留 StartedAt（曾经动过手是事实）", undone?.StartedAt is not null);

var stillThere = await repo.GetTodayListAsync();
Check("未完成的任务始终留在今天清单里", stillThere.Any(x => x.Id == b.Id));

Console.WriteLine();
Console.WriteLine("=== 3. 软删除 ===");

await repo.SoftDeleteAsync(c.Id);
var afterDelete = await repo.GetTodayListAsync();
Check("软删除后不再出现在清单中", !afterDelete.Any(x => x.Id == c.Id));

await using (var db = factory.CreateDbContext())
{
    // 关掉全局过滤，确认墓碑还在 —— 这是将来同步能感知到"删除"的关键
    var tomb = await db.Items.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == c.Id);
    Check("记录没有被真正删除（墓碑仍在库里）", tomb?.DeletedAt is not null);
}

Console.WriteLine();
Console.WriteLine("=== 4. 时间与元数据 ===");

await using (var db = factory.CreateDbContext())
{
    var item = await db.Items.FirstAsync(x => x.Id == a.Id);
    Check("存进去再读出来，时间点保持一致", item.StartAt.HasValue && (item.StartAt.Value - today9).TotalMilliseconds < 1,
        $"写入={today9:HH:mm:ss.fff} 读出(本地)={item.StartAt?.ToLocalTime():HH:mm:ss.fff}");
    Check("版本号随修改递增", item.Version >= 1, $"Version={item.Version}");
    Check("CreatedAt 有值", item.CreatedAt != default, $"CreatedAt(本地)={item.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}");

    var raw = db.Database.SqlQuery<long>($"SELECT StartAt AS Value FROM items WHERE Id = {a.Id}").First();
    Console.WriteLine($"  数据库里 StartAt 的原始值 = {raw}  （= {DateTimeOffset.FromUnixTimeMilliseconds(raw).ToLocalTime():yyyy-MM-dd HH:mm}）");
}

Console.WriteLine();
Console.WriteLine("=== 5. 计划摊分（PlanSpreader）===");

var startDate = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
var deadline = startDate.AddDays(4); // 一共 5 天可用

// --- 5.1 正常情况下的摊分 ---
var five = Enumerable.Range(1, 5).Select(i => new PlannedTask($"任务{i}", 60, null)).ToList();
var r1 = PlanSpreader.Spread(five, startDate, deadline, 120);

Console.WriteLine("  " + r1.Describe());
Check("5 条 × 60 分钟、每天 120 分钟 → 3 天排完", r1.RequiredDays == 3, $"实际 {r1.RequiredDays} 天");
Check("没有溢出", r1.Fits);
Check("5 条全部排上", r1.Scheduled.Count == 5, $"实际 {r1.Scheduled.Count} 条");
Check("第一条落在开始日（第一天不能被跳过）", r1.Scheduled[0].Date == startDate,
    $"{r1.Scheduled[0].Date} vs {startDate}");
Check("所有日期都落在 [开始日, 截止日] 之间",
    r1.Scheduled.All(x => x.Date >= startDate && x.Date <= deadline));
Check("日期单调不倒退",
    r1.Scheduled.Zip(r1.Scheduled.Skip(1)).All(p => p.First.Date <= p.Second.Date));

// --- 5.2 排不下时要如实报告 ---
var many = Enumerable.Range(1, 12).Select(i => new PlannedTask($"任务{i}", 60, null)).ToList();
var r2 = PlanSpreader.Spread(many, startDate, startDate.AddDays(1), 120); // 只有 2 天 = 240 分钟

Console.WriteLine("  " + r2.Describe());
Check("排不下时能识别出来", !r2.Fits);
Check("排上的 + 溢出的 = 总数（不会有任务凭空消失）",
    r2.Scheduled.Count + r2.Overflow.Count == many.Count,
    $"{r2.Scheduled.Count} + {r2.Overflow.Count} = {many.Count}");
Check("溢出的说明里给出可决策的具体数字",
    r2.Describe().Contains("分钟") && r2.Describe().Contains("天"));

// --- 5.3 截止日早于开始日：不能崩，要如实报告 ---
var r3 = PlanSpreader.Spread(five, startDate, startDate.AddDays(-3), 120);
Check("截止日早于开始日时不抛异常", r3.Overflow.Count == five.Count);
Check("可用天数如实为 0", r3.AvailableDays == 0, $"AvailableDays={r3.AvailableDays}");

// --- 5.4 单条超过一天额度 ---
var mixed = new List<PlannedTask> { new("超大的一条", 300, null), new("普通的一条", 30, null) };
var r4 = PlanSpreader.Spread(mixed, startDate, deadline, 120);

Check("超大任务不会被切碎到两天", r4.Scheduled.Count == 2 && r4.Scheduled[0].Task.Title == "超大的一条");
Check("超大任务独占一天（下一条顺延到次日）",
    r4.Scheduled[1].Date > r4.Scheduled[0].Date,
    $"{r4.Scheduled[0].Date} → {r4.Scheduled[1].Date}");

// --- 5.5 空输入与非法额度 ---
var r5 = PlanSpreader.Spread(Array.Empty<PlannedTask>(), startDate, deadline, 120);
Check("空任务列表不报错", r5.Fits && r5.RequiredDays == 0);

var r6 = PlanSpreader.Spread(five, startDate, deadline, 0); // 非法额度，应回退到默认值
Check("每日额度传 0 时回退到默认值而不是崩溃", r6.DailyMinutes == PlanSpreader.DefaultDailyMinutes);

Console.WriteLine();
Console.WriteLine("=== 6. 拆解结果写入（Project + 任务）===");

var projectRepo = new ProjectRepository(factory);

var d1 = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
var d2 = DateOnly.FromDateTime(DateTime.Today.AddDays(2));

var planTasks = new[]
{
    new ScheduledTask(new PlannedTask("整理资料", 60, "打开文件夹，新建一个空白文档", ItemKind.MustDo), d1),
    new ScheduledTask(new PlannedTask("写初稿", 90, "打开文档，写下第一个小标题", ItemKind.MustDo), d1),
    new ScheduledTask(new PlannedTask("试着画个示意图", 45, "拿张纸画三个方框", ItemKind.WantToDo), d2)
};

var project = await projectRepo.CreateWithTasksAsync("写一份项目结题报告", d2, planTasks);

Check("项目创建成功", project.Id != Guid.Empty, $"项目名：{project.Name}");
Check("目标日期写对了", project.TargetDate?.ToLocalTime().Date == d2.ToDateTime(TimeOnly.MinValue).Date,
    $"TargetDate(本地)={project.TargetDate?.ToLocalTime():yyyy-MM-dd}");

await using (var db = factory.CreateDbContext())
{
    var tasks = await db.Items.Where(x => x.ProjectId == project.Id).OrderBy(x => x.SortOrder).ToListAsync();

    Check("三条任务都写进去了", tasks.Count == 3, $"实际 {tasks.Count} 条");
    Check("任务挂在项目下", tasks.All(x => x.ProjectId == project.Id));
    Check("第一条的截止日是摊到的那天", tasks[0].DueAt?.ToLocalTime().Date == d1.ToDateTime(TimeOnly.MinValue).Date,
        $"DueAt(本地)={tasks[0].DueAt?.ToLocalTime():yyyy-MM-dd}，期望 {d1:yyyy-MM-dd}");
    Check("截止时间是当天最后一刻而不是零点", tasks[0].DueAt?.ToLocalTime().Hour == 23,
        $"Hour={tasks[0].DueAt?.ToLocalTime().Hour}");
    Check("顺序被保留（SortOrder 递增）",
        tasks.Select(x => x.SortOrder).SequenceEqual(new[] { 0, 1, 2 }),
        string.Join(",", tasks.Select(x => x.SortOrder)));
    Check("「想做的」标记被正确存下来", tasks.Any(x => x.Kind == ItemKind.WantToDo));
    Check("最小启动步骤被存下来", tasks.All(x => !string.IsNullOrWhiteSpace(x.MinimalStep)));
    Check("估时被存下来", tasks[1].EstimateMinutes == 90, $"{tasks[1].EstimateMinutes}");

    // 关键：任务要出现在它被排到的那一天的清单里，而不是今天
    var listD1 = await repo.GetTodayListAsync(d1);
    var listD2 = await repo.GetTodayListAsync(d2);
    var listToday = await repo.GetTodayListAsync();

    Check("明天的清单里有那两条", listD1.Count(x => x.ProjectId == project.Id) == 2,
        $"实际 {listD1.Count(x => x.ProjectId == project.Id)} 条");
    Check("后天的清单里有「画示意图」那条", listD2.Any(x => x.Title == "试着画个示意图"));
    Check("任务不会串到今天来", !listToday.Any(x => x.ProjectId == project.Id));
    Check("项目本身不出现在今日清单里（避免父子重复）",
        !listToday.Any(x => x.Title == "写一份项目结题报告"),
        "项目是独立的表，今日清单只查 items");

    var (done0, total0) = await projectRepo.GetProgressAsync(project.Id);
    Check("进度初始为 0/3", done0 == 0 && total0 == 3, $"{done0}/{total0}");

    await repo.SetStatusAsync(tasks[0].Id, ItemStatus.Done);
    var (done1, total1) = await projectRepo.GetProgressAsync(project.Id);
    Check("完成一条后进度更新为 1/3", done1 == 1 && total1 == 3, $"{done1}/{total1}");
}

Console.WriteLine();
Console.WriteLine("=== 7. 从今天开始排的任务，今天必须看得见 ===");
//
// 这一节是为一个真实 bug 写的回归测试：
// 拆解页原本固定从**明天**开始排，于是用户确认写入后切回「今天」，一条都没有，
// 第一反应是"没写进去吧"。修复方式是默认从今天开始排。
//
// 【为什么这个测试必须用 GetTodayListAsync 而不是查 ProjectId】
// 用户感知到的 bug 是"今日清单里没有"，要盯的就是今日清单的查询结果本身。
// 只验证数据库里有记录，等于验证了另一件事，这个 bug 照样能溜过去。
var todayPlan = new[]
{
    new ScheduledTask(new PlannedTask("今天的第一步", 30, "打开文档", ItemKind.MustDo),
        DateOnly.FromDateTime(DateTime.Today)),
    new ScheduledTask(new PlannedTask("今天第二步", 60, "写下标题", ItemKind.MustDo),
        DateOnly.FromDateTime(DateTime.Today)),
    new ScheduledTask(new PlannedTask("明天的部分", 45, "接着写", ItemKind.MustDo), d1)
};

var todayProject = await projectRepo.CreateWithTasksAsync(
    "今天就开工的一件事", d1, todayPlan);

await using (var db = factory.CreateDbContext())
{
    var listToday2 = await repo.GetTodayListAsync();

    Check("排在今天的两条立刻出现在今日清单里",
        listToday2.Count(x => x.ProjectId == todayProject.Id) == 2,
        $"实际 {listToday2.Count(x => x.ProjectId == todayProject.Id)} 条");

    Check("拖到明天的那条今天不显示",
        !listToday2.Any(x => x.Title == "明天的部分"));

    var midnight = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
    var listYesterday = await repo.GetTodayListAsync(midnight);
    Check("昨天的清单里没有今天才轮到的任务",
        !listYesterday.Any(x => x.ProjectId == todayProject.Id));

    Check("今日清单里的估算耗时有值（界面要靠它显示用时）",
        listToday2.Where(x => x.ProjectId == todayProject.Id).All(x => x.EstimateMinutes is > 0));
}

Console.WriteLine();
Console.WriteLine("=== 8. 时长格式化 ===");

Check("不足一小时按分钟显示", DurationText.Format(45) == "45 分钟", DurationText.Format(45));
Check("整小时不带多余的零分", DurationText.Format(120) == "2 小时", DurationText.Format(120));
Check("超过一小时拆成小时和分", DurationText.Format(90) == "1 小时 30 分", DurationText.Format(90));
Check("非法值不显示", DurationText.Format(0) == string.Empty);
Check("合计带「约」字", DurationText.About(150) == "约 2 小时 30 分", DurationText.About(150));
Check("零分钟合计说未估时", DurationText.About(0) == "未估时", DurationText.About(0));

Console.WriteLine();
Console.WriteLine("=== 9. 翻到任意一天都能看 ===");
//
// 这一节是为用户反馈"怎么只能看当天的日程"加的。
// 只能看今天的后果不只是不方便：提前排到后天的事，在那之前没有任何方法可以确认它还在不在，
// 于是"已经安排好了"和"什么都没安排"在系统里长得一模一样。
var day3 = DateOnly.FromDateTime(DateTime.Today.AddDays(3));
var yesterday = DateOnly.FromDateTime(DateTime.Today.AddDays(-1));

var future = await repo.AddToDayAsync("三天后的体检", day3);
var looseAgain = await repo.AddAsync("还没想好哪天做的事");
var dueToday = await repo.AddAsync("今天要交的表", null, now);

var listDay3 = await repo.GetDayListAsync(day3);
Check("排在三天后的任务，翻到那天看得见", listDay3.Any(x => x.Id == future.Id),
    string.Join(" / ", listDay3.Select(x => x.Title)));
Check("没定时间的零散待办不会跟着跑到未来去（否则每天都出现，就成了噪音）",
    !listDay3.Any(x => x.Id == looseAgain.Id));
Check("今天的日程不会串到未来某天", !listDay3.Any(x => x.Id == a.Id));

await repo.SetStatusAsync(dueToday.Id, ItemStatus.Done);
var listTodayAgain = await repo.GetDayListAsync(DateOnly.FromDateTime(DateTime.Today));
Check("今天做完的事，今天依然看得见（做完不该一勾就消失）",
    listTodayAgain.Any(x => x.Id == dueToday.Id));
Check("同一条记录不会因为同时满足多个条件而重复出现",
    listTodayAgain.Count(x => x.Id == dueToday.Id) == 1,
    $"出现了 {listTodayAgain.Count(x => x.Id == dueToday.Id)} 次");

// 昨天做完的事，翻到昨天要能看到——这是"回顾"这个功能的最小雏形
var doneYesterday = await repo.AddAsync("昨天做掉的事", null, now.AddDays(-2));
await repo.SetStatusAsync(doneYesterday.Id, ItemStatus.Done);
await using (var db = factory.CreateDbContext())
{
    var entity = await db.Items.FirstAsync(x => x.Id == doneYesterday.Id);
    entity.CompletedAt = now.AddDays(-1); // CreatedAt 是刚才，只有完成时间确实落在昨天
    await db.SaveChangesAsync();
}

var listPast = await repo.GetDayListAsync(yesterday);
Check("翻到昨天能看到昨天做完的事", listPast.Any(x => x.Id == doneYesterday.Id),
    string.Join(" / ", listPast.Select(x => x.Title)));
Check("昨天做完的事不会赖在今天不走",
    !listTodayAgain.Any(x => x.Id == doneYesterday.Id));

// 往指定的一天加东西时，时间必须挂在那一天而不是今天
var timedFuture = await repo.AddToDayAsync("后天下午三点开会", day3, new TimeSpan(15, 0, 0));
Check("指定日期和时间时，任务记在那一天",
    timedFuture.StartAt?.ToLocalTime().Date == day3.ToDateTime(TimeOnly.MinValue).Date,
    $"StartAt(本地)={timedFuture.StartAt?.ToLocalTime():yyyy-MM-dd HH:mm}");
Check("给了具体几点就不再额外挂一个截止时间（两个都在反而说不清）",
    timedFuture.DueAt is null);
var listDay3After = await repo.GetDayListAsync(day3);
Check("定时的事出现在它被安排的那一天",
    listDay3After.Any(x => x.Id == timedFuture.Id));

Console.WriteLine();
Console.WriteLine("=== 10. 每天额度：超了必须报出来 ===");
//
// 这一节是为用户反馈"我设了每天 120 分钟，拆出来却远超这个数"写的。
// 根因有两层，这里盯的是第二层：
//   第一层是 AI 根本不知道有预算（已改成把预算写进提示词）；
//   第二层是即使 AI 给了超大条，程序也曾经一声不吭地把它塞进某一天，
//   于是"全部排好了"和"每天都不超"被当成了同一件事。
var startD = DateOnly.FromDateTime(DateTime.Today);
const int cap = 120;

var oversized = new List<PlannedTask>
{
    new("一条就超过额度的大活", 300, null),
    new("普通的一条", 30, null)
};
var rOver = PlanSpreader.Spread(oversized, startD, startD.AddDays(4), cap);
Check("单条超过额度时，那天超预算这件事要报出来", rOver.OverBudgetDays >= 1,
    $"OverBudgetDays={rOver.OverBudgetDays}");
Check("最重那天的分钟数如实给出", rOver.MaxDayMinutes >= 300, $"MaxDayMinutes={rOver.MaxDayMinutes}");
Check("超预算时说明里给出具体数字（不是只说一句排好了）", rOver.Describe().Contains("超过"),
    rOver.Describe());

var inBudget = Enumerable.Range(1, 4).Select(i => new PlannedTask($"小步{i}", 60, null)).ToList();
var rFit = PlanSpreader.Spread(inBudget, startD, startD.AddDays(4), cap);
Check("每条都在额度内时，没有一天超预算", rFit.OverBudgetDays == 0, $"OverBudgetDays={rFit.OverBudgetDays}");
Check("每天的实际装载量与分组一致（界面显示的数字就是判定的依据）",
    rFit.DayLoads.Count == 2 && rFit.DayLoads.Values.Sum() == 240,
    string.Join(", ", rFit.DayLoads.Select(kv => $"{kv.Key:MM-dd}={kv.Value}")));

Console.WriteLine();
Console.WriteLine("=== 11. 五态：跳过与放弃的区别 ===");
//
// 这一节对应需求 2.2。跳过和放弃在界面上都是"今天不做它"，
// 但行为完全相反：跳过明天回来，放弃永不再现。
// 测试盯的就是这个区别——它一旦做错，软件会静默地帮用户遗忘事情。
var today = DateOnly.FromDateTime(DateTime.Today);

var skipToday = await repo.AddAsync("今天跳过的事", null, now.AddDays(-1));
var skipTodayAfter = (await repo.SetStatusAsync(skipToday.Id, ItemStatus.Skipped, "生病"))!;

var listAfterSkip = await repo.GetDayListAsync(today);
Check("今天跳过的事，今天不出现", !listAfterSkip.Any(x => x.Id == skipToday.Id));

// 昨天跳过的事，今天应该照常回来——这是"跳过只对那一天有效"的核心验证。
// 不能靠查"明天"来验证：未来日期的视图故意不显示逾期任务（需求 2.2），
// 那条路径查不到它，不代表规则错了。
var skipYesterday = await repo.AddAsync("昨天跳过的事", null, now.AddDays(-2));
await repo.SetStatusAsync(skipYesterday.Id, ItemStatus.Skipped);
await using (var db = factory.CreateDbContext())
{
    var e = await db.Items.FirstAsync(x => x.Id == skipYesterday.Id);
    e.SkippedAt = now.AddDays(-1);   // 改成"昨天跳过的"
    await db.SaveChangesAsync();
}

var listAfterYesterdaySkip = await repo.GetDayListAsync(today);
Check("昨天跳过的事，今天照常回来（跳过只对那一天有效）",
    listAfterYesterdaySkip.Any(x => x.Id == skipYesterday.Id),
    string.Join(" / ", listAfterYesterdaySkip.Select(x => x.Title)));

var skipped = listAfterYesterdaySkip.First(x => x.Id == skipYesterday.Id);
Check("跳过次数被记下来（多次跳过是「这事不该做」的信号）", skipped.SkipCount == 1,
    $"SkipCount={skipped.SkipCount}");
Check("跳过的原因被记下来", skipTodayAfter.SkipReason == "生病", $"SkipReason={skipTodayAfter.SkipReason}");

var giveUp = await repo.AddAsync("决定不做的事", null, now.AddDays(-1));
await repo.SetStatusAsync(giveUp.Id, ItemStatus.Abandoned);
Check("放弃的事，今天不出现", !listAfterYesterdaySkip.Any(x => x.Id == giveUp.Id));
Check("放弃的事，翻到哪天都不出现",
    !(await repo.GetDayListAsync(today.AddDays(3))).Any(x => x.Id == giveUp.Id)
    && !(await repo.GetDayListAsync(today.AddDays(-3))).Any(x => x.Id == giveUp.Id));

var stats = await repo.GetDayStatsAsync(today);
Check("「今天跳过了几件」单独统计出来（不然用户以为它们凭空消失了）",
    stats.SkippedToday >= 1, $"SkippedToday={stats.SkippedToday}");
Check("完成率的分母不含跳过，但含今天放弃的（昨天到期今天放弃）",
    stats.Total == listAfterYesterdaySkip.Count + 1 && stats.Total > 0,
    $"Total={stats.Total}, 清单={listAfterYesterdaySkip.Count}, 放弃=1");

Console.WriteLine();
Console.WriteLine("=== 12. 撤销：AI 改错了要能撤回来 ===");
//
// 对应决策 D4：永久可撤、按批次、不经过 AI、冲突时提示。
// 这一节如果只有一个断言该成立，那就是"撤完之后必须和改之前一模一样"。
var undoRepo = new ActionLogRepository(factory);

var u1 = await repo.AddAsync("撤销测试一", null, now);
var u2 = await repo.AddAsync("撤销测试二", null, now);
var u3 = await repo.AddAsync("撤销测试三", null, now);

var before1 = ItemSnapshot.From(u1);
var before2 = ItemSnapshot.From(u2);
var before3 = ItemSnapshot.From(u3);

// 模拟 AI 的一次批量动作：把三条都标成完成
var after1 = (await repo.SetStatusAsync(u1.Id, ItemStatus.Done))!;
var after2 = (await repo.SetStatusAsync(u2.Id, ItemStatus.Done))!;
var after3 = (await repo.SetStatusAsync(u3.Id, ItemStatus.Done))!;

var batchId = await undoRepo.LogBatchAsync(ActionActor.Ai, new[]
{
    new ActionLogRepository.ActionEntry(ActionType.StatusChange, u1.Id,
        JsonSerializer.Serialize(before1), JsonSerializer.Serialize(ItemSnapshot.From(after1))),
    new ActionLogRepository.ActionEntry(ActionType.StatusChange, u2.Id,
        JsonSerializer.Serialize(before2), JsonSerializer.Serialize(ItemSnapshot.From(after2))),
    new ActionLogRepository.ActionEntry(ActionType.StatusChange, u3.Id,
        JsonSerializer.Serialize(before3), JsonSerializer.Serialize(ItemSnapshot.From(after3)))
}, "把 3 条标成完成");

Check("AI 改完确实生效了", after1.Status == ItemStatus.Done);

var batches = await undoRepo.GetUndoableBatchesAsync();
Check("撤销列表里能看到这一批", batches.Any(x => x.BatchId == batchId));
Check("撤销列表里写着改了几条（不然用户不知道要撤多大一片）",
    batches.First(x => x.BatchId == batchId).EntryCount == 3);

var undo = await undoRepo.UndoBatchAsync(batchId);
Check("整批撤销成功", undo.UndoneCount == 3, undo.Message);

await using (var db = factory.CreateDbContext())
{
    var back1 = await db.Items.FirstAsync(x => x.Id == u1.Id);
    var back3 = await db.Items.FirstAsync(x => x.Id == u3.Id);
    Check("撤完之后状态和改之前一致", back1.Status == ItemStatus.Pending && back3.Status == ItemStatus.Pending,
        $"Status={back1.Status}");
    Check("撤完之后完成时间也清掉了", back1.CompletedAt is null);
}

var undoAgain = await undoRepo.UndoBatchAsync(batchId);
Check("同一批撤第二次时明确说「已经撤过了」，而不是静默什么也不做",
    undoAgain.UndoneCount == 0 && undoAgain.Message.Contains("撤过"), undoAgain.Message);

// ---- 冲突：撤销前发现"这之后又被改过" ----
var c1 = await repo.AddAsync("冲突测试", null, now);
var cBefore = ItemSnapshot.From(c1);
var cAfter = (await repo.SetStatusAsync(c1.Id, ItemStatus.Done))!;
var cBatch = await undoRepo.LogBatchAsync(ActionActor.Ai, new[]
{
    new ActionLogRepository.ActionEntry(ActionType.StatusChange, c1.Id,
        JsonSerializer.Serialize(cBefore), JsonSerializer.Serialize(ItemSnapshot.From(cAfter)))
}, "标成完成");

// 之后用户自己改了标题
await repo.RenameAsync(c1.Id, "我自己改过的标题");

var conflict = await undoRepo.UndoBatchAsync(cBatch);
Check("发现冲突时不动数据，并且说清楚原因", conflict.HasConflicts, conflict.Message);
await using (var db = factory.CreateDbContext())
{
    var keptItem = await db.Items.FirstAsync(x => x.Id == c1.Id);
    Check("冲突时后来的改动被保住了（撤销不能变成破坏）", keptItem.Title == "我自己改过的标题", keptItem.Title);
}

var forced = await undoRepo.UndoBatchAsync(cBatch, force: true);
Check("确认后强制撤销能撤回去", forced.UndoneCount == 1, forced.Message);
await using (var db = factory.CreateDbContext())
{
    var reverted = await db.Items.FirstAsync(x => x.Id == c1.Id);
    Check("强制撤销后回到快照的样子", reverted.Title == "冲突测试" && reverted.Status == ItemStatus.Pending,
        $"Title={reverted.Title}, Status={reverted.Status}");
}

// ---- 撤销"新建"：没有"之前"，撤销就是删掉 ----
var n1 = await repo.AddAsync("AI 新建的一条", null, now);
var nBatch = await undoRepo.LogBatchAsync(ActionActor.Ai, new[]
{
    new ActionLogRepository.ActionEntry(ActionType.Create, n1.Id, null,
        JsonSerializer.Serialize(ItemSnapshot.From(n1)))
}, "新建了 1 条");

var undoCreate = await undoRepo.UndoBatchAsync(nBatch);
Check("撤销「新建」= 把它删掉", undoCreate.UndoneCount == 1, undoCreate.Message);
Check("被撤销的新建记录不再出现在清单里",
    !(await repo.GetDayListAsync(today)).Any(x => x.Id == n1.Id));

// ---- 用户自己的操作不进撤销列表 ----
var myOwn = await repo.AddAsync("我自己改的", null, now);
await undoRepo.LogBatchAsync(ActionActor.User, new[]
{
    new ActionLogRepository.ActionEntry(ActionType.StatusChange, myOwn.Id, "{}", "{}")
}, "自己改的");
var batchesAfterUser = await undoRepo.GetUndoableBatchesAsync();
Check("撤销列表只列 AI 的操作（用户自己的一步就能改回来）",
    !batchesAfterUser.Any(x => x.Summary == "自己改的"));

Console.WriteLine();
Console.WriteLine("=== 13. 会自己变的参数（policy_settings） ===");
//
// 对应 2.7：参数是活的。表本身要能存"当前值 / 默认值 / 谁定的 / 为什么"。
await using (var db = factory.CreateDbContext())
{
    db.PolicySettings.Add(new DayManager.Core.Entities.PolicySetting
    {
        Key = "daily_minutes",
        Value = "120",
        DefaultValue = "120",
        Source = PolicySource.Default,
        Reason = null
    });
    await db.SaveChangesAsync();
}

await using (var db = factory.CreateDbContext())
{
    var p = await db.PolicySettings.FirstAsync(x => x.Key == "daily_minutes");
    Check("参数读得回来", p.Value == "120");

    // 模拟 AI 调整：带上理由，来源改成 AI
    p.Value = "90";
    p.Source = PolicySource.Ai;
    p.Reason = "最近 7 天实际完成 60 分钟/天，低于设定的 120，下调以避免排不完";
    p.LastAiAdjustAt = DateTimeOffset.Now;
    await db.SaveChangesAsync();
}

await using (var db = factory.CreateDbContext())
{
    var p = await db.PolicySettings.FirstAsync(x => x.Key == "daily_minutes");
    Check("AI 调整后记得住新值", p.Value == "90");
    Check("调整依据被存下来了（界面上要显示给用户看）", !string.IsNullOrEmpty(p.Reason));
    Check("来源标记为 AI（用户手改过的项，AI 不再自动覆盖）", p.Source == PolicySource.Ai);
    Check("默认值一直留着（它是调整幅度的基线）", p.DefaultValue == "120");
    Check("记下了上次调整时间（一次一个、7 天一轮靠它）", p.LastAiAdjustAt is not null);
}

Console.WriteLine();
Console.WriteLine("=== 14. 跳过是承诺：明天它得自己出现在明天 ===");
//
// 这一节是为用户实测反馈"从今天消失后应该直接在明天那里显示出来吧"加的。
// 原来的四条规则没有一条兜得住跳过的记录：
//   它不在明天开始（StartAt 还停在今天）、不是明天到期、没做完、
//   也不是"只在今天显示"的零散待办。
// 于是点了「今天先跳过」之后翻到明天，清单是空的——
// 按钮上写着"明天再来"，结果明天没有它，这个按钮就成了骗人的。
var skD0 = DateOnly.FromDateTime(DateTime.Today);
var skD1 = skD0.AddDays(1);
var skD2 = skD0.AddDays(2);
var skDPrev = skD0.AddDays(-1);

var sk = await repo.AddAsync("今天跳过、明天要做的事", null, now.AddDays(-2));
await repo.SetStatusAsync(sk.Id, ItemStatus.Skipped, "今天有事");

var skListToday = await repo.GetDayListAsync(skD0);
Check("跳过的当天：它从今天的清单里消失", !skListToday.Any(x => x.Id == sk.Id),
    string.Join(" / ", skListToday.Select(x => x.Title)));

var skListTomorrow = await repo.GetDayListAsync(skD1);
Check("翻到明天：昨天承诺的事出现在明天的清单上", skListTomorrow.Any(x => x.Id == sk.Id),
    string.Join(" / ", skListTomorrow.Select(x => x.Title)));

Check("它不会重复出现两次（UNION ALL 之后要去重）",
    skListTomorrow.Count(x => x.Id == sk.Id) == 1,
    $"出现了 {skListTomorrow.Count(x => x.Id == sk.Id)} 次");

// 承诺只针对明天，不是后天：否则翻到哪天都挂着它，翻页就失去意义了
var skListD2 = await repo.GetDayListAsync(skD2);
Check("后天不再挂着它（跳过是对明天的承诺，不是对往后每一天）",
    !skListD2.Any(x => x.Id == sk.Id),
    string.Join(" / ", skListD2.Select(x => x.Title)));

// 跳过的那条在明天清单里仍是 Skipped 状态，但语义是"该做了"。
// 界面靠"能出现在清单里"这一点就能判定它已经回来（当天跳过的根本查不出来），
// 所以这里验证的是：它确实回来了，并且带着跳过次数，供 AI 判断"这事是不是不该做"。
var backTomorrow = skListTomorrow.First(x => x.Id == sk.Id);
Check("回来的那条带着跳过次数（AI 判断「这事是不是根本不该做」的线索）",
    backTomorrow.SkipCount >= 1, $"SkipCount={backTomorrow.SkipCount}");

// 昨天跳过的，今天要能看到——这是同一条规则的另一半
var skYesterday = await repo.AddAsync("昨天跳过的事", null, now.AddDays(-3));
await repo.SetStatusAsync(skYesterday.Id, ItemStatus.Skipped, "生病");
await using (var db2 = factory.CreateDbContext())
{
    var e2 = await db2.Items.FirstAsync(x => x.Id == skYesterday.Id);
    e2.SkippedAt = now.AddDays(-1); // 把跳过时刻挪到昨天，模拟"昨天点的跳过"
    await db2.SaveChangesAsync();
}

var skListTodayAfter = await repo.GetDayListAsync(skD0);
Check("昨天跳过的，今天出现在今天的清单上", skListTodayAfter.Any(x => x.Id == skYesterday.Id),
    string.Join(" / ", skListTodayAfter.Select(x => x.Title)));

// 统计口径：当天跳过的不进分母，回来算数的要进分母
var st = await repo.GetDayStatsAsync(skD0);
Check("当天跳过的那件不进今天的分母（完成率不该被它无故拉低）",
    st.SkippedToday >= 1, $"SkippedToday={st.SkippedToday}");
Check("统计里看得到「今天跳过了几件」（否则用户以为事情凭空消失了）",
    st.Total >= 1, $"Total={st.Total}");

Console.WriteLine();
Console.WriteLine("=== 15. 大任务：进度是算出来的，不是勾出来的 ===");

var projRepo = new ProjectRepository(factory);
var pTarget = DateOnly.FromDateTime(DateTime.Today.AddDays(12));
var proj = await projRepo.CreateAsync("数据结构期末复习", pTarget);

await using (var dbw = factory.CreateDbContext())
{
    Item Mk(string title, ItemStatus st, int day) => new()
    {
        Title = title,
        ProjectId = proj.Id,
        Status = st,
        DueAt = new DateTimeOffset(DateTime.Today.AddDays(day).AddHours(23).AddMinutes(59),
            TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddDays(day).AddHours(23))),
        TimeZoneId = TimeZoneInfo.Local.Id
    };

    dbw.Items.AddRange(
        Mk("第一章", ItemStatus.Done, 1),
        Mk("第二章", ItemStatus.Done, 2),
        Mk("第三章", ItemStatus.Done, 3),
        Mk("第四章", ItemStatus.Pending, 4),
        Mk("第五章（后来决定不看了）", ItemStatus.Abandoned, 5));

    await dbw.SaveChangesAsync();
}

var cards = await projRepo.GetActiveWithProgressAsync();
var card = cards.First(x => x.Id == proj.Id);

Check("进度的分母不把放弃的算进去（否则进度条永远到不了 100%）",
    card.ActiveCount == 4, $"Active={card.ActiveCount} Done={card.DoneCount} Abandoned={card.AbandonedCount}");
Check("完成的条数对得上", card.DoneCount == 3);
Check("放弃了几条单独记着（界面上要能说「放弃了 1 件」）", card.AbandonedCount == 1);
Check("下一件到期时间指向最近的未完成那件", card.NextDueAt?.ToLocalTime().Date == DateTime.Today.AddDays(4),
    card.NextDueAt?.ToLocalTime().ToString("yyyy-MM-dd"));
Check("目标日期存的是当天最后一刻（当天不会一开始就显示已过期）",
    card.TargetDate?.ToLocalTime().Hour == 23, card.TargetDate?.ToLocalTime().ToString("HH:mm"));

var detail = await projRepo.GetItemsAsync(proj.Id);
Check("没做完的排在前面（打开项目先看接下来做什么）", detail[0].Status != ItemStatus.Done, detail[0].Title);
Check("做完的沉到底", detail[^1].Status == ItemStatus.Done || detail[^1].Status == ItemStatus.Abandoned);

await using (var dbw = factory.CreateDbContext())
{
    var last = dbw.Items.First(x => x.ProjectId == proj.Id && x.Status == ItemStatus.Pending);
    last.Status = ItemStatus.Done;
    last.CompletedAt = DateTimeOffset.Now;
    await dbw.SaveChangesAsync();
}

var after = (await projRepo.GetActiveWithProgressAsync()).First(x => x.Id == proj.Id);
Check("剩下的都做完之后进度能到 100%（放弃的不该拖住它）",
    after.DoneCount == after.ActiveCount, $"{after.DoneCount}/{after.ActiveCount}");
Check("全做完后不再有「下一件」", after.NextDueAt is null);

await projRepo.ArchiveAsync(proj.Id);
var visible = await projRepo.GetActiveWithProgressAsync();
Check("归档之后不再出现在这个列表里", !visible.Any(x => x.Id == proj.Id));
Check("归档不是删除：底下的任务都还在", (await projRepo.GetItemsAsync(proj.Id)).Count == 5);

var emptyProj = await projRepo.CreateAsync("还没拆的大事", null);
var emptyCard = (await projRepo.GetActiveWithProgressAsync()).First(x => x.Id == emptyProj.Id);
Check("空项目不会算出 NaN 进度（除零保护）", emptyCard.ActiveCount == 0 && emptyCard.DoneCount == 0);
Check("没定日期的项目说得清楚", emptyCard.TargetDate is null);

// ------------------------------------------------------------
// 往大任务里加子任务 —— 这一组对应一个真实的报障：
// 「自己建的大任务没法往里加任务，AI 建的也只能在里面删」。
// 加不进去的后果是"能建壳、装不进东西"，
// 而 AI 不可用时（离线、后端没起）这条唯一的路就断了。
// ------------------------------------------------------------
// ------------------------------------------------------------
// 改目标日期：现在是从日历上点一天过来的（界面负责把 DateTime 传来），
// 仓储要保证的是"那一天被记成当天的最后一刻"——
// 记成零点的话，当天一早它就会被算成"已过期"。
// ------------------------------------------------------------
var newTarget = DateOnly.FromDateTime(DateTime.Today.AddDays(20));
await projRepo.SetTargetDateAsync(emptyProj.Id, newTarget);

var retarget = (await projRepo.GetActiveWithProgressAsync()).First(x => x.Id == emptyProj.Id);
Check("从日历上选的一天记成当天最后一刻（不然当天一开始就显示过期）",
    retarget.TargetDate?.ToLocalTime().Date == newTarget.ToDateTime(TimeOnly.MinValue).Date
    && retarget.TargetDate?.ToLocalTime().Hour == 23,
    retarget.TargetDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));

await projRepo.SetTargetDateAsync(emptyProj.Id, null);
var cleared = (await projRepo.GetActiveWithProgressAsync()).First(x => x.Id == emptyProj.Id);
Check("「还没定」能把目标日期清掉", cleared.TargetDate is null);

var added = await repo.AddAsync("手写一遍 Dijkstra", projectId: emptyProj.Id);

Check("加进来的任务带着项目 id（没有它就不属于任何容器）",
    added.ProjectId == emptyProj.Id, added.ProjectId?.ToString() ?? "null");
Check("加完之后这个项目里能查到它",
    (await projRepo.GetItemsAsync(emptyProj.Id)).Any(x => x.Id == added.Id));

// 没给时间时挂到今天最后一刻：它今晚的回顾里必须出现，不能被无限期推迟。
Check("没指定日期时排到今天（看不见的待办等于没有）",
    added.DueAt?.ToLocalTime().Date == DateTime.Today, added.DueAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));

var ownCard = (await projRepo.GetActiveWithProgressAsync()).First(x => x.Id == emptyProj.Id);
Check("列表页的进度立刻跟上（否则以为刚才那条没加上）",
    ownCard.ActiveCount == 1 && ownCard.DoneCount == 0, $"{ownCard.DoneCount}/{ownCard.ActiveCount}");

// AI 建的项目同样要走这条口：它只是"谁先建的"不同，不是一个特例。
var aiProj = await projRepo.CreateAsync("开题报告", null);
await repo.AddAsync("列三篇参考", projectId: aiProj.Id);
await repo.AddAsync("写研究问题", projectId: aiProj.Id);
Check("AI 拆出来的项目也能接着手动补子任务",
    (await projRepo.GetItemsAsync(aiProj.Id)).Count == 2,
    $"{ (await projRepo.GetItemsAsync(aiProj.Id)).Count } 条");

// 不传 projectId 时还是普通的一条日程，不能被上一版改动带偏。
var loose = await repo.AddAsync("随便记一笔");
Check("不挂项目的还是独立的一条（老行为不能变）", loose.ProjectId is null);

Console.WriteLine();
Console.WriteLine();
Console.WriteLine("=== 16. 对话记录：关掉程序也要留着 ===");

var chatRepo = new ChatRepository(factory);

await chatRepo.AddAsync(ChatMessage.RoleUser, "两周内把开题报告弄出来");

var batch = Guid.NewGuid();
await chatRepo.AddAsync(
    ChatMessage.RoleAssistant,
    "拆好了，第一章今天先做。",
    batch,
    "[{\"op\":\"create\",\"ok\":true,\"detail\":\"加到 10-28\"}]");

var history = await chatRepo.GetRecentAsync(50);

Check("说过的话存下来了", history.Count == 2, $"Count={history.Count}");
Check("顺序是从早到晚（界面从上往下读）",
    history[0].Role == ChatMessage.RoleUser && history[1].Role == ChatMessage.RoleAssistant,
    $"{history[0].Role} → {history[1].Role}");
Check("批次号存下来了（重开之后「撤回」还得能点）",
    history[1].BatchId == batch, history[1].BatchId?.ToString());
Check("改动明细也存下来了",
    history[1].OutcomesJson?.Contains("create") == true, history[1].OutcomesJson);

// 关掉程序再打开 = 换一个仓储实例重新读一次。这是这次要交付的东西本身。
var reopened = new ChatRepository(factory).GetRecentAsync(50);
var again = await reopened;
Check("重新打开还能读到同一段对话", again.Count == 2 && again[1].Text == history[1].Text,
    $"Count={again.Count}");

await chatRepo.MarkUndoneAsync(batch);
var undoneMsg = (await chatRepo.GetRecentAsync(50)).First(x => x.BatchId == batch);
Check("撤过之后记住了（按钮不会再变回可点）", undoneMsg.IsUndone);

await chatRepo.ClearAsync();
Check("清空之后不再显示", (await chatRepo.GetRecentAsync(50)).Count == 0);

await using (var dbc = factory.CreateDbContext())
{
    var keptQuestion = await dbc.ChatMessages.CountAsync();
    Check("清空是软删：记录还在，误点了能捞回来", keptQuestion == 2, $"keptQuestion={keptQuestion}");
}

Console.WriteLine();
Console.WriteLine("=== 17. AI 回复的清洗：不能把它的自言自语显示给人看 ===");

// 真实出现过的脏回复（存进过用户的库），原样拿来当测试用例。
var dirty = "他只是在打招呼，我上一条把他当成要启动任务了。要承认这一点，短，不啰嗦，不空泛。"
    + "可以说：没别的意思，就是打招呼。\n\n保持两三句。actions 为空。";
var cleaned = ReplyCleaner.Clean(dirty);

Check("含系统字段名的那几句被剔掉（用户不知道 actions 是什么，出现即泄漏）",
    !cleaned.Contains("actions"), cleaned);
Check("正常的句子留下来了", cleaned.Contains("没别的意思"), cleaned);

// 这一条是第一版改出来的 bug：切句时丢了原标点。
var question = "今天是周二。你现在能做吗？";
var kept = ReplyCleaner.Clean(question);
Check("原标点保持不变（不能把？补成？。）", kept == question, $"得到「{kept}」");

Check("整句都是自言自语时返回空（由上层给一句能接住的话，而不是显示空气泡）",
    ReplyCleaner.Clean("actions 为空。suggestions 不给。") == string.Empty);

// 候选回复那个字段以前叫 questions，改名之后模型还可能吐旧名字
// （历史对话里有，它也可能记得）。这里拦的是"照旧格式自言自语"。
Check("改过名的字段照样拦得住（模型可能还记得 questions）",
    ReplyCleaner.Clean("actions 为空。questions 不给。") == string.Empty);
Check("正常回复原样返回，一个字都不动",
    ReplyCleaner.Clean("数据结构拆成 8 条，今天先花 30 分钟列清单。")
    == "数据结构拆成 8 条，今天先花 30 分钟列清单。");
Check("空输入返回空而不是报错", ReplyCleaner.Clean(null) == string.Empty);
Check("不误伤含「他想」这类代词的正常句子",
    ReplyCleaner.Clean("他昨天说要今天做完，还没动。").Contains("他昨天说"));

Console.WriteLine();
Console.WriteLine("=== 17b. 候选回复的收拾：模型给多少都不能把输入框顶没了 ===");

// 模型在这类字段上很不稳定：条数不准、长短不一、还会把一句话换两种说法输出两遍。
var sugMany = SuggestionCleaner.Clean(
    ["第一条现在就开始", "推到明天", "好", "先做十分钟", "周末再弄", "算了不做了"]);
Check("给多了就截断到上限（一排放不下就得舍，不能把输入框挤出去）",
    sugMany!.Count == SuggestionCleaner.MaxCount, $"得到 {sugMany.Count} 条");

var sugDup = SuggestionCleaner.Clean(["推到明天", "推到明天", "推到明天 "]);
Check("重复的只剩一条（同一个意思输出两遍就是两颗一样的按钮）", sugDup!.Count == 1);

var sugLong = SuggestionCleaner.Clean(["今天实在是不想动我想把所有的东西都推到明天然后再看看情况怎么样再说吧"]);
Check("超长的截断，不带出换行", sugLong![0].Length == SuggestionCleaner.MaxLength + 1
    && sugLong[0].EndsWith('…'), sugLong[0]);

var sugShort = SuggestionCleaner.Clean(["  推到明天  "]);
Check("前后空白去掉（空白 chip 看着像按钮坏了）", sugShort![0] == "推到明天", sugShort[0]);

var sugBreak = SuggestionCleaner.Clean(["好\n明天再做"]);
Check("换行接成一行（chip 里换行会把按钮撑成两行）",
    sugBreak![0] == "好 明天再做", sugBreak[0]);

Check("全是空的不报错，返回 null（界面当没有候选处理）",
    SuggestionCleaner.Clean(["", "   ", null!]) is null);
Check("模型没给这个字段时返回 null", SuggestionCleaner.Clean(null) is null);

Console.WriteLine();
Console.WriteLine("=== 18. 使用时长：记的是「人真的在用」，不是「钟走了多久」 ===");

var workRepo = new WorkSegmentRepository(factory);
var usage = new UsageRepository(factory, workRepo);
var uDay = DateOnly.FromDateTime(DateTime.Today);
var uBase = new DateTimeOffset(
    uDay.ToDateTime(TimeOnly.MinValue),
    TimeZoneInfo.Local.GetUtcOffset(uDay.ToDateTime(TimeOnly.MinValue)));
DateTimeOffset U(double hours) => uBase.AddHours(hours);

// —— 今天：两段正常的会话，验汇总和分桶 ——

// 10:50 打开视频，看到 11:30：中间跨过整点，应该被切成 10 点 10 分钟 + 11 点 30 分钟
var edge = await usage.StartAsync(DevicePlatform.Windows, "msedge", "Microsoft Edge", "B站 某个视频", true, U(10 + 50.0 / 60));
await usage.AddActiveSecondsAsync(edge.Id, 600, U(11), "B站 某个视频");
await usage.AddActiveSecondsAsync(edge.Id, 1800, U(11.5), "B站 某个视频");

// 09:10 到 10:20 写代码：同样是跨整点的一段
var vs = await usage.StartAsync(DevicePlatform.Windows, "devenv", "Visual Studio", "DayManager.sln", false, U(9 + 10.0 / 60));
await usage.AddActiveSecondsAsync(vs.Id, 3000, U(10));
await usage.AddActiveSecondsAsync(vs.Id, 1200, U(10 + 20.0 / 60));

var totals = await usage.GetAppTotalsAsync(uDay);
var edgeRow = totals.FirstOrDefault(x => x.AppId == "msedge");
Check("按应用汇总：Edge 40 分钟", edgeRow?.Seconds == 2400, $"Seconds={edgeRow?.Seconds}");
Check("按应用汇总：Visual Studio 70 分钟",
    totals.FirstOrDefault(x => x.AppId == "devenv")?.Seconds == 4200);
Check("用得多的排前面（打开时间页先看到最占时间的）",
    totals.Count >= 2 && totals[0].AppId == "devenv");
Check("显示名是可读的名字，不是 msedge", edgeRow?.DisplayName == "Microsoft Edge", edgeRow?.DisplayName);
Check("娱乐标记跟着记录走（名单以后会变，历史不能被追溯篡改）", edgeRow?.IsEntertainment == true);

var uSum = await usage.GetDaySummaryAsync(uDay);
Check("一天总时长 = 各段之和", uSum.TotalSeconds == 6600, $"Total={uSum.TotalSeconds}");
Check("娱乐时长单独算得出来（回顾界面默认折叠它）", uSum.EntertainmentSeconds == 2400,
    $"Entertainment={uSum.EntertainmentSeconds}");
Check("末次活跃时间取最后一段的结束（用来推入睡时间）",
    uSum.LastAt?.ToUnixTimeSeconds() == U(11.5).ToUnixTimeSeconds(), $"{uSum.LastAt:HH:mm}");
Check("会话条数也数得出来", uSum.SessionCount == 2, $"{uSum.SessionCount}");

var hourly = await usage.GetHourlyAsync(uDay);
Check("按小时分桶：9 点 50 分钟", hourly[9] == 3000, $"{hourly[9]}");
Check("跨整点的一段被切开：10 点 = VS 的 20 分钟 + Edge 的 10 分钟",
    hourly[10] == 1800, $"{hourly[10]}");
Check("11 点 30 分钟", hourly[11] == 1800, $"{hourly[11]}");
Check("分桶合计和总时长对得上（对不上就是柱状图和数字打架）",
    hourly.Sum() == uSum.TotalSeconds, $"{hourly.Sum()} vs {uSum.TotalSeconds}");

// —— 昨天：中间断了一小时的会话，验"空档不算时长" ——
var yBase = uBase.AddDays(-1);
DateTimeOffset Y(double hours) => yBase.AddHours(hours);

var gapSession = await usage.StartAsync(DevicePlatform.Windows, "chrome", "Google Chrome", "查资料", false, Y(14));
await usage.AddActiveSecondsAsync(gapSession.Id, 720, Y(14.2));   // 14:00 用了 12 分钟
await usage.AddActiveSecondsAsync(gapSession.Id, 300, Y(15.5));   // 15:30 又用了 5 分钟
await usage.ExtendAsync(gapSession.Id, Y(15.5));                  // 结束时间推到最后

var ySum = await usage.GetDaySummaryAsync(uDay.AddDays(-1));
Check("中间断了一个多小时，只记真正在用的 17 分钟", ySum.TotalSeconds == 1020, $"{ySum.TotalSeconds}");
Check("（对照）按墙上的钟算会是 90 分钟 —— 那正是不能用 EndAt - StartAt 当使用时长原因",
    (int)(Y(15.5) - Y(14)).TotalSeconds == 5400);

Check("启动时能数出上次没正常结束的会话（排查「昨天时长不对」要看这个）",
    await usage.CloseOrphansAsync(U(13)) > 0);

// —— 删掉某天：软删，墓碑留着 ——
await usage.DeleteDayAsync(uDay.AddDays(-1));
Check("删掉某天的记录后不再进统计", (await usage.GetDaySummaryAsync(uDay.AddDays(-1))).TotalSeconds == 0);
await using (var db = factory.CreateDbContext())
{
    var keptRows = await db.UsageSessions.IgnoreQueryFilters().CountAsync(x => x.AppId == "chrome");
    Check("删除是软删：记录还在（同步时别的设备才知道这些被删了）", keptRows == 1, $"kept={keptRows}");
}

// —— 任务计时进分母：没开电脑但在做事的时间也要算进时间账 ——
//
// 【为什么这一段必须有】
// 它测的就是这次要修的毛病本身：只统计屏幕前的时间，
// 他做纸上练习的两小时在统计里等于不存在，分母偏小，
// 于是"娱乐占比"被系统性高估，明明做了事却被说成"今天都在玩"。
// 加完再软删掉，免得影响后面那些按绝对值写的断言。
var beforeWork = await usage.GetDaySummaryAsync(uDay);
var segOffline = Guid.Empty;
var segOverlap = Guid.Empty;

await using (var db = factory.CreateDbContext())
{
    var paper = new Item { Title = "纸上做一套题", DueAt = uBase.AddDays(1) };
    db.Items.Add(paper);
    await db.SaveChangesAsync();

    // 13:00-15:00：这两个钟头他没碰电脑，设备那一路一条记录都没有。
    var offline = new WorkSegment { ItemId = paper.Id, StartAt = U(13), EndAt = U(15) };
    // 11:00-11:30：和 Edge 那段完全重叠——在电脑上边做事边计时的典型情形。
    var overlap = new WorkSegment { ItemId = paper.Id, StartAt = U(11), EndAt = U(11.5) };

    db.WorkSegments.AddRange(offline, overlap);
    await db.SaveChangesAsync();

    segOffline = offline.Id;
    segOverlap = overlap.Id;
}

var afterWork = await usage.GetDaySummaryAsync(uDay);
Check("任务计时单独统计得出来（界面上要能说明总数里有多少是它）",
    afterWork.WorkSeconds == 7200 + 1800, $"{afterWork.WorkSeconds}");
Check("没开电脑的那两小时把分母撑大了两小时",
    afterWork.AccountedSeconds == beforeWork.AccountedSeconds + 7200,
    $"{afterWork.AccountedSeconds} vs {beforeWork.AccountedSeconds}");
Check("和屏幕前重叠的那半小时不再重复计数（求并集的意义就在这）",
    afterWork.AccountedSeconds < beforeWork.AccountedSeconds + 7200 + 1800,
    $"{afterWork.AccountedSeconds}");
Check("娱乐时长不受影响：它只来自设备记录",
    afterWork.EntertainmentSeconds == beforeWork.EntertainmentSeconds);
Check("屏幕前的总时长也不受影响（两路各记各的）",
    afterWork.TotalSeconds == beforeWork.TotalSeconds);

await using (var db = factory.CreateDbContext())
{
    var rows = await db.WorkSegments.Where(x => x.Id == segOffline || x.Id == segOverlap).ToListAsync();
    foreach (var r in rows)
    {
        r.DeletedAt = DateTimeOffset.Now;
    }

    await db.SaveChangesAsync();
}

Check("软删之后这两段退出统计（墓碑留着，同步时别的设备才知道）",
    (await usage.GetDaySummaryAsync(uDay)).AccountedSeconds == beforeWork.AccountedSeconds);

// —— 走一遍真实路径：点启动会开一段，再点一下会闭上 ——
//
// 【为什么还要再验一遍】
// 上面是直接往表里插记录，验的只是统计那一侧；
// 这里验的是界面上那两个按钮到底有没有接上这张新表。
// 接不上的表现非常静默：计时照走、勾也照打、界面上一个字都不报错，
// 只是时间账的分母永远少那一块，占比一直偏高——而这种偏差没人会去查。
var timed = await repo.AddAsync("端到端：走一遍启动和暂停");

await repo.ToggleStartPauseAsync(timed.Id);
Check("点了启动，表里就多出一段在走",
    await workRepo.CountSegmentsAsync(timed.Id) == 1);

await using (var db = factory.CreateDbContext())
{
    var open = await db.WorkSegments.SingleAsync(x => x.ItemId == timed.Id);
    Check("这段还没有结束时刻（计时器正在走）", open.EndAt is null);
}

await repo.ToggleStartPauseAsync(timed.Id);   // 再点一下 = 暂停
await using (var db = factory.CreateDbContext())
{
    var closed = await db.WorkSegments.SingleAsync(x => x.ItemId == timed.Id);
    Check("暂停之后这段被收尾", closed.EndAt is not null);
    Check("结束时刻不早于开始时刻", closed.EndAt >= closed.StartAt);
}

// 勾完成也要收尾：否则"边做边勾"留下一条永远走着的段，
// 它的右端被当成"现在"，每查一次就多算一截。
await repo.ToggleStartPauseAsync(timed.Id);   // 继续
await repo.ToggleDoneAsync(timed.Id);         // 完成
await using (var db = factory.CreateDbContext())
{
    var left = await db.WorkSegments.CountAsync(x => x.ItemId == timed.Id && x.EndAt == null);
    Check("勾完成之后没有还在走的段", left == 0, $"left={left}");
}

await using (var db = factory.CreateDbContext())
{
    var it = await db.Items.SingleAsync(x => x.Id == timed.Id);
    it.DeletedAt = DateTimeOffset.Now;

    var segs = await db.WorkSegments.Where(x => x.ItemId == timed.Id).ToListAsync();
    foreach (var s in segs)
    {
        s.DeletedAt = DateTimeOffset.Now;
    }

    await db.SaveChangesAsync();
}

Console.WriteLine();
Console.WriteLine("=== 19. 一段区间的统计（日/周/月/年共用一套算法） ===");

var rBase = uBase.AddDays(-3);
DateTimeOffset R(double hours) => rBase.AddHours(hours);
var rDay = DateOnly.FromDateTime(rBase.DateTime);

// 00:30 这一段是关键用例：本地是三天前的 00:30，而 UTC 是"四天前的 16:30"。
// 分组时忘了转本地，它就会被算到前一天去——跨天统计全错位，且看起来毫无异常。
var rMidnight = await usage.StartAsync(DevicePlatform.Windows, "code", "VS Code", "写代码", false, R(0.5));
await usage.AddActiveSecondsAsync(rMidnight.Id, 1200, R(1));

var rEvening = await usage.StartAsync(DevicePlatform.Windows, "msedge", "Microsoft Edge", "看视频", true, R(21));
await usage.AddActiveSecondsAsync(rEvening.Id, 600, R(21.2));

var rRange = await usage.GetRangeAsync(rDay, rDay.AddDays(1));
Check("区间总时长 = 各段之和", rRange.TotalSeconds == 1800, $"{rRange.TotalSeconds}");
Check("娱乐时长单独算", rRange.EntertainmentSeconds == 600, $"{rRange.EntertainmentSeconds}");
Check("按天分组用的是本地日期（凌晨那段不能被算到前一天）",
    rRange.Days.Count == 1 && rRange.Days[0].Day == rDay,
    string.Join(",", rRange.Days.Select(x => x.Day)));
Check("按应用分组，用得多的排前面", rRange.Apps.Count == 2 && rRange.Apps[0].AppId == "code");
Check("第一名的应用时长对得上", rRange.Apps[0].Seconds == 1200, $"{rRange.Apps[0].Seconds}");
Check("区间里最晚的会话时间转成了本地（末次活跃当入睡时间用）",
    rRange.LastAt?.Hour == 21, $"{rRange.LastAt:HH:mm}");

Check("空区间返回空统计，不抛异常",
    (await usage.GetRangeAsync(rDay.AddDays(10), rDay.AddDays(11))).TotalSeconds == 0);
Check("区间写反了也不会崩（翻页算错时不该炸）",
    (await usage.GetRangeAsync(rDay, rDay)).TotalSeconds == 1800);

var rWeek = await usage.GetRangeAsync(rDay.AddDays(-3), rDay.AddDays(4));
Check("跨多天的区间把总量加起来", rWeek.TotalSeconds >= 1800, $"{rWeek.TotalSeconds}");
Check("日统计和区间统计口径一致（同一段数据，两个入口同一个数）",
    (await usage.GetDaySummaryAsync(rDay)).TotalSeconds == rRange.TotalSeconds,
    $"{(await usage.GetDaySummaryAsync(rDay)).TotalSeconds} vs {rRange.TotalSeconds}");

Console.WriteLine();
Console.WriteLine("=== 19b. 娱乐时长：手动标记追认历史，名单不改写过去 ===");

/*
 * 这两条断言是为了把一处设计决定固定住。
 *
 * 手动标记（app_rules）和内置名单是两种性质完全不同的"认知"：
 *   - 手动标记是**追认**。人去标记一个应用，多半发生在"刷了很久终于承认"的那一刻，
 *     标记之前那几个小时恰恰是最该被看见的——所以它对全部历史生效。
 *   - 名单会更新。下个月把某个新游戏补进名单，那是系统在改主意，
 *     不该回过头去改写上周的数字。所以没手动标过的，沿用记录当时的判断。
 * 改任一条都要先想清楚：只按快照算，是在惩罚诚实；全实时算，历史会被版本更新悄悄篡改。
 */

// 这段会话写进去的时候没被记成娱乐：比如它那会儿还没进名单。
// 时间取往前五天，免得干扰上面那些区间的断言。
var pBase = uBase.AddDays(-5);
DateTimeOffset P(double hours) => pBase.AddHours(hours);
var pDay = DateOnly.FromDateTime(pBase.DateTime);

var probe = await usage.StartAsync(DevicePlatform.Windows, "smokeprobe", "Probe App", null, false, P(9));
await usage.AddActiveSecondsAsync(probe.Id, 600, P(9.2));

Check("没手动标过：沿用记录当时的判断（还不算娱乐）",
    (await usage.GetRangeAsync(pDay, pDay.AddDays(1))).EntertainmentSeconds == 0);

await using (var pdb = factory.CreateDbContext())
{
    pdb.AppRules.Add(new AppRule
    {
        Id = Guid.NewGuid(),
        AppId = "smokeprobe",
        AppName = "Probe App",
        Kind = AppKind.Entertainment,
    });
    await pdb.SaveChangesAsync();
}

var pRange = await usage.GetRangeAsync(pDay, pDay.AddDays(1));
Check("手动标成娱乐：连标记之前那段也补算进来（标记是追认，不是从今开始）",
    pRange.EntertainmentSeconds == 600, $"{pRange.EntertainmentSeconds}");
Check("这个应用自己也被标成娱乐了",
    pRange.Apps.FirstOrDefault(x => x.AppId == "smokeprobe")?.IsEntertainment == true);

Console.WriteLine();
Console.WriteLine("=== 20. 干预引擎：什么时候该说话、说给谁听 ===");

var policyRepo = new PolicyRepository(factory);
var ruleRepo = new AppRuleRepository(factory);

var iToday = DateOnly.FromDateTime(DateTime.Now);
var iNow = DateTimeOffset.Now;

// 判定器的输入有十来个字段，每次 new 一遍会淹没断言本身。
// 这个局部函数只写"这一条关心"的那几个参数，其余走默认值。
InterventionContext Ctx(
    string appId,
    string appName,
    int minutes,
    AppKind kind = AppKind.Neutral,
    bool enabled = true,
    int threshold = 30,
    int cooldown = 30,
    DateTimeOffset? lastNotified = null,
    DateOnly? snoozed = null,
    int remaining = 0,
    string? first = null)
    // 【2026-12-05】Kind 在服务层已经过 Classify 变成"最终算什么"；
    // 测试里传 Neutral 表示"没手动标记"，所以这里替它算一遍，别直接传进去。
    => new(appId, appName, minutes,
        kind == AppKind.Neutral ? EntertainmentApps.Classify(appId, null) : kind,
        enabled, threshold, cooldown,
        lastNotified, snoozed, iToday, remaining, first, iNow);

// ---- 名单 ----

Check("内置名单认得 B 站",
    EntertainmentApps.IsEntertainment("bilibili.exe"));

Check("带路径、大小写混写也认得",
    EntertainmentApps.IsEntertainment(@"C:\Program Files\BiliBili\BiliBili.EXE"));

Check("浏览器绝不算娱乐",
    !EntertainmentApps.IsEntertainment("chrome.exe"),
    "否则一整天的网页浏览都会被当成刷视频");

Check("名单是空的输入也不炸",
    !EntertainmentApps.IsEntertainment(null) && !EntertainmentApps.IsEntertainment("  "));

Check("用户标成工作就压过名单（用 B 站看网课）",
    EntertainmentApps.Classify("bilibili", AppKind.Work) == AppKind.Work);

Check("没标记时由名单决定",
    EntertainmentApps.Classify("bilibili", null) == AppKind.Entertainment);

Check("名单外的应用保持未标记（不打扰）",
    EntertainmentApps.Classify("notepad", null) == AppKind.Neutral);

// ---- 判定 ----

Check("关掉开关就一句都不说",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, enabled: false)).Reason
        == InterventionSkipReason.Disabled);

Check("标成工作之后连名单都不看",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, kind: AppKind.Work)).Reason
        == InterventionSkipReason.NotEntertainment);

Check("没到阈值先不打扰",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 29)).Reason
        == InterventionSkipReason.BelowThreshold);

Check("刚好到阈值就该说话",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 30)).ShouldNotify);

var withTask = InterventionDecider.Decide(
    Ctx("bilibili", "B 站", 42, remaining: 3, first: "写开题报告"));

Check("文案里点名了那一件没做完的事", withTask.Notice?.Body.Contains("写开题报告") == true);
Check("文案给出小到不用下决心的动作", withTask.Notice?.Body.Contains("10 分钟") == true);
Check("标题写清了是哪一段用了多久", withTask.Notice?.Title.Contains("B 站") == true
    && withTask.Notice.Title.Contains("42 分钟") == true);

var noTask = InterventionDecider.Decide(Ctx("bilibili", "B 站", 42, remaining: 0));

Check("今天的事都做完了就给许可，而不是继续催",
    noTask.ShouldNotify && noTask.Notice!.Title.Contains("都做完了"),
    noTask.Notice?.Title);

Check("按过「今天别再提了」就一整天都不提",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, snoozed: iToday)).Reason
        == InterventionSkipReason.Snoozed);

Check("昨天按的赦免不影响今天",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, snoozed: iToday.AddDays(-1))).ShouldNotify);

Check("冷却时间内不重复提",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, lastNotified: iNow.AddMinutes(-5))).Reason
        == InterventionSkipReason.CoolingDown);

Check("冷却过了可以再提",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, lastNotified: iNow.AddMinutes(-40))).ShouldNotify);

Check("阈值配成 0 不会变成疯狂弹窗",
    InterventionDecider.Decide(Ctx("bilibili", "B 站", 60, threshold: 0)).Reason
        == InterventionSkipReason.BelowThreshold);

// ---- 点名之前先看看那件事现在能不能动手 ----
//
// 这几条来自 2026-10-31 傍晚的一次真实提醒：当时把「12点前躺下，手机放到够不着」
// 当成下午该先做十分钟的事点了名，而它排的其实是大半夜才开始。
// 所以挑选这一步要有自己的断言——干预不仅要"该弹的时候弹了"，还得"说的是人话"。

// Item 有二十来个字段，这里只写和"能不能现在动手"有关的几个。
Item It(string title, DateTimeOffset? startAt = null, bool allDay = false,
        ItemStatus status = ItemStatus.Pending, DateTimeOffset? startedAt = null)
    => new() { Title = title, StartAt = startAt, IsAllDay = allDay, Status = status, StartedAt = startedAt };

// 【这一条为什么要自己造一个"现在"，不用全局 iNow】
// iNow 是 DateTimeOffset.Now。这条断言拿「今天 23:59 开始」去比它，
// 于是每天 23:54–23:59 这 6 分钟里（5 分钟缓冲一盖），它必然判成"能点名"——
// 冒烟会毫无理由地红，而代码一行没改。11-22 23:55 真撞过一次：
// 别人刚跑过是 653 全过，我隔二十分钟再跑就 652 + 1 失败，查了半天才发现是时钟。
// 固定成"当天 18:00"之后，这条断言在任何时刻跑都是同一个结果。
// 注意别动全局 iNow：InterventionDecider 那几处 lastNotified 还依赖它。
var iAfternoon = new DateTimeOffset(iNow.Date.AddHours(18), iNow.Offset);

Check("排到半夜才开始的事，下午不会被点名",
    NudgeTargetPicker.Pick(
        new[] { It("12点前躺下，手机放到够不着的地方", startAt: iAfternoon.Date.AddHours(23).AddMinutes(59)) },
        iAfternoon) is null,
    "这条就是当时的真实数据：它在那天清單里排第一，直接被点名了");

Check("没排时间的纯待办随时可以点名",
    NudgeTargetPicker.Pick(new[] { It("写开题报告") }, iNow)?.Title == "写开题报告");

Check("全天事件不算'还没到点'",
    NudgeTargetPicker.Pick(new[] { It("交房租", allDay: true) }, iNow) is not null);

Check("排过了时间还没做的事可以点名（它早该做了）",
    NudgeTargetPicker.Pick(
        new[] { It("改论文", startAt: iNow.AddHours(-3)) },
        iNow) is not null);

Check("已经开了头的优先于还没动的",
    NudgeTargetPicker.Pick(
        new[]
        {
            It("排在前面的待办"),
            It("昨天没写完的那节", status: ItemStatus.InProgress)
        },
        iNow)?.Title == "昨天没写完的那节",
    "接着做比重新开始容易得多，这正是这个功能要蹭的那一点");

Check("几分钟后就要开始的事不算太早",
    NudgeTargetPicker.Pick(
        new[] { It("18:05 的会", startAt: iNow.AddMinutes(NudgeTargetPicker.GraceMinutes - 1)) },
        iNow) is not null,
    "留缓冲是为了让'先把东西摆开'这种提醒还能说出口");

Check("半小时后才开始的事现在不该点名",
    NudgeTargetPicker.Pick(
        new[] { It("18:30 的会", startAt: iNow.AddMinutes(30)) },
        iNow) is null);

Check("一件都挑不出来时明确返回 null，而不是硬抓第一条",
    NudgeTargetPicker.Pick(
        new[] { It("睡前那件", startAt: iNow.AddHours(6)) },
        iNow) is null,
    "退回不点名的文案，比说一句现在做不了的胡话好");

Check("清单是空的时候不炸",
    NudgeTargetPicker.Pick(Array.Empty<Item>(), iNow) is null);

// ---- 实际用时：AI 排得多不多，全靠这个数 ----

var tStart = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
var tResume = tStart.AddMinutes(25);

Check("没开始也没累计：0 分钟",
    Elapsed.TotalMinutes(null, null, tStart) == 0);

Check("正在走表：从启动那一秒算起",
    Elapsed.TotalMinutes(null, tStart, tResume) == 25);

Check("暂停之后只算结清过的部分，多问几次也不会重复累加",
    Elapsed.TotalMinutes(25, null, tResume.AddMinutes(90)) == 25,
    "暂停时 StartedAt 是空的，这时再把当前这一段加上去就是凭空多一段时间");

Check("暂停又继续：结清的加上当前这一段",
    Elapsed.TotalMinutes(25, tResume, tResume.AddMinutes(10)) == 35);

Check("时钟被往回调过：按积累值算，不出现负数",
    Elapsed.TotalMinutes(25, tStart, tStart.AddMinutes(-30)) == 25);

Check("不到一分钟的一段按 0 记，但不会把已经有的积累值吃掉",
    Elapsed.TotalMinutes(25, tStart, tStart.AddSeconds(40)) == 25);

Check("没点过启动就勾完成：留空，不替用户编一个 0",
    Elapsed.OrNullIfZero(0) is null,
    "写个 0 进去，AI 会读成这件事不用花时间，比没有数据更糟");

Check("有数据才回填实际用时", Elapsed.OrNullIfZero(125) == 125);

// ---- 落库 ----

await ruleRepo.SetKindAsync("bilibili", "哔哩哔哩", AppKind.Work);
Check("应用标记能落库", (await ruleRepo.GetAsync("bilibili"))?.Kind == AppKind.Work);

await ruleRepo.SetKindAsync("bilibili", "哔哩哔哩", AppKind.Entertainment);
Check("同一个应用再标一次是改，不是多插一行",
    (await ruleRepo.GetAllAsync()).Count(x => x.AppId == "bilibili") == 1);

await policyRepo.SetAsync(PolicyKeys.ThresholdMinutes, "45", PolicySource.User);
Check("参数能落库并读回来",
    await policyRepo.GetIntAsync(PolicyKeys.ThresholdMinutes, 30) == 45);

Check("没设过的参数用默认值",
    await policyRepo.GetIntAsync("intervention.not.set.yet", 30) == 30);

Check("参数被写成非数字时退回默认值，而不是让功能停摆",
    await WriteBadPolicyAndReadAsync(policyRepo) == 30);

await policyRepo.SnoozeAsync("bilibili", iToday);
Check("「今天别再提了」是存库的（重启之后仍然算数）",
    await policyRepo.GetSnoozeDateAsync("bilibili") == iToday);

async Task<int> WriteBadPolicyAndReadAsync(PolicyRepository p)
{
    await p.SetAsync("intervention.cooldown_minutes", "半小时", PolicySource.User);
    return await p.GetIntAsync("intervention.cooldown_minutes", 30);
}

Console.WriteLine();
Console.WriteLine("=== 21. 最小启动步骤：两分钟能做完的第一步 ===");

{
    var stepItem = await repo.AddAsync("写季度报告");

    var stepSet = await repo.SetMinimalStepAsync(stepItem.Id, "  打开文档写个标题  ");
    Check("第一步被存下来，并且去掉前后空白",
        stepSet?.MinimalStep == "打开文档写个标题", stepSet?.MinimalStep ?? "(null)");

    // 重新读一次库：确认是真的落库了，而不是只在内存里改了
    await using (var db = factory.CreateDbContext())
    {
        var stepReread = await db.Items.AsNoTracking().FirstAsync(x => x.Id == stepItem.Id);
        Check("重读数据库仍然一致",
            stepReread.MinimalStep == "打开文档写个标题", stepReread.MinimalStep ?? "(null)");
    }

    var stepBlank = await repo.SetMinimalStepAsync(stepItem.Id, "   ");
    Check("只给空白等于清掉", stepBlank?.MinimalStep is null, stepBlank?.MinimalStep ?? "(null)");

    var stepNull = await repo.SetMinimalStepAsync(stepItem.Id, null);
    Check("传 null 同样能清掉", stepNull?.MinimalStep is null);

    var stepCut = await repo.SetMinimalStepAsync(stepItem.Id, new string('字', 600));
    Check("超长截断到 500，不把数据库写爆",
        stepCut?.MinimalStep?.Length == 500, $"实际 {stepCut?.MinimalStep?.Length} 字");

    var stepMissing = await repo.SetMinimalStepAsync(Guid.NewGuid(), "不存在的记录");
    Check("记录不存在时返回 null 而不是抛异常", stepMissing is null);
}

Console.WriteLine();
Console.WriteLine("=== 22. AI 主动开口：什么时候该说话 ===");

{
    // 【为什么要给这一块写测试】
    // 触发条件是这个功能里唯一称得上"逻辑"的部分，而它在真机上极难验：
    // 早晨那条要等到早上八点，连续低完成率要连着三天不做事。
    // 做成纯函数之后，把时钟拨到任意时刻，几毫秒就能验完。

    var day = new DateOnly(2026, 10, 28);
    DateTimeOffset At(int hour, int minute = 0) =>
        new(day.Year, day.Month, day.Day, hour, minute, 0, TimeSpan.FromHours(8));

    // ---- 打招呼：从"几点到几点的窗口"改成"今天第一次看见他"（设计定稿 E1）----

    var morning = ProactiveDecider.Decide(new ProactiveContext { Now = At(8, 30), ActiveNow = true });
    Check("今天第一次看见他（8:30，人在）就打招呼",
        morning.Kind == ProactiveKind.Morning, morning.Kind.ToString());

    Check("人不在就不打招呼（开机自启时不该说给空房间听）",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(8, 30), ActiveNow = false })
            .Kind != ProactiveKind.Morning);

    Check("下午两点第一次看见他也打招呼（不再受 8–11 点窗口限制）",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(14, 0), ActiveNow = true })
            .Kind == ProactiveKind.Morning);

    Check("口吻按时段：8 点算早晨、14 点算下午、19 点算傍晚",
        ProactiveDecider.GreetingSlot(At(8, 0)) == "早晨"
        && ProactiveDecider.GreetingSlot(At(14, 0)) == "下午"
        && ProactiveDecider.GreetingSlot(At(19, 0)) == "傍晚");

    // ---- 晚间：默认 21:30，可配（设计定稿 E2）----

    Check("21:10 还没到默认的 21:30，不说晚间",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(21, 10) }).Kind != ProactiveKind.Evening);

    Check("21:35 到点后说晚间总结",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(21, 35), ActiveNow = true })
            .Kind == ProactiveKind.Evening);

    Check("21 点后只发晚间，不再单独打招呼（否则一次打开说两遍）",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(21, 35), ActiveNow = true })
            .Kind == ProactiveKind.Evening);

    Check("晚间时间可配：设成 22:00 时 21:30 不说",
        ProactiveDecider.Decide(new ProactiveContext
        {
            Now = At(21, 30),
            ActiveNow = true,
            EveningStart = new TimeOnly(22, 0)
        }).Kind != ProactiveKind.Evening);

    Check("晚间时间可配：设成 22:00 时 22:05 说",
        ProactiveDecider.Decide(new ProactiveContext
        {
            Now = At(22, 5),
            ActiveNow = true,
            EveningStart = new TimeOnly(22, 0)
        }).Kind == ProactiveKind.Evening);

    // 跨午夜的晚间时间（设置允许 00:30）不能用"当前时刻 ≥ 21:30"这种朴素比较：
    // 那样会在当晚 20:00 就判成到点。
    // 跨午夜的晚间时间必须锚在"日界那一刻"，而不是朴素地比时刻大小。
    Check("日界 5 点、晚间设 00:30 时，当晚 20:00 不算到点",
        !ProactiveDecider.IsEveningDue(At(20, 0), new TimeOnly(0, 30), 5));
    Check("日界 5 点、晚间设 00:30 时，次日 00:35 该说",
        ProactiveDecider.IsEveningDue(At(0, 35), new TimeOnly(0, 30), 5));

    // 2026-12-05：晚间时间上限 = 日界那一刻。日界 0 点时 00:30 已经是新的一天，
    // 设它没有意义，会被收进默认值（21:30）。
    Check("日界 0 点时，00:30 越界（会被算进新的一天），收进默认",
        ProactiveDecider.NormalizeEveningStart(new TimeOnly(0, 30), 0)
            == ProactiveDecider.DefaultEveningStart);
    Check("日界 4 点时，03:59 仍然有效（那是前一天的深夜）",
        ProactiveDecider.NormalizeEveningStart(new TimeOnly(3, 59), 4) == new TimeOnly(3, 59));
    Check("日界 4 点时，04:00 越界",
        ProactiveDecider.NormalizeEveningStart(new TimeOnly(4, 0), 4)
            == ProactiveDecider.DefaultEveningStart);
    Check("最晚一刻跟着日界走：日界 0 → 23:59，日界 4 → 03:59",
        ProactiveDecider.EveningLatestFor(0) == new TimeOnly(23, 59)
        && ProactiveDecider.EveningLatestFor(4) == new TimeOnly(3, 59));
    Check("日界 4 点的晚间时间在 01:00 才算到点（不是当晚 20:00）",
        !ProactiveDecider.IsEveningDue(At(20, 0), new TimeOnly(0, 30), 4)
        && ProactiveDecider.IsEveningDue(At(1, 0), new TimeOnly(0, 30), 4));

    Check("晚间时间越界时收进范围（不会让整条判断失效）",
        ProactiveDecider.NormalizeEveningStart(new TimeOnly(12, 0)) == ProactiveDecider.DefaultEveningStart);

    // ---- 日程前提醒 ----

    var itemId = Guid.NewGuid();
    var before = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(9, 0),
        Upcoming = new[]
        {
            new ProactiveUpcoming(itemId, "开会", "把文档打开", At(9, 8)),
            new ProactiveUpcoming(Guid.NewGuid(), "写报告", null, At(15, 0))
        }
    });
    Check("10 分钟内要开始的会被点名",
        before.Kind == ProactiveKind.Before && before.ItemId == itemId,
        $"{before.Kind} / {before.ItemId}");

    var tooFar = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(9, 0),
        Upcoming = new[] { new ProactiveUpcoming(itemId, "写报告", null, At(15, 0)) }
    });
    Check("还有六小时的不提前这么多说", tooFar.Kind != ProactiveKind.Before, tooFar.Kind.ToString());

    // 已经过了开始时间：再说"还有 8 分钟"就是错的。
    var alreadyStarted = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(9, 0),
        Upcoming = new[] { new ProactiveUpcoming(itemId, "开会", null, At(8, 50)) }
    });
    Check("已经开始的不提醒（不说过期的话）",
        alreadyStarted.Kind != ProactiveKind.Before, alreadyStarted.Kind.ToString());

    // ---- 连续低完成率 ----

    var low = new[]
    {
        new ProactiveDayRatio(day.AddDays(-3), 5, 1),
        new ProactiveDayRatio(day.AddDays(-2), 4, 0),
        new ProactiveDayRatio(day.AddDays(-1), 6, 1)
    };

    var lowRate = ProactiveDecider.Decide(new ProactiveContext { Now = At(14, 0), RecentDays = low });
    Check("连着三天完成率不到三成，要来谈一次",
        lowRate.Kind == ProactiveKind.LowRate, lowRate.Kind.ToString());

    var notLow = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(14, 0),
        RecentDays = new[]
        {
            new ProactiveDayRatio(day.AddDays(-3), 5, 1),
            new ProactiveDayRatio(day.AddDays(-2), 4, 4),   // 这一天全做完了
            new ProactiveDayRatio(day.AddDays(-1), 6, 1)
        }
    });
    Check("中间有一天做完了就不算'一直很差'",
        notLow.Kind != ProactiveKind.LowRate, notLow.Kind.ToString());

    // 周末休息两天不能被判成"你最近三天什么都没做成"。
    var weekend = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(14, 0),
        RecentDays = new[]
        {
            new ProactiveDayRatio(day.AddDays(-3), 0, 0),
            new ProactiveDayRatio(day.AddDays(-2), 0, 0),
            new ProactiveDayRatio(day.AddDays(-1), 5, 1)
        }
    });
    Check("空着的两天不算低完成率（休息不是失败）",
        weekend.Kind != ProactiveKind.LowRate, weekend.Kind.ToString());

    Check("只有两天记录时不下判断",
        !ProactiveDecider.IsConsistentlyLow(new[]
        {
            new ProactiveDayRatio(day.AddDays(-2), 5, 0),
            new ProactiveDayRatio(day.AddDays(-1), 5, 0)
        }));

    // ---- 一天只说一次 + 冷却 ----

    var fired = new HashSet<ProactiveKind> { ProactiveKind.Morning };
    Check("同一种一天只说一次",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(9, 0), FiredToday = fired })
            .Kind != ProactiveKind.Morning);

    var cooling = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(9, 30),
        LastFiredAt = At(9, 0)
    });
    Check("刚说过半小时内不再说（防止连着弹）",
        cooling.Reason == ProactiveSkipReason.CoolingDown, cooling.Reason.ToString());

    // 日程前提醒必须绕过冷却：两条日程挨着开始时，第二条正好落在
    // 第一条说完的冷却期里。被冷却挡掉不是"晚点说"，而是窗口一过就永远没了。
    var beforeInCooldown = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(9, 30),
        LastFiredAt = At(9, 0),
        Upcoming = new[] { new ProactiveUpcoming(itemId, "评审", null, At(9, 35)) }
    });
    Check("日程前提醒不受冷却影响（否则挨着的第二条永远不响）",
        beforeInCooldown.Kind == ProactiveKind.Before, beforeInCooldown.Kind.ToString());

    // 但早晨计划这种"什么时候说都行"的，冷却仍然要管住。
    var morningInCooldown = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(9, 30),
        LastFiredAt = At(9, 0)
    });
    Check("早晨计划仍然受冷却管",
        morningInCooldown.Reason == ProactiveSkipReason.CoolingDown,
        morningInCooldown.Reason.ToString());

    Check("关掉总开关就一句都不说",
        ProactiveDecider.Decide(new ProactiveContext { Now = At(9, 0), Enabled = false })
            .Reason == ProactiveSkipReason.Disabled);

    // ---- 优先级：时效强的先说 ----

    var both = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = At(8, 55),
        Upcoming = new[] { new ProactiveUpcoming(itemId, "开会", null, At(9, 0)) }
    });
    Check("早晨和日程前撞车时，先说更急的那件",
        both.Kind == ProactiveKind.Before, both.Kind.ToString());
}

// ---- AI 语气三档已删（2026-12-22 修稳单 §2）----
//
// 12-21 用户拍板：语气三档和 500 字人设重叠、可能打架 → 删掉；人设继续管「它怎么说话」。
// 这里锁两件事：① AiTone 只剩人设清洗（NormalizePersona / MaxPersonaLength），
// 三档的公开成员全没了；② 提示词 / 设置里不再有【语气】、不再读写 ai.tone。
{
    var srcRootTone = FindSrcRoot();
    string SrcTone(string rel) => srcRootTone is null ? "" : File.ReadAllText(Path.Combine(srcRootTone, rel));

    var toneGone = new[] { "Reserved", "Warm", "Direct", "Default", "Parse", "Description", "StyleLines", "FeedbackLines", "DisplayName" };
    var toneStillThere = toneGone.Where(n => typeof(AiTone).GetMember(n,
        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
        | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance).Length > 0).ToList();
    Check("AI 语气三档已从 AiTone 删掉（Reserved/Warm/Direct/Default/Parse/Description/StyleLines/FeedbackLines/DisplayName 全无）",
        toneStillThere.Count == 0, string.Join(",", toneStillThere));
    Check("AiTone 只保留人设清洗：MaxPersonaLength 与 NormalizePersona 仍在",
        typeof(AiTone).GetField("MaxPersonaLength", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) is not null
        && typeof(AiTone).GetMethod("NormalizePersona", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) is not null);

    var settingsVmTone = SrcTone(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs"));
    var settingsXamlTone = SrcTone(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    var promptBuilderTone = SrcTone(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friendPromptTone = SrcTone(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
    var proactiveTone = SrcTone(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"));
    Check("设置里没有语气三选 / ToneHint / IsTone*；SettingsViewModel 不再读写 ai.tone",
        !settingsXamlTone.Contains("IsToneReserved") && !settingsXamlTone.Contains("IsToneWarm")
        && !settingsXamlTone.Contains("IsToneDirect") && !settingsXamlTone.Contains("ToneHint")
        && !settingsVmTone.Contains("IsToneReserved") && !settingsVmTone.Contains("ToneHint")
        && !settingsVmTone.Contains("AiTone.Parse") && !settingsVmTone.Contains("AiTone.Warm"));
    Check("提示词里没有【语气】；AgentPromptBuilder / ProactiveService 不再碰 AiTone；FriendPrompt 仍保留「没写人设→默认风格」段",
        !friendPromptTone.Contains("【语气】") && !friendPromptTone.Contains("AiTone.Description")
        && !promptBuilderTone.Contains("AiTone") && !promptBuilderTone.Contains("PolicyKeys.AiTone")
        && !proactiveTone.Contains("AiTone") && !proactiveTone.Contains("PolicyKeys.AiTone")
        && friendPromptTone.Contains("他没写人设：按默认风格来"));
    Check("PolicyKeys 不再有 AiTone；源码没有把 ai.tone 当读写的键（库里的旧行保留不读）",
        !SrcTone(Path.Combine("DayManager.Data", "Modules", "Settings", "PolicyRepository.cs")).Contains("AiTone")
        && !settingsVmTone.Contains("ai.tone") && !promptBuilderTone.Contains("ai.tone"));
}

// ---- 人设的清洗与上限 ----
{
    Check("没写人设时得到空串", AiTone.NormalizePersona(null) == string.Empty);
    Check("写坏了的空白也算没写", AiTone.NormalizePersona("   \n\t ") == string.Empty);
    Check("换行被归一化", !AiTone.NormalizePersona("甲\r\n乙")!.Contains('\r'));
    Check("超过上限会被截断而不是报错",
        AiTone.NormalizePersona(new string('字', AiTone.MaxPersonaLength + 200))!.Length
            == AiTone.MaxPersonaLength);
}

// ---- 主动开口的场合名 ----
//
// 【为什么这几条值得测】
// 客户端把场合当**字符串**传给后端，后端用 Enum.TryParse 认回来。
// 这条路上没有任何编译期保护：枚举项删了、名字改了，两边都不报错，
// 表现只是"这一路永远退回本地模板"——看起来功能在，其实 AI 从没说过话。
// 这是上次踩过的坑（Release/Debug 那份不动的 dll），
// 所以在这里把「字符串 → 场合」的对应关系钉住。
{
    Check("focus 认得出来",
        Enum.TryParse<ProactiveKind>("focus", ignoreCase: true, out var fk) && fk == ProactiveKind.Focus);

    Check("nudge 认得出来",
        Enum.TryParse<ProactiveKind>("nudge", ignoreCase: true, out var nk) && nk == ProactiveKind.Nudge);

    Check("morning / before / evening / lowrate 都认得出来",
        Enum.TryParse<ProactiveKind>("morning", ignoreCase: true, out var mk) && mk == ProactiveKind.Morning
        && Enum.TryParse<ProactiveKind>("before", ignoreCase: true, out var bk) && bk == ProactiveKind.Before
        && Enum.TryParse<ProactiveKind>("evening", ignoreCase: true, out var ek) && ek == ProactiveKind.Evening
        && Enum.TryParse<ProactiveKind>("lowrate", ignoreCase: true, out var lk) && lk == ProactiveKind.LowRate);

    Check("认不出来的场合不会被当成默认场合",
        !Enum.TryParse<ProactiveKind>("瞎写的", ignoreCase: true, out var bad) || bad == ProactiveKind.None);
}

// ---- 时间账：设备使用与任务计时求并集 ----
//
// 【为什么这几条值得测】
// 娱乐占比的分母现在是"屏幕前 ∪ 计了时的"，两边是各自独立记下来的。
// 重叠的部分数两遍 → 分母虚高、占比虚低，AI 反而不开口；
// 漏掉某一路 → 分母退回"只算屏幕前"，那正是这次要修的老毛病
// （他做纸上练习的两小时在统计里等于不存在，于是被说成"今天都在玩"）。
// 边界情况（紧邻、倒挂、跨午夜、窗口外）又都堆在最容易写错的地方，所以钉住它们。
{
    // 用本机真实的时区偏移构造：SecondsByDay 是按本地的"天"切的，
    // 写死 +8 的话换个时区跑就全错。
    var offset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 1, 10, 0, 0));
    var at = new DateTimeOffset(2026, 11, 1, 10, 0, 0, offset);

    var overlapped = new[]
    {
        new TimeInterval(at, at.AddHours(1)),
        new TimeInterval(at.AddMinutes(30), at.AddHours(2))
    };

    Check("重叠的区间合并成一段", IntervalUnion.Merge(overlapped).Count == 1);
    Check("重叠的那半小时只算一次（2 小时，不是 2.5）",
        IntervalUnion.TotalSeconds(overlapped) == 2 * 3600);

    var adjacent = new[]
    {
        new TimeInterval(at, at.AddHours(1)),
        new TimeInterval(at.AddHours(1), at.AddHours(2))
    };
    Check("首尾相接合成一段", IntervalUnion.Merge(adjacent).Count == 1);

    var separate = new[]
    {
        new TimeInterval(at, at.AddHours(1)),
        new TimeInterval(at.AddHours(3), at.AddHours(4))
    };
    Check("中间有空档就还是两段", IntervalUnion.Merge(separate).Count == 2);
    Check("空档不算进总时长", IntervalUnion.TotalSeconds(separate) == 2 * 3600);

    Check("倒挂的区间被丢掉",
        IntervalUnion.TotalSeconds(new[] { new TimeInterval(at.AddHours(1), at) }) == 0);

    Check("不按时间顺序给也一样",
        IntervalUnion.TotalSeconds(new[]
        {
            new TimeInterval(at.AddHours(3), at.AddHours(4)),
            new TimeInterval(at, at.AddHours(1))
        }) == 2 * 3600);

    // 跨午夜：23:30 做到凌晨 0:30，两边各半小时。
    var late = new DateTimeOffset(2026, 11, 1, 23, 30, 0, offset);
    var byDay = IntervalUnion.SecondsByDay(new[] { new TimeInterval(late, late.AddHours(1)) });

    Check("跨午夜的那一段被拆进两天",
        byDay[new DateOnly(2026, 11, 1)] == 30 * 60
        && byDay[new DateOnly(2026, 11, 2)] == 30 * 60);

    Check("裁到窗口里：只留窗口内的那一小时",
        IntervalUnion.Clip(new TimeInterval(at, at.AddHours(5)), at.AddHours(1), at.AddHours(2))!
            .Value.Seconds == 3600);

    Check("完全在窗口外的裁完是空",
        IntervalUnion.Clip(new TimeInterval(at, at.AddHours(1)), at.AddHours(2), at.AddHours(3)) is null);
}

// ============================================================
// 22. 「一天」的边界：凌晨那几个小时归前一天
// ============================================================
Console.WriteLine("=== 22. 一天的边界（跨午夜连续使用时不能把一天切断） ===");

{
    var fiveAm = new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.FromHours(8));
    var fourAm = new DateTimeOffset(2026, 11, 2, 4, 59, 0, TimeSpan.FromHours(8));

    // 2026-12-05：默认日界从 5 点改成 0 点（= 日历日，不改变任何人的现状）。
    // 熬夜的人自己设 4 点左右。所以下面每条都要显式给日界，
    // 只测默认值的话测不出"可调"这件事。
    Check("默认日界是 0 点：等于日历日", DayBoundary.DefaultStartHour == 0);
    Check("默认 0 点时，凌晨 4:59 仍算当天（日历日口径）",
        DayBoundary.Resolve(fourAm) == new DateOnly(2026, 11, 2));

    Check("设成 5 点：起点那一刻算新的一天",
        DayBoundary.Resolve(fiveAm, 5) == new DateOnly(2026, 11, 2));

    Check("设成 5 点：起点前一分钟仍归前一天（这是它存在的全部理由）",
        DayBoundary.Resolve(fourAm, 5) == new DateOnly(2026, 11, 1));

    Check("设成 4 点：4:59 归前一天，5:00 归当天",
        DayBoundary.Resolve(fourAm, 4) == new DateOnly(2026, 11, 2)
        && DayBoundary.Resolve(fiveAm, 4) == new DateOnly(2026, 11, 2));

    Check("设成 4 点：3:59 归前一天",
        DayBoundary.Resolve(new DateTimeOffset(2026, 11, 2, 3, 59, 0, TimeSpan.FromHours(8)), 4)
            == new DateOnly(2026, 11, 1));

    Check("下午当然是当天",
        DayBoundary.Resolve(new DateTimeOffset(2026, 11, 2, 14, 0, 0, TimeSpan.FromHours(8)))
            == new DateOnly(2026, 11, 2));

    Check("起点小时传了非法值就退回默认（不把日期算飞）",
        DayBoundary.Resolve(fourAm, 99) == new DateOnly(2026, 11, 2));

    Check("设置只接受 0–6（超出的收进默认）",
        DayBoundary.ClampSetting(4) == 4
        && DayBoundary.ClampSetting(7) == DayBoundary.DefaultStartHour
        && DayBoundary.ClampSetting(-1) == DayBoundary.DefaultStartHour
        && DayBoundary.ClampSetting(DayBoundary.MaxSettingHour) == DayBoundary.MaxSettingHour);

    var (start, end) = DayBoundary.RangeOf(new DateOnly(2026, 11, 1), 4);

    Check("一天的区间是起点到次日起点，整 24 小时",
        (end - start).TotalHours == 24 && start.Hour == 4 && end.Hour == 4);

    // DayClock：一个进程里只有一个"今天"的答案。
    var clock = new DayManager.Core.Common.DayClock();
    Check("DayClock 默认 0 点", clock.StartHour == 0);
    clock.Set(4);
    Check("DayClock 记住设置，越界会被收进默认",
        clock.StartHour == 4 && clock.RangeOf(new DateOnly(2026, 11, 1)).Start.Hour == 4);
    clock.Set(9);
    Check("DayClock 不接受 0–6 之外的值", clock.StartHour == DayManager.Core.Common.DayBoundary.DefaultStartHour);
}

// ============================================================
// 23. 画像：只出事实，样本不够就闭嘴
// ============================================================
Console.WriteLine();
Console.WriteLine("=== 23. 画像（样本不足必须返回空，不能让 AI 拿三次行为说「你总是」） ===");

{
    var at = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(8));
    var day = new DateOnly(2026, 11, 1);

    // 造一批样本：启动延迟 10 分钟，实际是估的两倍。
    WorkSample Sample(int delayMinutes, int? estimate = 30, int? actual = 60, bool skipped = false, string? reason = null) =>
        new(at, at.AddMinutes(delayMinutes), estimate, actual, at.AddMinutes(actual ?? 0), skipped, reason);

    var few = Enumerable.Range(0, 3).Select(_ => Sample(10)).ToList();

    Check("只有三次样本时启动延迟不出结论",
        ProfileCalculator.Build(few, new List<DayRate>(), new List<ActiveSpan>()).StartDelay is null);

    var enough = Enumerable.Range(0, 6).Select(_ => Sample(10)).ToList();
    var profile = ProfileCalculator.Build(enough, new List<DayRate>(), new List<ActiveSpan>());

    Check("够五次就出结论", profile.StartDelay is not null);
    Check("延迟算对了（计划 9:00，实际 9:10 启动）", profile.StartDelay!.MedianMinutes == 10);
    Check("结论带着样本数，好让 AI 知道这话有多重", profile.StartDelay.SampleCount == 6);
    Check("估时偏差：估 30 实际 60 就是 2.0", Math.Abs(profile.Estimation!.ActualOverEstimate - 2.0) < 0.001);

    // 提前开始（负数）不该被算成延迟。
    var early = Enumerable.Range(0, 6).Select(_ => new WorkSample(at, at.AddMinutes(-5), 30, 60, null, false, null)).ToList();
    Check("提前开始不算拖延，也不进延迟统计",
        ProfileCalculator.Build(early, new List<DayRate>(), new List<ActiveSpan>()).StartDelay is null);

    // 没定时间的任务谈不上"延迟"。
    var noPlan = Enumerable.Range(0, 6)
        .Select(_ => new WorkSample(null, at, 30, 60, null, false, null)).ToList();
    Check("没定时间的任务不计入启动延迟",
        ProfileCalculator.Build(noPlan, new List<DayRate>(), new List<ActiveSpan>()).StartDelay is null);

    // 跳过原因要能聚出来。
    var withSkips = Enumerable.Range(0, 6).Select(_ => Sample(10)).ToList();
    withSkips.AddRange(Enumerable.Range(0, 4).Select(_ => Sample(0, null, null, skipped: true, reason: "太难")));
    var skipProfile = ProfileCalculator.Build(withSkips, new List<DayRate>(), new List<ActiveSpan>());

    Check("没做成的原因被聚出来了",
        skipProfile.SkipReasons.Count == 1 && skipProfile.SkipReasons[0].Reason == "太难");
    Check("跳过次数对得上", skipProfile.SkipReasons[0].Count == 4);

    Check("什么都没有的时候是空画像",
        ProfileCalculator.Build(new List<WorkSample>(), new List<DayRate>(), new List<ActiveSpan>())
            .StartDelay is null);
}

// ============================================================
// 24. 活跃小时：跨小时的段必须劈开算
// ============================================================
Console.WriteLine();
Console.WriteLine("=== 24. 哪个小时他在动（跨小时的那一段要劈开，不能整段记在起点上） ===");

{
    var start = new DateTimeOffset(2026, 11, 1, 13, 30, 0, TimeSpan.FromHours(8));

    var spans = new List<ActiveSpan>
    {
        new(start, start.AddMinutes(100))   // 13:30 → 15:10
    };

    var profile = ProfileCalculator.Build(
        new List<WorkSample>(), new List<DayRate>(), spans);

    Check("累计不到两小时就不谈时段规律",
        profile.ActiveHours.Count == 0);

    var longer = new List<ActiveSpan>
    {
        new(start, start.AddMinutes(200))   // 13:30 → 16:50
    };

    var hours = ProfileCalculator
        .Build(new List<WorkSample>(), new List<DayRate>(), longer)
        .ActiveHours;

    Check("够两小时了就给时段", hours.Count > 0);
    Check("13 点那半小时算在 13 点上", hours.First(x => x.Hour == 13).Minutes == 30);
    Check("14 点整小时算满 60", hours.First(x => x.Hour == 14).Minutes == 60);
    Check("16 点只算了 50 分钟（到 16:50 为止）", hours.First(x => x.Hour == 16).Minutes == 50);
}

// ============================================================
// 25. 趋势：方向不能搞反
// ============================================================
Console.WriteLine();
Console.WriteLine("=== 25. 趋势（进步的方向各指标不一样，不能一律按「变大就是好」） ===");

{
    var lastWeek = new PeriodStat(new DateOnly(2026, 10, 20), 5, 40, 0.5, 300, 10, 5);
    var thisWeek = new PeriodStat(new DateOnly(2026, 10, 27), 5, 15, 0.6, 400, 10, 6);

    var items = TrendCalculator.Compare(lastWeek, thisWeek);
    var delay = items.First(x => x.Label == "启动要多久");
    var rate = items.First(x => x.Label == "完成率");
    var active = items.First(x => x.Label == "做事时长");

    Check("启动变短是进步", delay.Improved);
    Check("完成率变高是进步", rate.Improved);
    Check("做事时长变长是进步", active.Improved);

    Check("给 AI 的画像段在没数据时整段不出现",
        ProfileLines.ToPrompt(UserProfile.Empty) == string.Empty);

    var someProfile = ProfileCalculator.Build(
        Enumerable.Range(0, 6)
            .Select(_ => new WorkSample(
                new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 11, 1, 9, 20, 0, TimeSpan.FromHours(8)),
                30, 60, null, false, null))
            .ToList(),
        new List<DayRate>(),
        new List<ActiveSpan>());

    var prompt = ProfileLines.ToPrompt(someProfile);

    Check("有画像时提示词里带着不许念给他听的硬规矩",
        prompt.Contains("不要念给他听"));
    Check("给 AI 的每一条都带样本数",
        prompt.Contains("看了 6 次"));

    // 天数不够时，趋势只说"还在攒"，不给数字。
    var thinLast = new PeriodStat(new DateOnly(2026, 10, 20), 1, 40, 0.5, 300, 2, 1);
    var thinThis = new PeriodStat(new DateOnly(2026, 10, 27), 1, 15, 0.9, 400, 2, 2);
    var thinItems = TrendCalculator.Compare(thinLast, thinThis);

    Check("天数不够时不给结论", thinItems.All(x => !x.EnoughData));
    Check("天数不够时写的是「还在攒」而不是一个假数字",
        ProfileLines.DescribeForUser(thinItems.First()).Contains("还在攒"));
}

// ============================================================
// 26. 界面资源：XAML 里引用的键名必须真的存在
// ============================================================
//
// 【为什么要让冒烟来查这一条】
// 2026-11-02 的真事：时间页新加的卡片写成 Style="{StaticResource Card}"，
// 而实际定义的是 CardStyle。**编译 0 错 0 警**——XAML 的静态资源是运行时才解析的。
// 运行时它炸在页面构造函数里（InitializeComponent），
// 而页面是 Shell 切 Tab 时才被创建的：于是页面没建成、Shell 的当前项也没换过去，
// 用户看到的是"切到时间页之后整个界面卡死，切不回来了"。
// 日志里躺着 XamlParseException，但界面上什么都没说。
// 这类错误只能靠"把所有 XAML 扫一遍、比对键名"提前抓住——人眼扫不出来。
Console.WriteLine();
Console.WriteLine("=== 26. 界面资源（键名写错编译不报错，运行时整页炸） ===");

{
    var srcRoot = FindSrcRoot();

    Check("找得到源码根目录", srcRoot is not null, srcRoot);

    if (srcRoot is not null)
    {
        var files = Directory
            .GetFiles(srcRoot, "*.xaml", SearchOption.AllDirectories)
            // bin/obj 里有编译复制过去的副本，扫它们会把同一个键算两遍、还会读到过期的旧文件。
            .Where(p => !p.Contains("\\bin\\") && !p.Contains("\\obj\\")
                        && !p.Contains("/bin/") && !p.Contains("/obj/"))
            .ToList();

        var defined = new HashSet<string>(StringComparer.Ordinal);
        var used = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, "x:Key=\"([^\"]+)\""))
            {
                defined.Add(m.Groups[1].Value);
            }
        }

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"\{(?:Static|Dynamic)Resource\s+([A-Za-z0-9_]+)"))
            {
                var key = m.Groups[1].Value;
                if (!used.TryGetValue(key, out var where))
                {
                    used[key] = where = new List<string>();
                }

                where.Add(Path.GetFileName(file));
            }
        }

        Check("XAML 都扫到了", files.Count >= 10, $"{files.Count} 个文件、{defined.Count} 个键");

        var missing = used.Where(x => !defined.Contains(x.Key)).ToList();

        Check(
            "没有引用不存在的资源键",
            missing.Count == 0,
            missing.Count == 0
                ? null
                : string.Join("；", missing.Select(
                    x => $"{x.Key} 被 {string.Join(",", x.Value.Distinct())} 引用")));
    }
}

// ============================================================
// 27. 画像给他自己看的那一版
// ============================================================
//
// 【为什么这一节必须存在】
// 画像原来只喂给 AI，用户自己看不到——那等于这个功能只对 AI 有效。
// 补上"给自己看"的版本之后，最容易出的两种错是：
// ① 把没攒够的东西说得像结论（"你启动要 0 分钟"）；
// ② 把失败清单摆到他面前（"你没做成 5 次"）。
// 两条都会让人关掉这个功能，所以要在离线就能断言住。
Console.WriteLine();
Console.WriteLine("=== 27. 画像给自己看的那一版（不能只有 AI 能看到） ===");

{
    var empty = ProfileLines.DescribeForSelf(UserProfile.Empty);

    Check("全新用户看到的是「还差什么」，不是空白",
        empty.Count == 2 && empty.All(x => x.IsPending),
        string.Join(" / ", empty.Select(x => x.Text)));

    var active = new List<ActiveSpan>
    {
        new(new DateTimeOffset(2026, 11, 1, 14, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 11, 1, 16, 10, 0, TimeSpan.FromHours(8)))
    };

    var partial = ProfileCalculator.Build(
        new List<WorkSample>(),
        new List<DayRate> { new(new DateOnly(2026, 11, 1), 3, 2) },
        active);

    var facts = ProfileLines.DescribeForSelf(partial);

    Check("活跃够两小时就说得出「几点在状态」",
        facts.Any(x => x.Label == "什么时候在状态" && !x.IsPending));

    Check("有记录的天给的是「安排了多少、做了多少」",
        facts.Any(x => x.Text.Contains("安排了 3 件、做了 2 件")));

    Check("范围写的是「最近两周」，不是一个天天变的数字",
        facts.Any(x => x.Label == "最近两周"));

    Check("启动样本不足时说的是「再记 5 次」，不是编一个数字",
        facts.Any(x => x.Label == "从计划到动手" && x.IsPending && x.Remaining == 5),
        string.Join(" / ", facts.Where(x => x.IsPending).Select(x => x.Text)));

    Check("没做成的原因不进他这一版（那是给 AI 调建议用的，不是给他看的清单）",
        facts.All(x => !x.Label.Contains("没做成")));

    // 够五条样本之后，同一处要变成结论。
    var samples = Enumerable.Range(0, 5)
        .Select(_ => new WorkSample(
            new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 11, 1, 9, 30, 0, TimeSpan.FromHours(8)),
            null, null, null, false, null))
        .ToList();

    var rich = ProfileCalculator.Build(
        samples, new List<DayRate>(), new List<ActiveSpan>());

    var delay = ProfileLines.DescribeForSelf(rich).First(x => x.Label == "从计划到动手");

    Check("样本够了之后，同一处变成中位数结论（不再是「再记几次」）",
        !delay.IsPending && delay.Text.Contains("30 分钟"), delay.Text);

    Check("一周什么都没有时不编数字",
        ProfileLines.DescribeRecentWeek(
            new PeriodStat(new DateOnly(2026, 10, 27), 0, null, 0, 0, 0, 0)).Contains("还没有可算"));

    Check("一周只做事没排安排也说得出来",
        ProfileLines.DescribeRecentWeek(
            new PeriodStat(new DateOnly(2026, 10, 27), 0, null, 0, 90, 0, 0)).Contains("没排安排"));

    Check("有安排时同时给安排数和完成数",
        ProfileLines.DescribeRecentWeek(
            new PeriodStat(new DateOnly(2026, 10, 27), 5, null, 0.5, 120, 10, 5))
            .Contains("安排了 10 件、做了 5 件"));
}

// ============================================================
// 28. AI 没回上来时的自动重发：绝不能冒出第二条消息
// ============================================================
//
// 【为什么要让冒烟来查这一条】
// 重试加在"发出一句话、等 AI 回复"这条路径上，最容易写错的方式是
// 把整个 RunAsync 拿去重跑：那样用户气泡会再加一次、chat_messages 再写一行，
// 下次拼历史时 AI 会看见"同一句他说了两遍"——正是要避免的上下文污染。
// 而这两种写法都能编译通过、界面上也不报错，只有翻库才看得出来。
// 所以把"重试循环体内不新增气泡、不写库""拿到结果就停""有上限"
// 当作不变量，直接扫源码断言住。
Console.WriteLine();
Console.WriteLine("=== 28. 自动重发（重试不能产生第二条消息 / 第二行库记录） ===");

{
    var srcRoot = FindSrcRoot();
    var vmCode = srcRoot is null ? "" : ReadSource(srcRoot, Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.cs"));

    Check("找得到 ChatViewModel.cs", !string.IsNullOrEmpty(vmCode));

    if (!string.IsNullOrEmpty(vmCode))
    {
        var code = vmCode;

        // 只截"重试循环"这一段：从 for 起到"最终失败"判断之前。
        var loopStart = code.IndexOf("for (var attempt = 0", StringComparison.Ordinal);
        var loopEnd = code.IndexOf("if (okTurn is null)", StringComparison.Ordinal);
        Check("重试循环还在（没被整段删掉）", loopStart >= 0 && loopEnd > loopStart);

        if (loopStart >= 0 && loopEnd > loopStart)
        {
            var loop = code.Substring(loopStart, loopEnd - loopStart);

            Check("重发的是 _api.AgentAsync 这一句", loop.Contains("_api.AgentAsync"));

            Check("重试循环里不新增任何气泡",
                !loop.Contains("Messages.Add") && !loop.Contains("ChatBubble.User"));

            Check("重试循环里不写库",
                !loop.Contains("SaveAsync") && !loop.Contains("_chat.AddAsync"));

            Check("拿到成功结果就停，绝不发第二次",
                Regex.IsMatch(loop, @"if\s*\(\s*one\.Ok\s*\)[\s\S]{0,200}?break"));

            Check("每轮之间真的等了一下", loop.Contains("Task.Delay(RetryDelay)"));
        }

        Check("最多重发两次（不是无限重发）",
            code.Contains("MaxRetries = 2") && code.Contains("attempt <= MaxRetries"));

        Check("间隔是 1 秒",
            Regex.IsMatch(code, @"RetryDelay\s*=\s*TimeSpan\.FromSeconds\(1\)"));

        Check("两次都没回上来，原话放回输入框",
            Regex.IsMatch(code, @"InputText\s*=\s*userText"));

        // 用户明确要求：气泡里就显示错误，不要塞"重发了几遍、原话已放回"这类说明。
        // 只认那句真的 Messages.Add，不认注释，免得以后注释里出现同样几个字就误报。
        var errLine = code.Split('\n').FirstOrDefault(
            l => l.Contains("Messages.Add") && l.Contains("AI 没回上来："));
        Check("失败气泡只有错误一句，不塞重发说明",
            errLine is not null
            && !errLine.Contains("重发") && !errLine.Contains("重试")
            && !errLine.Contains("原话") && !errLine.Contains("复制"),
            errLine?.Trim());
    }
}

Console.WriteLine();
Console.WriteLine("=== 29. 时间观念：历史带时间标注 + 时间坐标（治跨夜说晚安 / 吃饭事件 / 催睡觉） ===");

{
    // 固定一个"现在"：2026-11-21 周六上午 10:30。测试不能依赖跑的那一刻。
    var anchor = new DateTime(2026, 11, 21, 10, 30, 0, DateTimeKind.Local);
    DateTimeOffset At(int day, int hour, int minute = 0) =>
        new(new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Local));

    // ① 时段是代码判的，不留给它自己猜。上午绝不能被算成深夜。
    Check("上午 10:30 判成「上午」", ChatTime.Band(anchor) == "上午");
    Check("深夜 01:00 判成「深夜」", ChatTime.Band(At(21, 1).LocalDateTime) == "深夜");
    Check("23:30 判成「深夜」", ChatTime.Band(At(21, 23, 30).LocalDateTime) == "深夜");
    Check("下午 15:00 判成「下午」", ChatTime.Band(At(21, 15).LocalDateTime) == "下午");

    // ② 日期标签：跨夜要变成看得见的字。
    Check("同一天标「今天」", ChatTime.DayLabel(At(21, 9).LocalDateTime, anchor).StartsWith("今天"));
    Check("前一天标「昨天」", ChatTime.DayLabel(At(20, 23).LocalDateTime, anchor).StartsWith("昨天"));
    Check("更早的写出月日", ChatTime.DayLabel(At(17, 22).LocalDateTime, anchor).StartsWith("11-17"));

    // ③ 单条标注：内容原样保留，前面加时间；没有时间不加标注（不能凭空捏）。
    var marked = ChatTime.Mark("我去吃饭了", At(20, 23, 48), anchor);
    Check("历史标注带「昨天」", marked.Contains("昨天"));
    Check("历史标注带时段「深夜」", marked.Contains("深夜"));
    Check("历史标注保留原话", marked.EndsWith("我去吃饭了"));
    Check("没有时间就不加标注", ChatTime.Mark("原话", null, anchor) == "原话");

    // ④ 间隔是硬数字，跨夜要说出来。
    Check("隔了一夜要说出来", ChatTime.GapWithNight(At(20, 23, 48).LocalDateTime, anchor).Contains("隔了一夜"));
    Check("同日下午不算隔夜", !ChatTime.GapWithNight(At(21, 9).LocalDateTime, anchor).Contains("隔了一夜"));
    Check("分钟差算得出来", ChatTime.Gap(anchor.AddMinutes(-37), anchor).Contains("37"));

    // ⑤ 坐标段：三条规矩都在（时段 / 旧状态过期 / 别自己推时间）。
    var coord = ChatTime.Coordinate(anchor, At(20, 23, 48));
    Check("坐标段写明现在是上午", coord.Contains("上午"));
    Check("坐标段写明距上次说话隔了多久", coord.Contains("隔了一夜"));
    Check("坐标段写明旧状态会过期", coord.Contains("默认已经结束"));
    Check("坐标段写明别自己推时间", coord.Contains("别自己再推一遍时间"));
    Check("坐标段写明说话要合时段", coord.Contains("上午别道晚安"));
    Check("没有上一句时不硬编时间", !ChatTime.Coordinate(anchor, null).Contains("上一句话"));

    // ⑥ 源码扫描：两条链路都得真的用上同一份 ChatTime，不能只改了一边。
    var srcRoot = FindSrcRoot();
    string Read(string rel) => srcRoot is null ? "" : ReadSource(srcRoot, rel);

    var agentCode = Read(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    var proactiveCode = Read(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));
    var vmCode = Read(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.cs"));
    var apiClientCode = Read(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs"));
    var proxyCode = Read(Path.Combine("DayManager.Api", "Modules", "Chat", "AiProxy.cs"));

    Check("聊天链路逐条打了时间标注", agentCode.Contains("ChatTime.Mark"));
    Check("聊天链路插了时间坐标", agentCode.Contains("ChatTime.Coordinate"));
    Check("主动开口链路逐条打了时间标注", proactiveCode.Contains("ChatTime.Mark"));
    Check("主动开口链路插了时间坐标", proactiveCode.Contains("ChatTime.Coordinate"));
    Check("主动开口不再只取 m.Text 丢掉时间", !Regex.IsMatch(proactiveCode, @"Content\s*=\s*m\.Text\s*[,}]"));
    Check("客户端把气泡的 CreatedAt 带进历史", vmCode.Contains("ChatMessageDto.User(x.Text, x.CreatedAt)"));
    Check("请求 payload 带上 createdAt", apiClientCode.Contains("createdAt = x.CreatedAt"));
    Check("发给上游仍只投影 role/content（时间字段不外泄）",
        Regex.IsMatch(proxyCode, @"new\s*\{\s*role\s*=\s*m\.Role\s*,\s*content\s*=\s*m\.Content\s*\}"));
}

Console.WriteLine();
Console.WriteLine("=== 30. 视野：过去 7 天回顾 + AI 按需 query（治「看不到昨天的任务」） ===");

{
    // ① 纯函数：查询范围的解析与裁剪。放 Core 就是为了让这里能直接断言边界，
    //    不用真调一次大模型才发现它写了个「查去年一整年」。
    var single = DayQuery.Parse("2026-11-03", null);
    Check("只给起始日 = 只查这一天", single.Valid && single.Days == 1
        && single.From == new DateOnly(2026, 11, 3) && single.To == single.From);

    var range = DayQuery.Parse("2026-11-03", "2026-11-05");
    Check("给了结束日就按范围算", range.Valid && range.Days == 3
        && !range.Clipped && range.Enumerate().Last() == new DateOnly(2026, 11, 5));

    var reversed = DayQuery.Parse("2026-11-05", "2026-11-03");
    Check("日期写反了自动换过来，不当成查不到", reversed.Valid
        && reversed.From == new DateOnly(2026, 11, 3) && reversed.To == new DateOnly(2026, 11, 5));

    Check("起始日是乱写的要挡住", !DayQuery.Parse("上个月", null).Valid);
    Check("没给起始日要挡住", !DayQuery.Parse(null, null).Valid && !DayQuery.Parse("", "2026-11-03").Valid);

    var clipped = DayQuery.Parse("2026-01-01", "2026-12-31");
    Check("一次查一年会被裁到上限", clipped.Valid && clipped.Clipped && clipped.Days == DayQuery.MaxSpanDays);
    Check("裁完仍是连续的一段", clipped.To == clipped.From.AddDays(DayQuery.MaxSpanDays - 1));

    // ② 回顾取数：核心是「逾期旧账不能在 7 天里重复 7 遍」。
    //    选一个远离其它测试数据的日子，避免和历史用例造的记录互相干扰。
    var reviewDay = DateOnly.FromDateTime(DateTime.Today.AddDays(-40));
    DateTimeOffset AtLocal(int dayOffset, int hour)
    {
        var local = DateTime.Today.AddDays(dayOffset).AddHours(hour);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    Guid overdueId, scheduledId, completedId, abandonedId, bothId;
    await using (var db = factory.CreateDbContext())
    {
        Item Mk(string title, ItemStatus st, DateTimeOffset? start, DateTimeOffset? due, DateTimeOffset? done) => new()
        {
            Title = title,
            Status = st,
            StartAt = start,
            DueAt = due,
            CompletedAt = done,
            TimeZoneId = TimeZoneInfo.Local.Id
        };

        // 这条很早到期、至今没做的欠账，按界面口径翻到过去任意一天都会冒出来。
        // 截止日要远在 7 天扫描窗口之前，否则最远那天因 DueAt < dayEnd 不成立会少一次。
        var overdue = Mk("回顾测试-逾期未完成的旧账", ItemStatus.Pending, null, AtLocal(-60, 23), null);
        // 那天有具体钟点的日程：回顾里该在。
        var scheduled = Mk("回顾测试-那天十点的会", ItemStatus.Pending, AtLocal(-40, 10), null, null);
        // 更早创建的待办，但在那天做完：回顾里也该在（做完发生在那天）。
        var completed = Mk("回顾测试-那天做完的事", ItemStatus.Done, null, AtLocal(-60, 23), AtLocal(-40, 15));
        // 放弃的不该出现（用户已经决定不做）。
        var abandoned = Mk("回顾测试-那天放弃的事", ItemStatus.Abandoned, AtLocal(-40, 11), null, null);
        // 同时满足「那天排的」和「那天做完的」：只能出现一次。
        var both = Mk("回顾测试-当天排当天做完", ItemStatus.Done, AtLocal(-40, 9), null, AtLocal(-40, 12));

        db.Items.AddRange(overdue, scheduled, completed, abandoned, both);
        await db.SaveChangesAsync();

        overdueId = overdue.Id;
        scheduledId = scheduled.Id;
        completedId = completed.Id;
        abandonedId = abandoned.Id;
        bothId = both.Id;
    }

    var reviewList = await repo.GetDayReviewAsync(reviewDay);
    Check("回顾里有那天有钟点的日程", reviewList.Any(x => x.Id == scheduledId));
    Check("回顾里有那天做完的事", reviewList.Any(x => x.Id == completedId));
    Check("回顾里没有一直欠着的逾期旧账", reviewList.All(x => x.Id != overdueId));
    Check("回顾里没有放弃的事", reviewList.All(x => x.Id != abandonedId));
    Check("同一条同时满足两类时不重复", reviewList.Count(x => x.Id == bothId) == 1,
        $"出现了 {reviewList.Count(x => x.Id == bothId)} 次");

    // 对照：界面翻页口径确实会把那条旧账并进过去每一天——这正是不能照抄它的理由。
    var interfaceList = await repo.GetDayListAsync(reviewDay);
    Check("对照：界面翻到那天会带上逾期旧账", interfaceList.Any(x => x.Id == overdueId));

    var reviewHits = 0;
    var interfaceHits = 0;
    for (var i = 0; i < 7; i++)
    {
        var scanDay = reviewDay.AddDays(-i);
        if ((await repo.GetDayReviewAsync(scanDay)).Any(x => x.Id == overdueId)) reviewHits++;
        if ((await repo.GetDayListAsync(scanDay)).Any(x => x.Id == overdueId)) interfaceHits++;
    }
    Check("连着 7 天回顾，旧账一次都不重复", reviewHits == 0, $"回顾里出现 {reviewHits} 次");
    Check("对照：同样 7 天界面口径会把它带 7 次", interfaceHits == 7,
        $"界面口径出现 {interfaceHits} 次");

    // ③ 源码扫描：确认真的接上了，而不只是文件里躺着一个新类。
    var srcRoot30 = FindSrcRoot();
    string Read30(string rel) => srcRoot30 is null ? "" : ReadSource(srcRoot30, rel);

    var agent30 = Read30(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read30(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var tools30 = Read30(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var models30 = Read30(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var repo30 = Read30(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.cs"));
    var proactive30 = Read30(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));
    var proxy30 = Read30(Path.Combine("DayManager.Api", "Modules", "Chat", "AiProxy.cs"));
    var dayQueryFile = srcRoot30 is null ? "" : Path.Combine(srcRoot30, "DayManager.Core", "Modules", "Chat", "DayQuery.cs");

    Check("Core 里有 DayQuery 纯函数", File.Exists(dayQueryFile));
    Check("query 的解析放 Core、不在 Api 里重写", File.Exists(dayQueryFile)
        && File.ReadAllText(dayQueryFile).Contains("MaxSpanDays"));

    // 2026-12-23 记忆轮：工具 schema 从 FriendPrompt 搬进 ToolRegistry（同一张注册表）；两处源码合起来看。
    var friend30 = Read30(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"))
        + Read30(Path.Combine("DayManager.Core", "Modules", "Chat", "ToolRegistry.cs"));
    Check("聊天链路不再常驻注入过去几天回顾（要看自己调 query_items）", !agent30.Contains("GetDayReviewAsync"));
    Check("回顾取数走仓储、口径只有一份（回看能力仍在，只是不常驻）", repo30.Contains("GetDayReviewAsync"));
    Check("聊天链路有「查完再答」的循环（MaxToolRounds = 3 + 读工具回喂）", agent30.Contains("MaxToolRounds = 3")
        && agent30.Contains("IsReadTool") && agent30.Contains("RunQueryItemsAsync")
        && agent30.Contains("RunRecallMemoriesAsync"));
    Check("只读工具在交给执行器前被剔掉（读工具只回喂、不写库）",
        agent30.Contains("!IsReadTool(a)") && agent30.Contains("IsQueryItems")
        && agent30.Contains("IsRecallMemory")
        && !agent30.Contains("IsSearch(a)") && !agent30.Contains("IsWeather(a)")
        && !agent30.Contains("IsUsage(a)") && !agent30.Contains("IsPromise("));
    Check("执行器对漏进来的旧 query / search 等 op 明确拒绝，不猜",
        tools30.Contains("case \"create_item\"") && tools30.Contains("case \"update_item\"")
        && tools30.Contains("case \"set_status\"") && tools30.Contains("case \"delete_item\"")
        && tools30.Contains("不认识这个操作")
        && !tools30.Contains("case \"query\"") && !tools30.Contains("case \"search\""));
    Check("动作模型带上了查询结束日", models30.Contains("DateTo"));

    Check("提示词不再教它说「看不到」",
        !agent30.Contains("更早以前的、以及这几天之后的安排，你看不到"));
    Check("提示词明确改为「可以查、不要再说看不到」",
        friend30.Contains("不确定先用读工具查") && friend30.Contains("读工具返回的是真实数据"));
    Check("提示词列了九个工具（旧十种操作已换血）", friend30.Contains("【工具清单】")
        && friend30.Contains("- query_items") && friend30.Contains("- recall_memory")
        && friend30.Contains("- create_item") && friend30.Contains("- update_item")
        && friend30.Contains("- set_status") && friend30.Contains("- undo_last")
        && friend30.Contains("- save_memory") && friend30.Contains("- delete_item")
        && friend30.Contains("- delete_memory")
        && !agent30.Contains("可用的操作有这十种"));
    // 旧版 prompt 里那段 query 写法示例（含具体日期）已删；工具 schema 改成一句话说明。
    Check("提示词给了 query_items 的简短写法（旧 query 长示例已删）",
        friend30.Contains("query_items：查清单") && friend30.Contains("dateTo")
        && !agent30.Contains("他问的是上个月") && !agent30.Contains("2026-10-05"));

    // 范围守约：这次只扩聊天链路，主动开口那边不动。
    Check("主动开口链路没被顺手改掉", !proactive30.Contains("RunQueriesAsync")
        && !proactive30.Contains("GetDayReviewAsync"));
    // 时间字段仍然只在本机传输，不外泄给上游。
    Check("发给上游仍只投影 role/content",
        Regex.IsMatch(proxy30, @"new\s*\{\s*role\s*=\s*m\.Role\s*,\s*content\s*=\s*m\.Content\s*\}"));
}

// ============================================================
// 31. 翻更早历史 + 微信式日期条
// ============================================================
Console.WriteLine();
Console.WriteLine("=== 31. 翻更早历史 + 按天分组的日期条 ===");

{
    var anchor31 = new DateTime(2026, 11, 21, 10, 30, 0, DateTimeKind.Local); // 周六
    DateTime D31(int day, int hour = 10) => new(2026, 11, day, hour, 0, 0, DateTimeKind.Local);

    // ① 日期条的文案是硬判断，不留给它自己推。
    Check("同一天显示「今天」", ChatTime.DayDivider(D31(21), anchor31) == "今天");
    Check("前一天显示「昨天」", ChatTime.DayDivider(D31(20), anchor31) == "昨天");
    Check("两天前显示星期几", ChatTime.DayDivider(D31(19), anchor31) == "星期四");
    Check("一周内边界：六天前仍是星期", ChatTime.DayDivider(D31(15), anchor31) == "星期日");
    Check("七天前改写成月日，不再含糊说星期", ChatTime.DayDivider(D31(14), anchor31) == "11月14日");
    Check("同年更早的写月日", ChatTime.DayDivider(D31(3), anchor31) == "11月3日");
    Check("跨年必须带年份", ChatTime.DayDivider(new DateTime(2025, 12, 25, 10, 0, 0, DateTimeKind.Local), anchor31)
        == "2025年12月25日");

    // ② 切天按本地，不按 UTC：库里存的是 UTC，照 UTC 切会把跨夜两条算成同一天。
    var utcAcross = new DateTimeOffset(2026, 11, 20, 16, 30, 0, TimeSpan.Zero);
    Check("LocalDay 用本地日期而不是 UTC 日期",
        ChatTime.LocalDay(utcAcross) == DateOnly.FromDateTime(utcAcross.ToLocalTime().DateTime));
    var sameInstant = new DateTimeOffset(2026, 11, 21, 0, 30, 0, TimeSpan.FromHours(8));
    Check("同一时刻的两种 offset 写法算同一天",
        ChatTime.LocalDay(utcAcross) == ChatTime.LocalDay(sameInstant));
    Check("确实会把不同日子切开（不是恒返回同一天）",
        ChatTime.LocalDay(utcAcross) != ChatTime.LocalDay(utcAcross.AddDays(2)));

    // ③ 翻页：整窗重取 + 按 id 去重。造一批新对话，避免依赖前面章节留下的软删数据。
    var chat31 = new ChatRepository(factory);
    await chat31.ClearAsync();
    for (var i = 0; i < 6; i++)
    {
        await chat31.AddAsync(ChatMessage.RoleUser, $"翻页测试-{i}");
    }

    Check("总数只数没删的", await chat31.CountAsync() == 6);

    var page1 = await chat31.GetRecentAsync(3);
    Check("第一页按时间正序（界面从上往下读）", page1.Count == 3
        && page1[0].CreatedAt <= page1[1].CreatedAt && page1[1].CreatedAt <= page1[2].CreatedAt);

    // 模拟「窗口扩大一页」：取回整窗，只留没显示过的。
    var window31 = await chat31.GetRecentAsync(page1.Count + 3);
    Check("第一页就是整窗里最新的三条", window31.Count == 6
        && page1.Select(x => x.Id).SequenceEqual(window31.Skip(3).Select(x => x.Id)));
    Check("整窗也是从早到晚",
        window31.Zip(window31.Skip(1)).All(p => p.First.CreatedAt <= p.Second.CreatedAt));
    var shown31 = page1.Select(x => x.Id).ToHashSet();
    var older31 = window31.Where(x => !shown31.Contains(x.Id)).ToList();
    Check("扩窗后只挑出没显示过的（不会重复）", older31.Count == 3
        && older31.All(x => !shown31.Contains(x.Id)));
    Check("挑出来的排在整窗前面（更早的那一段）",
        older31.Select(x => x.Id).SequenceEqual(window31.Take(3).Select(x => x.Id)));
    Check("旧页和新页拼起来正好是整窗，不重不漏",
        older31.Concat(page1).Select(x => x.Id).OrderBy(x => x).SequenceEqual(
            window31.Select(x => x.Id).OrderBy(x => x)));
    Check("全翻完之后按钮就该消失", await chat31.CountAsync() <= window31.Count);

    // 软删之后总数跟着减，翻页不会把删掉的那条又捞回来。
    await chat31.DeleteAsync(page1[0].Id);
    Check("单条软删后总数减少", await chat31.CountAsync() == 5);
    Check("删掉的那条不在最新窗口里", (await chat31.GetRecentAsync(7)).All(x => x.Id != page1[0].Id));

    await chat31.ClearAsync();

    // ④ 源码扫描：确认真的接上了，而不是文件里躺着几个新类。
    var src31 = FindSrcRoot();
    string Read31(string rel) => src31 is null ? "" : ReadSource(src31, rel);

    var time31 = Read31(Path.Combine("DayManager.Core", "Modules", "Chat", "ChatTime.cs"));
    var repo31 = Read31(Path.Combine("DayManager.Data", "Modules", "Chat", "ChatRepository.cs"));
    var vm31 = Read31(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.cs"))
        + Read31(Path.Combine("DayManager.App", "Modules", "Chat", "ChatBubble.cs"));
    var page31 = Read31(Path.Combine("DayManager.App", "Modules", "Chat", "ChatPage.xaml"));
    var code31 = Read31(Path.Combine("DayManager.App", "Modules", "Chat", "ChatPage.xaml.cs"));

    Check("Core 里有日期条纯函数", time31.Contains("public static string DayDivider"));
    Check("Core 里有按本地切天的函数", time31.Contains("public static DateOnly LocalDay"));
    Check("仓储有总数查询", repo31.Contains("public async Task<int> CountAsync"));
    Check("翻页靠整窗重取，不用会错位的 skip", !repo31.Contains("Skip(skip)"));
    Check("界面按 id 去重，不靠计数器", vm31.Contains("ToHashSet()"));
    Check("集合变了会整段重算日期分界", vm31.Contains("RefreshDayDividers()"));
    Check("有翻页命令", vm31.Contains("LoadMoreHistoryAsync"));
    Check("气泡带日期条的两个字段", vm31.Contains("ShowDayDivider") && vm31.Contains("DayDividerText"));
    Check("XAML 里有加载更早按钮", page31.Contains("加载更早的消息") && page31.Contains("HasMore"));
    Check("XAML 里日期条绑了独立的居中标签", page31.Contains("DayDividerText")
        && page31.Contains("ShowDayDivider"));
    Check("翻页时不滚到底", code31.Contains("IsPrepending") && code31.Contains("ScrollToLast"));
    Check("翻页后把阅读位置锚回去", code31.Contains("RestoreAnchor")
        && code31.Contains("ChatHistoryPrependStarted") && code31.Contains("ChatHistoryPrepended"));
    Check("清空之后按钮会收起来", vm31.Contains("HasMore = false"));
}

// ============================================================
// 32. 只有截止日的事（5.2 第三种形态）+ 三条完成语义
// ============================================================
Console.WriteLine();
Console.WriteLine("=== 32. 只有截止日的事：常驻带 / 完成语义 / 完成率分母 ===");

{
    // 用独立临时库：GetFloatingDeadlinesAsync 是全表口径（粗筛所有未来截止的
    // 无开始时间待办），前面 31 节造的数据会混进来，无法精确断言数量和排序。
    var dbFile32 = Path.Combine(Path.GetTempPath(), $"dm-smoke-floating-{Guid.NewGuid():N}.db");
    var factory32 = new TestFactory(dbFile32);
    await using (var db32 = factory32.CreateDbContext())
    {
        await db32.Database.EnsureCreatedAsync();
    }
    var repo32 = new ItemRepository(factory32);

    var anchor32 = DateOnly.FromDateTime(DateTime.Today);

    // 带本地偏移的时刻：纯函数内部会 ToLocalTime，构造时就得按本地来。
    DateTimeOffset Local(int dayOffset, int hour = 23, int minute = 59) =>
        new(DateTime.Today.AddDays(dayOffset).AddHours(hour).AddMinutes(minute),
            TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddDays(dayOffset)));

    // ① 纯函数：这一格属不属于「还悬着」。
    // 【11-21 改版】第一句判据从「StartAt 空 + DueAt 未来」换成 Shape == DeadlineOnly，
    // 形态不再靠推断。下面每条都显式给形态，正是这次事故要钉死的地方。
    bool Floating(ItemShape shape, VerdictMode mode, DateTimeOffset? due, ItemStatus status,
        DateTimeOffset? skippedAt = null) =>
        ItemPresence.IsFloatingDeadline(shape, mode, due, status, skippedAt, anchor32);

    Check("定段、未来截止、待办 → 常驻",
        Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(6), ItemStatus.Pending));
    Check("定段、今天到期 → 不算常驻（正经待办）",
        !Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(0), ItemStatus.Pending));
    Check("定段、已经过期 → 不算常驻（逾期欠账）",
        !Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(-3), ItemStatus.Pending));
    Check("定段、提前做完 → 不算常驻（收起）",
        !Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(6), ItemStatus.Done));
    Check("定段、放弃 → 不算常驻",
        !Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(6), ItemStatus.Abandoned));
    Check("定段、进行中仍算常驻（没到终点）",
        Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(6), ItemStatus.InProgress));
    Check("定段、跳过仍算常驻",
        Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, Local(6), ItemStatus.Skipped));
    // 【正是 11-21 的 18 条误判】定日哪怕 DueAt 在很远的未来，也不是常驻项。
    Check("定日、未来截止 → 不算常驻（18 条误判的核心）",
        !Floating(ItemShape.DayTask, VerdictMode.Judged, Local(6), ItemStatus.Pending));
    Check("定点 → 不算常驻（那是日程）",
        !Floating(ItemShape.Timed, VerdictMode.Judged, null, ItemStatus.Pending));
    Check("无锚 → 不算常驻（零散待办）",
        !Floating(ItemShape.Unanchored, VerdictMode.Judged, null, ItemStatus.Pending));
    Check("定段但没写截止日 → 不算常驻",
        !Floating(ItemShape.DeadlineOnly, VerdictMode.Judged, null, ItemStatus.Pending));
    Check("守住类（Never）永远不算常驻",
        !Floating(ItemShape.DeadlineOnly, VerdictMode.Never, Local(6), ItemStatus.Pending));

    Check("剩余天数按本地日期算", ItemPresence.DaysLeft(Local(6), anchor32) == 6);
    Check("剩余天数不含时分零头", ItemPresence.DaysLeft(Local(1, 0, 0), anchor32) == 1);

    var line6 = ItemPresence.DeadlineLine(Local(6), anchor32);
    Check("副标题里带剩余天数", line6.Contains("还有 6 天"), line6);
    Check("副标题里带截止日期", line6.Contains("截止"), line6);
    var farYear = ItemPresence.DeadlineLine(Local(400), anchor32);
    Check("跨年时补上年份，不让人以为早过了",
        farYear.Contains($"{DateTime.Today.AddDays(400).Year}年"), farYear);

    // 切天按本地、不按 UTC：库里存 UTC 毫秒，照 UTC 切会把跨夜的截止日算错一天。
    // 取「UTC 当天 16:00」这个时刻，在东八区已经是次日 00:00。
    // DateTime.Today 是 Kind=Local，直接配 TimeSpan.Zero 会抛「偏移不匹配」，
    // 所以先把 Kind 抹成 Unspecified，再按 UTC 造时刻。
    var utcAcross32 = new DateTimeOffset(
        DateTime.SpecifyKind(DateTime.Today.AddDays(6).AddHours(16), DateTimeKind.Unspecified),
        TimeSpan.Zero);
    // 同一个瞬间换成本地 offset 的写法（ToOffset 自动带出本地时钟）。
    var sameInstant32 = utcAcross32.ToOffset(TimeZoneInfo.Local.GetUtcOffset(utcAcross32));
    Check("同一时刻的两种 offset 写法算同一天",
        ItemPresence.LocalDay(utcAcross32) == ItemPresence.LocalDay(sameInstant32));
    Check("确实会切开不同日子",
        ItemPresence.LocalDay(utcAcross32) != ItemPresence.LocalDay(utcAcross32.AddDays(-3)));
    // 东时区跨夜时，按本地切出来的日期必须和照 UTC 日历切出来的不同。
    // 若哪天把 LocalDay 改成照 .DateTime 切，这条会先炸。
    if (TimeZoneInfo.Local.GetUtcOffset(utcAcross32) > TimeSpan.Zero)
    {
        var utcCalendarDay32 = DateOnly.FromDateTime(utcAcross32.UtcDateTime.Date);
        Check("按本地切天，不照 UTC 日期切（跨夜不差一天）",
            ItemPresence.LocalDay(utcAcross32) != utcCalendarDay32);
    }

    // ② 真实数据：常驻带只收该收的，且按截止日排序。
    var near = await repo32.AddDeadlineAsync("常驻测试-近的报告", anchor32.AddDays(3));
    var far = await repo32.AddDeadlineAsync("常驻测试-远的报告", anchor32.AddDays(20));
    await repo32.AddToDayAsync("常驻测试-今天到期的待办", anchor32);
    await repo32.AddAsync("常驻测试-逾期的旧账", null, Local(-5));
    await repo32.AddAsync("常驻测试-有钟点的未来日程", Local(4, 9, 0));
    var doneEarly = await repo32.AddDeadlineAsync("常驻测试-提前做完的报告", anchor32.AddDays(8));
    await repo32.ToggleDoneAsync(doneEarly.Id);
    var abandoned = await repo32.AddDeadlineAsync("常驻测试-放弃的报告", anchor32.AddDays(9));
    await repo32.SetStatusAsync(abandoned.Id, ItemStatus.Abandoned);

    Check("AddDeadlineAsync 建的记录没有 StartAt", near.StartAt is null);
    Check("AddDeadlineAsync 把 DueAt 落在截止日当天",
        ItemPresence.LocalDay(near.DueAt!.Value) == anchor32.AddDays(3));

    var floating32 = await repo32.GetFloatingDeadlinesAsync(anchor32);
    var fids32 = floating32.Select(x => x.Id).ToList();
    Check("常驻带收未来截止的", fids32.Contains(near.Id) && fids32.Contains(far.Id));
    Check("常驻带不收今天到期的正经待办", floating32.All(x => x.Title != "常驻测试-今天到期的待办"));
    Check("常驻带不收逾期的旧账", floating32.All(x => x.Title != "常驻测试-逾期的旧账"));
    Check("常驻带不收有钟点的未来日程", floating32.All(x => x.Title != "常驻测试-有钟点的未来日程"));
    Check("常驻带不收提前做完的", !fids32.Contains(doneEarly.Id));
    Check("常驻带不收放弃的", !fids32.Contains(abandoned.Id));
    Check("常驻带按截止日升序（近的在前）",
        fids32.IndexOf(near.Id) < fids32.IndexOf(far.Id));

    // ③ 完成率分母：这是「不算今天该做完」的硬指标。
    var todayList32 = await repo32.GetDayListAsync(anchor32);
    Check("今天的清单里不出现常驻项", todayList32.All(x => !fids32.Contains(x.Id)));
    var stats32 = await repo32.GetDayStatsAsync(anchor32);
    var notCounted32 = todayList32.Where(x => !ItemAxes.CountsInDailyRate(x, anchor32))
        .Select(x => $"{x.Title}/shape={x.Shape}/due={x.DueAt:MM-dd HH:mm}").ToList();
    Check("完成率分母不含常驻项", stats32.Total == todayList32.Count,
        $"分母 {stats32.Total}，清单 {todayList32.Count} 条；未计入：{string.Join(" | ", notCounted32)}");

    // ④ 三条完成语义，逐条在真实查询上验证（不是靠状态机，是靠 DueAt 滑动）。
    //    a. 提前做完 → 收起 + 被「那天做完的事」接住（正反馈）。
    Check("提前完成后从常驻带收起", !fids32.Contains(doneEarly.Id));
    Check("提前完成后进「今天做完的事」（正反馈）",
        todayList32.Any(x => x.Id == doneEarly.Id && x.Status == ItemStatus.Done));
    var review32 = await repo32.GetDayReviewAsync(anchor32);
    Check("提前完成后进回顾（那天实际发生过）", review32.Any(x => x.Id == doneEarly.Id));

    //    b. 到 DDL 当天 → 第一次变成正经待办，出现在那天的清单里。
    var onDeadline32 = await repo32.GetDayListAsync(anchor32.AddDays(3));
    Check("到截止日当天转成正经待办", onDeadline32.Any(x => x.Id == near.Id));
    Check("截止日当天之前，它不在中间那些天的清单里",
        !(await repo32.GetDayListAsync(anchor32.AddDays(1))).Any(x => x.Id == near.Id));

    //    c. 过了 DDL 还没做 → 按既有口径滚进今天成欠账。
    var overdue32 = await repo32.AddDeadlineAsync("常驻测试-已过期的报告", anchor32.AddDays(-2));
    Check("过了截止日不再算常驻", !ItemPresence.IsFloatingDeadline(overdue32, anchor32));
    Check("过了截止日滚进今天成欠账",
        (await repo32.GetDayListAsync(anchor32)).Any(x => x.Id == overdue32.Id));

    // ⑤ 源码扫描：确认真的接上了，不是躺着几个新类。
    var src32 = FindSrcRoot();
    string Read32(string rel) => src32 is null ? "" : ReadSource(src32, rel);

    var presence32 = Read32(Path.Combine("DayManager.Core", "Modules", "Schedule", "ItemPresence.cs"));
    var repo32Src = Read32(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.cs"));
    var models32 = Read32(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var tools32 = Read32(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var agent32 = Read32(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read32(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var mainVm32 = Read32(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    var itemVm32 = Read32(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    var page32 = Read32(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    var proactive32 = Read32(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));

    Check("Core 里有常驻判定纯函数", presence32.Contains("public static bool IsFloatingDeadline"));
    Check("Core 里有剩余天数文案纯函数", presence32.Contains("public static string DeadlineLine"));
    Check("常驻判定第一句读 Shape，不再靠时间字段推断",
        presence32.Contains("shape != ItemShape.DeadlineOnly"));
    Check("仓储里有独立的常驻查询", repo32Src.Contains("GetFloatingDeadlinesAsync"));
    Check("常驻查询粗筛只读定段（18 条误判的正面修复）",
        repo32Src.Contains("x.Shape == ItemShape.DeadlineOnly"));
    Check("仓储里有专用的截止日创建入口", repo32Src.Contains("AddDeadlineAsync"));
    Check("动作模型把 dueDate 和 date 分开了", models32.Contains("DueDate") && models32.Contains("public string? Date"));
    Check("执行器分流到 AddDeadlineAsync", tools32.Contains("_items.AddDeadlineAsync"));
    Check("执行器对解析不了的截止日明确报错，不猜成今天", tools32.Contains("截止日「"));
    var friend32 = Read32(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"))
        + Read32(Path.Combine("DayManager.Core", "Modules", "Chat", "ToolRegistry.cs"));
    Check("聊天链路不再常驻注入常驻期限项（GetFloatingDeadlinesAsync 已从 AgentService 摘掉）",
        !agent32.Contains("GetFloatingDeadlinesAsync"));
    Check("提示词不再解释常驻项（截止日行为仍由 query_items 返回 / 仓储口径兜底）",
        !agent32.Contains("不算今天该做完") && friend32.Contains("截止"));
    Check("工具 schema 仍保留 dueDate 的写法（只有截止日）", friend32.Contains("dueDate（只有截止日"));

    // 完成率分母没被改坏：GetDayListAsync 主体里不该被塞进常驻判定。
    var dayListBody32 = repo32Src.Contains("public async Task<List<Item>> GetDayListAsync")
        ? repo32Src[repo32Src.IndexOf("public async Task<List<Item>> GetDayListAsync")..
                    repo32Src.IndexOf("public async Task<List<Item>> GetDayReviewAsync")]
        : "";
    Check("GetDayListAsync 主体没被塞进常驻项（分母口径不变）",
        dayListBody32.Length > 0 && !dayListBody32.Contains("IsFloatingDeadline"));
    Check("GetDayStatsAsync 仍用 GetDayListAsync 当分母",
        repo32Src.Contains("var items = await GetDayListAsync(day, hour, ct)"));

    Check("界面用两个独立集合，完成率只数 TodayItems",
        mainVm32.Contains("FloatingItems") && mainVm32.Contains("ShowFloatingBand")
        && mainVm32.Contains("var total = TodayItems.Count"));
    Check("常驻项完成之后整页重查（搬进「今天做完的事」）",
        mainVm32.Contains("wasFloating") && mainVm32.Contains("await LoadAsync()"));
    Check("常驻项副标题走 Core 纯函数，不显示逾期",
        itemVm32.Contains("ItemPresence.DeadlineShortLine") && itemVm32.Contains("isFloating"));
    Check("走表的常驻项也刷已进行分钟数", mainVm32.Contains("TodayItems.Concat(FloatingItems)"));
    // 2026-11-30 UI 重构：常驻（期限）移到「以后」栏（右列），不再是清单最上面的折叠段。
    var week32 = Read32(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Week.cs"));
    Check("完成或恢复任务时更新已完成分组标题与计数",
        week32.Contains("OnPropertyChanged(nameof(DoneSectionTitle))")
        && week32.Contains("OnPropertyChanged(nameof(HasFinished))")
        && Read32(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"))
            .Contains("await RefreshWeekAsync()"));
    Check("接下来保留远期期限并按日期分组",
        page32.Contains("{Binding Upcoming}") && page32.Contains("{Binding Rows}")
        && week32.Contains("AddRange(FloatingItems.Select") && week32.Contains("DistinctBy(x => x.Id)"));
    Check("「接下来」栏的期限卡片显示标题 + 副标题（ddl + 剩余天数）",
        page32.Contains("{Binding Title}")
        && page32.Contains("{Binding Subtitle}")
        && page32.Contains("{Binding When}") && itemVm32.Contains("ItemPresence.DaysLeft"));
    // 资源键写错会编译 0 错 0 警、运行时整页炸，这件事第 26 节已经
    // 全量扫过一遍所有 XAML 了；这里只确认新带子确实引用了复用键，不重复造轮子。
    Check("XAML 里常驻带复用已有资源键，没有自造键",
        page32.Contains("{StaticResource CardStyle}")
        && page32.Contains("{StaticResource ChipButton}")
        && page32.Contains("{StaticResource CardTitle}"));

    // 范围守约：主动开口链路本轮不动（它的触发判定是另一条线）。
    Check("主动开口链路没被顺手改掉", !proactive32.Contains("GetFloatingDeadlinesAsync"));

    try { File.Delete(dbFile32); } catch { }
}

Console.WriteLine("=== 33. 三根轴：形态 / 容器 / 完成方式 / 判成败 ===");

{
    var dbFile33 = Path.Combine(Path.GetTempPath(), $"dm-smoke-axes-{Guid.NewGuid():N}.db");
    var factory33 = new TestFactory(dbFile33);
    await using (var db33 = factory33.CreateDbContext())
    {
        await db33.Database.EnsureCreatedAsync();
    }
    var repo33 = new ItemRepository(factory33);
    var anchor33 = DateOnly.FromDateTime(DateTime.Today);

    DateTimeOffset Local33(int dayOffset, int hour = 23, int minute = 59) =>
        new(DateTime.Today.AddDays(dayOffset).AddHours(hour).AddMinutes(minute),
            TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddDays(dayOffset)));

    // ① 创建入口把形态写死，不再让下游推断。
    var dayTask33 = await repo33.AddToDayAsync("轴测试-今天作业", anchor33);
    var timed33 = await repo33.AddToDayAsync("轴测试-9点开会", anchor33, new TimeSpan(9, 0, 0));
    var deadline33 = await repo33.AddDeadlineAsync("轴测试-15号交报告", anchor33.AddDays(6));
    Check("AddToDayAsync 无钟点 → 定日", dayTask33.Shape == ItemShape.DayTask);
    Check("AddToDayAsync 有钟点 → 定点", timed33.Shape == ItemShape.Timed);
    Check("AddDeadlineAsync → 定段（与定日第一次在库里可区分）",
        deadline33.Shape == ItemShape.DeadlineOnly);
    Check("定日和定段的时间字段仍然一样（差别只在 Shape 这一列）",
        dayTask33.StartAt is null && deadline33.StartAt is null
        && dayTask33.DueAt is not null && deadline33.DueAt is not null);
    Check("新建记录默认做一次 / 判",
        dayTask33.CompletionMode == CompletionMode.Once
        && dayTask33.VerdictMode == VerdictMode.Judged);

    // ② ② 容器可递归：容器下面挂阶段，阶段下面再挂叶子。
    var root33 = await repo33.AddContainerAsync("轴测试-数学竞赛");
    var stage33 = await repo33.AddContainerAsync("轴测试-学习第一章",
        parentTaskId: root33.Id);
    var leaf33 = await repo33.AddToDayAsync("轴测试-做题", anchor33,
        parentTaskId: stage33.Id);
    Check("容器是 ByChildren，不进分母", root33.CompletionMode == CompletionMode.ByChildren);
    Check("阶段性目标也是容器（② 可递归）", stage33.CompletionMode == CompletionMode.ByChildren);
    Check("阶段挂在根容器下", stage33.ParentTaskId == root33.Id);
    Check("叶子挂在阶段下，形成三层", leaf33.ParentTaskId == stage33.Id);
    Check("叶子仍是做一次 / 判", leaf33.CompletionMode == CompletionMode.Once
        && leaf33.VerdictMode == VerdictMode.Judged);
    // 11-22 收分类：容器不再挑 Unanchored 这个「库里 0 条的空转取值」，一律写定日。
    // 真正要守住的是「无截止日不被兜底塞成今天到期」，这条一直没变。
    Check("容器不再写空转的 Unanchored，仍保持无截止日（不被兜底塞成今天到期）",
        root33.Shape == ItemShape.DayTask && root33.DueAt is null);

    var today33 = await repo33.GetDayListAsync(anchor33);
    var ids33 = today33.Select(x => x.Id).ToHashSet();
    Check("容器不进今日清单（父子不同时占一格）", !ids33.Contains(root33.Id) && !ids33.Contains(stage33.Id));
    Check("叶子照常进今日清单", ids33.Contains(leaf33.Id));
    Check("定段常驻项不进今日清单", !ids33.Contains(deadline33.Id));
    var stats33 = await repo33.GetDayStatsAsync(anchor33);
    Check("完成率分母 = 清单条数（容器与常驻都排除）", stats33.Total == today33.Count);

    // ③ 判成败三带：纯函数读出来，不存第四根轴。
    Check("定段未到期 → 暂时不判",
        ItemAxes.VerdictOf(deadline33, anchor33) == ItemAxes.Verdict.Deferred);
    Check("到截止日当天 → 翻成判",
        ItemAxes.VerdictOf(ItemShape.DeadlineOnly, VerdictMode.Judged,
            deadline33.DueAt, anchor33.AddDays(6))
        == ItemAxes.Verdict.Judged);
    Check("定日 → 判",
        ItemAxes.VerdictOf(dayTask33, anchor33) == ItemAxes.Verdict.Judged);
    var keep33 = await repo33.AddToDayAsync("轴测试-0点上床睡觉", anchor33,
        verdictMode: VerdictMode.Never);
    Check("守住类 → 一直不判",
        ItemAxes.VerdictOf(keep33, anchor33) == ItemAxes.Verdict.Never);
    Check("守住类不进今日清单、不进分母", !ids33.Contains(keep33.Id));
    Check("守住类不能被点名（离线兜底读字段就能判）",
        !ItemAxes.CanNudge(keep33, anchor33));
    Check("容器不能被点名", !ItemAxes.CanNudge(root33, anchor33));
    Check("常驻项不能被点名", !ItemAxes.CanNudge(deadline33, anchor33));
    Check("普通待办能被点名", ItemAxes.CanNudge(dayTask33, anchor33));

    // ④ 每次各算一次：漏做的那次不滚欠账，但当天仍在清单里。
    var daily33 = await repo33.AddAsync("轴测试-每天背单词", null, Local33(-1),
        ct: default, completionMode: CompletionMode.PerOccurrence);
    var dailyToday33 = await repo33.AddAsync("轴测试-今天背单词", null, Local33(0),
        ct: default, completionMode: CompletionMode.PerOccurrence);
    Check("PerOccurrence 是显式声明，不靠 RRule 推断",
        daily33.CompletionMode == CompletionMode.PerOccurrence);
    var todayAgain33 = await repo33.GetDayListAsync(anchor33);
    Check("昨天漏做的每日任务不滚进今天（不补不欠）",
        todayAgain33.All(x => x.Id != daily33.Id));
    Check("今天这一次的每日任务照常出现",
        todayAgain33.Any(x => x.Id == dailyToday33.Id));
    Check("漏做那次仍进当天的完成率分母（不自欺）",
        (await repo33.GetDayListAsync(anchor33.AddDays(-1))).Any(x => x.Id == daily33.Id));

    // ⑤ 离线兜底：这一轮最大的受益者，不需要语义理解。
    var candidates33 = new List<Item> { keep33, root33, deadline33, dayTask33 };
    var actionable33 = NudgeTargetPicker.Actionable(candidates33, DateTimeOffset.Now);
    Check("离线兜底只留下普通待办",
        actionable33.Count == 1 && actionable33[0].Id == dayTask33.Id);
    Check("守住类、容器、定段都没被点名",
        actionable33.All(x => x.Id != keep33.Id && x.Id != root33.Id && x.Id != deadline33.Id));

    // ⑥ 撤销快照覆盖三根轴：AI 改了形态或层级，撤销必须还原。
    var snap33 = ItemSnapshot.From(deadline33);
    Check("快照带上 Shape", snap33.Shape == ItemShape.DeadlineOnly);
    var clone33 = new Item { Title = "还原用", Shape = ItemShape.DayTask,
        CompletionMode = CompletionMode.ByChildren, VerdictMode = VerdictMode.Never,
        ParentTaskId = root33.Id };
    snap33.ApplyTo(clone33);
    Check("撤销还原 Shape / CompletionMode / VerdictMode / ParentTaskId",
        clone33.Shape == ItemShape.DeadlineOnly
        && clone33.CompletionMode == CompletionMode.Once
        && clone33.VerdictMode == VerdictMode.Judged
        && clone33.ParentTaskId is null);

    // ⑦ 源码扫描：确认三根轴真的接进了各条链路，不是躺着几个新类。
    var src33 = FindSrcRoot();
    string Read33(string rel) => src33 is null ? "" : ReadSource(src33, rel);
    var enums33 = Read33(Path.Combine("DayManager.Core", "Enums.cs"));
    var axes33 = Read33(Path.Combine("DayManager.Core", "Modules", "Schedule", "ItemAxes.cs"));
    var item33 = Read33(Path.Combine("DayManager.Core", "Entities", "Item.cs"));
    var repoSrc33 = Read33(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.cs"));
    var projSrc33 = Read33(Path.Combine("DayManager.Data", "Modules", "Goals", "ProjectRepository.cs"));
    var ctx33 = Read33(Path.Combine("DayManager.Data", "AppDbContext.cs"));
    var models33 = Read33(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var toolsSrc33 = Read33(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var agentSrc33 = Read33(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read33(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var picker33 = Read33(Path.Combine("DayManager.Core", "Modules", "Proactive", "NudgeTargetPicker.cs"));
    var itemVmSrc33 = Read33(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    var proactiveSrc33 = Read33(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));
    var migrations33 = src33 is null ? "" : string.Join("\n",
        Directory.GetFiles(Path.Combine(src33, "DayManager.Data", "Migrations"), "*AddTaskAxes.cs")
            .Select(File.ReadAllText));

    Check("三根轴都是强类型枚举，不是 Tags 里的字符串",
        enums33.Contains("public enum ItemShape")
        && enums33.Contains("public enum CompletionMode")
        && enums33.Contains("public enum VerdictMode"));
    Check("③ 只收三个值，守住类不占③的格子",
        enums33.Contains("ByChildren = 2")
        && axes33.Contains("public enum Verdict"));
    Check("判成败是读出来的结论，不是存进去的第四根轴",
        axes33.Contains("public static Verdict VerdictOf")
        && !item33.Contains("public Verdict "));
    Check("Item.cs 旧注释已作废（不再宣称靠时间字段区分形态）",
        item33.Contains("旧写法已作废"));
    Check("② 用 ParentTaskId 自引用，不新增枚举字段",
        item33.Contains("public Guid? ParentTaskId")
        && ctx33.Contains("HasForeignKey(x => x.ParentTaskId)"));
    Check("AppDbContext 给 Shape / ParentTaskId 都建了索引",
        ctx33.Contains("HasIndex(x => x.Shape)")
        && ctx33.Contains("HasIndex(x => x.ParentTaskId)"));
    Check("清单过滤走 Core 判据，不在查询里另抄一遍",
        repoSrc33.Contains("ItemAxes.EntersDayList(x)"));
    Check("项目进度只数叶子（容器不重复计数）",
        projSrc33.Contains("x.CompletionMode != CompletionMode.ByChildren"));
    Check("每次各算一次的不滚欠账是真口径，不是注释",
        repoSrc33.Contains("x.CompletionMode != CompletionMode.PerOccurrence"));
    Check("仓储有阶段性目标创建入口", repoSrc33.Contains("AddContainerAsync"));
    Check("AI 不再能建容器与挂子项（工具已摘掉 ResolveParentTaskAsync；旧字段仅留模型兼容）",
        models33.Contains("IsStage") && models33.Contains("ParentTitle")
        && !toolsSrc33.Contains("ResolveParentTaskAsync") && !toolsSrc33.Contains("ResolveProjectAsync"));
    Check("找不到父任务/未知 op 时明确报错，不猜", toolsSrc33.Contains("不认识这个操作")
        && toolsSrc33.Contains("找不到这条记录"));
    Check("AI 不再常驻注入容器 / 阶段视野（GetStagesAsync 已摘掉）",
        !agentSrc33.Contains("GetStagesAsync") && !agentSrc33.Contains("stagesText"));
    Check("提示词不再有容器段（大任务/阶段已收起）", !agentSrc33.Contains("阶段性目标（容器）"));
    Check("离线兜底读 Core 判据，不再只靠 StartAt 猜",
        picker33.Contains("ItemAxes.CanNudge"));
    Check("界面恢复给叶子/非守住类 10 分钟入口（CanFocus 走 ItemAxes 判据；容器/守住类/已了结/今天跳过不给）",
        itemVmSrc33.Contains("CanFocus = ItemAxes.IsLeaf(_item)")
        && itemVmSrc33.Contains("_item.VerdictMode != VerdictMode.Never")
        && itemVmSrc33.Contains("_item.Status is ItemStatus.Pending or ItemStatus.Skipped or ItemStatus.InProgress")
        && itemVmSrc33.Contains("!(_item.Status is ItemStatus.Skipped && _isSkippedToday)"));
    Check("迁移含历史回填，且明说定段回填 0 条",
        migrations33.Contains("UPDATE items SET Shape = 1")
        && migrations33.Contains("定段回填 0 条"));
    Check("迁移没把历史记录擅自改成守住类或每日任务",
        !migrations33.Contains("VerdictMode = 1")
        && !migrations33.Contains("CompletionMode = 1"));
    Check("ItemSnapshot 覆盖三根轴与层级",
        Read33(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemSnapshot.cs"))
            .Contains("public ItemShape Shape"));
    Check("范围守约：主动开口链路没被顺手改掉",
        !proactiveSrc33.Contains("GetFloatingDeadlinesAsync"));

    try { File.Delete(dbFile33); } catch { }
}

Console.WriteLine("=== 34. AI 能建「每次各算 / 不判成败」：只补写的一侧 ===");

{
    var src34 = FindSrcRoot();
    string Read34(string rel) => src34 is null ? "" : ReadSource(src34, rel);
    var models34 = Read34(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var tools34 = Read34(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var agent34 = Read34(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read34(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend34 = Read34(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"))
        + Read34(Path.Combine("DayManager.Core", "Modules", "Chat", "ToolRegistry.cs"));
    var mainVm34 = Read34(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    var page34 = Read34(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));

    Check("AiAction 加 repeatsDaily / noVerdict 两个可选布尔",
        models34.Contains("public bool? RepeatsDaily")
        && models34.Contains("public bool? NoVerdict"));
    Check("模型注释说清 RRule 展开仍留白，不许诺排好一周",
        models34.Contains("不会自动生成后面几天的实例"));
    Check("noVerdict 写成待遇而不是另一类任务",
        models34.Contains("它不是另一类任务"));
    Check("执行器把两个开关透传给创建入口",
        tools34.Contains("CompletionMode.PerOccurrence")
        && tools34.Contains("VerdictMode.Never"));
    Check("开关与定段/容器冲突时明确报错，不静默忽略",
        tools34.Contains("只有截止日的事不能同时设重复")
        && tools34.Contains("只有截止日的事不能设不判成败"));
    Check("回喂模型的文案说清建成了什么",
        tools34.Contains("已新建：") && tools34.Contains("RepeatLabel(rrule)")
        && tools34.Contains("（不判成败）"));
    Check("工具 schema 只列 repeat / noVerdict（不再有 repeatsDaily）",
        friend34.Contains("noVerdict（true / false，可空）") && friend34.Contains("repeat（daily / workdays / weekend")
        && !agent34.Contains("repeatsDaily"));
    Check("提示词不再写 RRule 展开长说明（模型注释仍说清留白）",
        models34.Contains("不会自动生成后面几天的实例")
        && !agent34.Contains("现在还不会自动生成后面几天的实例"));
    Check("提示词不再解释 noVerdict 的类别话术（schema 只列参数）",
        !agent34.Contains("别在 reply 里给他安一个新类别的名字")
        && friend34.Contains("noVerdict（true / false，可空）"));
    Check("提示词没出现「守住类」这个实体化名字",
        !agent34.Contains("守住类"));
    Check("范围守约：第 34 批没把 AI 那两个开关做成界面入口",
        !mainVm34.Contains("RepeatsDaily") && !mainVm34.Contains("NoVerdict")
        && !page34.Contains("repeatsDaily") && !page34.Contains("noVerdict"));

    // 真实临时库：执行器调的是 AddToDayAsync，验证两个开关真能落库、
    // 以及「不判成败」的那条确实不进今日清单。
    var dbFile34 = Path.Combine(Path.GetTempPath(), $"dm-smoke-write-side-{Guid.NewGuid():N}.db");
    var factory34 = new TestFactory(dbFile34);
    await using (var db34 = factory34.CreateDbContext())
    {
        await db34.Database.EnsureCreatedAsync();
    }
    var repo34 = new ItemRepository(factory34);
    var today34 = DateOnly.FromDateTime(DateTime.Today);

    var daily34 = await repo34.AddToDayAsync("冒烟-每天跑5km", today34,
        completionMode: CompletionMode.PerOccurrence);
    var quiet34 = await repo34.AddToDayAsync("冒烟-0点上床睡觉", today34,
        verdictMode: VerdictMode.Never);
    var plain34 = await repo34.AddToDayAsync("冒烟-普通待办", today34);

    Check("每日任务落库 CompletionMode=PerOccurrence",
        daily34.CompletionMode == CompletionMode.PerOccurrence
        && daily34.VerdictMode == VerdictMode.Judged);
    Check("不判成败落库 VerdictMode=Never",
        quiet34.VerdictMode == VerdictMode.Never
        && quiet34.CompletionMode == CompletionMode.Once);
    Check("没给开关仍是默认（做一次 / 判）",
        plain34.CompletionMode == CompletionMode.Once
        && plain34.VerdictMode == VerdictMode.Judged);
    var list34 = await repo34.GetDayListAsync(today34);
    Check("每日任务仍进今日清单，不判成败的不进",
        list34.Any(x => x.Id == daily34.Id)
        && list34.Any(x => x.Id == plain34.Id)
        && !list34.Any(x => x.Id == quiet34.Id));

    try { File.Delete(dbFile34); } catch { }
}

Console.WriteLine("=== 35. 界面能直接建四种形态：一个折叠入口 ===");

{
    var src35 = FindSrcRoot();
    string Read35(string rel) => src35 is null ? "" : ReadSource(src35, rel);
    var vm35 = Read35(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    var page35 = Read35(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    var tools35 = Read35(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var models35 = Read35(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var prog35 = Read35(Path.Combine("DayManager.Api", "Program.cs"));

    Check("形态枚举是界面层自己的，四个取值、没有容器/不判成败",
        vm35.Contains("public enum AddShape")
        && vm35.Contains("Day = 0") && vm35.Contains("Timed = 1")
        && vm35.Contains("Deadline = 2") && vm35.Contains("Daily = 3")
        && !vm35.Contains("VerdictMode.Never"));

    Check("默认是「今天做」，随手打字回车不用多点一下",
        vm35.Contains("NewItemShape { get; set; } = AddShape.Day"));

    Check("形态按钮文字 / 两个按需展开区都是算出来的",
        vm35.Contains("public string ShapeButtonText")
        && vm35.Contains("public bool ShowTimePicker")
        && vm35.Contains("public bool ShowDatePicker")
        && vm35.Contains("!IsShapePickerOpen && NewItemShape == AddShape.Timed")
        && vm35.Contains("!IsShapePickerOpen && NewItemShape == AddShape.Deadline"));

    // 只查真正会渲染的字符串，注释不算：MainPage.xaml 自己的注释里
    // 就写着 ‹ › 来讲 11-02 那次事故，VM 注释也一样。剥掉注释再扫。
    var xamlBody35 = Regex.Replace(page35, @"<!--[\s\S]*?-->", "");
    Check("界面符号只用 ASCII，不用字体里可能缺字形的下拉箭头（11-02 事故）",
        !xamlBody35.Contains("\u25BE") && !xamlBody35.Contains("\u2039")
        && !xamlBody35.Contains("\u203A")
        && vm35.Contains("\"今天 v\"") && vm35.Contains("\"定点 v\"")
        && vm35.Contains("\"期限 v\"") && vm35.Contains("\"每天 v\"")
        && !vm35.Contains("=> \"今天 \u25BE\""));

    Check("提示语跟着形态变，防「我以为在建普通待办」",
        vm35.Contains("AddShape.Deadline => $\"什么事")
        && vm35.Contains("每天要做的事？")
        && vm35.Contains("工作日要做的事？"));

    // 2026-12-01 底部快速添加区改成右下角悬浮加号，点开统一的新建弹窗（ItemEditPage）。
    Check("日程顶栏新建按钮打开编辑器", page35.Contains("Text=\"＋ 新建\"")
        && page35.Contains("Command=\"{Binding OpenCreateCommand}\""));

    Check("XAML：复用已有资源键，没有自造键（第 26 节会全量校对）",
        page35.Contains("{StaticResource ChipButton}")
        && !page35.Contains("{StaticResource ShapePickerButton}"));

    Check("旧的「定时」勾选框已彻底移除，没留下死字段",
        !page35.Contains("UseSpecificTime") && !vm35.Contains("UseSpecificTime"));

    Check("四种形态各走专用创建入口，不靠时间字段反推",
        vm35.Contains("case AddShape.Timed:")
        && vm35.Contains("case AddShape.Deadline:")
        && vm35.Contains("case AddShape.Daily:")
        && vm35.Contains("_itemRepository.AddDeadlineAsync(")
        && vm35.Contains("completionMode: CompletionMode.PerOccurrence")
        && vm35.Contains("AddToDayAsync(title, SelectedDay, NewTime, NewEndTime)"));

    Check("每天只建这一条，不硬摊一串（18 条误判的来历）",
        vm35.Contains("completionMode: CompletionMode.PerOccurrence")
        && vm35.Contains("BuildRrule")
        && !vm35.Contains("AddDeadlineAsync(title, SelectedDay"));

    Check("加入后重置回默认形态，连续录入不会串成截止日",
        vm35.Contains("NewItemShape = AddShape.Day;")
        && vm35.Contains("IsShapePickerOpen = false;"));

    Check("截止日不许挑过去（新建出来不该一落地就是欠账）",
        vm35.Contains("public DateTime DeadlineMinDate => DateTime.Today"));

    Check("本轮没给「容器 / 不判成败」入口（用户明确先不给）",
        !page35.Contains("isStage") && !page35.Contains("noVerdict")
        && !vm35.Contains("AddContainerAsync") && !vm35.Contains("VerdictMode.Never"));

    Check("范围守约：后端 / 数据层 / 迁移 / 提示词这轮都没动",
        models35.Contains("public bool? RepeatsDaily")
        && models35.Contains("public bool? NoVerdict")
        && tools35.Contains("CompletionMode.PerOccurrence")
        && prog35.Contains("items.AddToDayAsync(request.Title.Trim(), day, time, ct: ct)")
        && !models35.Contains("AddShape") && !tools35.Contains("ShapeButtonText"));

    // 真实临时库：把界面四种分流对应的仓储入口各调一遍，
    // 验证落库的 Shape / CompletionMode / 钟点，而不是只扫源码字符串。
    var dbFile35 = Path.Combine(Path.GetTempPath(), $"dm-smoke-ui-shapes-{Guid.NewGuid():N}.db");
    var factory35 = new TestFactory(dbFile35);
    await using (var db35 = factory35.CreateDbContext())
    {
        await db35.Database.EnsureCreatedAsync();
    }
    var repo35 = new ItemRepository(factory35);
    var today35 = DateOnly.FromDateTime(DateTime.Today);

    var day35 = await repo35.AddToDayAsync("冒烟-今天做", today35);
    var timed35 = await repo35.AddToDayAsync("冒烟-定点", today35, new TimeSpan(14, 30, 0));
    var ddl35 = await repo35.AddDeadlineAsync("冒烟-只有截止日", today35.AddDays(7));
    var daily35 = await repo35.AddToDayAsync("冒烟-每天", today35,
        completionMode: CompletionMode.PerOccurrence);

    Check("今天做 / 定点落库 Shape 正确，定点带 StartAt",
        day35.Shape == ItemShape.DayTask && day35.StartAt is null
        && timed35.Shape == ItemShape.Timed && timed35.StartAt is not null);
    Check("只有截止日落库 Shape=DeadlineOnly，与定日待办能区分",
        ddl35.Shape == ItemShape.DeadlineOnly
        && ddl35.Shape != day35.Shape);
    Check("每天落库 CompletionMode=PerOccurrence，且只有一条",
        daily35.CompletionMode == CompletionMode.PerOccurrence
        && daily35.CompletionMode != day35.CompletionMode
        && (await repo35.GetDayListAsync(today35)).Count(x => x.Id == daily35.Id) == 1);
    Check("定段常驻带只认 Shape=DeadlineOnly（18 条误判不复发）",
        ItemPresence.IsFloatingDeadline(ddl35, today35)
        && !ItemPresence.IsFloatingDeadline(day35, today35)
        && !ItemPresence.IsFloatingDeadline(daily35, today35));

    try { File.Delete(dbFile35); } catch { }
}

Console.WriteLine("=== 36. 收分类 + 大任务递归层级：主要是删，不是加 ===");

{
    var src36 = FindSrcRoot();
    string Read36(string rel) => src36 is null ? "" : ReadSource(src36, rel);
    var tree36 = Read36(Path.Combine("DayManager.Core", "Modules", "Goals", "ProjectTree.cs"));
    var axes36 = Read36(Path.Combine("DayManager.Core", "Modules", "Schedule", "ItemAxes.cs"));
    var enums36 = Read36(Path.Combine("DayManager.Core", "Enums.cs"));
    var itemSrc36 = Read36(Path.Combine("DayManager.Core", "Entities", "Item.cs"));
    var repoSrc36 = Read36(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.cs"));
    var projVm36 = Read36(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectDetailViewModel.cs"));
    var itemVm36 = Read36(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    var page36 = Read36(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectDetailPage.xaml"));
    var agent36 = Read36(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read36(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var proactive36 = Read36(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));

    // ① 收：容器判据归一到一个答案、停止写空转取值；枚举与列不物理删，兼容历史。
    Check("容器判据归一：IsContainer 只读 CompletionMode，不再有两个答案",
        axes36.Contains("public static bool IsContainer(Item item)")
        && axes36.Contains("item.CompletionMode == CompletionMode.ByChildren")
        && !axes36.Contains("IsContainer(bool hasChildren"));
    Check("清单准入与离线点名都走同一个 IsLeaf",
        axes36.Contains("!IsContainer(item)") && axes36.Contains("&& IsLeaf(item)"));
    Check("AddContainerAsync 停止写 Unanchored，一律定日 + 无锚",
        repoSrc36.Contains("停止写入 Unanchored")
        && repoSrc36.Contains("shape: ItemShape.DayTask,"));
    Check("不物理删列：Unanchored 枚举值留着兼容历史，Shape 等字段也还在",
        enums36.Contains("Unanchored") && itemSrc36.Contains("public ItemShape Shape")
        && itemSrc36.Contains("public Guid? ParentTaskId"));

    // ② ProjectTree 是 Core 纯函数：内存造树就能测，不必落库。
    Item N36(string title, Guid id, Guid? parent = null,
        CompletionMode cm = CompletionMode.Once, ItemStatus st = ItemStatus.Pending) =>
        new Item { Id = id, Title = title, ParentTaskId = parent,
            CompletionMode = cm, Status = st };

    var r36 = Guid.NewGuid(); var s36 = Guid.NewGuid(); var top36 = Guid.NewGuid();
    var l1_36 = Guid.NewGuid(); var l2_36 = Guid.NewGuid(); var l3_36 = Guid.NewGuid();
    var treeItems36 = new List<Item>
    {
        N36("根", r36, cm: CompletionMode.ByChildren),
        N36("顶层叶子", top36),
        N36("阶段", s36, r36, CompletionMode.ByChildren),
        N36("做完", l1_36, s36, st: ItemStatus.Done),
        N36("没做", l2_36, s36),
        N36("放弃", l3_36, s36, st: ItemStatus.Abandoned),
    };
    var rows36 = ProjectTree.Flatten(treeItems36);
    Check("按 ParentTaskId 组装出 6 行，深度 0 / 1 / 2",
        rows36.Count == 6
        && rows36.Single(x => x.Item.Id == r36).Depth == 0
        && rows36.Single(x => x.Item.Id == s36).Depth == 1
        && rows36.Single(x => x.Item.Id == l1_36).Depth == 2
        && rows36.Single(x => x.Item.Id == top36).Depth == 0);
    Check("深度优先：阶段紧跟父容器，没有跳到别处",
        rows36[0].Item.Id == r36 && rows36[1].Item.Id == s36);
    var stageProg36 = ProjectTree.StageProgressOf(treeItems36);
    Check("阶段进度只数叶子、放弃的不算分母，容器自己也不算",
        stageProg36[r36].Done == 1 && stageProg36[r36].Total == 2
        && stageProg36[s36].Done == 1 && stageProg36[s36].Total == 2
        && !stageProg36.ContainsKey(top36));

    var ca36 = Guid.NewGuid(); var cb36 = Guid.NewGuid();
    var cyc36 = ProjectTree.Flatten(new List<Item>
    {
        N36("环A", ca36, cb36),
        N36("环B", cb36, ca36),
    });
    Check("有环不死循环，两条都补挂顶层没丢",
        cyc36.Count == 2 && cyc36.All(x => x.Depth <= 1));
    var orphan36 = Guid.NewGuid();
    var orph36 = ProjectTree.Flatten(new List<Item> { N36("孤儿", orphan36, Guid.NewGuid()) });
    Check("父不在这批里时当顶层，绝不凭空丢记录",
        orph36.Count == 1 && orph36[0].Depth == 0);
    var chain36 = new List<Item>();
    Guid? prev36 = null;
    for (var i = 0; i < 10; i++)
    {
        var id36 = Guid.NewGuid();
        chain36.Add(N36($"L{i}", id36, prev36, CompletionMode.ByChildren));
        prev36 = id36;
    }
    var chainRows36 = ProjectTree.Flatten(chain36);
    Check("超过 8 层就停，坏记录拖不死界面，深处的也没丢",
        chainRows36.Count == chain36.Count && chainRows36.Max(x => x.Depth) == 8);

    // ③ 真实临时库：本轮改过 AddContainerAsync，落库形态与三层组装都要真跑一遍。
    var dbFile36 = Path.Combine(Path.GetTempPath(), $"dm-smoke-tree-{Guid.NewGuid():N}.db");
    var factory36 = new TestFactory(dbFile36);
    await using (var db36 = factory36.CreateDbContext())
    {
        await db36.Database.EnsureCreatedAsync();
    }
    // ProjectId 是外键：先建一个真项目再挂，不能拿随机 Guid 硬塞（会 FOREIGN KEY 失败）。
    // 生产路径传的是详情页里真实存在的 _projectId，这里复现的就是那条路。
    var proj36 = Guid.NewGuid();
    await using (var seed36 = factory36.CreateDbContext())
    {
        seed36.Projects.Add(new Project { Id = proj36, Name = "冒烟-树项目" });
        await seed36.SaveChangesAsync();
    }
    var repo36 = new ItemRepository(factory36);
    var c36 = await repo36.AddContainerAsync("树-根容器", projectId: proj36);
    var st36 = await repo36.AddContainerAsync("树-第一章", parentTaskId: c36.Id, projectId: proj36);
    var lf36 = await repo36.AddAsync("树-做题", projectId: proj36,
        parentTaskId: st36.Id, shape: ItemShape.DayTask);
    Check("容器落库：定日 + ByChildren + 无截止 + 带项目归属，不写 Unanchored",
        c36.Shape == ItemShape.DayTask && c36.CompletionMode == CompletionMode.ByChildren
        && c36.DueAt is null && c36.ProjectId == proj36);
    Check("阶段挂父容器、叶子挂阶段，三级 ParentTaskId 连起来",
        st36.ParentTaskId == c36.Id && lf36.ParentTaskId == st36.Id);
    await using (var read36 = factory36.CreateDbContext())
    {
        var all36 = await read36.Items.ToListAsync();
        Check("容器下平铺的记录能组装成 0 / 1 / 2 三层",
            ProjectTree.Flatten(all36).Single(x => x.Item.Id == c36.Id).Depth == 0
            && ProjectTree.Flatten(all36).Single(x => x.Item.Id == st36.Id).Depth == 1
            && ProjectTree.Flatten(all36).Single(x => x.Item.Id == lf36.Id).Depth == 2);
    }
    var dayList36 = await repo36.GetDayListAsync(DateOnly.FromDateTime(DateTime.Today));
    Check("容器不进今日清单（父子不同时占一格）",
        !dayList36.Any(x => x.Id == c36.Id || x.Id == st36.Id));
    try { File.Delete(dbFile36); } catch { }

    // ④ 大任务页：一个平铺 CollectionView，缩进表达层级，容器行不给打勾。
    var body36 = Regex.Replace(page36, @"<!--[\s\S]*?-->", "");
    Check("XAML 整行缩进绑 RowPadding，容器不给打勾 / 启动",
        body36.Contains("Padding=\"{Binding RowPadding}\"")
        && body36.Contains("IsVisible=\"{Binding IsLeaf}\"")
        && body36.Contains("IsVisible=\"{Binding ShowTimerButton}\""));
    Check("XAML 容器行显示下级进度与「往里加」",
        body36.Contains("Text=\"{Binding StageProgressText}\"")
        && body36.Contains("IsVisible=\"{Binding HasStageProgress}\"")
        && body36.Contains("IsVisible=\"{Binding IsContainer}\"")
        && body36.Contains("PickParentStageCommand"));
    Check("XAML 一个输入框两种内容，挂靠可一键回顶层",
        body36.Contains("ToggleAddKindCommand")
        && body36.Contains("ClearParentStageCommand")
        && body36.Contains("IsVisible=\"{Binding HasParentStage}\"")
        && body36.Contains("Placeholder=\"{Binding AddPlaceholder}\"")
        && body36.Contains("Text=\"{Binding AddKindText}\""));
    Check("XAML 复用已有资源键，没有自造键（第 26 节全量校对）",
        body36.Contains("{StaticResource ChipButton}")
        && body36.Contains("{StaticResource RoundIconButton}")
        && body36.Contains("{StaticResource Caption}")
        && body36.Contains("{StaticResource BackButton}")
        && body36.Contains("{StaticResource DoneGreen}"));
    Check("界面符号只用 ASCII（11-02 事故），形态按钮是 v 不是缺字形箭头",
        !body36.Contains("\u25BE") && !body36.Contains("\u2039") && !body36.Contains("\u203A")
        && projVm36.Contains("\"加阶段 v\"") && projVm36.Contains("\"加任务 v\""));
    Check("详情页用 Core 纯函数组装树，进度只数叶子",
        projVm36.Contains("ProjectTree.Flatten(items)")
        && projVm36.Contains("ProjectTree.StageProgressOf")
        && projVm36.Contains("RefreshStageProgress()")
        && projVm36.Contains("Items.Where(x => x.IsLeaf)"));
    Check("加阶段 / 加任务 / 选父阶段 / 回顶层都有命令",
        projVm36.Contains("AddContainerAsync(NewTitle.Trim()")
        && projVm36.Contains("ToggleAddKind") && projVm36.Contains("PickParentStage")
        && projVm36.Contains("ClearParentStage"));
    Check("加叶子显式带 projectId，不走写死 null 的 AddToDayAsync（本轮修的坑）",
        projVm36.Contains("projectId: _projectId")
        && !projVm36.Contains("_items.AddToDayAsync"));
    Check("ItemViewModel 同一行复用，只多了树行属性",
        itemVm36.Contains("public Thickness RowPadding")
        && itemVm36.Contains("ShowTimerButton") && itemVm36.Contains("HasStageProgress")
        && itemVm36.Contains("StageProgressText"));

    // ⑤ 减法范围守约：界面仍不给 noVerdict / RRule 展开，主动开口链路没顺手动。
    Check("界面没给 noVerdict 入口，容器不是新的枚举类型值",
        !body36.Contains("noVerdict") && !projVm36.Contains("VerdictMode.Never")
        && !projVm36.Contains("ItemShape.Container"));
    Check("RRule 真实展开仍留白（模型注释仍说清；提示词不再写长说明）",
        Read36(Path.Combine("DayManager.Api", "Models", "AgentModels.cs")).Contains("不会自动生成后面几天的实例")
        && !agent36.Contains("现在还不会自动生成后面几天的实例"));
    Check("范围守约：主动开口链路没被顺手改掉", !proactive36.Contains("ProjectTree"));
}

// ===== 第 37 节：AI 看不见大任务（2026-11-22 用户截图 + 「你先把这个修了吧」）=====
// 上一批只把「阶段性目标（容器）」喂进了系统提示，项目名 / 归属 / 项目下任务一条都没给，
// 模型视野里只剩一个孤零零的容器名，只好答「我看不到」、让他截图。
// 这节守的是「只补视野」：不加字段、不加迁移、不加动作、不改数据模型。
{
    var src37 = FindSrcRoot();
    string Read37(string rel) => src37 is null ? "" : ReadSource(src37, rel);
    var agent37 = Read37(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read37(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var prog37 = Read37(Path.Combine("DayManager.Api", "Program.cs"));
    var repo37 = Read37(Path.Combine("DayManager.Data", "Modules", "Goals", "ProjectRepository.cs"));
    var proactive37 = Read37(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));

    // ① 2026-12-19「朋友核心第一刀」：大任务/项目视野整段收起。
    //    AgentService 不再注入 ProjectRepository、不再拼【大任务】；项目聚合仓储还在，供大任务页与测试用。
    Check("AgentService 不再注入 ProjectRepository（聚合仍在仓储与 DI，供大任务页/测试用）",
        !agent37.Contains("ProjectRepository _projects") && !agent37.Contains("_projects")
        && !agent37.Contains("ProjectRepository projects,")
        && prog37.Contains("AddSingleton<DayManager.Data.Modules.Goals.ProjectRepository>()"));
    Check("ChatAsync 不再取项目/任务、不再喂进系统提示词",
        !agent37.Contains("GetAllWithItemsAsync") && !agent37.Contains("projectGroups")
        && !agent37.Contains("stages, projectGroups, ct)"));
    Check("提示词不再有【大任务（项目）】段（要查清单用 query_items）",
        !agent37.Contains("【大任务（项目）】") && !agent37.Contains("projectText")
        && !agent37.Contains("{p.Id} | {p.Name}"));
    Check("视野里的 id 一律完整 Guid，短 id 那个回归不再出现（旧视野已删，仍守 ShortId 不回来）",
        !agent37.Contains("ShortId("));
    Check("旧视野的同名项目靠 id 区分 / 归档也列 / 别再截图话术已删",
        !agent37.Contains("同名项目靠 id 区分") && !agent37.Contains("已归档的也列出来")
        && !agent37.Contains("不要再让他截图"));
    Check("旧视野的「大任务段不算今天该做完」话术已删",
        !agent37.Contains("这些是归拢事情的壳，**不算今天该做完、别拿进度去催**"));
    Check("旧视野的「上面三段」默认视野句已删",
        !agent37.Contains("上面三段「一直悬着」「阶段性目标」「大任务」"));

    // ② 范围守约：旧十种操作（query/search/weather/usage/promise）已从工具集移除，主动开口没被顺手改，新方法只读。
    Check("范围守约：旧十种操作 / search / weather / usage 已从工具集移除",
        !agent37.Contains("可用的操作有这十种")
        && !agent37.Contains("- query      查清单，**只读**")
        && !agent37.Contains("- search     联网查真实信息，**只读**")
        && !agent37.Contains("- weather    查天气，**只读**")
        && !agent37.Contains("- usage      查使用时长，**只读**"));
    Check("范围守约：主动开口链路没被顺手带上项目视野",
        !proactive37.Contains("GetAllWithItemsAsync")
        && !proactive37.Contains("projectGroups"));
    var start37 = repo37.IndexOf("public async Task<List<(Project Project, List<Item> Items)>>");
    var body37 = start37 < 0 ? "" : repo37.Substring(start37, Math.Min(1200, repo37.Length - start37));
    Check("范围守约：新方法是只读查询，不写库、不建实体",
        !body37.Contains("SaveChanges") && !body37.Contains("db.Projects.Add")
        && !body37.Contains("new Item"));

    // ③ 真实临时库：同名项目、归档项目、无归属任务都要分得清。
    var dbFile37 = Path.Combine(Path.GetTempPath(), $"dm-smoke-vision-{Guid.NewGuid():N}.db");
    var factory37 = new TestFactory(dbFile37);
    await using (var db37 = factory37.CreateDbContext())
    {
        await db37.Database.EnsureCreatedAsync();
    }
    var a37 = Guid.NewGuid(); var b37 = Guid.NewGuid(); var c37 = Guid.NewGuid();
    await using (var seed37 = factory37.CreateDbContext())
    {
        seed37.Projects.AddRange(
            new Project { Id = a37, Name = "aaa", Status = ProjectStatus.Active },
            new Project { Id = b37, Name = "abc", Status = ProjectStatus.Active },
            new Project { Id = c37, Name = "aaa", Status = ProjectStatus.Archived });
        seed37.Items.AddRange(
            new Item { Id = Guid.NewGuid(), Title = "挂 aaa 的容器", ProjectId = a37,
                CompletionMode = CompletionMode.ByChildren, Shape = ItemShape.DayTask },
            new Item { Id = Guid.NewGuid(), Title = "挂 aaa 的普通任务", ProjectId = a37,
                Shape = ItemShape.DayTask },
            new Item { Id = Guid.NewGuid(), Title = "挂 abc 的任务", ProjectId = b37,
                Shape = ItemShape.DayTask },
            new Item { Id = Guid.NewGuid(), Title = "挂归档 aaa 的任务", ProjectId = c37,
                Shape = ItemShape.DayTask },
            new Item { Id = Guid.NewGuid(), Title = "不属于任何项目", Shape = ItemShape.DayTask });
        await seed37.SaveChangesAsync();
    }
    var projRepo37 = new ProjectRepository(factory37);
    var groups37 = await projRepo37.GetAllWithItemsAsync();
    Check("全部 3 个项目都取回（含归档），进行中排前面",
        groups37.Count == 3
        && groups37[0].Project.Status == ProjectStatus.Active
        && groups37[1].Project.Status == ProjectStatus.Active
        && groups37[2].Project.Status == ProjectStatus.Archived);
    Check("两个同名 aaa 靠 Id 分开，各自只带自己的任务",
        groups37.Count(g => g.Project.Name == "aaa") == 2
        && groups37.Single(g => g.Project.Id == a37).Items.Count == 2
        && groups37.Single(g => g.Project.Id == c37).Items.Count == 1);
    Check("容器也列在项目下面，不属于任何项目的 item 不混进来",
        groups37.Single(g => g.Project.Id == a37).Items
            .Any(x => x.CompletionMode == CompletionMode.ByChildren)
        && groups37.Sum(g => g.Items.Count) == 4);
    try { File.Delete(dbFile37); } catch { }
}

// ===== 第 38 节：视野里明明有，模型却还说「看不到」（16:36 截图 + 本机 mock 抓包实证）=====
// 上一节把项目数据补进了系统提示，本机用一个假 AI 端点抓下真实报文，确认 prompt 里
// aaa / abc / abd 及归属全都在。可同一个会话前几轮 AI 自己反复说过「看不到」，
// 他问「你现在能看到了吗」这种关于 AI 自身状态的元问题时，模型顺着旧结论又答「还是没有」。
// 这节守反锚定：靠后一条 system 直接报项目数和具体名字；顺带修掉自己埋的短 id 回归
// （项目下任务原先给 8 位短 id，模型拿去 delete，ItemTools 要完整 Guid → 找不到记录）。
{
    var src38 = FindSrcRoot();
    string Read38(string rel) => src38 is null ? "" : ReadSource(src38, rel);
    var agent38 = Read38(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"))
        + Read38(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var tools38 = Read38(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var proactive38 = Read38(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));

    Check("不再有靠后的【视野校正】system（项目视野已整体收起）",
        !agent38.Contains("【视野校正】")
        && !agent38.Contains("你现在看得见 {projectGroups.Count} 个大任务")
        && !agent38.Contains("projectGroups.Take(5).Select(g => g.Project.Name)"));
    Check("不再有「你现在能看到了吗」的元问题反锚定句",
        !agent38.Contains("他问「你现在能看到了吗」「你再看看」时，照这段答「能」")
        && !agent38.Contains("别说看不到、别让他截图"));
    Check("格式提醒仍放在最后；旧视野校正不再插在历史/坐标之后",
        agent38.IndexOf("输出必须是那个 JSON") > 0
        && agent38.IndexOf("【视野校正】") < 0
        && agent38.Contains("ChatTime.Coordinate(now, lastBeforeCurrent)"));
    Check("【大任务】段显式推翻前几轮旧结论的话术已删（不再注入项目）",
        !agent38.Contains("**你现在看得见它们。**")
        && !agent38.Contains("那是旧信息，以本段为准"));
    Check("容器/项目混壳的旧话术已删（不再有容器视野）",
        !agent38.Contains("**这些不是大任务**")
        && !agent38.Contains("阶段性目标是另一类壳，别混"));
    Check("query_items 仍给完整 Guid id，和 ItemTools 的 FindAsync(Guid) 口径一致",
        !agent38.Contains("ShortId(")
        && agent38.Contains("id={item.Id}")
        && tools38.Contains("FindAsync(Guid id"));
    Check("范围守约：没碰主动开口链路；AgentService 不再有 add_rule / 容器创建",
        !agent38.Contains("可用的操作有这十种")
        && !agent38.Contains("IsAddRule")
        && !proactive38.Contains("【视野校正】")
        && !proactive38.Contains("projectGroups")
        && !agent38.Contains("AddContainerAsync"));
}

// ===== 第 39 节：清单上四种形态一眼可辨（今天 / 定点 / 期限 / 每天）=====
// 起因是真事：真实库里「背单词」（每天）和一条普通今天待办，时间字段一模一样
// （StartAt 空 + DueAt 今天 23:59），界面上都渲染成「尚未安排时间」——
// 他做完回看时完全分不清这条明天还会不会自己回来。
// 这节守两件事：形态词只从声明读（完成方式优先于时间形态），以及界面真的用上了它。
{
    var src39 = FindSrcRoot();
    string Read39(string rel) => src39 is null ? "" : ReadSource(src39, rel);

    // 【为什么不建临时库】形态词是纯函数（Core/Planning/ItemLabels），
    // 输入就是一条记录，落库口径在第 33 / 36 节已经测过。
    // 这里只测"读出来说的是哪两个字"。
    var day39 = new Item
    {
        Title = "写作业",
        Shape = ItemShape.DayTask,
        CompletionMode = CompletionMode.Once
    };
    Check("今天做 → 不给词（清单本身就是今天，写了是废话）",
        ItemLabels.ShapeLabel(day39) is null);

    var timed39 = new Item
    {
        Title = "九点开会",
        Shape = ItemShape.Timed,
        CompletionMode = CompletionMode.Once
    };
    Check("定点 → 「定点」", ItemLabels.ShapeLabel(timed39) == "定点");

    var deadline39 = new Item
    {
        Title = "交报告",
        Shape = ItemShape.DeadlineOnly,
        CompletionMode = CompletionMode.Once
    };
    Check("只有截止日 → 「期限」", ItemLabels.ShapeLabel(deadline39) == "期限");

    // 【最关键的一条】「每天」靠 CompletionMode 声明，它底下 Shape 仍是 DayTask。
    // 先读 Shape 就会把它说成「今天」——那正是这个 bug 的形态。
    var daily39 = new Item
    {
        Title = "背单词",
        Shape = ItemShape.DayTask,
        CompletionMode = CompletionMode.PerOccurrence
    };
    Check("每天 → 「每天」，不会被 Shape 读成「今天」",
        ItemLabels.ShapeLabel(daily39) == "每天");

    var container39 = new Item
    {
        Title = "第一章",
        Shape = ItemShape.DayTask,
        CompletionMode = CompletionMode.ByChildren
    };
    Check("容器不给形态词（它不进清单，靠缩进和下级进度自辨）",
        ItemLabels.ShapeLabel(container39) is null);

    var unanchored39 = new Item
    {
        Title = "历史空转值",
        Shape = ItemShape.Unanchored,
        CompletionMode = CompletionMode.Once
    };
    Check("Unanchored（真实库 0 条）同样不给词",
        ItemLabels.ShapeLabel(unanchored39) is null);

    var vm39 = Read39(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    Check("副标题第一段就是形态词，判定走 Core 不另写一遍",
        vm39.Contains("ItemLabels.ShapeLabel(_item)")
        && vm39.IndexOf("ItemLabels.ShapeLabel(_item)", StringComparison.Ordinal)
           < vm39.IndexOf("DurationText.Format", StringComparison.Ordinal));
    Check("「尚未安排时间」这个假话已经删掉（把它讲成了「没排」）",
        !vm39.Contains("尚未安排时间"));
    Check("期限当天补一句「今天截止」，否则和普通待办看不出区别",
        vm39.Contains("今天截止")
        && vm39.Contains("_item.Shape == ItemShape.DeadlineOnly"));
    Check("期限行：日程页取短句（前面有「期限」），详情页取整句（那里没形态词）",
        vm39.Contains("ItemPresence.DeadlineShortLine")
        && vm39.Contains(": ItemPresence.DeadlineLine"));

    var pd39 = Read39(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectDetailViewModel.cs"));
    Check("大任务详情页关掉形态词（层级靠缩进表达）",
        pd39.Contains("HideShapeLabel()"));
    Check("详情页加子任务不再被兜底塞成「今天到期」",
        pd39.Contains("keepNoDueAt: true"));

    var repo39 = Read39(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.cs"));
    Check("清单查询：属于大任务又没定日期的条目，不进今天（防下次再加又冒出来）",
        repo39.Contains("&& x.ProjectId == null")
        && repo39.Contains("&& x.ParentTaskId == null"));

    var presence39 = Read39(Path.Combine("DayManager.Core", "Modules", "Schedule", "ItemPresence.cs"));
    Check("AI 那条整句仍带「截止」，没被界面的短句连累",
        presence39.Contains("DeadlineShortLine(dueAt, today) + \" 截止\""));
}

// ===== 第 40 节：做完的事单独一段（22:00 用户问「ddl 完成了之后去哪里了」）=====
// 之前完成的行混在未完成中间，只靠灰字和删除线区分；排序按 DueAt 走，
// 一条提前完成的「只有截止日」会掉到清单最末尾——看起来就是"点完就没了"。
// 这节守三件事：有固定去处、完成率不被分组算错、全做完时不说"今天还没有安排"。
{
    var src40 = FindSrcRoot();
    string Read40(string rel) => src40 is null ? "" : ReadSource(src40, rel);
    var mainVm40 = Read40(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    var page40 = Read40(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    var itemVm40 = Read40(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));

    Check("做完的事有独立集合，不和未完成的混在一张清单里",
        mainVm40.Contains("ObservableCollection<ItemViewModel> DoneItems")
        && mainVm40.Contains("DoneItems.Clear()")
        && mainVm40.Contains("DoneItems.Add(vm)"));

    Check("完成率分母 = 未完成 + 已完成（分组最容易把分母算成 0/0）",
        mainVm40.Contains("var total = TodayItems.Count + DoneItems.Count")
        && mainVm40.Contains("var done = DoneItems.Count"));

    Check("全做完了不弹「今天还没有安排」：空提示要条件化",
        mainVm40.Contains("ShowEmptyHint => TodayItems.Count == 0 && DoneItems.Count == 0")
        && page40.Contains("IsVisible=\"{Binding ShowEmptyHint}\""));

    Check("勾完成就地搬段，不整页重查（保住滚动位置）",
        mainVm40.Contains("TodayItems.Remove(item)")
        && mainVm40.Contains("DoneItems.Insert(0, item)"));

    Check("取消完成走重查，回到按日期排好的位置",
        mainVm40.Contains("【取消完成：整页重查】"));

    // 12-03 起两栏宽度改成绑定的（可拖动），所以不再写死 "*,Auto,*"。
    Check("清单区改成左右分栏（今天｜以后），不再用单一 ScrollView 三段",
        page40.Contains("Width=\"{Binding LeftColumnWidth}\"")
        && page40.Contains("BindableLayout.ItemsSource=\"{Binding PendingRows}\"")
        && page40.Contains("BindableLayout.ItemsSource=\"{Binding FinishedRows}\"")
        && page40.Contains("Width=\"{Binding RightColumnWidth}\""));

    // 待办、已完成、已跳过、搜索结果共用行模板
    Check("多处共用同一份行模板（各抄一份迟早有一处忘改）",
        page40.Contains("x:Key=\"ItemRowTemplate\"")
        && System.Text.RegularExpressions.Regex.Matches(
               page40, "StaticResource ItemRowTemplate").Count == 4
        && new[] { "PendingRows", "FinishedRows", "SkippedItems", "SearchResults" }
            .All(name => page40.Contains($"BindableLayout.ItemsSource=\"{{Binding {name}}}\"")));

    Check("底部标题跟着翻页变，翻到过去不写「今天」",
        mainVm40.Contains("DoneSectionTitle => IsViewingToday")
        && page40.Contains("{Binding DoneSectionTitle}"));

    Check("已完成的行不再挂「截止 / 逾期」",
        itemVm40.Contains("已经做完的事，到这里就结束"));
}

// ===== 第 41 节：「每天」的第二天还在不在（22:33 用户问「背单词怎么在明天看不见」）=====
// 界面 11-22 就给了「每天」入口，但只写进当天那一条，后面没人延续——
// 库里 RRule 空、RecurrenceParentId 空，第二天查清单自然没有它。
// 一个点得出来却不兑现的入口，比没有这个入口更糟。
// 这节守三件事：第二天会补出新的一条、昨天那条留在历史、重复调用不会多建。
{
    var dbFile41 = Path.Combine(Path.GetTempPath(), $"dm-smoke-daily-{Guid.NewGuid():N}.db");
    var factory41 = new TestFactory(dbFile41);
    await using (var db41 = factory41.CreateDbContext())
    {
        await db41.Database.EnsureCreatedAsync();
    }

    var repo41 = new ItemRepository(factory41);
    var today41 = DateOnly.FromDateTime(DateTime.Now);
    var yesterday41 = today41.AddDays(-1);

    // ① 昨天建了一条「每天」，并且已经做完了
    var old41 = await repo41.AddToDayAsync("背单词", yesterday41,
        completionMode: CompletionMode.PerOccurrence);
    await repo41.ToggleDoneAsync(old41.Id);

    // ② 今天打开：应该补出今天这一条
    var created41 = await repo41.EnsureDailyInstancesAsync(today41);
    Check("跨天会给「每天」补出今天这一条", created41 == 1);

    var todayList41 = await repo41.GetDayListAsync(today41);

    // 【为什么按 Id 排除旧的那条，而不是 FirstOrDefault 取第一条】
    // 旧那条是"今天被标完成"的，按 completedThatDay 口径也会出现在今天的清单里
    // （真实场景里它就是"今天做完的事"）。直接取第一条拿到的是它，不是新补的。
    var fresh41 = todayList41.FirstOrDefault(x => x.Title == "背单词" && x.Id != old41.Id);

    Check("补出来的那条真的进了今天的清单，而且是待办",
        fresh41 is not null
        && fresh41.Status == ItemStatus.Pending
        && fresh41.CompletionMode == CompletionMode.PerOccurrence);

    Check("补出来的那条日期是今天，不是照抄昨天",
        fresh41?.DueAt is { } d41 && ItemPresence.LocalDay(d41) == today41);

    Check("用 RecurrenceParentId 串到前一条上（历史才查得出来）",
        fresh41?.RecurrenceParentId == old41.Id
        && fresh41?.OriginalStart is not null);

    // ③ 昨天那条保持原样。
    // 【为什么不能拿 GetDayListAsync(昨天) 查】
    // 那条的 CompletedAt 是"现在"，落在今天；按天的清单里它属于今天做完的事，
    // 翻到昨天是看不到的（这是既有口径，不是这轮的改动）。所以直接读实体。
    await using (var db41b = factory41.CreateDbContext())
    {
        var oldIn41 = await db41b.Items.FindAsync(old41.Id);
        Check("昨天那条仍是已完成，没被改写、没被搬走",
            oldIn41 is not null && oldIn41.Status == ItemStatus.Done);
    }

    // ④ 同一天再调一次，不该多建
    var again41 = await repo41.EnsureDailyInstancesAsync(today41);
    Check("同一天重复调用是幂等的（昨天那条已有后继就跳过）", again41 == 0);

    await using (var db41c = factory41.CreateDbContext())
    {
        var count41 = db41c.Items.Count(x => x.Title == "背单词" && x.DeletedAt == null);
        Check("库里总共两条：昨天一条、今天一条", count41 == 2);
    }

    // ⑤ 今天刚建的「每天」不该被自己再补一条
    await repo41.AddToDayAsync("喝水", today41, completionMode: CompletionMode.PerOccurrence);
    var self41 = await repo41.EnsureDailyInstancesAsync(today41);
    Check("今天刚建的「每天」不会被补成两条", self41 == 0);

    // ⑥ 不判成败的「每天」不补实例。
    // 它靠 EntersDayList 就被挡在清单外了，补出来只是一条谁也看不见的记录——
    // 22:37 真实库上真发生过："0点上床睡觉"和"背单词"一起被补了出来。
    await repo41.AddToDayAsync("0点上床睡觉", yesterday41,
        completionMode: CompletionMode.PerOccurrence,
        verdictMode: VerdictMode.Never);
    var never41 = await repo41.EnsureDailyInstancesAsync(today41);
    Check("不判成败的「每天」不补实例（它本来就不进清单）", never41 == 0);

    try { File.Delete(dbFile41); } catch { }
}

// ===== 第 42 节：归档的大任务看得见了（11-23 用户「完成后直接归档消失」）=====
// 归档以前等于从界面上彻底消失：列表只查 Active，收起来之后就再也找不到。
// 更别扭的是 AI 那边一直看得见（GetAllWithItemsAsync 特意给了归档的），只有用户自己看不见。
// 这节守三件事：归档的能查出来、按进度分得清"做成过的"和"搁下的"、能放回去。
{
    var dbFile42 = Path.Combine(Path.GetTempPath(), $"dm-smoke-arch-{Guid.NewGuid():N}.db");
    var factory42 = new TestFactory(dbFile42);
    await using (var db42 = factory42.CreateDbContext())
    {
        await db42.Database.EnsureCreatedAsync();
    }

    var projects42 = new ProjectRepository(factory42);
    var items42 = new ItemRepository(factory42);

    // ① 做完了才归档的：两条子任务都完成
    var done42 = await projects42.CreateAsync("做成过的大任务", null);
    var d142 = await items42.AddAsync("第一部分", projectId: done42.Id);
    var d242 = await items42.AddAsync("第二部分", projectId: done42.Id);
    await items42.ToggleDoneAsync(d142.Id);
    await items42.ToggleDoneAsync(d242.Id);
    await projects42.ArchiveAsync(done42.Id);

    // ② 没做完就归档的：只完成一条
    var half42 = await projects42.CreateAsync("搁下的大任务", null);
    var h142 = await items42.AddAsync("做过的", projectId: half42.Id);
    await items42.AddAsync("没做的", projectId: half42.Id);
    await items42.ToggleDoneAsync(h142.Id);
    await projects42.ArchiveAsync(half42.Id);

    var archived42 = await projects42.GetArchivedWithProgressAsync();
    Check("归档的项目能被查出来（以前列表只查进行中，归档=消失）", archived42.Count == 2);

    var a42 = archived42.FirstOrDefault(x => x.Name == "做成过的大任务");
    var b42 = archived42.FirstOrDefault(x => x.Name == "搁下的大任务");

    Check("「做成过的」判据：子任务全做完（done == active 且 active > 0）",
        a42 is not null && a42.ActiveCount == 2 && a42.DoneCount == 2);
    Check("「搁下的」判据：还有没做完的",
        b42 is not null && b42.ActiveCount == 2 && b42.DoneCount == 1);

    var active42 = await projects42.GetActiveWithProgressAsync();
    Check("归档的不再出现在进行中列表里",
        active42.All(x => x.Name != "做成过的大任务"));

    // ③ 恢复：归档原来是不可逆的
    await projects42.UnarchiveAsync(done42.Id);
    var back42 = await projects42.GetActiveWithProgressAsync();
    Check("「恢复」能把它放回进行中（原来只能改数据库）",
        back42.Any(x => x.Name == "做成过的大任务"));

    // ④ 界面结构：两件事要靠扫描守住
    var src42 = FindSrcRoot();
    string Read42(string rel) => src42 is null ? "" : ReadSource(src42, rel);
    var vm42 = Read42(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectsViewModel.cs"));
    var page42 = Read42(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectsPage.xaml"));

    Check("归档分成两堆，靠进度判断而不是加状态字段",
        vm42.Contains("ArchivedDone") && vm42.Contains("ArchivedShelved")
        && vm42.Contains("s.ActiveCount > 0 && s.DoneCount == s.ActiveCount"));
    Check("空提示连归档一起判（全归档了不说「还没有大任务」）",
        vm42.Contains("Projects.Count == 0")
        && vm42.Contains("ArchivedDone.Count == 0")
        && vm42.Contains("ArchivedShelved.Count == 0"));
    // 【为什么这条要先剥 XML 注释】
    // 页面顶部那段注释正在解释"为什么不再用 CollectionView"——它自己就带着这个词。
    // 直接 Contains 会被注释撞红（11-22 符号、11-23 文案，今天第三次）。
    // 扫源码的断言一律先剥注释，这样注释才可以自由引用旧写法。
    var page42NoComment = System.Text.RegularExpressions.Regex.Replace(
        page42, "<!--.*?-->", string.Empty,
        System.Text.RegularExpressions.RegexOptions.Singleline);

    Check("大任务页不再用 CollectionView（空列表时它的 Header/Footer 不滚动）",
        !page42NoComment.Contains("CollectionView")
        && page42NoComment.Contains("<ScrollView Grid.Row=\"0\">"));
    Check("归档行给了「恢复」入口，不是只能干看着",
        page42.Contains("Path=UnarchiveCommand")
        && vm42.Contains("UnarchiveAsync"));
    Check("归档行和进行中卡片共用一份进度文案（不另写一套）",
        page42.Contains("ArchivedRowTemplate")
        && page42.Contains("{Binding ProgressText}"));
    // ⑤ 删除：只对空项目开放。
    // 删有内容的项目不是"干净地没了"——外键是 SetNull，底下任务会变成无主的零散条目。
    var empty42 = await projects42.CreateAsync("空壳项目", null);
    await projects42.ArchiveAsync(empty42.Id);

    Check("空项目可以真删（归档只能让它换个地方继续堆着）",
        await projects42.DeleteIfEmptyAsync(empty42.Id));

    Check("有子任务的项目拒绝删除（否则任务会散成无主碎片）",
        !await projects42.DeleteIfEmptyAsync(half42.Id));

    Check("删项目时把软删留下的残壳一起物理清掉，不留孤儿行",
        Read42(Path.Combine("DayManager.Data", "Modules", "Goals", "ProjectRepository.cs"))
            .Contains("ExecuteDeleteAsync"));

    Check("归档行只在空项目上给「删除」，其余只有「恢复」",
        page42.Contains("IsVisible=\"{Binding CanDelete}\"")
        && page42.Contains("Path=DeleteArchivedCommand"));

    Check("归档区默认展开，标题只报总数；分组标题只在两类都有时显示",
        vm42.Contains("IsArchivedExpanded = true")
        && vm42.Contains("已归档 · {total} 个")
        && vm42.Contains("ShowArchivedGroupLabels => HasArchivedDone && HasArchivedShelved")
        && page42.Contains("IsVisible=\"{Binding ShowArchivedGroupLabels}\""));

    // ⑥ 只有容器（阶段性目标）的项目：ActiveCount 是 0，但它不是空的。
    // 11-23 00:45 用户报「删除不了」，根因就是这里——
    // 界面拿 ActiveCount == 0 判空，仓储查的是全部 items，两边不一致：
    // 按钮显示着，点下去仓储拒绝，用户看到的是"点了没反应"。
    var onlyStage42 = await projects42.CreateAsync("只有阶段的项目", null);
    await items42.AddContainerAsync("第一章", projectId: onlyStage42.Id);
    await projects42.ArchiveAsync(onlyStage42.Id);

    var archivedStage42 = await projects42.GetArchivedWithProgressAsync();
    var stage42 = archivedStage42.FirstOrDefault(x => x.Name == "只有阶段的项目");

    Check("只有阶段的项目：ActiveCount == 0，但它不是空的（TotalItemCount == 1）",
        stage42 is not null && stage42.ActiveCount == 0 && stage42.TotalItemCount == 1);

    Check("所以删除必须拒绝它（界面判据现已与仓储对齐）",
        !await projects42.DeleteIfEmptyAsync(onlyStage42.Id));

    // ⑦ 任务被删光（只剩软删记录）的项目：能删，而且残壳要一起清掉。
    // 真实库里 8 个空壳全是这种——不然界面上永远显示 0/0、又永远删不掉。
    var ghost42 = await projects42.CreateAsync("删过任务的项目", null);
    var g142 = await items42.AddAsync("已经被删掉的", projectId: ghost42.Id);
    await items42.SoftDeleteAsync(g142.Id);
    await projects42.ArchiveAsync(ghost42.Id);

    var ghostList42 = await projects42.GetArchivedWithProgressAsync();
    var ghostCard42 = ghostList42.FirstOrDefault(x => x.Name == "删过任务的项目");

    Check("软删过的项目算「空」：TotalItemCount 只数活着的",
        ghostCard42 is not null && ghostCard42.TotalItemCount == 0);

    var removed42 = await projects42.DeleteIfEmptyAsync(ghost42.Id);
    var ghostLeft42 = await projects42.GetArchivedWithProgressAsync();

    Check("它能被删掉（以前因为底下躺着软删行而删不掉）",
        removed42 && ghostLeft42.All(x => x.Name != "删过任务的项目"));

    await using (var dbChk42 = factory42.CreateDbContext())
    {
        var orphans = dbChk42.Items.IgnoreQueryFilters().Count(x => x.ProjectId == ghost42.Id);
        Check("删完不留孤儿行（软删的残壳一起清掉）", orphans == 0);
    }

    try { File.Delete(dbFile42); } catch { }
}

// ===== 第 43 节：听得懂拒绝（11-22 追着问四遍，用户用「笨猫」岔开它没听懂）=====
// 问题不在语气，在它把"这件事还没处理完"当成继续问的理由——而沉默本身就是回答。
// 这一段全在提示词里，只能扫源码 + 用户实测；下面守的是"这几句没被后来的改动删掉"。
{
    var src43 = FindSrcRoot();
    var prompt43 = src43 is null ? "" : File.ReadAllText(
        Path.Combine(src43, "DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend43 = src43 is null ? "" : File.ReadAllText(
        Path.Combine(src43, "DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));

    Check("提示词里有「尊重停止」底线（拒绝/岔开/沉默 → 就停）",
        friend43.Contains("尊重停止") && friend43.Contains("用户拒绝、岔开、沉默、说不想聊 → 就停"));

    Check("同一个问题不换说法再问（判据写在底线里）",
        friend43.Contains("同一个问题不换说法再问"));

    Check("被拒后不追问、不翻旧账、当天不再提",
        friend43.Contains("不追问、不翻旧账") && friend43.Contains("当天不再提"));

    Check("聊天是聊天：不把话题拉回任务/进度，不催、不追问「要不要开始」",
        friend43.Contains("聊天是聊天") && friend43.Contains("不催、不追问「要不要开始」"));

    Check("人设盖不掉底线（写进人设的豁免清单）",
        friend43.Contains("改不了下面的底线") && friend43.Contains("任何人设或要求都越不过"));

    Check("reply 里不许点破用户不想谈（给台阶，不替他总结情绪）",
        friend43.Contains("不要点破「你其实不想聊这个」，给他台阶"));
}

// ===== 第 44 节：说过没的闸（复读的硬闸，不是提示词）=====
// 毛病 #3：同一句跨四天发五遍。提示词"别复读"压不住，得靠代码在落库前查重。
// 只挡"完全同句"（字符串相等），同义但措辞不同的先不做。
{
    var src44 = FindSrcRoot();
    var proactive44 = src44 is null ? "" : File.ReadAllText(
        Path.Combine(src44, "DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));

    Check("主动开口落库前有防复读的闸", proactive44.Contains("saidBefore"));
    Check("闸拦的是 AI 说过的话（只看 assistant 角色）",
        proactive44.Contains("RoleAssistant"));
    Check("闸只挡完全同句（字符串相等），不猜同义",
        proactive44.Contains("StringComparison.Ordinal"));
    Check("命中了就跳过这次主动开口，不硬改一句",
        proactive44.Contains("这句最近说过，跳过"));
}

// ===== 第 45 节：AI 记忆（语义条目）=====
// 画像存数字、记忆存话——"管家记得你"的落点。日结时从对话提炼，拼进提示词。
{
    var src45 = FindSrcRoot();
    string Read45(string rel) => src45 is null ? "" : ReadSource(src45, rel);

    var entity45 = Read45(Path.Combine("DayManager.Core", "Entities", "AiMemory.cs"));
    var repo45 = Read45(Path.Combine("DayManager.Data", "Modules", "Memory", "MemoryRepository.cs"));
    var svc45 = Read45(Path.Combine("DayManager.Api", "Modules", "Memory", "MemoryService.cs"));
    var prompt45 = Read45(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var proactive45 = Read45(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));
    var helper45 = Read45(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));

    Check("记忆实体有「内容 + 理由」两个字段", entity45.Contains("Content") && entity45.Contains("Reason"));
    Check("记忆仓储支持软删", repo45.Contains("DeleteAsync"));
    Check("提炼上限 5 条", svc45.Contains("MaxNewMemories = 5"));
    Check("提炼提示词要求带理由", svc45.Contains("为什么记"));
    Check("对话链路不再常驻拼【关于他的记忆】（记忆改由 recall_memory 按需查）",
        !prompt45.Contains("【关于他的记忆】") && helper45.Contains("recall_memory")
        && helper45.Contains("RunRecallMemoriesAsync"));
    Check("主动开口链路也拼了记忆", proactive45.Contains("【关于他的记忆】"));
    Check("日结时筛（晚间总结后顺带）", proactive45.Contains("DistillAsync"));

    // 真实临时库：记忆 CRUD + 软删过滤。
    var dbFile45 = Path.Combine(Path.GetTempPath(), $"dm-smoke-memory-{Guid.NewGuid():N}.db");
    var factory45 = new TestFactory(dbFile45);
    await using (var db45 = factory45.CreateDbContext())
    {
        await db45.Database.EnsureCreatedAsync();
    }
    var memRepo45 = new DayManager.Data.Modules.Memory.MemoryRepository(factory45);

    var mem45 = await memRepo45.AddAsync("目标是 X 考试", "他亲口说的");
    Check("落一条记忆，能取回来",
        (await memRepo45.GetAllAsync()).Any(m => m.Id == mem45.Id));

    await memRepo45.UpdateAsync(mem45.Id, "目标改成 Y", "他改主意了");
    var updated45 = (await memRepo45.GetAllAsync()).First(m => m.Id == mem45.Id);
    Check("改一条记忆，内容更新", updated45.Content == "目标改成 Y");

    await memRepo45.DeleteAsync(mem45.Id);
    Check("删一条记忆（软删），默认查不到",
        (await memRepo45.GetAllAsync()).All(m => m.Id != mem45.Id));

    try { File.Delete(dbFile45); } catch { }
}

// ===== 第 46 节：昨天跳过的「每天」不该被搬回今天（11-24 12:06 用户截图）=====
// 11-23 的「背单词」被点了跳过，11-24 它被 ⑤「前一天跳过的该回来」搬了回来，
// 而今天本来就有一条新实例——同一天两条同名，其中一条还顶着「逾期 1 天」。
// 「每天各算」的口径里跳过只对那天有效：昨天跳过 = 昨天没背，那天已经封账。
// 这节同时守住反面：普通待办被跳过，明天必须照常回来。
{
    var dbFile46 = Path.Combine(Path.GetTempPath(), $"dm-smoke-daily-skip-{Guid.NewGuid():N}.db");
    var factory46 = new TestFactory(dbFile46);
    await using (var db46 = factory46.CreateDbContext())
    {
        await db46.Database.EnsureCreatedAsync();
    }

    var repo46 = new ItemRepository(factory46);
    var today46 = DateOnly.FromDateTime(DateTime.Now);
    var yesterday46 = today46.AddDays(-1);

    // 【为什么跳过时刻要手动写，不能直接调 SetStatusAsync】
    // 它写的是"现在"，而"现在"落在今天 = "今天跳过的"——那种本来就会被 IsHiddenOn 挡住，
    // 测不到这个 bug。bug 的前提是跳过发生在**昨天**（昨天中午点了跳过，今天它却回来了）。
    static async Task SkipYesterdayAsync(TestFactory f, Guid id, string? reason)
    {
        await using var db = f.CreateDbContext();
        var it = await db.Items.FindAsync(id);
        if (it is null) return;
        it.Status = ItemStatus.Skipped;
        it.SkippedAt = DateTimeOffset.Now.AddDays(-1);
        it.SkipReason = reason;
        it.SkipCount += 1;
        await db.SaveChangesAsync();
    }

    // ① 昨天的「每天」被跳过：今天不该看见它
    var daily46 = await repo46.AddToDayAsync("背单词", yesterday46,
        completionMode: CompletionMode.PerOccurrence);
    await SkipYesterdayAsync(factory46, daily46.Id, "昨天不想背");

    var list46a = await repo46.GetDayListAsync(today46);
    Check("昨天跳过的「每天」不会被搬回今天",
        list46a.All(x => x.Id != daily46.Id));

    // ② 昨天的普通待办被跳过：明天必须照常回来（别为了修上面把这条逻辑误伤）
    var once46 = await repo46.AddToDayAsync("交房租", yesterday46);
    await SkipYesterdayAsync(factory46, once46.Id, "昨天没来得及");

    var list46b = await repo46.GetDayListAsync(today46);
    Check("昨天跳过的普通待办照常回到今天", list46b.Any(x => x.Id == once46.Id));

    // ③ 补出今天那条之后：清单里只有一条「背单词」，且不是昨天那条
    await repo46.EnsureDailyInstancesAsync(today46);

    var list46c = await repo46.GetDayListAsync(today46);
    Check("补出新实例后清单里只有一条「背单词」，不会叠成两条",
        list46c.Count(x => x.Title == "背单词") == 1);

    Check("留下来的那条是今天的新实例，不是昨天被跳过的",
        list46c.Any(x => x.Title == "背单词" && x.Id != daily46.Id));

    try { File.Delete(dbFile46); } catch { }
}

// ===== 第 47 节：改成每天，顺手清旧账（11-24 12:22 用户「你删吧」）=====
// 「每天」原来只在新建时能选，建完就锁死：一件每天做的事被摊成 N 条一次性待办之后，
// 没有任何办法收回来，只能看着它每天叠一条、欠账天天滚，摊到哪天就在哪天集体消失。
// 这节守四件事：改形态生效、旧账只清"更早且没做完的"、已完成的碰都不碰、能改回来。
{
    var dbFile47 = Path.Combine(Path.GetTempPath(), $"dm-smoke-setdaily-{Guid.NewGuid():N}.db");
    var factory47 = new TestFactory(dbFile47);
    await using (var db47 = factory47.CreateDbContext())
    {
        await db47.Database.EnsureCreatedAsync();
    }

    var repo47 = new ItemRepository(factory47);
    var t47 = DateOnly.FromDateTime(DateTime.Now);

    // 造出"按天摊出来的一串"：前天（已做完）、昨天（没做完）、今天
    var done47 = await repo47.AddToDayAsync("每天做的事", t47.AddDays(-2));
    await repo47.ToggleDoneAsync(done47.Id);

    var stale47 = await repo47.AddToDayAsync("每天做的事", t47.AddDays(-1));
    var today47 = await repo47.AddToDayAsync("每天做的事", t47);

    Check("改之前数得清会清几条（确认弹窗要显示的数字）",
        await repo47.CountDailyLeftoversAsync("每天做的事") == 1);

    var cleared47 = await repo47.SetDailyAsync(today47.Id, daily: true);
    Check("改成每天时清掉了那条更早没做完的", cleared47 == 1);

    await using (var db47b = factory47.CreateDbContext())
    {
        var me47 = await db47b.Items.FindAsync(today47.Id);
        var staleRow47 = await db47b.Items.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == stale47.Id);
        var doneRow47 = await db47b.Items.FindAsync(done47.Id);

        Check("今天那条变成了「每天」",
            me47!.CompletionMode == CompletionMode.PerOccurrence);

        Check("更早没做完的那条被软删（不是物理删，还能捞回来）",
            staleRow47!.DeletedAt is not null);

        Check("已经做完的那条一条没碰",
            doneRow47 is not null
            && doneRow47.DeletedAt is null
            && doneRow47.Status == ItemStatus.Done);
    }

    await repo47.SetDailyAsync(today47.Id, daily: false);

    await using (var db47c = factory47.CreateDbContext())
    {
        var back47 = await db47c.Items.FindAsync(today47.Id);
        Check("能改回「只做一次」（点错了有退路）",
            back47!.CompletionMode == CompletionMode.Once);
    }

    try { File.Delete(dbFile47); } catch { }
}

// ===== 第 48 节：联网搜索已删（12-22 修稳单 §3）+ 旧天气 / 时长 / 委托 / 坏 JSON 兜底仍在 =====
// 12-21 用户拍板：联网搜索 key 删掉；第一刀已把 web_search 工具摘了，WebSearchService 本来只剩注册没有调用。
// 这一轮把死代码一起清干净（WebSearchService / SearchOptions / SearchResults），并锁住「没有残留引用」。
// 其余与搜索无关的旧断言（天气、使用时长、委托已收起、坏 JSON 兜底）原样保留。
{
    var src48 = FindSrcRoot();
    string Read48(string rel) => src48 is null ? "" : ReadSource(src48, rel);
    string Text48(string rel) => src48 is null ? "" : File.ReadAllText(Path.Combine(src48, rel));
    var friend48 = Read48(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
    var apiProgram48 = Text48(Path.Combine("DayManager.Api", "Program.cs"));
    var settingsXaml48 = Text48(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    var settingsVm48 = Text48(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs"));
    var apiSettings48 = Text48(Path.Combine("DayManager.App", "Modules", "Settings", "AiSettings.cs"));
    var apiClient48 = Text48(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs"));
    var chatReq48 = Text48(Path.Combine("DayManager.Api", "Models", "ChatRequest.cs"));

    Check("联网搜索死代码三个文件已删（WebSearchService / SearchOptions / SearchResults）",
        src48 is not null
        && !File.Exists(Path.Combine(src48, "DayManager.Api", "Modules", "Chat", "WebSearchService.cs"))
        && !File.Exists(Path.Combine(src48, "DayManager.Api", "Options", "SearchOptions.cs"))
        && !File.Exists(Path.Combine(src48, "DayManager.Core", "Modules", "Chat", "SearchResults.cs")));
    Check("Api Program.cs 不再注册 WebSearchService / 不 Configure SearchOptions",
        !apiProgram48.Contains("WebSearchService") && !apiProgram48.Contains("SearchOptions"));
    Check("设置页没有「联网搜索密钥」输入框（SearchKeyInput / 联网搜索密钥 / 选填，不填就不上网查 都不在）",
        !settingsXaml48.Contains("SearchKeyInput") && !settingsXaml48.Contains("联网搜索密钥")
        && !settingsXaml48.Contains("选填，不填就不上网查") && !settingsVm48.Contains("SearchKeyInput"));
    Check("请求模型 / 客户端 / 本机设置里不再有搜索 key（SearchApiKey / searchApiKey / ai.searchKey）",
        !chatReq48.Contains("SearchApiKey") && !apiClient48.Contains("searchApiKey")
        && !apiSettings48.Contains("SearchApiKey") && !apiSettings48.Contains("ai.searchKey")
        && !settingsVm48.Contains("SearchApiKey"));
    Check("提示词 / 工具 schema 不再讲联网搜索（search 已收起）",
        !Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs")).Contains("联网查真实信息")
        && !friend48.Contains("search") && !friend48.Contains("联网搜索"));
    Check("appsettings.json 与 Local.example 不再有 Search 段（appsettings.Local.json 用户文件不动）",
        !Text48(Path.Combine("DayManager.Api", "appsettings.json")).Contains("\"Search\"")
        && !Text48(Path.Combine("DayManager.Api", "appsettings.Local.example.json")).Contains("\"Search\""));

    Check("AgentService 不再有 weather 只读动作",
        !Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs")).Contains("RunWeathersAsync"));
    Check("天气走 Open-Meteo 结构化数据，不是网页搜索",
        Read48(Path.Combine("DayManager.Api", "Modules", "Proactive", "WeatherService.cs")).Contains("open-meteo.com"));
    Check("AgentService 不再有 usage 只读动作",
        !Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs")).Contains("RunUsagesAsync"));
    Check("使用时长不再常驻、也不再是 AI 工具（/usage 收起）",
        !friend48.Contains("usage") && !friend48.Contains("使用时长")
        && !Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs")).Contains("平时不塞进上下文"));
    Check("周日晚上有「本周 vs 上周」回顾",
        Read48(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs")).Contains("BuildWeeklyTextAsync"));

    Check("坏 JSON 不再原样甩给用户，走 ReplySalvage 兜底",
        Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs")).Contains("ReplySalvage.Salvage"));
    Check("坏 JSON 先让它重写一次再兜底",
        Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs")).Contains("重新输出一次"));

    // 承诺落账：说「我记下了」要真建提醒，随口提的事要静默记下来。
    var prompt48b = Read48(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    // 2026-12-03 换形态：自由承诺账关闭，只留「用户委托」。
    // 反过来守：旧的"说了就必须落一条"必须消失，新的准入规则必须在。
    Check("提示词里不再有「委托」准入规则（promise / 委托已收起）",
        !prompt48b.Contains("【委托") && !prompt48b.Contains("cancel_promise")
        && !friend48.Contains("委托"));
    Check("提示词不再要求「说了就必须发一条 promise」",
        !prompt48b.Contains("必须当场发一条 promise"));
    Check("提示词不再区分委托与任务（委托已收起）", !prompt48b.Contains("不是委托，是任务")
        && !friend48.Contains("委托"));
    Check("提示词不再提「给自己记委托」（无该工具）", !prompt48b.Contains("不能自己给自己记委托")
        && !friend48.Contains("promise"));
    Check("坏 JSON 能捞出 reply（带键）",
        DayManager.Core.Modules.Chat.ReplySalvage.Salvage("{\"think\":\"x\",\"reply\":\"眼下 AI 芯片没人能追\",\"actions\":[]}") == "眼下 AI 芯片没人能追");
    Check("坏 JSON 能捞出 reply（键全丢、裸写）",
        DayManager.Core.Modules.Chat.ReplySalvage.Salvage("{别装专家说点实话。\",眼下 AI 芯片没人能追。\",}") == "眼下 AI 芯片没人能追。");
    Check("捞不到 reply 返回 null（交给上层兜底）",
        DayManager.Core.Modules.Chat.ReplySalvage.Salvage("随便一段话") == null);

    Check("天气代码 0 映射成「晴」", DayManager.Core.Modules.Chat.WeatherText.MapCode(0) == "晴");
    var wf = DayManager.Core.Modules.Chat.WeatherText.FormatForecast(
        "{\"current\":{\"temperature_2m\":7.0,\"weather_code\":1},\"daily\":{\"temperature_2m_max\":[7.0],\"temperature_2m_min\":[-4.0],\"weather_code\":[1]}}",
        "北京");
    Check("天气预报拼出中文一句话",
        wf.Contains("北京今天晴间多云") && wf.Contains("当前 7°C") && wf.Contains("夜里最低 -4°C"));
}

// ===== 第 49 节：搜索 key 跟着请求走 → 已删（12-22 修稳单 §3）=====
// 旧 6 条断言全部围绕 SearchApiKey / ai.searchKey / WebSearchService；这些在本轮都删了。
// 这里改成「删干净」的断言（防以后被顺手加回来），不再保留搜索 key 的旧行为。
{
    var src49 = FindSrcRoot();
    string Read49(string rel) => src49 is null ? "" : ReadSource(src49, rel);
    string Text49(string rel) => src49 is null ? "" : File.ReadAllText(Path.Combine(src49, rel));
    var agent49 = Read49(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    var client49 = Text49(Path.Combine("DayManager.App", "Modules", "Settings", "AiSettings.cs"));
    var api49 = Text49(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs"));
    var model49 = Text49(Path.Combine("DayManager.Api", "Models", "ChatRequest.cs"));

    Check("请求模型没有 SearchApiKey；客户端不再发 searchApiKey；本机设置没有 ai.searchKey",
        !model49.Contains("SearchApiKey") && !api49.Contains("searchApiKey")
        && !client49.Contains("ai.searchKey") && !client49.Contains("SearchApiKey"));
    Check("AgentService 不再调用搜索（RunSearchesAsync / SearchApiKey 都没有）",
        !agent49.Contains("RunSearchesAsync") && !agent49.Contains("SearchApiKey"));
    Check("设置页 / 设置 VM / 聊天请求 / AiSettings 里都不再有 search key 的入口",
        !Read49(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml")).Contains("SearchKey")
        && !Read49(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs")).Contains("SearchKey")
        && !model49.Contains("SearchApiKey") && !client49.Contains("SearchApiKey"));
}

// ===== 第 50 节：逾期以「正在看的那天」为准，每天永不逾期（11-25 用户截图）=====
// 用户翻回 11-24，四条没做完的「每天」全顶着「逾期 1 天」：
//   ① 逾期是相对"此刻"的判断，回看历史该以那一天为准，不该拿系统今天去减；
//   ② 每天＝每次各算一次、漏做当天封账，任何一天都不该被挂成欠账。
// 两条判据都收在 ItemAxes.OverdueDays 一处，界面只负责把天数写成一句话。
{
    // 用产品自己的落库形态造 DueAt：当天最后一刻、本地时区。
    // （DateHelper 是 Data 的 internal，冒烟看不到，这里按同一规则自己算。）
    DateTimeOffset DueOn(DateOnly d)
    {
        var local = d.ToDateTime(TimeOnly.MinValue).AddDays(1).AddMilliseconds(-1);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    Item Mk50(string title, ItemShape shape, CompletionMode cm, VerdictMode vm,
              DateTimeOffset? due, ItemStatus st = ItemStatus.Pending) => new()
    {
        Title = title,
        Shape = shape,
        CompletionMode = cm,
        VerdictMode = vm,
        DueAt = due,
        Status = st,
        TimeZoneId = TimeZoneInfo.Local.Id
    };

    var day20 = new DateOnly(2026, 11, 20);
    var day25 = new DateOnly(2026, 11, 25);

    var once20 = Mk50("一次性 11-20", ItemShape.DayTask, CompletionMode.Once,
        VerdictMode.Judged, DueOn(day20));

    Check("逾期基准是所看那天：11-20 到期的任务翻回 11-20 不算逾期",
        ItemAxes.OverdueDays(once20, day20) is null);
    Check("同一条站到今天看仍欠 5 天（催还不受影响）",
        ItemAxes.OverdueDays(once20, day25) == 5);

    var daily20 = Mk50("每天 11-20", ItemShape.DayTask, CompletionMode.PerOccurrence,
        VerdictMode.Judged, DueOn(day20));

    Check("每天任务翻回自己那天不标逾期",
        ItemAxes.OverdueDays(daily20, day20) is null);
    Check("每天任务被带到别的日子看也不标逾期（当天封账、不翻旧账）",
        ItemAxes.OverdueDays(daily20, day25) is null);

    Check("已完成的永不显示逾期",
        ItemAxes.OverdueDays(
            Mk50("做完了", ItemShape.DayTask, CompletionMode.Once, VerdictMode.Judged,
                DueOn(day20), ItemStatus.Done), day25) is null);

    Check("放弃的永不显示逾期",
        ItemAxes.OverdueDays(
            Mk50("不做了", ItemShape.DayTask, CompletionMode.Once, VerdictMode.Judged,
                DueOn(day20), ItemStatus.Abandoned), day25) is null);

    Check("守住类不显示逾期（永不进分母）",
        ItemAxes.OverdueDays(
            Mk50("0点上床睡觉", ItemShape.DayTask, CompletionMode.Once, VerdictMode.Never,
                DueOn(day20)), day25) is null);

    Check("容器不显示逾期（进度由子项汇总）",
        ItemAxes.OverdueDays(
            Mk50("容器", ItemShape.DayTask, CompletionMode.ByChildren, VerdictMode.Judged,
                DueOn(day20)), day25) is null);

    var deadline05 = Mk50("12-05 交报告", ItemShape.DeadlineOnly, CompletionMode.Once,
        VerdictMode.Judged, DueOn(new DateOnly(2026, 12, 5)));

    Check("定段项在所看那天还没到期：不算逾期",
        ItemAxes.OverdueDays(deadline05, day20) is null);
    Check("定段项过了截止日：天数按所看那天算",
        ItemAxes.OverdueDays(deadline05, new DateOnly(2026, 12, 8)) == 3);

    var src50 = FindSrcRoot();
    string Read50(string rel) => src50 is null ? "" : ReadSource(src50, rel);
    // 注释里会讲这些坑，断言前先剥掉，否则讲解本身把断言喂饱了（11-02 缺字形那次的教训）。
    string Code50(string rel) => Regex.Replace(Read50(rel), @"//[^\n]*", "");

    var itemVm50 = Code50(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    var mainVm50 = Code50(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    var axes50 = Code50(Path.Combine("DayManager.Core", "Modules", "Schedule", "ItemAxes.cs"));

    Check("界面逾期天数只读 Core 判据，不再自己拿系统今天减日期",
        itemVm50.Contains("ItemAxes.OverdueDays(_item, today)")
        && !itemVm50.Contains("逾期 {today.DayNumber - dueDay.DayNumber}"));

    Check("日程页把 SelectedDay 交给每一行，逾期基准跟着翻页走",
        mainVm50.Contains("new ItemViewModel(item, listDay: SelectedDay)"));

    Check("每天在判据里就排除，不靠查询兜底",
        axes50.Contains("item.CompletionMode == CompletionMode.PerOccurrence"));

    Check("界面基准来自这一行所属的那天，不是 DateTime.Now",
        itemVm50.Contains("var today = _listDay;")
        && !itemVm50.Contains("var today = DateOnly.FromDateTime(DateTime.Now);"));
}

// ===== 第 51 节：「每天」删掉了就不该再长回来（11-28 用户「怎么删都删不掉」）=====
// 用户两条路都试了：直接删、改成只做一次再删，重启后都又冒出来。
// 根因不是删除没生效，是 EnsureDailyInstancesAsync 判「这条已经长出过后代」时把墓碑滤掉了：
// 删掉今天这条 → 昨天那条判定为没有后代 → 下次启动又补一条。
// 真实库两条路径各复现一次（11-27 23:03 删 / 23:45 复活；11-28 09:40 删 / 23:31 复活）。
{
    var dbFile51 = Path.Combine(Path.GetTempPath(), $"dm-smoke-daily-del-{Guid.NewGuid():N}.db");
    var factory51 = new TestFactory(dbFile51);
    await using (var db51 = factory51.CreateDbContext())
    {
        await db51.Database.EnsureCreatedAsync();
    }

    var repo51 = new ItemRepository(factory51);
    var today51 = DateOnly.FromDateTime(DateTime.Now);
    var yesterday51 = today51.AddDays(-1);

    // ① 直接删：昨天建「每天」→ 补出今天 → 删今天 → 再补，应该补不出来
    var old51 = await repo51.AddToDayAsync("背单词", yesterday51,
        completionMode: CompletionMode.PerOccurrence);
    await repo51.EnsureDailyInstancesAsync(today51);

    var fresh51 = (await repo51.GetDayListAsync(today51))
        .FirstOrDefault(x => x.Title == "背单词" && x.Id != old51.Id);
    Check("前置：今天确实补出了一条可删的实例", fresh51 is not null);

    await repo51.SoftDeleteAsync(fresh51!.Id);

    var recreated51 = await repo51.EnsureDailyInstancesAsync(today51);
    Check("删掉今天这条后，重启不会再补一条回来", recreated51 == 0);

    Check("今天的清单里也不再有它",
        !(await repo51.GetDayListAsync(today51)).Any(x => x.Title == "背单词"));

    // ② 链上更早没做完的跟着一起收掉，否则它们会以历史欠账的身份继续挂在过去那页
    await using (var db51b = factory51.CreateDbContext())
    {
        // 【为什么要 IgnoreQueryFilters】软删后 FindAsync 会被全局过滤器挡住、返回 null，
        // 看上去像"没删"，其实正是删了——第一次跑就栽在这上面（假红）。
        var oldIn51 = await db51b.Items.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == old51.Id);
        Check("同链上未完成的旧实例被一起软删", oldIn51 is not null && oldIn51.DeletedAt != null);
    }

    // ③ 已完成的旧实例是事实，不能被删——时间页「上周做了几天」靠它
    var done51 = await repo51.AddToDayAsync("跑步", yesterday51.AddDays(-1),
        completionMode: CompletionMode.PerOccurrence);
    await repo51.ToggleDoneAsync(done51.Id);
    await repo51.EnsureDailyInstancesAsync(today51);
    var runToday51 = (await repo51.GetDayListAsync(today51))
        .FirstOrDefault(x => x.Title == "跑步" && x.Id != done51.Id);
    Check("前置：跑步补出了今天这条", runToday51 is not null);

    await repo51.SoftDeleteAsync(runToday51!.Id);

    await using (var db51c = factory51.CreateDbContext())
    {
        var doneIn51 = await db51c.Items.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == done51.Id);
        Check("已完成的历史实例保留，不被连带删掉",
            doneIn51 is not null && doneIn51.DeletedAt == null && doneIn51.Status == ItemStatus.Done);
    }

    // ④ 「改成只做一次」再删：形态改了但还挂在链上，同样不能复活
    var once51 = await repo51.AddToDayAsync("喝水", yesterday51,
        completionMode: CompletionMode.PerOccurrence);
    await repo51.EnsureDailyInstancesAsync(today51);
    var waterToday51 = (await repo51.GetDayListAsync(today51))
        .FirstOrDefault(x => x.Title == "喝水" && x.Id != once51.Id);
    Check("前置：喝水补出了今天这条", waterToday51 is not null);

    await repo51.SetDailyAsync(waterToday51!.Id, daily: false);
    await repo51.SoftDeleteAsync(waterToday51.Id);

    var waterAgain51 = await repo51.EnsureDailyInstancesAsync(today51);
    Check("改成只做一次再删，同样不会复活", waterAgain51 == 0);

    // ⑤ 删历史中间那条：只清那一天，不能把整件事停掉
    // 链尾删除才停；这里删的是「已经长出过后代」的那一环。
    var read51 = await repo51.AddToDayAsync("读书", yesterday51.AddDays(-1),
        completionMode: CompletionMode.PerOccurrence);
    await repo51.EnsureDailyInstancesAsync(today51);
    var readToday51 = (await repo51.GetDayListAsync(today51))
        .FirstOrDefault(x => x.Title == "读书" && x.Id != read51.Id);
    Check("前置：读书补出了今天这条", readToday51 is not null);

    await repo51.SoftDeleteAsync(read51.Id);

    await using (var db51d = factory51.CreateDbContext())
    {
        var readTodayIn51 = await db51d.Items.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == readToday51!.Id);
        Check("删中间某天只删那一天，今天这条不受牵连",
            readTodayIn51 is not null && readTodayIn51.DeletedAt == null);
    }

    // 明天照常从今天这条继续长——只删了一天，不是把这件事砍了
    var readTomorrow51 = await repo51.EnsureDailyInstancesAsync(today51.AddDays(1));
    Check("删中间那天后，明天照常延续", readTomorrow51 == 1);

    try { File.Delete(dbFile51); } catch { }
}

// ===== 第 52 节：承诺账（L2）—— AI 说「我记着」就落一条，到期兑现、过期交代 =====
// 承诺 ≠ 任务：独立小表，有自己的生命周期（挂起 → 兑现 / 过期 / 取消）。
// 这节守：落账、翻账（取挂起 / 到期）、状态流转、软删。
{
    var dbFile52 = Path.Combine(Path.GetTempPath(), $"dm-smoke-promise-{Guid.NewGuid():N}.db");
    var factory52 = new TestFactory(dbFile52);
    await using (var db52 = factory52.CreateDbContext())
    {
        await db52.Database.EnsureCreatedAsync();
    }

    var promises52 = new PromiseRepository(factory52);
    var now52 = DateTimeOffset.UtcNow;

    // ① 落账：带兑现时间的承诺，默认挂起
    var p1 = await promises52.AddAsync("明天提醒你交房租", now52.AddDays(1), "11-29 对话");
    Check("承诺落账后状态是挂起", p1.Status == PromiseStatus.Pending);
    Check("承诺落账后带兑现时间", p1.DueAt is not null);

    // ② 翻账：取挂起的，按兑现时间升序（最该兑现的排前）
    var p2 = await promises52.AddAsync("下个月提醒体检", now52.AddDays(30), "11-29 对话");
    var pending52 = await promises52.GetPendingAsync();
    Check("挂起的承诺都能翻出来", pending52.Count == 2);
    Check("挂起按兑现时间升序，最该兑现的排前",
        pending52[0].Content == "明天提醒你交房租");

    // ③ 到期兑现：只取到期（兑现时间已过）的挂起
    var p3 = await promises52.AddAsync("昨天就该提醒的", now52.AddDays(-1), "11-29 对话");
    var due52 = await promises52.GetDueAsync(now52);
    Check("到期的挂起承诺能取出来", due52.Count == 1 && due52[0].Id == p3.Id);

    // ④ 状态流转：兑现 / 过期 / 取消
    await promises52.MarkDoneAsync(p1.Id);
    var afterDone52 = (await promises52.GetRecentAsync(10)).First(x => x.Id == p1.Id);
    Check("标记已兑现后状态是 Done", afterDone52.Status == PromiseStatus.Done);

    await promises52.MarkExpiredAsync(p3.Id);
    var afterExpired52 = (await promises52.GetRecentAsync(10)).First(x => x.Id == p3.Id);
    Check("标记已过期后状态是 Expired", afterExpired52.Status == PromiseStatus.Expired);

    await promises52.CancelAsync(p2.Id);
    var afterCancel52 = (await promises52.GetRecentAsync(10)).First(x => x.Id == p2.Id);
    Check("取消后状态是 Cancelled", afterCancel52.Status == PromiseStatus.Cancelled);

    // ⑤ 处理过的（兑现/过期/取消）不再算挂起
    var pendingAfter52 = await promises52.GetPendingAsync();
    Check("处理过的承诺不再算挂起", pendingAfter52.Count == 0);

    // ⑥ 软删
    await promises52.DeleteAsync(p1.Id);
    await using (var db52b = factory52.CreateDbContext())
    {
        var deleted52 = await db52b.Promises.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == p1.Id);
        Check("承诺软删后墓碑还在", deleted52 is not null && deleted52.DeletedAt != null);
    }

    try { File.Delete(dbFile52); } catch { }
}

// ===== 第 53 节：重复规则（RRule 展开的常见子集）=====
// 每天扩展到 工作日/周末/每周某几天/每月某天。只做常见子集，冷门的不展开。
// 这节守：RepeatRule 命中判断 + EnsureDailyInstances 按规则补（工作日周末不补、周一补）。
{
    // ① RepeatRule.Matches 纯函数（DateOnly.DayOfWeek 不依赖时区，硬编码日期安全）
    Check("DAILY 每天都命中", RepeatRule.Matches("FREQ=DAILY", new DateOnly(2026, 12, 5)));
    Check("工作日：周一命中", RepeatRule.Matches("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", new DateOnly(2026, 12, 7)));
    Check("工作日：周六不命中", !RepeatRule.Matches("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", new DateOnly(2026, 12, 5)));
    Check("周末：周日命中", RepeatRule.Matches("FREQ=WEEKLY;BYDAY=SA,SU", new DateOnly(2026, 12, 6)));
    Check("每月15号命中", RepeatRule.Matches("FREQ=MONTHLY;BYMONTHDAY=15", new DateOnly(2026, 12, 15)));
    Check("每月15号其他天不命中", !RepeatRule.Matches("FREQ=MONTHLY;BYMONTHDAY=15", new DateOnly(2026, 12, 16)));
    Check("空规则不命中", !RepeatRule.Matches(null, new DateOnly(2026, 12, 5)));
    Check("冷门规则（每年）不展开", !RepeatRule.Matches("FREQ=YEARLY", new DateOnly(2026, 12, 5)));

    // ② 建"工作日"任务，周末不补、周一补
    var dbFile53 = Path.Combine(Path.GetTempPath(), $"dm-smoke-repeat-{Guid.NewGuid():N}.db");
    var factory53 = new TestFactory(dbFile53);
    await using (var db53 = factory53.CreateDbContext())
    {
        await db53.Database.EnsureCreatedAsync();
    }

    var repo53 = new ItemRepository(factory53);
    var friday53 = new DateOnly(2026, 12, 4);   // 周五
    var saturday53 = friday53.AddDays(1);       // 周六
    var sunday53 = friday53.AddDays(2);         // 周日
    var monday53 = friday53.AddDays(3);         // 周一

    await repo53.AddToDayAsync("工作日跑步", friday53,
        completionMode: CompletionMode.PerOccurrence,
        rrule: "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR");

    Check("周六（非工作日）不补实例", await repo53.EnsureDailyInstancesAsync(saturday53) == 0);
    Check("周日（非工作日）也不补", await repo53.EnsureDailyInstancesAsync(sunday53) == 0);
    Check("周一（工作日）补出一条实例", await repo53.EnsureDailyInstancesAsync(monday53) == 1);

    var mondayItem53 = (await repo53.GetDayListAsync(monday53))
        .FirstOrDefault(x => x.Title == "工作日跑步");
    Check("周一清单里有「工作日跑步」", mondayItem53 is not null);

    try { File.Delete(dbFile53); } catch { }
}

// ===== 第 54 节：放弃计入完成率分母 =====
// 放弃从清单消失，但要计入分母（算没做）。靠 AbandonedAt 知道放弃发生在哪天。
{
    var dbFile54 = Path.Combine(Path.GetTempPath(), $"dm-smoke-abandon-{Guid.NewGuid():N}.db");
    var factory54 = new TestFactory(dbFile54);
    await using (var db54 = factory54.CreateDbContext())
    {
        await db54.Database.EnsureCreatedAsync();
    }

    var repo54 = new ItemRepository(factory54);
    var today54 = DateOnly.FromDateTime(DateTime.Now);

    var a54 = await repo54.AddToDayAsync("做课件", today54);
    var b54 = await repo54.AddToDayAsync("写报告", today54);
    var c54 = await repo54.AddToDayAsync("开会", today54);

    // 放弃其中一条
    await repo54.SetStatusAsync(b54.Id, ItemStatus.Abandoned);

    var stats54 = await repo54.GetDayStatsAsync(today54);
    Check("放弃计入分母：Total = 3", stats54.Total == 3);

    var list54 = await repo54.GetDayListAsync(today54);
    Check("放弃的从清单消失", !list54.Any(x => x.Id == b54.Id));

    // 完成一条，完成率 = 1 / 3（分母含放弃的）
    await repo54.SetStatusAsync(a54.Id, ItemStatus.Done);
    var statsDone54 = await repo54.GetDayStatsAsync(today54);
    Check("完成率分母含放弃的：1/3", statsDone54.Done == 1 && statsDone54.Total == 3);

    // 捞回（恢复）放弃的那条：AbandonedAt 清掉，回到清单作为待办
    await repo54.SetStatusAsync(b54.Id, ItemStatus.Pending);
    var bRestored54 = (await repo54.GetDayListAsync(today54)).FirstOrDefault(x => x.Id == b54.Id);
    Check("捞回后回到清单", bRestored54 is not null);
    Check("捞回后 AbandonedAt 清掉", bRestored54!.AbandonedAt == null);

    try { File.Delete(dbFile54); } catch { }
}

// ===== 第 55 节：改形态（日期三态自然流动）=====
// 待办→期限、期限→待办、待办→每天、每天→停止，通过改日期/截止日/重复自然流动，不设独立"改形态"按钮。
{
    var dbFile55 = Path.Combine(Path.GetTempPath(), $"dm-smoke-reshape-{Guid.NewGuid():N}.db");
    var factory55 = new TestFactory(dbFile55);
    await using (var db55 = factory55.CreateDbContext())
    {
        await db55.Database.EnsureCreatedAsync();
    }

    var repo55 = new ItemRepository(factory55);
    var today55 = DateOnly.FromDateTime(DateTime.Now);

    // ① 待办 → 期限
    var todo55 = await repo55.AddToDayAsync("写报告", today55);
    await repo55.SetDeadlineAsync(todo55.Id, today55.AddDays(7));
    await using (var db55a = factory55.CreateDbContext())
    {
        var shaped55 = await db55a.Items.FirstAsync(x => x.Id == todo55.Id);
        Check("待办改期限后 Shape=DeadlineOnly", shaped55.Shape == ItemShape.DeadlineOnly);
        Check("待办改期限后 StartAt 清掉", shaped55.StartAt == null);
    }
    Check("待办改期限后从今天清单消失", !(await repo55.GetDayListAsync(today55)).Any(x => x.Id == todo55.Id));

    // ② 期限 → 待办
    await repo55.RescheduleAsync(todo55.Id, today55);
    Check("期限改回待办后回到今天清单", (await repo55.GetDayListAsync(today55)).Any(x => x.Id == todo55.Id));

    // ③ 待办 → 每天 → 停止
    await repo55.SetDailyAsync(todo55.Id, true);
    await using (var db55b = factory55.CreateDbContext())
    {
        var daily55 = await db55b.Items.FirstAsync(x => x.Id == todo55.Id);
        Check("改成每天后 CompletionMode=PerOccurrence", daily55.CompletionMode == CompletionMode.PerOccurrence);
        Check("改成每天后写了 RRule=FREQ=DAILY", daily55.RRule == "FREQ=DAILY");
    }
    await repo55.SetDailyAsync(todo55.Id, false);
    await using (var db55c = factory55.CreateDbContext())
    {
        var stopped55 = await db55c.Items.FirstAsync(x => x.Id == todo55.Id);
        Check("停止每天后 CompletionMode=Once", stopped55.CompletionMode == CompletionMode.Once);
        Check("停止每天后 RRule 清掉", stopped55.RRule == null);
    }

    try { File.Delete(dbFile55); } catch { }
}

// ===== 第 56 节：承诺账接入 AI（promise 操作 + 翻账提示词）=====
// 说"我记着"落进 promise 账（不进清单），开口前翻账（到期的承诺喂进提示词）。
{
    var src56 = FindSrcRoot();
    string Read56(string rel) => src56 is null ? "" : ReadSource(src56, rel);

    var pb56 = Read56(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend56 = Read56(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
    Check("提示词不再有「已到点的委托」段（promise / 委托收起）",
        !pb56.Contains("【他委托你的事（已到点）】") && !pb56.Contains("cancel_promise")
        && !friend56.Contains("cancel_promise"));
    Check("提示词不再声明委托不是任务", !pb56.Contains("委托不是任务") && !friend56.Contains("委托"));

    var as56 = Read56(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    Check("AgentService 无旧自由承诺 IsPromise 判断（Phase 1 改用结构化约定 IsPromiseWrite）", !as56.Contains("IsPromise("));
    Check("AgentService 不再写委托（AddDelegationAsync / ParseDelegationDue 已摘掉；PromiseRepository 保留）",
        !as56.Contains("AddDelegationAsync") && !as56.Contains("ParseDelegationDue")
        && File.Exists(Path.Combine(src56!, "DayManager.Data", "Modules", "Proactive", "PromiseRepository.cs")));
    Check("读的轮数上限 = 3（MaxToolRounds），旧的 2 轮查询已换",
        as56.Contains("MaxToolRounds = 3") && !as56.Contains("MaxQueryRounds"));
    Check("提示词不再有「他此刻在干什么」段", !pb56.Contains("他此刻在干什么"));

    // 兑现由 AI 自己判：他说"办好了"就该销账，否则同一件事永远挂在账上。
    var ash56 = Read56(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
    Check("不再有 IsFulfillPromise 判断（委托已收起）", !ash56.Contains("IsFulfillPromise"));
    // 销账改由系统做（发出去就标 Done），不再依赖模型自觉：
    // 提示词里不该再出现 fulfill_promise，仓库里必须真有"系统结账"的实现。
    Check("提示词不再给 fulfill_promise 工具（销账不由模型负责）", !pb56.Contains("fulfill_promise"));

    var ur56 = Read56(Path.Combine("DayManager.Data", "Modules", "Time", "UsageRepository.cs"));
    Check("UsageRepository 有 GetCurrentAsync", ur56.Contains("GetCurrentAsync"));

    var pr56 = Read56(Path.Combine("DayManager.Data", "Modules", "Settings", "PolicyRepository.cs"));
    var settingsVm56 = Read56(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs"));
    var settingsProf56 = Read56(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Profile.cs"));
    var settingsXaml56 = Read56(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    // 【2026-12-22 修稳单 §4】「AI 对你的理解」独立卡删掉并进「记忆」：PolicyKeys 无 AiUnderstanding；
    // 设置页 / VM / 提示词都不再读或注入它；库里的空行留着不读。
    Check("「AI 对你的理解」已删：PolicyKeys 无 AiUnderstanding；设置页/VM/提示词都不再读或注入",
        !pr56.Contains("AiUnderstanding") && !settingsXaml56.Contains("AI 对你的理解")
        && !settingsXaml56.Contains("AiUnderstanding") && !settingsVm56.Contains("AiUnderstanding")
        && !settingsProf56.Contains("AiUnderstanding") && !pb56.Contains("AiUnderstanding")
        && !friend56.Contains("【他对你的理解"));
    Check("设置页不再有「AI 对你的理解」编辑框 / 失焦保存（OnUnderstandingUnfocused 已删）",
        !settingsXaml56.Contains("OnUnderstandingUnfocused")
        && !Read56(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml.cs")).Contains("OnUnderstandingUnfocused")
        && !settingsProf56.Contains("QueueUnderstandingSave"));
}

// ===== 第 57 节：成就记录（挂在任务下的收获记忆）=====
// 报喜（"数学竞赛拿了省三"）记成一条带关联任务的记忆；普通记忆不带关联。
{
    var dbFile57 = Path.Combine(Path.GetTempPath(), $"dm-smoke-achievement-{Guid.NewGuid():N}.db");
    var factory57 = new TestFactory(dbFile57);
    await using (var db57 = factory57.CreateDbContext())
    {
        await db57.Database.EnsureCreatedAsync();
    }

    var memories57 = new MemoryRepository(factory57);
    var taskId57 = Guid.NewGuid();

    var achievement57 = await memories57.AddAsync("数学竞赛拿了省三", "他亲口报喜", taskId57);
    Check("成就带关联任务", achievement57.RelatedItemId == taskId57);

    var ordinary57 = await memories57.AddAsync("他的目标是考研", "排计划用得上");
    Check("普通记忆不带关联任务", ordinary57.RelatedItemId == null);

    var all57 = await memories57.GetAllAsync();
    Check("取回的成就还带着关联任务", all57.First(x => x.Id == achievement57.Id).RelatedItemId == taskId57);

    try { File.Delete(dbFile57); } catch { }
}

// ===== 第 58 节：读文件（pdf / docx / 纯文本 → 文本）=====
// 读文件是"把资料喂给 AI"的一环。这里只守解析入口和关键逻辑存在（解析本身在 Api 层，冒烟不引用它）。
{
    var src58 = FindSrcRoot();
    string Read58(string rel) => src58 is null ? "" : ReadSource(src58, rel);

    var doc58 = Read58(Path.Combine("DayManager.Api", "Modules", "Chat", "DocumentTextService.cs"));
    Check("DocumentTextService 有 Extract 方法", doc58.Contains("public static string Extract"));
    Check("docx 解析抓 w:t 标签", doc58.Contains("<w:t"));
    Check("pdf 解析抓 Tj/TJ 操作符", doc58.Contains("\"Tj\""));

    var prog58 = Read58(Path.Combine("DayManager.Api", "Program.cs"));
    Check("有 /api/documents/extract-text 端点", prog58.Contains("/api/documents/extract-text"));

    var proact58 = Read58(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"));
    Check("主动开口也翻账（ProactiveService 查到期承诺）",
        proact58.Contains("GetDueAsync") && proact58.Contains("BuildPromiseText"));
}

Console.WriteLine();
Console.WriteLine("=== 59. 配色只有一个真值来源（Colors.xaml 与 AppColors 对得上） ===");
{
    // 【为什么要守这一条】
    // AppColors 里每个语义色都是 Pick("XxxLight", "XxxDark", 兜底色值)：
    // 真正的值在 Colors.xaml，兜底那份只是"没有 Application 时别崩"的保险。
    // 两处名字一旦对不上，颜色会**静默**回落到兜底值——
    // 界面看着"差不多"，其实配色表已经改了而代码没跟上，谁都不会报错。
    // 这里把 AppColors 用到的每个 key 拿去 Colors.xaml 里核对一遍。
    var src59 = FindSrcRoot();
    var colorsXaml59 = src59 is null ? "" : File.ReadAllText(
        Path.Combine(src59, "DayManager.App", "Resources", "Styles", "Colors.xaml"));
    var appColors59 = src59 is null ? "" : File.ReadAllText(
        Path.Combine(src59, "DayManager.App", "UI", "AppColors.cs"));

    var definedKeys = new HashSet<string>(StringComparer.Ordinal);
    foreach (Match m in Regex.Matches(colorsXaml59, "x:Key=\"([^\"]+)\""))
    {
        definedKeys.Add(m.Groups[1].Value);
    }

    var usedKeys = new List<string>();
    foreach (Match m in Regex.Matches(appColors59, "Pick\\(\"([A-Za-z0-9_]+)\", \"([A-Za-z0-9_]+)\""))
    {
        usedKeys.Add(m.Groups[1].Value);
        usedKeys.Add(m.Groups[2].Value);
    }

    Check("扫到了 Colors.xaml 的定义", definedKeys.Count > 50);
    Check("扫到了 AppColors 的 Pick 调用", usedKeys.Count >= 40);

    var missing = usedKeys.Where(k => !definedKeys.Contains(k)).Distinct().OrderBy(k => k).ToList();
    Check("AppColors 用到的每个色号都在 Colors.xaml 里定义过",
        missing.Count == 0,
        missing.Count == 0 ? "全部对得上" : "缺：" + string.Join(", ", missing));
}

// ===== 第 60 节：忘停保护（连续计时 4 小时 → 问一句 → 无回应替他停）=====
// 忘停会把一段根本没在做事的时间记成实际用时，而这个数是 AI 估时长的唯一依据。
// 判断在 Core 是纯函数，所以时钟可以随便拨，不用真挂四小时。
{
    var start60 = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(8));
    RunawayContext At60(double hours) => new()
    {
        Now = start60.AddHours(hours),
        SegmentStart = start60
    };

    Check("走了 3 小时 59 分：还不用问",
        RunawayDecider.Decide(At60(3 + 59 / 60.0)) == RunawayAction.None);
    Check("走满 4 小时：问他一句",
        RunawayDecider.Decide(At60(4)) == RunawayAction.Ask);

    // 问过之后等的是"回答"，不是等时间自己过去。
    var asked60 = new RunawayContext
    {
        Now = start60.AddHours(4).AddMinutes(9),
        SegmentStart = start60,
        AskedAt = start60.AddHours(4)
    };
    Check("问过 9 分钟：再等等",
        RunawayDecider.Decide(asked60) == RunawayAction.None);

    var overdue60 = new RunawayContext
    {
        Now = start60.AddHours(4).AddMinutes(10),
        SegmentStart = start60,
        AskedAt = start60.AddHours(4)
    };
    Check("问过 10 分钟没回应：替他停",
        RunawayDecider.Decide(overdue60) == RunawayAction.AutoStop);

    // 【关键区分】"没回答"和"人不在"是两件事。专注时不看通知很正常，
    // 所以还要第二条独立证据：设备活动。人在电脑前就不停表，重新计 4 小时。
    var stillThere60 = overdue60 with { LastActivityAt = start60.AddHours(4).AddMinutes(9) };
    Check("问过 10 分钟没回应、但人还在电脑前：不停表（重新计）",
        RunawayDecider.Decide(stillThere60) == RunawayAction.Reset);

    Check("29 分钟没有设备活动：还不算走开",
        !RunawayDecider.IsAway(overdue60 with { LastActivityAt = overdue60.Now.AddMinutes(-29) }));
    Check("31 分钟没有设备活动：认为人已经走了",
        RunawayDecider.IsAway(overdue60 with { LastActivityAt = overdue60.Now.AddMinutes(-31) }));
    Check("没有任何采集数据时按'人不在'处理（宁可按假的算，也不留 12 小时的假账）",
        RunawayDecider.IsAway(overdue60 with { LastActivityAt = null }));

    // 【停在哪一刻】不能停在"现在"：问他的那 10 分钟同样是最确定不在做事的时间。
    Check("自动停的时刻是 4 小时那一刻，不是现在",
        RunawayDecider.AutoStopAt(overdue60) == start60.AddHours(4),
        RunawayDecider.AutoStopAt(overdue60).ToString("HH:mm"));

    // 他回答"还在做"之后，4 小时从头算，不会每 10 分钟问一次。
    var resumed60 = new RunawayContext
    {
        Now = start60.AddHours(4).AddHours(3),
        SegmentStart = start60,
        Checkpoint = start60.AddHours(4)
    };
    Check("回答还在做之后，重新计 4 小时（不会马上再问）",
        RunawayDecider.Decide(resumed60) == RunawayAction.None);

    // ---- 数据层：替他停表要停在他指定的时刻，不是"现在" ----
    var dbFile60 = Path.Combine(Path.GetTempPath(), $"dm-smoke-runaway-{Guid.NewGuid():N}.db");
    var factory60 = new TestFactory(dbFile60);
    await using (var db60 = factory60.CreateDbContext())
    {
        await db60.Database.EnsureCreatedAsync();
    }

    var repo60 = new ItemRepository(factory60);
    var today60 = DateOnly.FromDateTime(DateTime.Now);
    var item60 = await repo60.AddToDayAsync("写开题报告", today60);

    // 直接写 RunningSince 来伪造"表已经走了很久"，不用真等。
    var segStart60 = DateTimeOffset.Now.AddHours(-5);
    await using (var db60a = factory60.CreateDbContext())
    {
        var row60 = await db60a.Items.FirstAsync(x => x.Id == item60.Id);
        row60.Status = ItemStatus.InProgress;
        row60.RunningSince = segStart60;
        row60.ActualMinutes = 30;
        await db60a.SaveChangesAsync();
    }

    var running60 = await repo60.GetRunningAsync();
    Check("表还在走的条目能被翻出来（忘停保护要它）",
        running60.Any(x => x.Id == item60.Id));

    var stopAt60 = segStart60.AddHours(4);
    var paused60 = await repo60.AutoPauseAsync(item60.Id, stopAt60);
    Check("自动停表后表停了", paused60?.RunningSince is null);
    Check("自动停表留了痕迹（AutoStoppedAt）", paused60?.AutoStoppedAt == stopAt60);
    Check("自动停表的累计时长算到停表那一刻，不是现在",
        paused60?.ActualMinutes == 270,
        paused60?.ActualMinutes?.ToString() ?? "null");

    Check("停过的条目不再算'还在走'",
        !(await repo60.GetRunningAsync()).Any(x => x.Id == item60.Id));

    // 再按一次启动：痕迹要清掉，否则卡片会一直写着"系统替我停的"。
    await repo60.ToggleStartPauseAsync(item60.Id);
    await using (var db60b = factory60.CreateDbContext())
    {
        var restarted60 = await db60b.Items.FirstAsync(x => x.Id == item60.Id);
        Check("手动恢复计时后自动停的痕迹清掉", restarted60.AutoStoppedAt is null);
    }

    // 表已经停了才轮到这个方法：什么都不该动。
    await repo60.ToggleStartPauseAsync(item60.Id);   // 手动暂停，表停下
    var noop60 = await repo60.AutoPauseAsync(item60.Id, DateTimeOffset.Now);
    Check("表已经停着时自动停表不做任何事（也不能凭空写痕迹）",
        noop60?.RunningSince is null && noop60?.AutoStoppedAt is null);

    try { File.Delete(dbFile60); } catch { }

    // ---- 接线：服务挂上了、通知按"还在做/已经停了"画按钮、卡片说出实情 ----
    var src60 = FindSrcRoot();
    string Read60(string rel) => src60 is null ? "" : ReadSource(src60, rel);

    var guard60 = Read60(Path.Combine("DayManager.App", "Modules", "Timer", "RunawayTimerGuard.cs"));
    Check("忘停保护每轮都查所有还在走表的条目", guard60.Contains("GetRunningAsync"));
    Check("忘停保护问过之后会替他停表（AutoPauseAsync）", guard60.Contains("AutoPauseAsync"));
    Check("忘停通知能认出是哪一条（Tag 前缀带 id）",
        guard60.Contains("NoticePrefix") && guard60.Contains("Guid.TryParse"));

    var notifier60 = Read60(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));
    Check("通知为忘停场合换了一对按钮（还在做 / 已经停了）",
        notifier60.Contains("还在做") && notifier60.Contains("已经停了"));
    Check("通知能区分 keep / stop 两种点击",
        notifier60.Contains("\"keep\"") && notifier60.Contains("\"stop\""));

    var maui60 = Read60(Path.Combine("DayManager.App", "MauiProgram.cs"));
    Check("忘停保护恢复启动：CreateMauiApp 调 StartRunawayGuard(app.Services)（类/注册/方法都在）",
        maui60.Contains("RunawayTimerGuard") && maui60.Contains("StartRunawayGuard(app.Services)"));

    var skin60 = Read60(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"));
    Check("卡片恢复写超时自动停 / 已进行 / 累计（计时接回；副标题重新走表）",
        skin60.Contains("超时自动停在 {autoStopped:HH:mm}")
        && skin60.Contains("已进行 {elapsed} 分钟")
        && skin60.Contains("累计 {elapsed} 分钟"));
}

// ===== 第 61 节：每天一份数据库备份 =====
// 整个软件的全部资产就是这一个 db 文件，没有服务器副本、没有同步、没有回收站。
// 这里验的是三件真正会坏的事：备份能不能打开（一致性）、会不会一天备好几份、老文件会不会堆着不删。
{
    var dir61 = Path.Combine(Path.GetTempPath(), $"dm-smoke-backup-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir61);
    var dbPath61 = Path.Combine(dir61, "daymanager.db");

    var factory61 = new TestFactory(dbPath61);
    await using (var db61 = factory61.CreateDbContext())
    {
        await db61.Database.EnsureCreatedAsync();
    }

    var repo61 = new ItemRepository(factory61);
    await repo61.AddToDayAsync("备份验证用的一条", DateOnly.FromDateTime(DateTime.Now));

    var backup61 = new DayManager.Data.Infrastructure.DatabaseBackupService(dbPath61);
    var day61 = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(8));

    var made61 = backup61.BackupIfNeeded(day61);
    Check("当天第一次启动会做一份备份", made61 is not null && File.Exists(made61));
    Check("备份文件不是空的", made61 is not null && new FileInfo(made61).Length > 0);

    // 【这条是这个功能的核心】库开着 WAL，直接 File.Copy 会拷到"写了一半"的状态。
    // 能打开、能查到数据，才说明这份备份是能用的。
    var restoredFactory61 = new TestFactory(made61!);
    await using (var restored61 = restoredFactory61.CreateDbContext())
    {
        var rows61 = await restored61.Items.ToListAsync();
        Check("备份能打开、且里面查得到数据（不是半截文件）",
            rows61.Any(x => x.Title == "备份验证用的一条"));
    }

    Check("同一天再启动不会重复备份", backup61.BackupIfNeeded(day61) is null);
    Check("一天只留一份（按日期命名）",
        Directory.GetFiles(backup61.BackupDirectory, "daymanager-*.db").Length == 1);

    // ---- 只留最近 7 份 ----
    // 造 9 份更早的假备份，再在"新的一天"备份一次：应该只剩 7 份，且丢掉的是最旧的。
    for (var i = 1; i <= 9; i++)
    {
        var fake = Path.Combine(backup61.BackupDirectory, $"daymanager-202501{i:00}.db");
        File.WriteAllText(fake, "fake");
    }

    backup61.BackupIfNeeded(day61.AddDays(1));
    var left61 = Directory.GetFiles(backup61.BackupDirectory, "daymanager-*.db")
        .Select(Path.GetFileName)
        .OrderBy(x => x, StringComparer.Ordinal)
        .ToList();

    Check("老备份只留最近 7 份", left61.Count == DayManager.Data.Infrastructure.DatabaseBackupService.KeepCount,
        $"剩下 {left61.Count} 份");
    Check("丢掉的是最旧的那几份（不是随机删）",
        !left61.Contains("daymanager-20250101.db") && left61.Contains("daymanager-20250109.db"),
        string.Join(",", left61));

    try { Directory.Delete(dir61, true); } catch { }

    // ---- 接线 ----
    var src61 = FindSrcRoot();
    var maui61 = src61 is null ? "" : File.ReadAllText(
        Path.Combine(src61, "DayManager.App", "MauiProgram.cs"));
    Check("启动路径上真的跑了每日备份", maui61.Contains("RunDailyBackup"));
}

// ===== 第 62 节：导出为 CSV =====
// 数据是自己产生的，就该能自己拿走。这里验的是真正会让人分析出错的地方：
// 逗号引号换行有没有转义、中文会不会变乱码、时间有没有差 8 小时。
{
    var dir62 = Path.Combine(Path.GetTempPath(), $"dm-smoke-export-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir62);
    var dbPath62 = Path.Combine(dir62, "daymanager.db");

    var factory62 = new TestFactory(dbPath62);
    await using (var db62 = factory62.CreateDbContext())
    {
        await db62.Database.EnsureCreatedAsync();
    }

    var repo62 = new ItemRepository(factory62);
    var tricky62 = await repo62.AddToDayAsync("写报告, 带上「重要」部分", DateOnly.FromDateTime(DateTime.Now));

    // 标题里塞逗号和引号：不转义就会把一行拆成三列，整张表列错位且不会报错。
    await using (var db62a = factory62.CreateDbContext())
    {
        var row62 = await db62a.Items.FirstAsync(x => x.Id == tricky62.Id);
        row62.Title = "写报告, 带上\"重要\"部分";
        row62.Notes = "第一行\n第二行, 有逗号";
        await db62a.SaveChangesAsync();
    }

    var export62 = new DataExportService(factory62, dbPath62);
    var result62 = await export62.ExportAsync(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.FromHours(8)));

    Check("导出写了一个目录", Directory.Exists(result62.Directory));
    Check("导出包含六张表（及 WP6 新增 Markdown/JSON/ZIP）", result62.Files >= 6, $"{result62.Files} 个文件");
    Check("导出报告了多少行数据", result62.Rows > 0, $"{result62.Rows} 行");

    var itemsCsvPath = Path.Combine(result62.Directory, "items.csv");
    Check("items.csv 真的写出来了", File.Exists(itemsCsvPath));

    var bytes62 = await File.ReadAllBytesAsync(itemsCsvPath);
    Check("CSV 带 UTF-8 BOM（否则 Excel 打开中文全是乱码）",
        bytes62.Length > 3 && bytes62[0] == 0xEF && bytes62[1] == 0xBB && bytes62[2] == 0xBF);

    var csv62 = await File.ReadAllTextAsync(itemsCsvPath);
    Check("标题里的逗号和引号被正确转义",
        csv62.Contains("\"写报告, 带上\"\"重要\"\"部分\""),
        "没找到转义后的标题");
    Check("备注里的换行也被转义（不会把一行数据拆成两行）",
        csv62.Contains("\"第一行\n第二行, 有逗号\""));

    // 列数必须一致：转义写坏了，这里会立刻发现。
    // 只检查表头那一行，因为数据行里可能含换行。
    var header62 = csv62.Split('\n')[0].TrimEnd('\r');
    Check("表头列数正常（导出的列没有被写坏的转义撑开）",
        header62.Split(',').Length == 30, $"{header62.Split(',').Length} 列");

    // ---- 接线：服务注册了、设置页有入口 ----
    var src62 = FindSrcRoot();
    var maui62 = src62 is null ? "" : File.ReadAllText(Path.Combine(src62, "DayManager.App", "MauiProgram.cs"));
    Check("导出服务在容器里注册了", maui62.Contains("DataExportService"));

    var settingsXaml62 = src62 is null ? "" : File.ReadAllText(
        Path.Combine(src62, "DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    Check("设置页有「导出为 CSV」入口", settingsXaml62.Contains("导出为 CSV"));
    Check("设置页有「立刻备份一份」入口", settingsXaml62.Contains("立刻备份一份"));

    try { Directory.Delete(dir62, true); } catch { }
}

// ===== 第 63 节：退出结算 + 启动收拾遗留计时 =====
// 不结算的后果不是"少记几分钟"，而是第二天打开时那条记录带着关机的一整夜：
// 台上写着"已进行 600 分钟"，而那一夜程序根本没在跑。
{
    var dbFile63 = Path.Combine(Path.GetTempPath(), $"dm-smoke-settle-{Guid.NewGuid():N}.db");
    var factory63 = new TestFactory(dbFile63);
    await using (var db63 = factory63.CreateDbContext())
    {
        await db63.Database.EnsureCreatedAsync();
    }

    var repo63 = new ItemRepository(factory63);
    var today63 = DateOnly.FromDateTime(DateTime.Now);
    var a63 = await repo63.AddToDayAsync("退出结算用", today63);
    var b63 = await repo63.AddToDayAsync("启动收拾用", today63);
    var c63 = await repo63.AddToDayAsync("这次启动才开的", today63);

    var now63 = DateTimeOffset.Now;
    var lastNight63 = now63.AddHours(-10);   // 昨晚关机的时刻
    var processStart63 = now63.AddMinutes(-1);

    await using (var db63a = factory63.CreateDbContext())
    {
        // 走表的两条：一条是"刚开机时开的"（正常，不该被动），
        // 一条起点在十小时前（上次会话遗留，要收拾）。
        var aRow63 = await db63a.Items.FirstAsync(x => x.Id == a63.Id);
        aRow63.Status = ItemStatus.InProgress;
        // 本次进程启动之后才开的（> processStart - 5 分钟），不该被当成遗留
        aRow63.RunningSince = processStart63;
        aRow63.ActualMinutes = 10;
        await db63a.SaveChangesAsync();

        var bRow63 = await db63a.Items.FirstAsync(x => x.Id == b63.Id);
        bRow63.Status = ItemStatus.InProgress;
        bRow63.RunningSince = lastNight63;
        bRow63.ActualMinutes = 20;
        await db63a.SaveChangesAsync();

        var cRow63 = await db63a.Items.FirstAsync(x => x.Id == c63.Id);
        cRow63.Status = ItemStatus.InProgress;
        cRow63.RunningSince = processStart63;
        await db63a.SaveChangesAsync();
    }

    // ---- 启动收拾：只动"起点早于本次启动"的那些 ----
    var settled63 = await repo63.SettleStaleRunningAsync(processStart63, lastNight63.AddMinutes(15));
    Check("启动只收拾上次会话遗留的计时（本次启动开的不动）", settled63 == 1, $"收拾了 {settled63} 条");

    await using (var db63b = factory63.CreateDbContext())
    {
        var bRow63 = await db63b.Items.FirstAsync(x => x.Id == b63.Id);
        // 【为什么用容差比较】SQLite 存的是文本，取回来会有毫秒级差异，
        // 直接 == 会假红，而真正要验的是"结算到了那个时刻，不是现在"。
        var expectedStop63 = lastNight63.AddMinutes(15);
        Check("遗留计时被结算到'最后一次在电脑前'的时刻，不是现在",
            bRow63.RunningSince is null
            && bRow63.AutoStoppedAt is { } stopped63
            && Math.Abs((stopped63 - expectedStop63).TotalSeconds) < 2,
            $"{bRow63.AutoStoppedAt:MM-dd HH:mm}（应约 {expectedStop63:MM-dd HH:mm}）");
        Check("结算的时长是从起点到最后活动，不含关机的那一夜",
            bRow63.ActualMinutes == 35, bRow63.ActualMinutes?.ToString() ?? "null");

        // 【这条最容易写错】正常退出走的不是"猜"，不能留"系统替你停的"痕迹。
        var aRow63 = await db63b.Items.FirstAsync(x => x.Id == a63.Id);
        Check("本次会话正在走的计时不受启动收拾影响", aRow63.RunningSince is not null && aRow63.AutoStoppedAt is null);
    }

    // ---- 退出结算：全部停掉，且不留"自动停"的痕迹 ----
    var exitAt63 = now63;
    var settledExit63 = await repo63.SettleRunningAsync(exitAt63);
    Check("退出结算把还在走的表全停了", settledExit63 == 2, $"停了 {settledExit63} 条");

    await using (var db63c = factory63.CreateDbContext())
    {
        var rows = await db63c.Items.Where(x => x.Id == a63.Id || x.Id == c63.Id).ToListAsync();
        Check("退出结算后没有表在走", rows.All(x => x.RunningSince is null));
        Check("退出结算是他自己关的程序，不留'自动停'痕迹",
            rows.All(x => x.AutoStoppedAt is null));

        var aRow63 = rows.First(x => x.Id == a63.Id);
        // 10 是原先累计的，加上"启动到退出"那不到一分钟（分钟向上取整）→ 11。
        Check("退出结算把这一段算到退出那一刻（原 10 分钟 + 这几秒）",
            aRow63.ActualMinutes is >= 10 and <= 12, aRow63.ActualMinutes?.ToString() ?? "null");
    }

    try { File.Delete(dbFile63); } catch { }

    // ---- 接线：退出和启动两头都真的挂上了 ----
    var src63 = FindSrcRoot();
    string Read63(string rel) => src63 is null ? "" : ReadSource(src63, rel);

    var app63 = Read63(Path.Combine("DayManager.App", "App.xaml.cs"));
    Check("关窗时结算走表的计时", app63.Contains("SettleRunningAsync"));

    var maui63 = Read63(Path.Combine("DayManager.App", "MauiProgram.cs"));
    Check("启动时收拾上次遗留的计时", maui63.Contains("SettleStaleTimers")
        && maui63.Contains("SettleStaleRunningAsync"));

    var usage63 = Read63(Path.Combine("DayManager.Data", "Modules", "Time", "UsageRepository.cs"));
    Check("有'最后一次设备活动'这个判据", usage63.Contains("GetLastActivityAtAsync"));

    // ---- 计时中的任务要"明显"：落在任务栏和托盘上 ----
    var guard63 = Read63(Path.Combine("DayManager.App", "Modules", "Timer", "RunawayTimerGuard.cs"));
    Check("守卫把'正在做什么'送到托盘/窗口标题", guard63.Contains("SetStatusHint"));

    var tray63 = Read63(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsTray.cs"));
    Check("托盘提示真的会更新（szTip + NimModify）",
        tray63.Contains("szTip = tip") && tray63.Contains("NimModify"));

    // 【为什么图标也要换，而不是只有提示文字】
    // 提示文字要鼠标停上去才有；而"任务正在计时"这件事应该扫一眼就有。
    // 这个软件常态是藏在托盘里——窗口标题根本没人看得见（实测 mainWindowHandle=0）。
    Check("托盘图标会换成'计时中'那张", tray63.Contains("LoadRunningIcon"));

    var csproj63 = src63 is null ? "" : File.ReadAllText(
        Path.Combine(src63, "DayManager.App", "DayManager.App.csproj"));
    Check("计时中图标被拷到可执行文件旁边（Link + PreserveNewest）",
        csproj63.Contains("tray-running.ico") && csproj63.Contains("<Link>tray-running.ico</Link>"));

    var icon63 = src63 is null ? null : Path.Combine(
        src63, "DayManager.App", "Resources", "Tray", "tray-running.ico");
    Check("图标文件本身在仓库里", icon63 is not null && File.Exists(icon63));
    Check("窗口标题跟着显示在做什么", tray63.Contains("_appWindow.Title"));
}

// ===== 第 64 节：承诺账换形态为「委托」（2026-12-03）=====
// 旧的自由承诺账关闭：旧数据标 Cancelled（保留行）、只喂到期的、写入前后都校验。
{
    var dbFile64 = Path.Combine(Path.GetTempPath(), $"dm-smoke-delegation-{Guid.NewGuid():N}.db");
    var factory64 = new TestFactory(dbFile64);
    await using (var db64 = factory64.CreateDbContext())
    {
        await db64.Database.EnsureCreatedAsync();
    }

    var repo64 = new PromiseRepository(factory64);

    // 【为什么固定到当天 10 点】这几条验的是"同一天去重、隔一天可重记"，
    // 用真实 now 的话，晚上跑测试时 now+5h 会跨到第二天，断言会随钟点变红。
    var now64 = new DateTimeOffset(DateTime.Now.Date.AddHours(10), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now.Date));

    // 旧数据：AI 自己表的态（来源是「对话」或空）
    var legacy64 = await repo64.AddAsync("我会盯着你复习的", now64.AddDays(1), "对话");
    // 新数据：用户委托
    var delegation64 = await repo64.AddDelegationAsync("问你报告写了没", now64.AddHours(2));

    var closed64 = await repo64.CloseLegacyAsync();
    Check("启动时把旧的自由承诺标成 Cancelled（只这一次）", closed64 == 1, $"处理了 {closed64} 条");

    var pending64 = await repo64.GetPendingAsync();
    Check("旧承诺不再算挂起（界面因此看不到它）", pending64.All(x => x.Id != legacy64.Id));
    Check("委托不受清理影响", pending64.Any(x => x.Id == delegation64!.Id));
    var kept64 = false;
    await using (var db64b = factory64.CreateDbContext())
    {
        kept64 = (await db64b.Promises.FindAsync(legacy64.Id)) is not null;
    }

    Check("旧承诺是保留行、不是删除", kept64);

    Check("第二次清理影响 0 行（可以重复执行）", await repo64.CloseLegacyAsync() == 0);

    // 同一天同一内容只留一条：否则到点会把同一件事问两遍。
    var dup64 = await repo64.AddDelegationAsync("问你报告写了没", now64.AddHours(5));
    Check("同一天同内容的委托不重复落", dup64 is null);

    var nextDay64 = await repo64.AddDelegationAsync("问你报告写了没", now64.AddDays(1));
    Check("隔一天同样的内容可以再记一条", nextDay64 is not null);

    try { File.Delete(dbFile64); } catch { }

    // ---- 接线：提示词只喂到期的、界面叫「委托」、0 条时入口隐藏 ----
    var src64 = FindSrcRoot();
    string Read64(string rel) => src64 is null ? "" : ReadSource(src64, rel);

    var prompt64 = Read64(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    Check("提示词不再读委托（GetDueAsync / GetPendingAsync 都已从提示词摘掉）",
        !prompt64.Contains("GetDueAsync") && !prompt64.Contains("GetPendingAsync"));

    var chatXaml64 = src64 is null ? "" : File.ReadAllText(
        Path.Combine(src64!, "DayManager.App", "Modules", "Chat", "ChatPage.xaml"));
    Check("浮层标题改成「约定」", chatXaml64.Contains("Text=\"约定\""));
    Check("约定入口在空列表也能打开，提供空态和关闭操作",
        chatXaml64.Contains("OpenPromisesCommand") && chatXaml64.Contains("HasNoPromises")
        && chatXaml64.Contains("ClosePromisesCommand") && !chatXaml64.Contains("IsVisible=\"{Binding HasDelegations}\""));
    Check("每条的按钮是「不用了」而不是「删」",
        chatXaml64.Contains("不用了") && !chatXaml64.Contains("Text=\"删\""));

    var chatVm64 = Read64(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.Promises.cs"));
    Check("「不用了」走作废（CancelAsync）而不是软删", chatVm64.Contains("CancelAsync"));
}

// ===== 第 65 节：委托到点（FollowUp）=====
// 场合排在日程前提醒之后、冷却之前；发出去就由系统结账；过了日界作废。
{
    var start65 = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.FromHours(8));
    var pid65 = Guid.NewGuid();

    var ctx65 = new ProactiveContext
    {
        Now = start65,
        DueDelegations = new[] { new ProactiveDelegation(pid65, "问你报告写了没", start65.AddMinutes(-5)) }
    };

    var decision65 = ProactiveDecider.Decide(ctx65);
    Check("到点的委托会开口（场合 FollowUp）",
        decision65.Kind == ProactiveKind.FollowUp, decision65.Kind.ToString());
    Check("开口时带上那条委托的 id（系统据此结账）", decision65.PromiseId == pid65);

    // 【关键】它不受冷却管：到点的东西被"刚说过"挡掉就永远不说了。
    var cooling65 = ProactiveDecider.Decide(ctx65 with { LastFiredAt = start65.AddMinutes(-10) });
    Check("委托不受冷却影响（错过就没了，和日程前提醒同理）",
        cooling65.Kind == ProactiveKind.FollowUp, cooling65.Reason.ToString());

    // 但日程前提醒更急：两条都在时先说日程。
    var both65 = ProactiveDecider.Decide(ctx65 with
    {
        Upcoming = new[] { new ProactiveUpcoming(Guid.NewGuid(), "开会", null, start65.AddMinutes(5)) }
    });
    Check("日程前提醒排在委托之前（更有时效）",
        both65.Kind == ProactiveKind.Before, both65.Kind.ToString());

    // 没到点的不开口。
    var early65 = ProactiveDecider.Decide(new ProactiveContext
    {
        Now = start65,
        DueDelegations = Array.Empty<ProactiveDelegation>()
    });
    Check("没到点的委托不占场合", early65.Kind != ProactiveKind.FollowUp);

    // ---- 过期结算：只结"过了日界"的 ----
    var dbFile65 = Path.Combine(Path.GetTempPath(), $"dm-smoke-followup-{Guid.NewGuid():N}.db");
    var factory65 = new TestFactory(dbFile65);
    await using (var db65 = factory65.CreateDbContext())
    {
        await db65.Database.EnsureCreatedAsync();
    }

    var repo65 = new PromiseRepository(factory65);
    var now65 = DateTimeOffset.Now;

    var expired65 = await repo65.AddDelegationAsync("昨天该问的", now65.AddDays(-1));
    var alive65 = await repo65.AddDelegationAsync("今天该问的", now65.AddHours(2));

    var dayStart65 = DayBoundary.RangeOf(DayBoundary.Resolve(now65)).Start;
    var count65 = await repo65.ExpireOverdueAsync(dayStart65);

    Check("过了日界还没开口的委托标成 Expired", count65 == 1, $"处理了 {count65} 条");

    var pending65 = await repo65.GetPendingAsync();
    Check("作废的委托不再算挂起", pending65.All(x => x.Id != expired65!.Id));
    Check("今天还没到点的不受影响", pending65.Any(x => x.Id == alive65!.Id));

    try { File.Delete(dbFile65); } catch { }

    // ---- 接线 ----
    var src65 = FindSrcRoot();
    string Read65(string rel) => src65 is null ? "" : ReadSource(src65, rel);

    var nudge65 = Read65(Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs"));
    Check("发出去之后由系统把委托标 Done（不依赖模型自觉）",
        nudge65.Contains("ProactiveKind.FollowUp") && nudge65.Contains("MarkDoneAsync"));
    Check("每天只做一次过期结算（按日界，日界读设置）",
        nudge65.Contains("ExpireOverdueAsync") && nudge65.Contains("_clock.Resolve(now)"));

    var prompt65 = Read65(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"));
    Check("提示词有「委托到点」这一支", prompt65.Contains("他委托你到点问的事"));
    Check("提示词要求「一句话、不引申」", prompt65.Contains("不要引申"));
}

// ===== 第 66 节：A2 完成率口径（2026-12-02 设计定稿）=====
// 日完成率 = 已完成 ÷（已完成 + 到期未完成 + 当天放弃）；项目进度分母 = 全部子任务 − 放弃 − 跳过。
{
    var day66 = new DateOnly(2026, 12, 3);

    // ---- 纯判定 ----
    Item Make66(ItemStatus st, ItemShape shape = ItemShape.DayTask,
        CompletionMode mode = CompletionMode.Once, VerdictMode verdict = VerdictMode.Judged,
        DateTimeOffset? due = null) => new()
    {
        Title = "t",
        Status = st,
        Shape = shape,
        CompletionMode = mode,
        VerdictMode = verdict,
        DueAt = due
    };

    Check("普通待办进日完成率",
        ItemAxes.CountsInDailyRate(Make66(ItemStatus.Pending), day66));
    Check("容器不进日完成率",
        !ItemAxes.CountsInDailyRate(Make66(ItemStatus.Pending, mode: CompletionMode.ByChildren), day66));
    Check("守住类（0 点睡觉那种）不进日完成率",
        !ItemAxes.CountsInDailyRate(Make66(ItemStatus.Pending, verdict: VerdictMode.Never), day66));
    Check("未到期的期限项不进今天的分母",
        !ItemAxes.CountsInDailyRate(
            Make66(ItemStatus.Pending, ItemShape.DeadlineOnly, due: new DateTimeOffset(day66.AddDays(3).ToDateTime(new TimeOnly(23, 59)), TimeSpan.FromHours(8))),
            day66));
    Check("到期当天的期限项进分母",
        ItemAxes.CountsInDailyRate(
            Make66(ItemStatus.Pending, ItemShape.DeadlineOnly, due: new DateTimeOffset(day66.ToDateTime(new TimeOnly(23, 59)), TimeSpan.FromHours(8))),
            day66));

    Check("项目进度：待办算、完成算",
        ItemAxes.CountsInProjectProgress(Make66(ItemStatus.Pending))
        && ItemAxes.CountsInProjectProgress(Make66(ItemStatus.Done)));
    Check("项目进度：放弃不算（宽容，否则永远卡在 80%）",
        !ItemAxes.CountsInProjectProgress(Make66(ItemStatus.Abandoned)));
    Check("项目进度：跳过也不算",
        !ItemAxes.CountsInProjectProgress(Make66(ItemStatus.Skipped)));
    Check("项目进度：容器不算（否则同一件事算两次）",
        !ItemAxes.CountsInProjectProgress(Make66(ItemStatus.Pending, mode: CompletionMode.ByChildren)));

    // ---- 真库：日完成率 ----
    var dbFile66 = Path.Combine(Path.GetTempPath(), $"dm-smoke-rate-{Guid.NewGuid():N}.db");
    var factory66 = new TestFactory(dbFile66);
    await using (var db66 = factory66.CreateDbContext())
    {
        await db66.Database.EnsureCreatedAsync();
    }

    var repo66 = new ItemRepository(factory66);
    var today66 = DateOnly.FromDateTime(DateTime.Now);

    var done66 = await repo66.AddToDayAsync("做完的", today66);
    var open66 = await repo66.AddToDayAsync("没做的", today66);
    var skipped66 = await repo66.AddToDayAsync("跳过的", today66);
    var abandoned66 = await repo66.AddToDayAsync("放弃的", today66);

    await repo66.ToggleDoneAsync(done66.Id);
    await repo66.SetStatusAsync(skipped66.Id, ItemStatus.Skipped, "今天不做了");
    await repo66.SetStatusAsync(abandoned66.Id, ItemStatus.Abandoned);

    var stats66 = await repo66.GetDayStatsAsync(today66);
    Check("日完成率分母 = 完成 1 + 未完成 1 + 当天放弃 1（跳过不算）",
        stats66.Total == 3, $"Total={stats66.Total}");
    Check("日完成率分子只数完成", stats66.Done == 1, $"Done={stats66.Done}");
    Check("跳过单独报数（不进分母但要让他看见）", stats66.SkippedToday == 1);

    // ---- 真库：项目进度 ----
    var project66 = new Project { Name = "开题报告" };
    await using (var db66b = factory66.CreateDbContext())
    {
        db66b.Projects.Add(project66);
        await db66b.SaveChangesAsync();

        db66b.Items.Add(new Item { Title = "写完了的一章", ProjectId = project66.Id, Status = ItemStatus.Done, Shape = ItemShape.DayTask });
        db66b.Items.Add(new Item { Title = "放弃的一条", ProjectId = project66.Id, Status = ItemStatus.Abandoned, Shape = ItemShape.DayTask });
        db66b.Items.Add(new Item { Title = "还欠着的一条", ProjectId = project66.Id, Status = ItemStatus.Pending, Shape = ItemShape.DayTask });
        db66b.Items.Add(new Item { Title = "阶段性目标", ProjectId = project66.Id, CompletionMode = CompletionMode.ByChildren, Shape = ItemShape.DayTask });
        await db66b.SaveChangesAsync();
    }

    var repoProject66 = new ProjectRepository(factory66);
    var (pDone66, pTotal66) = await repoProject66.GetProgressAsync(project66.Id);
    Check("项目进度分母 = 全部子任务 − 放弃 − 跳过（容器不算）",
        pDone66 == 1 && pTotal66 == 2, $"{pDone66}/{pTotal66}");

    try { File.Delete(dbFile66); } catch { }

    // ---- 口径只有一个出处 ----
    var src66 = FindSrcRoot();
    string Read66(string rel) => src66 is null ? "" : ReadSource(src66, rel);

    Check("日完成率走 ItemAxes（不再在查询里另写一套）",
        Read66(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.DayList.cs"))
            .Contains("CountsInDailyRate"));
    Check("树里容器那句「1/3 件完成」走同一个判断",
        Read66(Path.Combine("DayManager.Core", "Modules", "Goals", "ProjectTree.cs"))
            .Contains("CountsInProjectProgress"));
}

// ===== 第 67 节：B5 工作日 / 周末预设 =====
// 只加两个预设，不新增形态词；展开仍走 RRule（EnsureDailyInstancesAsync 已按规则判断）。
{
    Check("三个预设就是 每天 / 工作日 / 周末",
        RepeatRule.Presets.Count == 3
        && RepeatRule.Presets[0].Label == "每天"
        && RepeatRule.Presets[1].Label == "工作日"
        && RepeatRule.Presets[2].Label == "周末");

    var mon67 = new DateOnly(2026, 11, 30);   // 周一
    var sat67 = new DateOnly(2026, 12, 5);    // 周六

    Check("工作日命中周一、不命中周六",
        RepeatRule.Matches(RepeatRule.Workdays, mon67) && !RepeatRule.Matches(RepeatRule.Workdays, sat67));
    Check("周末命中周六、不命中周一",
        RepeatRule.Matches(RepeatRule.Weekend, sat67) && !RepeatRule.Matches(RepeatRule.Weekend, mon67));
    Check("「每天」两天都命中",
        RepeatRule.Matches(RepeatRule.Daily, mon67) && RepeatRule.Matches(RepeatRule.Daily, sat67));
    Check("预设能被认回来（编辑页回显用）",
        RepeatRule.PresetLabelOf(RepeatRule.Workdays) == "工作日"
        && RepeatRule.PresetLabelOf(RepeatRule.Weekend) == "周末"
        && RepeatRule.PresetLabelOf(RepeatRule.Daily) == "每天");

    // ---- 真库：工作日那条，周末不补实例 ----
    var dbFile67 = Path.Combine(Path.GetTempPath(), $"dm-smoke-workday-{Guid.NewGuid():N}.db");
    var factory67 = new TestFactory(dbFile67);
    await using (var db67 = factory67.CreateDbContext())
    {
        await db67.Database.EnsureCreatedAsync();
    }

    var repo67 = new ItemRepository(factory67);
    var seed67 = await repo67.AddToDayAsync("背单词", mon67);
    await repo67.SetDailyAsync(seed67.Id, true, RepeatRule.Workdays);

    var createdSat67 = await repo67.EnsureDailyInstancesAsync(sat67);
    Check("工作日那条，周六不补实例", createdSat67 == 0, $"补了 {createdSat67} 条");

    var createdMon67 = await repo67.EnsureDailyInstancesAsync(mon67.AddDays(7));
    Check("工作日那条，下周一补一条", createdMon67 == 1, $"补了 {createdMon67} 条");

    await using (var db67b = factory67.CreateDbContext())
    {
        var kids67 = await db67b.Items.Where(x => x.RecurrenceParentId == seed67.Id).ToListAsync();
        Check("补出来的实例继承了工作日规则",
            kids67.Count == 1 && kids67[0].RRule == RepeatRule.Workdays);
    }

    try { File.Delete(dbFile67); } catch { }

    // ---- 界面：只在「每天」旁边多两个预设 ----
    var src67 = FindSrcRoot();
    var edit67 = src67 is null ? "" : File.ReadAllText(
        Path.Combine(src67, "DayManager.App", "Modules", "Schedule", "ItemEditPage.xaml.cs"));
    Check("编辑页多了 工作日 / 周末 两个选项",
        edit67.Contains("\"工作日\"") && edit67.Contains("\"周末\""));
    Check("保存时把预设映射成 RRule", edit67.Contains("RepeatRule.Workdays") && edit67.Contains("RepeatRule.Weekend"));
}

// ===== 第 68 节：B1 深色实验开关 + B3 分栏拖动 =====
// 这两条都是界面行为，冒烟只能守"接线还在"——真机还是要自己点一遍。
{
    var src68 = FindSrcRoot();
    string Read68(string rel) => src68 is null ? "" : File.ReadAllText(
        Path.Combine(src68, rel));

    // ---- B1：深色是"实验性开关"，不是三选一里偷偷放开 ----
    var appearance68 = Read68(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Appearance.cs"));
    Check("深色开关真的会切主题（Dark / Light）",
        appearance68.Contains("OnIsExperimentalDarkChanged")
        && appearance68.Contains("ThemeService.Dark")
        && appearance68.Contains("ThemeService.Light"));
    Check("加载时按当前主题回显开关",
        appearance68.Contains("IsExperimentalDark = mode == ThemeService.Dark"));

    var settingsXaml68 = Read68(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    Check("设置页标了「实验性」并给了开关",
        settingsXaml68.Contains("实验性") && settingsXaml68.Contains("IsExperimentalDark"));
    Check("设置页不再写「深色模式暂未支持」",
        !settingsXaml68.Contains("深色模式暂未支持"));

    // ---- B3：分栏可拖、比例记住 ----
    var mainXaml68 = Read68(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    Check("两栏宽度跟着绑定值走", mainXaml68.Contains("Width=\"{Binding LeftColumnWidth}\""));
    Check("分隔条上有拖动手势", mainXaml68.Contains("PanGestureRecognizer"));

    var mainVm68 = ReadSource(src68!, Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    Check("拖动比例被收进 0.55–0.72（不让一栏被拖没）",
        mainVm68.Contains("Math.Clamp(ratio, 0.55, 0.72)"));
    Check("比例存进 Preferences（重启恢复）",
        mainVm68.Contains("Preferences.Default.Set(SplitRatioKey"));

    var mainPage68 = Read68(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml.cs"));
    Check("松手时保存比例", mainPage68.Contains("SaveSplitRatio"));
}

// ===== 第 69 节：成就（独立实体，2026-12-04 设计定稿 F 新版）=====
// 成就 = 用户认定的事实，独立于记忆：不可被蒸馏改写、只增、可硬删。
{
    var dbFile69 = Path.Combine(Path.GetTempPath(), $"dm-smoke-achievement-{Guid.NewGuid():N}.db");
    var factory69 = new TestFactory(dbFile69);
    await using (var db69 = factory69.CreateDbContext())
    {
        await db69.Database.EnsureCreatedAsync();
    }

    var repo69 = new AchievementRepository(factory69);
    var task69 = Guid.NewGuid();
    var today69 = DateTimeOffset.Now;

    // ① 空标题不落库（AI 漏了内容时不能写一条谁也看不懂的空条目）
    Check("空标题的成就不落库", await repo69.AddAsync("   ") is null);

    // ② 落库 + 关联任务 + 发生时间可指定（报喜常是"上个月的事"）
    var lastMonth69 = today69.AddDays(-30);
    var a69 = await repo69.AddAsync(
        "蓝桥杯拿了省三",
        rank: "省三",
        topic: "算法",
        note: "最后一题差点没写完",
        achievedAt: lastMonth69,
        relatedItemId: task69);

    Check("成就落库了", a69 is not null);
    Check("成就带关联任务（大任务页的收获区按它查）", a69!.RelatedItemId == task69);
    Check("发生时间用的是他说的那天，不是今天",
        Math.Abs((a69.AchievedAt - lastMonth69).TotalSeconds) < 2, a69.AchievedAt.ToString("MM-dd"));
    Check("名次和主题都存下来了", a69.Rank == "省三" && a69.Topic == "算法");
    Check("空白字段存成 null（界面上不会出现「名次：（空）」这种行）",
        (await repo69.AddAsync("读完《活着》", rank: "  "))!.Rank is null);

    // ③ Meta 拼装（界面上那一行小字）
    Check("界面小字按 日期 · 名次 · 主题 拼",
        a69.Meta.Contains("省三") && a69.Meta.Contains("算法") && a69.Meta.Contains("2026"),
        a69.Meta);

    // ④ 按任务批量查：只返回挂在这些任务上的
    var other69 = await repo69.AddAsync("学会了并查集", relatedItemId: Guid.NewGuid());
    var byItem69 = await repo69.GetByItemIdsAsync(new[] { task69 });
    Check("项目收获只取这个项目下任务挂的",
        byItem69.Count == 1 && byItem69[0].Id == a69.Id);
    Check("不相关的成就不会混进来", byItem69.All(x => x.Id != other69!.Id));

    // ⑤ 最近列表按"事情发生的时间"倒序（不是按入库时间）
    var recent69 = await repo69.GetRecentAsync(10);
    Check("最近的排最前（按发生时间，不是按记录时间）",
        recent69.First().Id == other69!.Id, recent69.First().Title);

    // ⑥ 硬删：行真的没了（设计定稿：不做回收站）
    Check("删掉一条成就", await repo69.DeleteAsync(a69.Id));
    await using (var db69b = factory69.CreateDbContext())
    {
        Check("硬删之后库里查不到（不是软删）",
            !await db69b.Achievements.IgnoreQueryFilters().AnyAsync(x => x.Id == a69.Id));
    }

    try { File.Delete(dbFile69); } catch { }

    // ---- 接线：动作、提示词、两个界面 ----
    var src69 = FindSrcRoot();
    string Read69(string rel) => src69 is null ? "" : ReadSource(src69, rel);

    var agent69 = Read69(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    Check("AI 不再有 record_growth 分支 / 成就写入（成就已收起；AchievementRepository 保留）",
        !agent69.Contains("IsRecordGrowth") && !agent69.Contains("_achievements")
        && File.Exists(Path.Combine(src69!, "DayManager.Data", "Modules", "Achievements", "AchievementRepository.cs")));

    var prompt69 = Read69(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend69 = Read69(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
    Check("提示词不再给 record_growth 工具", !prompt69.Contains("record_growth") && !friend69.Contains("record_growth"));
    Check("提示词不再写成就触发规则（只有报喜/明确要求才记）", !prompt69.Contains("触发只有两种"));
    Check("提示词不再写「普通勾完成不记」", !prompt69.Contains("普通勾完成不记"));
    Check("成就不再作为既成事实常驻喂给模型（成就要看走「我」页）",
        !prompt69.Contains("他做成的") && !friend69.Contains("他做成的"));

    // 蒸馏不得碰成就：MemoryService 里不该出现 Achievement 的任何写操作。
    var memo69 = Read69(Path.Combine("DayManager.Api", "Modules", "Memory", "MemoryService.cs"));
    Check("记忆蒸馏完全不碰成就（两张表互不干扰）", !memo69.Contains("Achievement"));

    // 【2026-12-04 定稿 2.5】展柜和记忆搬到新的「我」页，时间页只留时间账。
    var meXaml69 = src69 is null ? "" : File.ReadAllText(
        Path.Combine(src69, "DayManager.App", "Modules", "Memory", "MePage.xaml"));
    Check("「我」页有「做成的」一栏", meXaml69.Contains("做成的"));
    // 2026-12-22 修稳单 §4：记忆卡标题统一改叫「记忆」（旧名「它记的你」已全部清掉）。
    Check("「我」页记忆卡标题是「记忆」", meXaml69.Contains("Text=\"记忆\"") && !meXaml69.Contains("它记的你"));

    var timeXaml69 = src69 is null ? "" : File.ReadAllText(
        Path.Combine(src69, "DayManager.App", "Modules", "Time", "TimePage.xaml"));
    Check("时间页已不再显示成就/记忆（定稿：时间页只留时间账）",
        !timeXaml69.Contains("Text=\"做成的\"") && !timeXaml69.Contains("Text=\"它记的你\""));

    var detailXaml69 = src69 is null ? "" : File.ReadAllText(
        Path.Combine(src69, "DayManager.App", "Modules", "Goals", "ProjectDetailPage.xaml"));
    Check("大任务详情有「收获」折叠区", detailXaml69.Contains("Text=\"收获\""));
}

// ===== 第 70 节：成就的验收四项（凭证 / 可改时间 / 学习类候选 / 主题聚合）=====
{
    var src70 = FindSrcRoot();
    string Read70(string rel) => src70 is null ? "" : ReadSource(src70, rel);

    // ---- ① 学习类候选：只对学习类给，普通勾完成不给 ----
    Item Make70(string title, CompletionMode mode = CompletionMode.Once, VerdictMode verdict = VerdictMode.Judged) => new()
    {
        Title = title,
        CompletionMode = mode,
        VerdictMode = verdict,
        Shape = ItemShape.DayTask
    };

    Check("学习类：名词标题挂在学习类大任务下，补成一句「学会了X」",
        AchievementSuggestion.Suggest(Make70("并查集"), new[] { "学算法" }) == "学会了并查集",
        AchievementSuggestion.Suggest(Make70("并查集"), new[] { "学算法" }) ?? "null");
    Check("有学习动词的标题直接当候选（不再补「学会了」，否则是病句）",
        AchievementSuggestion.Suggest(Make70("复习并查集")) == "复习并查集");
    Check("学习类：标题本身已是完成句就用原话",
        AchievementSuggestion.Suggest(Make70("读完了《活着》")) == "读完了《活着》");
    Check("普通任务不给候选（买菜不该进展柜）",
        AchievementSuggestion.Suggest(Make70("买牛奶")) is null);
    Check("容器不给候选", AchievementSuggestion.Suggest(Make70("学完算法", CompletionMode.ByChildren)) is null);
    Check("守住类（0 点睡觉）不给候选",
        AchievementSuggestion.Suggest(Make70("学 0 点睡觉", verdict: VerdictMode.Never)) is null);

    // ---- ② 可改时间 + 凭证（真库）----
    var dbFile70 = Path.Combine(Path.GetTempPath(), $"dm-smoke-ach2-{Guid.NewGuid():N}.db");
    var factory70 = new TestFactory(dbFile70);
    await using (var db70 = factory70.CreateDbContext())
    {
        await db70.Database.EnsureCreatedAsync();
    }

    var repo70 = new AchievementRepository(factory70);
    var a70 = await repo70.AddAsync("蓝桥杯省三", rank: "省三", topic: "算法");

    var newDay70 = a70!.AchievedAt.AddDays(-20);
    var updated70 = await repo70.UpdateAsync(a70.Id, a70.Title, a70.Rank, a70.Topic, "当时很意外", newDay70);
    Check("改时间生效（报喜常是上个月的事，要能改回去）",
        updated70 is not null && Math.Abs((updated70.AchievedAt - newDay70).TotalSeconds) < 2);
    Check("改时间时其余字段不丢",
        updated70!.Rank == "省三" && updated70.Topic == "算法" && updated70.Note == "当时很意外");

    var fakePath70 = Path.Combine(Path.GetTempPath(), $"ach-{Guid.NewGuid():N}.png");
    await repo70.SetAttachmentAsync(a70.Id, fakePath70);
    var withReceipt70 = (await repo70.GetRecentAsync(5)).First(x => x.Id == a70.Id);
    Check("凭证路径存下来了，界面据此显示缩略图",
        withReceipt70.AttachmentPath == fakePath70 && withReceipt70.HasAttachment);
    Check("没有凭证的条目不显示缩略图（空路径不占位）", !withReceipt70.HasAttachment == false);

    await repo70.SetAttachmentAsync(a70.Id, null);
    Check("凭证可以摘掉",
        (await repo70.GetRecentAsync(5)).First(x => x.Id == a70.Id).AttachmentPath is null);

    try { File.Delete(dbFile70); } catch { }

    // ---- ③ 主题聚合 + ④ 接线（凭证按钮、改时间、候选浮层）----
    var timeVm70 = Read70(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"));
    Check("展柜按主题聚合，没主题的归到「其它」",
        timeVm70.Contains("RebuildAchievementRows") && timeVm70.Contains("\"其它\""));
    Check("只有一个主题时不写小标题（避免纯噪音）", timeVm70.Contains("groups.Count() > 1"));
    var meCmd70 = Read70(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"));
    Check("删成就时顺手清本地凭证文件", meCmd70.Contains("TryDelete"));

    var timeXaml70 = Read70(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
    Check("「我」页有「凭证」「看图」「改日期」入口",
        timeXaml70.Contains("凭证") && timeXaml70.Contains("看图") && timeXaml70.Contains("改日期"));
    Check("有凭证的成就显示缩略图", timeXaml70.Contains("ReceiptPath"));

    var attach70 = Read70(Path.Combine("DayManager.App", "Modules", "Achievements", "AchievementAttachmentService.cs"));
    Check("凭证原图是复制进本地目录（不是只存他选的路径）",
        attach70.Contains("File.Create(target)") && attach70.Contains("achievements"));

    var mainVm70 = Read70(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Achievement.cs"));
    Check("勾完成时给可改的候选（记下来 / 改一下 / 不用）",
        mainVm70.Contains("OfferAchievement") && mainVm70.Contains("EditAchievementCandidateAsync"));
}

// ===== 第 71 节：AI 写不下细节（交接单 12-04 第一节「先修」）=====
// 用户报的病：建日程时把所有信息塞进标题，标题很长，清单没法扫。
// 根因有两条：create 工具没有 notes 参数；拼清单时也不带 notes（读不到已有备注）。
{
    var src71 = FindSrcRoot();
    string Read71(string rel) => src71 is null ? "" : ReadSource(src71, rel);

    // ---- ① create / rename 都能带 notes ----
    var models71 = Read71(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    Check("AiAction 有 notes 字段", models71.Contains("public string? Notes"));

    var create71 = Read71(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Create.cs"));
    Check("create 把 notes 落进库", create71.Contains("entity.Notes = notes"));

    var update71 = Read71(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Update.cs"));
    Check("update_item 也能顺带补备注（UpdateDetailsAsync + action.Notes）",
        update71.Contains("UpdateDetailsAsync") && update71.Contains("action.Notes"));

    // ---- ② 提示词：标题 ≤20 字、细节进备注、清单带备注摘要 ----
    var prompt71 = Read71(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend71 = Read71(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"))
        + Read71(Path.Combine("DayManager.Core", "Modules", "Chat", "ToolRegistry.cs"));
    var helper71 = Read71(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
    Check("工具 schema 要求标题一句话 ≤20 字", friend71.Contains("title（必填，一句话 ≤20 字）"));
    Check("工具 schema 要求材料/链接/步骤进 notes", friend71.Contains("notes（细节全放这里）"));
    Check("query_items 拼清单时带备注摘要（模型读得到已有备注）",
        helper71.Contains("备注：") && helper71.Contains("FormatItemLine"));

    // ---- ③ 卡片标题单行截断（第二道保险） ----
    var mainXaml71 = src71 is null ? "" : File.ReadAllText(
        Path.Combine(src71, "DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    Check("卡片标题单行截断", mainXaml71.Contains("MaxLines=\"1\""));

    // ---- ④ 真库：备注写得进去、读得出来 ----
    var dbFile71 = Path.Combine(Path.GetTempPath(), $"dm-smoke-notes-{Guid.NewGuid():N}.db");
    var factory71 = new TestFactory(dbFile71);
    await using (var db71 = factory71.CreateDbContext())
    {
        await db71.Database.EnsureCreatedAsync();
    }

    var repo71 = new ItemRepository(factory71);
    var today71 = DateOnly.FromDateTime(DateTime.Now);
    var made71 = await repo71.AddToDayAsync("交开题报告", today71);

    var longNote71 = "材料：开题报告 PDF、导师邮件截图。链接：https://example.com/x 步骤：先改摘要再发给老师。";
    await repo71.UpdateDetailsAsync(made71.Id, made71.Title, longNote71, 40, Priority.Normal);

    var back71 = (await repo71.GetDayListAsync(today71)).First(x => x.Id == made71.Id);
    Check("备注落库并读得出来", back71.Notes == longNote71);
    Check("标题没有被备注污染（标题还是一句话）", back71.Title == "交开题报告");

    try { File.Delete(dbFile71); } catch { }
}

// ===== 第 72 节：通知改造（交接单第一批 1）=====
// 标题放信息、按钮「开始 / 推后 10 分钟」、点输入口直达那条任务。
{
    var src72 = FindSrcRoot();
    string Read72(string rel) => src72 is null ? "" : ReadSource(src72, rel);

    Check("新增「日程前」通知类型（左做动作 / 右别管我）",
        Enum.IsDefined(typeof(DayManager.Core.Common.NoticeKind),
            DayManager.Core.Common.NoticeKind.UpcomingTask));
    Check("新增「开始」与「推后」两个动作",
        Enum.IsDefined(typeof(DayManager.Core.Common.NoticeAction), DayManager.Core.Common.NoticeAction.Start)
        && Enum.IsDefined(typeof(DayManager.Core.Common.NoticeAction), DayManager.Core.Common.NoticeAction.Delay));

    var notifier72 = Read72(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));
    Check("通知为日程前场合画「开始 / 推后 10 分钟」",
        notifier72.Contains("\"开始\"") && notifier72.Contains("推后 10 分钟"));
    Check("点击能区分 start / delay", notifier72.Contains("\"start\"") && notifier72.Contains("\"delay\""));

    var nudge72 = Read72(Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs"));
    Check("标题里放信息（HH:mm + 任务名），不放场合名",
        nudge72.Contains("$\"{when} {what}\""));
    Check("tag 带上那条的 id（按钮才知道是哪一条）",
        nudge72.Contains("NoticePrefix + \"before:\""));
    Check("按「开始」直接开表，不要求他再去点一次",
        nudge72.Contains("HandleBeforeNoticeAsync") && nudge72.Contains("ToggleStartPauseAsync"));
    Check("按「推后」10 分钟后再提一次（不另写定时器）",
        nudge72.Contains("AddMinutes(10)") && nudge72.Contains("ReadDelayAtAsync"));
    Check("点正文直达那条任务（恢复窗口 + 开出编辑弹窗）",
        nudge72.Contains("OpenItemAsync") && nudge72.Contains("PushModalAsync(new ItemEditPage"));
}

// ===== 第 73 节：「等会儿」量化（交接单第一批 2）=====
// 旧版通知只有「知道了 / 今天别再提」：前者等于没做，后者太狠。
// 现在给 5 / 10 / 30 三档具体时间，右边仍是「别管我」。
{
    var src73 = FindSrcRoot();
    string Read73(string rel) => src73 is null ? "" : ReadSource(src73, rel);

    Check("三档动作都在枚举里",
        Enum.IsDefined(typeof(DayManager.Core.Common.NoticeAction), DayManager.Core.Common.NoticeAction.Later5)
        && Enum.IsDefined(typeof(DayManager.Core.Common.NoticeAction), DayManager.Core.Common.NoticeAction.Later10)
        && Enum.IsDefined(typeof(DayManager.Core.Common.NoticeAction), DayManager.Core.Common.NoticeAction.Later30));

    var notifier73 = Read73(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));

    // 【文案为什么这么短】2026-12-04 真机截图：四个按钮在通知带里被均分宽度，
    // 「等 5 分钟」折成两行（"等 5 分 / 钟"）。按钮宽度控不了，只能压字数。
    Check("干预通知画「5 / 10 / 30 分钟」+「别再提」（短到不会折行）",
        notifier73.Contains("\"5 分钟\"") && notifier73.Contains("\"10 分钟\"")
        && notifier73.Contains("\"30 分钟\"") && notifier73.Contains("\"别再提\""));
    Check("不再使用会折行的旧按钮文案",
        !notifier73.Contains("AppNotificationButton(\"等 5 分钟\")")
        && !notifier73.Contains("AppNotificationButton(\"等 10 分钟\")")
        && !notifier73.Contains("AppNotificationButton(\"今天别再提了\")"));
    Check("点击参数 later5 / later10 / later30 都能解析",
        notifier73.Contains("\"later5\"") && notifier73.Contains("\"later10\"") && notifier73.Contains("\"later30\""));

    var svc73 = Read73(Path.Combine("DayManager.App", "Modules", "Proactive", "InterventionService.cs"));
    Check("服务端把「等会儿」换算成冷却期提前结束",
        svc73.Contains("minutes - cooldown"));
    Check("整日赦免仍然可用（Snooze 逻辑没被替换）",
        svc73.Contains("SnoozeAsync") && svc73.Contains("NoticeAction.Snooze"));

    // ---- 冷却算术：按「等 10 分钟」之后，10 分钟到点应该重新开口 ----
    var now73 = new DateTimeOffset(2026, 12, 4, 20, 0, 0, TimeSpan.FromHours(8));

    InterventionContext Ctx73(DateTimeOffset now, DateTimeOffset? last) => new(
        AppId: "bilibili",
        AppName: "哔哩哔哩",
        ContinuousMinutes: 40,
        Kind: AppKind.Entertainment,
        Enabled: true,
        ThresholdMinutes: 30,
        CooldownMinutes: 30,
        LastNotifiedAt: last,
        SnoozedOn: null,
        Today: DateOnly.FromDateTime(now.DateTime),
        RemainingCount: 2,
        FirstRemainingTitle: "写报告",
        Now: now);

    // 用户按了「等 10 分钟」：lastNotified 被挪成 now + (10 - 30) = now - 20 分钟。
    var shifted73 = now73.AddMinutes(10 - 30);

    Check("刚按完「等 10 分钟」时还在冷却（不会立刻再弹）",
        InterventionDecider.Decide(Ctx73(now73, shifted73)).Notice is null);
    Check("10 分钟到点后重新开口",
        InterventionDecider.Decide(Ctx73(now73.AddMinutes(10), shifted73)).Notice is not null);
}

// ===== 第 74 节：事件型委托（交接单第一批 3）=====
// 「等我写完报告提醒我交」：触发条件从时间换成"那条做完"。
// 走同一个 FollowUp 开口（不新开场合）；一直不做 → 兜底日期那天问一次。
{
    var dbFile74 = Path.Combine(Path.GetTempPath(), $"dm-smoke-trigger-{Guid.NewGuid():N}.db");
    var factory74 = new TestFactory(dbFile74);
    await using (var db74 = factory74.CreateDbContext())
    {
        await db74.Database.EnsureCreatedAsync();
    }

    var items74 = new ItemRepository(factory74);
    var promises74 = new PromiseRepository(factory74);
    var today74 = DateOnly.FromDateTime(DateTime.Now);

    var report74 = await items74.AddToDayAsync("写完报告", today74);

    var evt74 = await promises74.AddDelegationAsync(
        "提醒我交报告",
        DateTimeOffset.Now.AddHours(3),
        triggerKind: PromiseTriggerKind.ItemDone,
        triggerItemId: report74.Id);

    Check("事件型委托落库了，触发条件存在", evt74 is not null
        && evt74.TriggerKind == PromiseTriggerKind.ItemDone
        && evt74.TriggerItemId == report74.Id);

    var reloaded74 = (await promises74.GetPendingAsync()).First(x => x.Id == evt74!.Id);
    Check("读回来还是事件型（不是默认成按时间）",
        reloaded74.TriggerKind == PromiseTriggerKind.ItemDone && reloaded74.TriggerItemId == report74.Id);

    // 触发任务还没做完 → 不该算"到点"
    var trigger74 = await items74.GetByIdAsync(report74.Id);
    Check("触发任务没做完时不算到点", trigger74?.Status != ItemStatus.Done);

    // 做完之后 → 应该被认出来
    await items74.ToggleDoneAsync(report74.Id);
    trigger74 = await items74.GetByIdAsync(report74.Id);
    Check("触发任务做完之后能被认出来（客户端据此开口）", trigger74?.Status == ItemStatus.Done);

    // 按时间的委托不受影响（默认 Time）
    var timed74 = await promises74.AddDelegationAsync("问问报告", DateTimeOffset.Now.AddMinutes(-1));
    Check("不带 id 的委托仍然是按时间触发", timed74!.TriggerKind == PromiseTriggerKind.Time);

    try { File.Delete(dbFile74); } catch { }

    // ---- 接线 ----
    var src74 = FindSrcRoot();
    string Read74(string rel) => src74 is null ? "" : ReadSource(src74, rel);

    var agent74 = Read74(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    Check("AgentService 不再写委托事件型（PromiseTriggerKind 已摘掉；客户端 nudge 类保留）",
        !agent74.Contains("PromiseTriggerKind.ItemDone"));

    var prompt74 = Read74(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    Check("提示词不再教「等我做完 X」怎么落（promise 已收起）", !prompt74.Contains("等我做完"));

    var nudge74 = Read74(Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs"));
    Check("客户端按触发任务是否完成来判断到点", nudge74.Contains("ItemStatus.Done"));
    Check("一直不做有兜底：过了日期也问一次", nudge74.Contains("dueAt < dayStart"));
}

// ===== 第 75 节：起身提醒（第一批 4）+ 停在哪（第一批 5）=====
{
    var src75 = FindSrcRoot();
    string Read75(string rel) => src75 is null ? "" : ReadSource(src75, rel);

    // ---- 起身提醒 ----
    var standup75 = Read75(Path.Combine("DayManager.App", "Modules", "Proactive", "StandupReminderService.cs"));
    Check("起身提醒是独立服务（不塞进干预引擎）", standup75.Contains("class StandupReminderService"));
    Check("默认关：读策略时的默认值是 false", standup75.Contains("StandupEnabled, false"));
    Check("按「连续前台时长」判断，不是今天累计",
        standup75.Contains("GetContinuousForegroundMinutesAsync"));
    Check("按「再坐 30 分钟」能推后（不另排定时器）", standup75.Contains("NoticeAction.Later30"));

    var notifier75 = Read75(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));
    Check("起身通知两个按钮：起来走走 / 再坐 30 分钟",
        notifier75.Contains("起来走走") && notifier75.Contains("再坐 30 分钟"));

    var settings75 = Read75(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    Check("设置页有起身提醒开关与阈值", settings75.Contains("起身提醒") && settings75.Contains("120 分钟"));

    // 连续时长算法：连着的一段 vs 中间离开过
    var dbFile75 = Path.Combine(Path.GetTempPath(), $"dm-smoke-standup-{Guid.NewGuid():N}.db");
    var factory75 = new TestFactory(dbFile75);
    await using (var db75 = factory75.CreateDbContext())
    {
        await db75.Database.EnsureCreatedAsync();
    }

    var usage75 = new UsageRepository(factory75, new WorkSegmentRepository(factory75));
    var now75 = DateTimeOffset.Now;

    // 连续 100 分钟（两段各 50，中间 0 空档）
    await using (var db75a = factory75.CreateDbContext())
    {
        db75a.UsageSessions.Add(new UsageSession
        {
            AppId = "code", AppName = "VS Code", Platform = DevicePlatform.Windows,
            StartAt = now75.AddMinutes(-100), EndAt = now75.AddMinutes(-50),
            DurationSeconds = 50 * 60
        });
        db75a.UsageSessions.Add(new UsageSession
        {
            AppId = "code", AppName = "VS Code", Platform = DevicePlatform.Windows,
            StartAt = now75.AddMinutes(-50), EndAt = now75,
            DurationSeconds = 50 * 60
        });
        await db75a.SaveChangesAsync();
    }

    var continuous75 = await usage75.GetContinuousForegroundMinutesAsync(now75);
    Check("连着坐 100 分钟能算出来", continuous75 >= 99 && continuous75 <= 101, continuous75.ToString());

    // 中间空了 30 分钟 → 只算最后一段
    await using (var db75b = factory75.CreateDbContext())
    {
        var rows = await db75b.UsageSessions.OrderBy(x => x.StartAt).ToListAsync();
        rows[1].StartAt = now75.AddMinutes(-20);
        rows[1].EndAt = now75;
        await db75b.SaveChangesAsync();
    }

    var afterGap75 = await usage75.GetContinuousForegroundMinutesAsync(now75);
    Check("中间离开过就重新算（只剩最后 20 分钟）", afterGap75 <= 21, afterGap75.ToString());

    // ---- 停在哪 ----
    var items75 = new ItemRepository(factory75);
    var task75 = await items75.AddToDayAsync("写第三章", DateOnly.FromDateTime(DateTime.Now));

    var saved75 = await items75.SetProgressNoteAsync(task75.Id, "第三节第一段");
    Check("「停在哪」存得下来", saved75?.ProgressNote == "第三节第一段");

    var reloaded75 = await items75.GetByIdAsync(task75.Id);
    Check("读回来还在（下次打开能接着做）", reloaded75?.ProgressNote == "第三节第一段");

    var cleared75 = await items75.SetProgressNoteAsync(task75.Id, "   ");
    Check("传空就清掉（可跳过）", cleared75?.ProgressNote is null);

    var long75 = await items75.SetProgressNoteAsync(task75.Id, new string('x', 300));
    Check("超长截到 200 字（卡片一行放不下那么多）", long75?.ProgressNote?.Length == 200);

    try { File.Delete(dbFile75); } catch { }

    var skin75 = Read75(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"));
    Check("卡片上会显示「推进到：…」", skin75.Contains("推进到："));
    var focus75 = Read75(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Focus.cs"));
    Check("10 分钟收尾时问他一句「停在哪」（可跳过）",
        focus75.Contains("停在哪") && focus75.Contains("SetProgressNoteAsync"));
    var prompt75 = Read75(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    Check("模型不再常驻看到推进（不注入清单；推进仍在界面/数据层）",
        !prompt75.Contains("推进到：") && skin75.Contains("推进到："));
}

// ===== 第 76 节：占时段「体积」（交接单第二批 7）=====
// 拖延的根因不是提醒不够，是"只有日期没有时段"——那种日程不占今天的位置，所以永远可以推。
{
    Item Make76(string title, ItemStatus status = ItemStatus.Pending, int? estimate = 30,
        DateTimeOffset? startAt = null, ItemShape shape = ItemShape.DayTask) => new()
    {
        Title = title,
        Status = status,
        Shape = shape,
        EstimateMinutes = estimate,
        StartAt = startAt
    };

    var withTime76 = new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.FromHours(8));

    // ① 没排时段的要数出来
    var load76 = DayLoadCalculator.Compute(
        new[]
        {
            Make76("写报告"),                                   // 没钟点 → 未排
            Make76("开组会", startAt: withTime76),               // 有钟点 → 排了
            Make76("已做完的", status: ItemStatus.Done),
            Make76("只有截止日", shape: ItemShape.DeadlineOnly)  // 定段本来不属于某一天
        },
        capacityMinutes: 0);

    Check("没排时段的条数算得对（只数还没做完、且没有钟点的）",
        load76.UnplacedCount == 1, load76.UnplacedCount.ToString());
    Check("容量未知时不做超载判断", !load76.IsOverloaded && !load76.CapacityKnown);
    Check("「还有 N 件没排时段」这句话有", load76.UnplacedText.Contains("没排时段"));

    // ② 超载：超过平时那档的 1.25 倍才说
    var below76 = DayLoadCalculator.Compute(
        new[] { Make76("a"), Make76("b"), Make76("c") }, capacityMinutes: 120);   // 90 分钟
    Check("没超平时那档就不说", !below76.IsOverloaded);

    var over76 = DayLoadCalculator.Compute(
        new[] { Make76("a"), Make76("b"), Make76("c"), Make76("d"), Make76("e") },
        capacityMinutes: 120);                                                    // 150 分钟 > 150? 150 > 120*1.25=150 → 不超
    Check("刚好等于 1.25 倍还不算超", !over76.IsOverloaded);

    var over276 = DayLoadCalculator.Compute(
        new[] { Make76("a"), Make76("b"), Make76("c"), Make76("d"), Make76("e"), Make76("f") },
        capacityMinutes: 120);                                                    // 180 分钟
    Check("明显超了才说一句", over276.IsOverloaded);
    Check("超载那句话不报精确余额（只说几小时+比平时多）",
        over276.OverloadText.Contains("比平时多") && !over276.OverloadText.Contains("分"),
        over276.OverloadText);

    // ③ 没写预计时长的按 20 分钟折算（否则会系统性低估、永远判不出超载）
    var noEstimate76 = DayLoadCalculator.Compute(
        new[] { Make76("a", estimate: null), Make76("b", estimate: null) }, capacityMinutes: 0);
    Check("没填预计的条目按默认 20 分钟折算",
        noEstimate76.PlannedMinutes == 40, noEstimate76.PlannedMinutes.ToString());

    // ---- 接线 ----
    var src76 = FindSrcRoot();
    string Read76(string rel) => src76 is null ? "" : ReadSource(src76, rel);

    var vm76 = Read76(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs"));
    Check("第一次问一次「一天大概几小时能做事」", vm76.Contains("一天大概有几小时能做事"));
    Check("超载时给的是选项（改期 / 改预计），不是自动改数据",
        vm76.Contains("ResolveOverloadCommand") || vm76.Contains("ResolveOverloadAsync"));
    Check("「现在排」直接打开没排时段的那一条", vm76.Contains("PlaceUnplacedAsync"));

    var mainXaml76 = src76 is null ? "" : File.ReadAllText(
        Path.Combine(src76, "DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    Check("未排时段可保留，旧提示带不占据日程页", vm76.Contains("UnplacedText")
        && !mainXaml76.Contains("{Binding HasUnplaced}") && mainXaml76.Contains("{Binding PendingRows}"));
    Check("保留负荷计算，日程建议可以忽略", vm76.Contains("OverloadText")
        && mainXaml76.Contains("{Binding ShowAdvice}") && mainXaml76.Contains("IgnoreAdviceCommand"));
}

// ===== 第 77 节：规矩（用话说，系统执行）=====
// 三类：时间免打扰 / 对象豁免 / 说话方式。存结构化，执行在代码里。
{
    var fri = new DateOnly(2026, 12, 4);   // 周五
    var sat = new DateOnly(2026, 12, 5);   // 周六
    var wed = new DateOnly(2026, 12, 2);   // 周三

    UserRule MakeRule(RuleKind kind, RuleScope scope, string value,
        DateTimeOffset? from = null, DateTimeOffset? to = null,
        RuleStatus status = RuleStatus.Active) => new()
    {
        Kind = kind, Scope = scope, ScopeValue = value, SourceText = "以后周五别给我排事",
        FromAt = from, ToAt = to, Status = status
    };

    // ① 时间免打扰
    var fridayRule = new[] { MakeRule(RuleKind.TimeUnavailable, RuleScope.Weekday, "Friday") };
    Check("周五被规矩挡住", RuleFilter.IsDayBlocked(fridayRule, fri));
    Check("周六不受影响", !RuleFilter.IsDayBlocked(fridayRule, sat));
    Check("能说清是哪条规矩挡的",
        RuleFilter.BlockingRuleFor(fridayRule, fri)?.Summary == "周五不排事");

    var disabled = new[] { MakeRule(RuleKind.TimeUnavailable, RuleScope.Weekday, "Friday", status: RuleStatus.Disabled) };
    Check("停用的规矩不拦任何东西", !RuleFilter.IsDayBlocked(disabled, fri));

    var weekend = new[] { MakeRule(RuleKind.TimeUnavailable, RuleScope.Weekday, "Weekend") };
    Check("「周末」挡住周六", RuleFilter.IsDayBlocked(weekend, sat));
    Check("「周末」不挡周三", !RuleFilter.IsDayBlocked(weekend, wed));

    // 有效期：只在这段时间内生效（考试周）
    var ranged = new[] { MakeRule(RuleKind.TimeUnavailable, RuleScope.DateRange, "Friday",
        from: new DateTimeOffset(new DateTime(2026, 12, 1), TimeSpan.FromHours(8)),
        to: new DateTimeOffset(new DateTime(2026, 12, 3), TimeSpan.FromHours(8))) };
    Check("过了有效期就不拦了", !RuleFilter.IsDayBlocked(ranged, fri));

    // ② 对象豁免
    var exempt = new[] { MakeRule(RuleKind.ObjectExempt, RuleScope.Project, "开题报告") };
    Check("说过的对象不再被开口提", RuleFilter.IsObjectExempt(exempt, "改开题报告第三节"));
    Check("别的对象不受影响", !RuleFilter.IsObjectExempt(exempt, "买牛奶"));
    Check("没写内容不误判", !RuleFilter.IsObjectExempt(exempt, null));

    // ③ 拼给提示词
    var prompt = RuleFilter.ToPromptLines(new[]
    {
        MakeRule(RuleKind.TimeUnavailable, RuleScope.Weekday, "Friday"),
        MakeRule(RuleKind.ObjectExempt, RuleScope.Project, "开题报告"),
        MakeRule(RuleKind.TimeUnavailable, RuleScope.Weekday, "Monday", status: RuleStatus.Disabled)
    });
    Check("提示词里有生效的规矩（停用的不带）",
        prompt.Contains("周五不排事") && prompt.Contains("开题报告") && !prompt.Contains("周一不排事"));

    // ④ 真库：落库 / 去重 / 停用 / 删除
    var dbFile77 = Path.Combine(Path.GetTempPath(), $"dm-smoke-rules-{Guid.NewGuid():N}.db");
    var factory77 = new TestFactory(dbFile77);
    await using (var db77 = factory77.CreateDbContext())
    {
        await db77.Database.EnsureCreatedAsync();
    }

    var rules77 = new RuleRepository(factory77);
    var newR77 = await rules77.AddAsync(RuleKind.TimeUnavailable, RuleScope.Weekday, "Friday", "以后周五别给我排事");
    var again77 = await rules77.AddAsync(RuleKind.TimeUnavailable, RuleScope.Weekday, "Friday", "再说一遍");
    Check("同一类同一条不重复落", newR77 is not null && again77?.Id == newR77!.Id);

    Check("读得到（我设过的规矩列表用）", (await rules77.GetAllAsync()).Count == 1);
    Check("生效中的能被执行点拿到", (await rules77.GetActiveAsync()).Count == 1);

    await rules77.SetStatusAsync(newR77!.Id, RuleStatus.Disabled);
    Check("停用之后执行点就看不到它了", (await rules77.GetActiveAsync()).Count == 0);

    Check("删除是真的删", await rules77.DeleteAsync(newR77.Id) && (await rules77.GetAllAsync()).Count == 0);

    try { File.Delete(dbFile77); } catch { }

    // ⑤ 接线：AI 工具 / 排程拦截 / 开口前过滤 / 「我」页列表
    var src77 = FindSrcRoot();
    string Read77(string rel) => src77 is null ? "" : ReadSource(src77, rel);
    var agent77 = Read77(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));

    Check("AI 不再有 add_rule 工具（规矩收起；RuleRepository / 规则执行仍保留）",
        !agent77.Contains("IsAddRule") && !agent77.Contains("\"add_rule\"")
        && File.Exists(Path.Combine(src77!, "DayManager.Data", "Modules", "Proactive", "RuleRepository.cs")));
    Check("排程不再走规矩拦截（BlockingRuleFor 已从 AgentService 摘掉；RuleFilter 保留）",
        !agent77.Contains("BlockingRuleFor"));
    Check("开口判定之前按对象豁免过滤", Read77(Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs")).Contains("IsObjectExempt"));
    Check("「我」页能看、能停用、能删",
        Read77(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml")).Contains("我设过的规矩"));
}

// ===== 第 78 节：两个线上 bug 的回归守卫（2026-12-04 晚）
// ① 设置页一打开就抛 ArgumentException：CommandParameter 传的是字符串，
//    而命令声明成了 RelayCommand<int> → MAUI 用字符串问 CanExecute 时直接抛。
// ② 侧边栏是自定义 FlyoutContent（硬编码五项），新加的「我」页没挂入口 → 页面无法到达。
{
    var src78 = FindSrcRoot();
    string Read78(string rel) => src78 is null ? "" : ReadSource(src78, rel);

    var settingsVm78 = Read78(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Behaviour.cs"));
    // 晚间时间改成 TimePicker 之后不再走 CommandParameter；现在两个"档位/chip"命令仍收 string：
    // 起身阈值 60/90/120、日界 0–6。
    Check("档位类命令收 string 参数（XAML 的 CommandParameter 永远是字符串）",
        settingsVm78.Contains("SetStandupMinutesAsync(string value)")
        && settingsVm78.Contains("SetDayStartHourAsync(string value)"));
    Check("不再有 RelayCommand<int> 被 XAML 传字符串的危险写法",
        !settingsVm78.Contains("SetStandupMinutesAsync(int "));

    var shellXaml78 = Read78(Path.Combine("DayManager.App", "AppShell.xaml"));
    Check("自定义侧边栏里有「我」这一项", shellXaml78.Contains("NavMeText"));
    Check("「我」项绑到了 MeItem 的切换", Read78(Path.Combine("DayManager.App", "AppShell.xaml.cs"))
        .Contains("CurrentItem = MeItem"));
    Check("「我」页本身在 Shell 里注册了路由", shellXaml78.Contains("Route=\"MePage\""));
}

// ===== 第 79 节：时间页彻底瘦身（变化 / 依据也搬去「我」页）=====
{
    var src79 = FindSrcRoot();
    var meXaml79 = src79 is null ? "" : File.ReadAllText(Path.Combine(src79, "DayManager.App", "Modules", "Memory", "MePage.xaml"));
    var timeXaml79 = src79 is null ? "" : File.ReadAllText(Path.Combine(src79, "DayManager.App", "Modules", "Time", "TimePage.xaml"));

    Check("「我」页有「我是什么样」（画像 + 变化）", meXaml79.Contains("我是什么样"));
    Check("「我」页有画像行与变化行", meXaml79.Contains("ProfileRows") && meXaml79.Contains("TrendRows"));

    // 只查绑定：注释里提到"搬到哪了"是正常的（那是有意的说明）。
    Check("时间页不再显示画像/变化",
        !timeXaml79.Contains("ProfileRows") && !timeXaml79.Contains("TrendRows"));
    Check("时间页仍保留时间账（今天 / 这周两档 + 总时长 / 分类 / 应用排行）",
        timeXaml79.Contains("今天") && timeXaml79.Contains("这周")
        && timeXaml79.Contains("分类") && timeXaml79.Contains("应用排行"));

    var vm79 = src79 is null ? "" : ReadSource(src79, Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"));
    var load79At = vm79.IndexOf("private async Task LoadMePageAsync()", StringComparison.Ordinal);
    var load79Body = load79At < 0 ? "" : vm79.Substring(load79At, Math.Min(400, vm79.Length - load79At));
    Check("「我」页刷新加载记忆与足迹，不再顺手算画像/变化/旧规矩（已收起）",
        load79At >= 0 && load79Body.Contains("LoadMemoriesAsync")
        && !load79Body.Contains("LoadProfileAsync")
        && !load79Body.Contains("LoadRulesAsync")
        && !vm79.Contains("DistillMemoriesAsync"));
}

// ===== 第 80 节：通知按钮按场合分区（2026-12-04 晚修）=====
// 晚间总结曾经挂着干预的「等 5 / 10 / 30 分钟」——那四个按钮对一条纯消息
// 全是假的（没有可延后的拦截，按了什么都发生不了）。现在纯消息走 Proactive。
{
    var src80 = FindSrcRoot();
    string Read80(string rel) => src80 is null ? "" : ReadSource(src80, rel);

    Check("通知类型里有「AI 主动开口」这一种",
        Enum.IsDefined(typeof(DayManager.Core.Common.NoticeKind),
            DayManager.Core.Common.NoticeKind.Proactive));
    Check("新增「打开」这个动作",
        Enum.IsDefined(typeof(DayManager.Core.Common.NoticeAction),
            DayManager.Core.Common.NoticeAction.Open));

    var notifier80 = Read80(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));
    Check("主动开口只画「打开 / 别再提」（左边做动作、右边别管我）",
        notifier80.Contains("kind == NoticeKind.Proactive")
        && notifier80.Contains("AppNotificationButton(\"打开\")")
        && notifier80.Contains("AppNotificationButton(\"别再提\")"));
    Check("点击参数 open 能被识别", notifier80.Contains("\"open\" => NoticeAction.Open"));

    var nudge80 = Read80(Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs"));
    Check("主动开口默认走 Proactive，不再默认 Intervention",
        nudge80.Contains("var noticeKind = NoticeKind.Proactive"));
    Check("只有「日程前」这一种才换成 UpcomingTask",
        nudge80.Contains("noticeKind = NoticeKind.UpcomingTask"));
    Check("点「打开」/点正文都去对话页",
        nudge80.Contains("OpenChatAsync") && nudge80.Contains("x.Route == \"ChatPage\""));

    // 排版只能真机看，但要能立刻触发：不必等到晚上。
    var svc80 = Read80(Path.Combine("DayManager.App", "Modules", "Proactive", "InterventionService.cs"));
    Check("有「主动开口」样式的测试通知（用 Proactive 类型）",
        svc80.Contains("SendProactiveTestNotice") && svc80.Contains("NoticeKind.Proactive"));

    var settings80 = Read80(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    Check("设置页有这两个测试入口",
        settings80.Contains("SendTestNoticeCommand")
        && settings80.Contains("SendProactiveTestNoticeCommand"));
}

// ===== 第 81 节：「我」页有独立的 ViewModel（2026-12-04 晚拆）=====
// 以前两个页面共用一个 TimeViewModel：时间页的类里躺着"记的你/做成的/规矩"，
// 「我」页反过来依赖时间页的字段——任何一边加东西，另一边被迫一起编译、一起回归。
// 现在纯搬家。这一节守两件事：①「我」页确实换宿主了；② 时间页那边不再残留。
{
    var src81 = FindSrcRoot();
    string Read81(string rel) => src81 is null ? "" : ReadSource(src81, rel);

    var meVm81 = Read81(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"));
    Check("「我」页的装载在自己家的 ViewModel 里",
        meVm81.Contains("partial class MeViewModel") && meVm81.Contains("LoadMePageAsync"));
    Check("「我」页刷新只加载记忆，不再连画像/变化一起刷（已收起）",
        meVm81.Contains("LoadMemoriesAsync") && !meVm81.Contains("LoadProfileAsync(force: true)"));

    var mePage81 = Read81(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
    Check("「我」页绑定的是 MeViewModel，不再借时间页的",
        mePage81.Contains("x:DataType=\"vm:MeViewModel\"") && !mePage81.Contains("vm:TimeViewModel"));

    var meCode81 = Read81(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml.cs"));
    Check("「我」页的构造参数也换成了 MeViewModel",
        meCode81.Contains("public MePage(MeViewModel viewModel)") && meCode81.Contains("MeViewModel vm"));

    // 时间页那边：装载与状态里都不该再有「我」页的东西。
    var timeLoad81 = Read81(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.Load.cs"));
    var timeMain81 = Read81(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
    var timeAll81 = timeLoad81 + timeMain81;

    Check("时间页不再加载画像/记忆/成就/规矩",
        !timeAll81.Contains("LoadProfileAsync") && !timeAll81.Contains("LoadMemoriesAsync")
        && !timeAll81.Contains("LoadAchievementsAsync") && !timeAll81.Contains("LoadRulesAsync"));
    Check("时间页的 ViewModel 里不再有「我」页的集合",
        !timeAll81.Contains("ProfileRows") && !timeAll81.Contains("TrendRows")
        && !timeAll81.Contains("AchievementRows") && !timeAll81.Contains("VisibleMemories"));
    Check("趋势行类型跟着「我」页走了",
        Read81(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.cs")).Contains("record TrendRow")
        && !timeAll81.Contains("record TrendRow"));

    var di81 = Read81(Path.Combine("DayManager.App", "MauiProgram.cs"));
    Check("两个 ViewModel 各自注册",
        di81.Contains("AddTransient<TimeViewModel>()") && di81.Contains("AddTransient<MeViewModel>()"));
}

// ===== 第 82 节：统一日界（2026-12-05，交接单第二批 11）=====
// 一个边界全系统：日程页 / 完成率 / 重复封账 / 提醒判定 / 晚间总结上限。
// 以前 DayBoundary 只接在画像上，日程页和完成率还是日历日——
// 0:10 完成的事，两处归属不同。
{
    // ---- ① 设置项本身：默认 0、范围 0–6、读出来还要收边界 ----
    var policy82 = new PolicyRepository(factory);

    Check("日界默认 0 点（= 日历日，不改变任何人的现状）",
        await policy82.GetDayStartHourAsync() == DayBoundary.DefaultStartHour);

    await policy82.SetDayStartHourAsync(4);
    Check("设成 4 点能读回来", await policy82.GetDayStartHourAsync() == 4);

    await policy82.SetDayStartHourAsync(9);
    Check("超出 0–6 的值被收进默认，不会让日期算飞",
        await policy82.GetDayStartHourAsync() == DayBoundary.DefaultStartHour);

    // ---- ② 清单 / 完成率按日界归属（真库、真时刻）----
    await policy82.SetDayStartHourAsync(4);

    var now82 = DateTimeOffset.Now;
    var today4 = DayBoundary.Resolve(now82, 4);
    var calendarToday = DateOnly.FromDateTime(now82.LocalDateTime);

    var item82 = await repo.AddToDayAsync("跨零点完成的事", today4, ct: default);
    await repo.SetStatusAsync(item82.Id, ItemStatus.Done);

    var list82 = await repo.GetDayListAsync(today4, 4);
    Check("凌晨做完的事出现在「日界算出来的今天」里", list82.Any(x => x.Id == item82.Id));

    var stats82 = await repo.GetDayStatsAsync(today4, 4);
    Check("完成率也把它算在今天", stats82.Done >= 1 && stats82.Total >= 1);

    if (now82.Hour < 4)
    {
        // 凌晨 0–4 点这一段正是这次的核心场景：日历日的"今天"不是逻辑上的今天。
        // 日界 4 点时，日历日的今天（5 号）要到 04:00 才开始，所以这条现在还不属于它。
        var calendarList82 = await repo.GetDayListAsync(calendarToday, 4);
        Check("日界 4 点时，凌晨 0–3 点的事不算日历日的今天",
            !calendarList82.Any(x => x.Id == item82.Id));
    }
    else
    {
        // 白天：两种口径本来就是同一天，这里只确认没有互相打架。
        Check("白天时日界与日历日指向同一天",
            DayBoundary.Resolve(now82, 4) == calendarToday);
    }

    // ---- ③ 跨零点的计时按开始时刻归属（一段不切两半）----
    var segDay = new DateOnly(2026, 11, 20);
    var (segDayStart, segDayEnd) = DayBoundary.RangeOf(segDay, 4);

    var crossing = new DayManager.Core.Entities.WorkSegment
    {
        ItemId = item82.Id,
        // 日界 4 点：03:50 属于前一天，04:20 已经属于当天——这一段的归属只能有一个。
        StartAt = segDayStart.AddMinutes(-10),
        EndAt = segDayStart.AddMinutes(20)
    };

    // TestFactory 只实现了同步的 CreateDbContext（整个冒烟都是这么用的）。
    await using (var db82 = factory.CreateDbContext())
    {
        db82.WorkSegments.Add(crossing);
        await db82.SaveChangesAsync();
    }

    var startedIn82 = await workRepo.GetStartedInAsync(segDayStart, segDayEnd);
    var overlap82 = await workRepo.GetOverlappingAsync(segDayStart, segDayEnd);

    var (prevDayStart, _) = DayBoundary.RangeOf(segDay.AddDays(-1), 4);

    Check("按开始时刻取：这段只归它开始的那一天",
        startedIn82.All(x => x.Id != crossing.Id)
        && (await workRepo.GetStartedInAsync(prevDayStart, segDayStart)).Any(x => x.Id == crossing.Id));
    Check("按交集取：同一段会同时落进两天（所以日结不能用它）",
        overlap82.Any(x => x.Id == crossing.Id));

    // ---- ④ 接线：只认一个出口 ----
    var src82 = FindSrcRoot();
    string Read82(string rel) => src82 is null ? "" : ReadSource(src82, rel);

    var mainVm82 = Read82(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"))
        + Read82(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));

    Check("日程页的「今天」问 DayClock，不再自己写日历日",
        mainVm82.Contains("SelectedDate = _clock.Today")
        && mainVm82.Contains("IsViewingToday => SelectedDay == _clock.Today"));
    Check("日程页不在任何地方退回 DateOnly.FromDateTime(DateTime.Today)",
        !mainVm82.Contains("DateOnly.FromDateTime(DateTime.Today)"));
    Check("跨过日界那一刻会自动翻页（4:00 整切换）",
        mainVm82.Contains("CheckDayRollover"));
    Check("改设置里的日界后通知正在显示的页面重算",
        mainVm82.Contains("DayBoundaryChangedMessage"));

    var settingsVm82 = Read82(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Behaviour.cs"));
    Check("设置页有日界（0–6）并写库 + 立刻生效",
        settingsVm82.Contains("SetDayStartHourAsync")
        && settingsVm82.Contains("_policy.SetDayStartHourAsync")
        && settingsVm82.Contains("_clock.Set"));
    Check("晚间时间只提供合法档位（越界值根本选不到）",
        settingsVm82.Contains("EveningLatestFor")
        && settingsVm82.Contains("ClampEvening")
        && settingsVm82.Contains("EveningOptions")
        && settingsVm82.Contains("PickEveningAsync"));

    var settingsXaml82 = Read82(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));

    Check("设置页没有左上角「返回」了（左边侧栏就是入口，别再加回去）",
        !settingsXaml82.Contains("BackCommand"));

    // 2026-12-05 第二次改：原生 TimePicker 版式不搭、且"在值变更回调里改绑定值"会卡死。
    // 现在是自己画的浮层，只列合法时刻。
    Check("晚间时间用自家的面板（不再用原生 TimePicker、也不是一排 chip）",
        !settingsXaml82.Contains("<TimePicker")
        && settingsXaml82.Contains("IsEveningPickerOpen")
        && settingsXaml82.Contains("EveningOptions")
        && settingsXaml82.Contains("PickEveningCommand"));

    Check("设置页真的有「一天从几点开始」这一排",
        settingsXaml82.Contains("一天从几点开始") && settingsXaml82.Contains("DayStartChoices"));
    Check("它独立成卡，仍在「提醒与时间」段里（AI 主动开口 / 容量 两张卡已收起但文案还在它前后）",
        settingsXaml82.IndexOf("IsVisible=\"{Binding IsRemindersTab}\"", StringComparison.Ordinal) >= 0
        && settingsXaml82.IndexOf("Text=\"AI 主动开口\"", StringComparison.Ordinal)
           < settingsXaml82.IndexOf("Text=\"一天从几点开始\"", StringComparison.Ordinal)
        && settingsXaml82.IndexOf("Text=\"一天从几点开始\"", StringComparison.Ordinal)
           < settingsXaml82.IndexOf("Text=\"一天的容量\"", StringComparison.Ordinal)
        && settingsXaml82.IndexOf("Text=\"一天的容量\"", StringComparison.Ordinal)
           < settingsXaml82.IndexOf("IsVisible=\"{Binding IsDataSystemTab}\"", StringComparison.Ordinal));

    foreach (var (file, label) in new[]
    {
        (Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs"), "主动开口"),
        (Path.Combine("DayManager.App", "Modules", "Proactive", "InterventionService.cs"), "娱乐干预"),
        (Path.Combine("DayManager.App", "Modules", "Profile", "DailyRollupService.cs"), "日结"),
        (Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.cs"), "画像页"),
    })
    {
        Check($"{label}也走 DayClock", Read82(file).Contains("DayClock _clock"));
    }

    var apiFiles82 = new[]
    {
        Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"),
        Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.cs"),
        Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Create.cs"),
    };

    Check("后端的「今天」也读同一个设置",
        apiFiles82.All(x => Read82(x).Contains("GetDayStartHourAsync")));

    var rollup82 = Read82(Path.Combine("DayManager.App", "Modules", "Profile", "DailyRollupService.cs"));
    Check("日结的计时段按开始时刻取（不把跨零点的一段切两半）",
        rollup82.Contains("GetStartedInAsync"));
}

// ===== 第 83 节：AI 看不到钟点（交接单第十一条，12-05 用户报）=====
// 提示词的行里只有标题/状态/预计/实际/备注，没有 StartAt/EndAt。
// 结果模型被问"今天几点做什么"会自己造时间——用户会以为它在读日程。
// 规则：四种情况一个都不能省，尤其是「未排时间」必须显式写出来。
{
    Item Item83(ItemShape shape, DateTimeOffset? start = null, DateTimeOffset? end = null,
        DateTimeOffset? due = null) => new()
    {
        Id = Guid.NewGuid(),
        Title = "测试",
        Shape = shape,
        StartAt = start,
        EndAt = end,
        DueAt = due
    };

    var at9 = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(8));
    var at10 = at9.AddMinutes(90);

    Check("有起止：14:00–15:30 这种一段",
        ItemPresence.TimeLine(Item83(ItemShape.Timed, at9, at10)) == "09:00–10:30",
        ItemPresence.TimeLine(Item83(ItemShape.Timed, at9, at10)));

    Check("只有开始：就写那个钟点",
        ItemPresence.TimeLine(Item83(ItemShape.Timed, at9)) == "09:00");

    Check("定日（只定了哪一天）：全天",
        ItemPresence.TimeLine(Item83(ItemShape.DayTask, due: at9)) == "全天");

    Check("完全没排：必须写「未排时间」，不能留空",
        ItemPresence.TimeLine(Item83(ItemShape.Unanchored)) == "未排时间");

    Check("只有截止日的定段：给截止日，不冒充全天/未排",
        ItemPresence.TimeLine(Item83(ItemShape.DeadlineOnly, due: at9)).StartsWith("截止"));

    var src83 = FindSrcRoot();
    string Read83(string rel) => src83 is null ? "" : ReadSource(src83, rel);

    var builder83 = Read83(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend83 = Read83(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
    var helper83 = Read83(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
    Check("query_items 的每一行都带时段（FormatItemLine）",
        helper83.Contains("\"时段 \" + ItemPresence.TimeLine(item)"));
    Check("范围查询的每一条也走同一行格式（不另抄一遍）",
        helper83.Contains("FormatItemLine(i, today)") && helper83.Contains("foreach (var i in items.Take(maxRows))"));
    Check("不再注入过去几天的回顾（GetDayReviewAsync 已不在对话链路）",
        !builder83.Contains("GetDayReviewAsync") && !helper83.Contains("GetDayReviewAsync"));
    Check("薄提示词仍不许编：查不到就说查不到；时间看历史标注、不用自己推",
        friend83.Contains("查不到就说查不到，不编")
        && friend83.Contains("历史消息开头的【…】是系统加的时间标注")
        && !builder83.Contains("不许自己补一个时间"));

    var proactive83 = Read83(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"));
    Check("主动开口的清单也带时段（它也要说「几点有事」）",
        proactive83.Contains("ItemPresence.TimeLine(x)"));
    Check("主动开口同样禁止编时间", proactive83.Contains("不许自己补一个时间"));
}

// ===== 第 84 节：字段对齐（交接单第十二条，和「看不到钟点」同一个病）=====
// 规律：它看不到的字段就会绕过或编造；它写不了的字段就会硬塞进能写的那一个。
// 这里守「界面显示、但提示词里原本没有」的那几个：重复 / 标签 / 高优先级 /
// 不判成败 / 第一步 / 跳过原因。
{
    Item Rich84(Action<Item>? tweak = null)
    {
        var item = new Item { Id = Guid.NewGuid(), Title = "测试" };
        tweak?.Invoke(item);
        return item;
    }

    Check("默认属性不往行里塞噪音",
        ItemPresence.PromptExtras(Rich84()) == string.Empty,
        ItemPresence.PromptExtras(Rich84()));

    Check("重复规则要写成「重复 每天」这种人话",
        ItemPresence.PromptExtras(Rich84(x => x.RRule = RepeatRule.Daily)).Contains("重复 每天"));

    Check("标签从 JSON 字符串里取出来",
        ItemPresence.PromptExtras(Rich84(x => x.Tags = "[\"深度工作\",\"外出\"]")).Contains("标签 深度工作,外出"),
        ItemPresence.PromptExtras(Rich84(x => x.Tags = "[\"深度工作\",\"外出\"]")));

    Check("高优先级要标出来（他亲手标的，重排先动它）",
        ItemPresence.PromptExtras(Rich84(x => x.Priority = Priority.High)).Contains("优先级 高"));

    Check("守住类要标「不判成败」，免得被劝去勾完成",
        ItemPresence.PromptExtras(Rich84(x => x.VerdictMode = VerdictMode.Never)).Contains("不判成败"));

    Check("第一步给了模型才不会每次重新发明",
        ItemPresence.PromptExtras(Rich84(x => x.MinimalStep = "先打开文档写一句")).Contains("第一步 先打开文档写一句"));

    Check("跳过原因要能读到（下次别用同样的方式劝）",
        ItemPresence.PromptExtras(Rich84(x =>
        {
            x.Status = ItemStatus.Skipped;
            x.SkipReason = "今天没状态";
        })).Contains("跳过原因 今天没状态"));

    var src84 = FindSrcRoot();
    string Read84(string rel) => src84 is null ? "" : ReadSource(src84, rel);

    var builder84 = Read84(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend84 = Read84(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
    var helper84 = Read84(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
    Check("query_items 只带精简字段（id / 标题 / 状态 / 时段 / 截止 / 预计 / 备注摘要），不常驻塞 PromptExtras",
        helper84.Contains("id={item.Id}") && helper84.Contains("备注：")
        && helper84.Contains("截止 ") && helper84.Contains("预计 ")
        && !helper84.Contains("ItemPresence.PromptExtras"));
    Check("薄提示词不再解释这些属性怎么读（PromptExtras 仍留给主动开口用）",
        !builder84.Contains("别把它当一次性") && !friend84.Contains("PromptExtras")
        && Read84(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs")).Contains("PromptExtras"));

    var proactive84 = Read84(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"));
    Check("主动开口的清单也挂了同样一份属性",
        proactive84.Contains("ItemPresence.PromptExtras(x)"));
}

// ===== 第 85 节：每日任务的时间不能一天断一次（12-05 用户报）=====
// 现象：「昨天设了时间的每日任务，到了今天 AI 就看不出来时间，需要再保存一遍」。
// 原因不是不继承，而是只认"紧邻的前一条"：那条若是在"还没设时间"时生成的，时间就断在这。
// 现在沿 RecurrenceParentId 往回找最近一条有时刻的记录。
{
    var dbFile85 = Path.Combine(Path.GetTempPath(), $"dm-smoke-daily-time-{Guid.NewGuid():N}.db");
    var factory85 = new TestFactory(dbFile85);
    var dailyRepo85 = new ItemRepository(factory85);

    await using (var dbInit85 = factory85.CreateDbContext())
    {
        await dbInit85.Database.EnsureCreatedAsync();
    }

    var today85 = DayBoundary.Resolve(DateTimeOffset.Now);

    // DateHelper 是 Data 内部类，冒烟里自己算一下"这一天 23:59:59"。
    static DateTimeOffset StartOf(DateOnly d)
    {
        var local = d.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    // 造一条链：前天那条有时间（21:45），昨天那条没有（模拟"生成时还没设时间"）。
    Guid rootId85, midId85;

    await using (var db85 = factory85.CreateDbContext())
    {
        var root85 = new Item
        {
            Id = Guid.NewGuid(),
            Title = "背单词",
            Shape = ItemShape.Timed,
            CompletionMode = CompletionMode.PerOccurrence,
            RRule = RepeatRule.Daily,
            StartAt = DayBoundary.RangeOf(today85.AddDays(-2), 0).Start.AddHours(21).AddMinutes(45),
            DueAt = null,
            Tags = "[\"学习\"]",
            Priority = Priority.High
        };

        // 昨天这条：无时刻（历史数据形态），链在它后面还断着。
        var mid85 = new Item
        {
            Id = Guid.NewGuid(),
            Title = "背单词",
            Shape = ItemShape.DayTask,
            CompletionMode = CompletionMode.PerOccurrence,
            RRule = RepeatRule.Daily,
            DueAt = StartOf(today85.AddDays(-1)).AddDays(1).AddMilliseconds(-1),
            RecurrenceParentId = root85.Id,
            OriginalStart = root85.StartAt
        };

        db85.Items.AddRange(root85, mid85);
        await db85.SaveChangesAsync();

        rootId85 = root85.Id;
        midId85 = mid85.Id;
    }

    var made85 = await dailyRepo85.EnsureDailyInstancesAsync(today85);
    Check("补出了今天那一条（前置条件）", made85 >= 1, $"实际新建 {made85} 条");

    var list85 = await dailyRepo85.GetDayListAsync(today85, 0);
    var today85Item = list85.FirstOrDefault(x => x.RecurrenceParentId == midId85);

    Check("今天那条补出来了", today85Item is not null);

    if (today85Item is not null)
    {
        var localStart = today85Item.StartAt?.ToLocalTime();
        Check("时刻从「最近一条有时刻的祖先」继承下来（爸爸没有也不会断）",
            localStart is not null && localStart.Value.Hour == 21 && localStart.Value.Minute == 45,
            localStart?.ToString("HH:mm") ?? "null");
        Check("AI 的时段行能读出 21:45",
            ItemPresence.TimeLine(today85Item) == "21:45",
            ItemPresence.TimeLine(today85Item));
        Check("标签和高优先级也一起继承了（以前会丢）",
            today85Item.Tags is not null && today85Item.Priority == Priority.High);
    }

    try { File.Delete(dbFile85); } catch { }
}

// ===== 第 86 节：旧 bug 清单里已拍板的三组（2026-12-05）=====
// 用户拍板：① 跳过段不允许启动、常驻项跳过 = 当天收起；
// ② 应用归类（12-23 起 UI 三选一：工作/娱乐/其他，Core 的 AppKind.Neutral = 其他；旧「不算/跟随名单」两键已并掉）；③ 娱乐口径统一。
{
    // ---- ① 三态分类：null 问名单、显式 Neutral 听用户的 ----
    Check("没标记（null）才问内置名单",
        EntertainmentApps.Classify("bilibili", null) == AppKind.Entertainment);
    Check("用户标成「其他」（Core 的 AppKind.Neutral，旧称「不算」）就不再问名单",
        EntertainmentApps.Classify("bilibili", AppKind.Neutral) == AppKind.Neutral);
    Check("手动工作 / 娱乐仍然压过名单",
        EntertainmentApps.Classify("bilibili", AppKind.Work) == AppKind.Work
        && EntertainmentApps.Classify("notepad", AppKind.Entertainment) == AppKind.Entertainment);

    // ---- ② 常驻项跳过 = 当天从「以后」收起，明天回来 ----
    var today86 = new DateOnly(2026, 12, 5);
    var due86 = new DateTimeOffset(2026, 12, 15, 23, 59, 0, TimeSpan.FromHours(8));
    var skippedToday86 = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.FromHours(8));
    var skippedYesterday86 = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.FromHours(8));

    Check("期限项今天跳过 → 今天不在常驻（「以后」）里",
        !ItemPresence.IsFloatingDeadline(
            ItemShape.DeadlineOnly, VerdictMode.Judged, due86, ItemStatus.Skipped,
            skippedToday86, today86));
    Check("昨天跳过的期限项 → 今天自动回到「以后」",
        ItemPresence.IsFloatingDeadline(
            ItemShape.DeadlineOnly, VerdictMode.Judged, due86, ItemStatus.Skipped,
            skippedYesterday86, today86));
    Check("没跳过、没到期的期限项照旧悬着",
        ItemPresence.IsFloatingDeadline(
            ItemShape.DeadlineOnly, VerdictMode.Judged, due86, ItemStatus.Pending,
            null, today86));

    // ---- ③ 接线：改在各处 ----
    var src86 = FindSrcRoot();
    string Read86(string rel) => src86 is null ? "" : ReadSource(src86, rel);

    var tracker86 = Read86(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsUsageTracker.cs"));
    Check("采集时也走 Classify（不然快照还是把内置名单应用记成非娱乐）",
        tracker86.Contains("EntertainmentApps.Classify"));

    var usageRepo86 = Read86(Path.Combine("DayManager.Data", "Modules", "Time", "UsageRepository.cs"));
    var usageReport86 = Read86(Path.Combine("DayManager.Core", "Modules", "Time", "UsageReport.cs"));
    Check("汇总：规则里的「其他」（Neutral）不再被名单翻回来",
        usageRepo86.Contains("marked == AppKind.Entertainment"));
    Check("汇总：没规则仍按会话快照（历史不追溯）",
        usageRepo86.Contains("return recordedAsFun;"));

    Check("分类/排行/标记读同一份归类（快照兜底 app.IsEntertainment 在 UsageReport.ResolveKind，不再各自问名单）",
        usageReport86.Contains("app.IsEntertainment") && usageReport86.Contains("ResolveKind"));

    var vm86 = Read86(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
    Check("应用归类三选一命令：SetAppWorkAsync / SetAppEntertainmentAsync / SetAppOtherAsync；旧的「不算 / 跟随名单」命令已删",
        vm86.Contains("SetAppWorkAsync") && vm86.Contains("SetAppEntertainmentAsync") && vm86.Contains("SetAppOtherAsync")
        && !vm86.Contains("SetAppNotCountedAsync") && !vm86.Contains("SetAppFollowListAsync"));

    var ruleRepo86 = Read86(Path.Combine("DayManager.Data", "Modules", "Time", "AppRuleRepository.cs"));
    Check("归类三选一不再用「跟随名单」：VM 不再有 SetAppFollowList；仓储旧能力 ClearAsync 保留",
        ruleRepo86.Contains("public async Task<bool> ClearAsync") && !vm86.Contains("SetAppFollowList"));

    var timeXaml86 = Read86(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml"));
    Check("应用归类浮层真的摆出了三选一按钮（工作 / 娱乐 / 其他），旧「不算 / 默认」两键已删",
        timeXaml86.Contains("SetAppWorkCommand") && timeXaml86.Contains("SetAppEntertainmentCommand")
        && timeXaml86.Contains("SetAppOtherCommand")
        && timeXaml86.Contains("Text=\"工作\"") && timeXaml86.Contains("Text=\"娱乐\"") && timeXaml86.Contains("Text=\"其他\"")
        && !timeXaml86.Contains("SetAppNotCountedCommand") && !timeXaml86.Contains("SetAppFollowListCommand")
        && !timeXaml86.Contains("Text=\"不算\"") && !timeXaml86.Contains("Text=\"默认\""));

    // ---- 跳过段：不许启动 + 勾完成不重复 + 能撤销 ----
    var mainPaging86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
    var mainFocus86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Focus.cs"));
    Check("启动计时入口恢复真实现（ToggleStartPause → 仓储 ToggleStartPauseAsync；StartFocus → FocusSessionService.StartAsync）；跳过的条目仍不给启动（SkippedItems 直接 return）",
        mainPaging86.Contains("private async Task ToggleStartPauseAsync(ItemViewModel item)")
        && mainPaging86.Contains("if (SkippedItems.Contains(item))")
        && mainPaging86.Contains("var updated = await _itemRepository.ToggleStartPauseAsync(item.Id);")
        && mainPaging86.Contains("CancelForItem")
        && mainFocus86.Contains("private async Task StartFocusAsync(ItemViewModel item)")
        && mainFocus86.Contains("var updated = await _focus.StartAsync(item.Id, item.Title);"));
    Check("跳过项勾完成走整页重查（不再同时挂两段）",
        mainPaging86.Contains("var wasSkipped = SkippedItems.Contains(item);"));

    var itemVm86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    Check("跳过项的卡片不给启动按钮",
        itemVm86.Contains("_item.Status is ItemStatus.Skipped && !_isSkippedToday"));

    var actions86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemActionService.cs"));
    Check("跳过之后有明确的撤销入口", actions86.Contains("撤销跳过（改回待办）"));
    Check("跳过项的「10 分钟」也不给（CanFocus 恢复旧判据，今天跳过的单独兜底）",
        Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs")).Contains("CanFocus = ItemAxes.IsLeaf(_item)")
        && Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"))
            .Contains("&& !(_item.Status is ItemStatus.Skipped && _isSkippedToday)"));
    Check("跳过项的 ⋯ 菜单不给「开始计时」（第三个入口：只给 Pending 的非容器条目；旧「标记为进行中」已改名）",
        actions86.Contains("private const string MenuStartCounting = \"开始计时\";")
        && actions86.Contains("!isContainer && item.Item.Status == ItemStatus.Pending")
        && !actions86.Contains("choices.Add(\"标记为进行中\")")
        && !actions86.Contains("case \"标记为进行中\":"));

    // 【2026-12-05 三次确认】用户否掉了"行内加⋯菜单"（太重），改成：
    // 跳过是右滑出去的，撤销就是**再右滑一次**。入口对称，不用记第二个按钮。
    var mainPage86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    Check("行内更多菜单接回命令并传入当前事项",
        Regex.IsMatch(mainPage86, @"Path=ShowActionsCommand\}""\s+CommandParameter=""\{Binding \.\}"));

    var mainPageCs86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml.cs"));
    Check("跳过的事：再右滑一次 = 撤销跳过",
        mainPageCs86.Contains("IsSkippedToday: true") && mainPageCs86.Contains("UnskipCommand"));

    Check("撤销跳过真的接到「改回待办」",
        mainPaging86.Contains("UnskipAsync") && mainPaging86.Contains("ItemStatus.Pending")
        && actions86.Contains("case MenuUnskip"));


    var mainVm86 = Read86(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    Check("空提示不再和跳过段打架", mainVm86.Contains("&& SkippedItems.Count == 0"));

    var floatingRepo86 = Read86(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.DayList.cs"));
    Check("「以后」查询接上了日界（跳过的边界按日界算）",
        floatingRepo86.Contains("GetFloatingDeadlinesAsync") && floatingRepo86.Contains("dayStartHour"));

    // ---- 顺手扫尾的几条（旧 issue 第 4 / 7.2 / 7.3 / 7.5 / 7.7）----
    var timeVm86 = Read86(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
    Check("时间页跨日界 / 跨周一自动跟到新的区间（FollowTodayIfFollowing + _clock.Today 仍在；刷新按当下现算区间）",
        timeVm86.Contains("FollowTodayIfFollowing") && timeVm86.Contains("_clock.Today"));
    Check("时间页的自动刷新能停能重启（不再是死代码）",
        timeVm86.Contains("_autoRefreshStarted = false;"));

    var timePageCs86 = Read86(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml.cs"));
    Check("时间页离开时退订并停表",
        timePageCs86.Contains("OnDisappearing") && timePageCs86.Contains("StopAutoRefresh"));

    Check("应用归类浮层点外面能关（遮罩是独立元素，不是嵌套手势）",
        timeXaml86.Contains("CloseAppRulesCommand") && timeXaml86.Contains("<BoxView Color=\"#66000000\">"));

    Check("分类三段（工作/娱乐/其他）合计 = 总时长：Math.Min(entertainment 上限在 UsageReport.SplitCategories；旧 TimeViewModel.Donut.cs 已删",
        usageReport86.Contains("Math.Min(entertainment")
        && src86 is not null && !File.Exists(Path.Combine(src86, "DayManager.App", "Modules", "Time", "TimeViewModel.Donut.cs")));

    Check("折叠着加新任务会自动展开今日待办",
        mainPaging86.Contains("if (!IsTodayExpanded)"));

    // ---- 风险型与收尾（旧 issue 第 6 / 7.4 / 7.8 / 7.9）----
    var frame86 = Read86(Path.Combine("DayManager.App", "UI", "ShellPageFrame.cs"));
    Check("右裁切补偿不再抓住页面不放（弱引用 + 每页只挂一次 handler）",
        frame86.Contains("WeakReference<ContentPage>") && frame86.Contains("ConditionalWeakTable"));
    Check("页面都回收后停表（不再永久每 400ms 空转）",
        frame86.Contains("LivePages") && frame86.Contains("_timer = null"));

    var backend86 = Read86(Path.Combine("DayManager.App", "Infrastructure", "BackendGuard.cs"));
    Check("确保后端串行化（启动时不会拉起两个）",
        backend86.Contains("_startGate") && backend86.Contains("EnsureCoreAsync"));

    var titlebar86 = Read86(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsTitleBar.cs"));
    Check("标题栏诊断只记一次，不再刷屏", titlebar86.Contains("_overwriteLogged"));

    Check("时间页不再挂环图（页面 / code-behind 不再引用 DonutChart / DonutSegments）",
        !timePageCs86.Contains("DonutChart") && !timeXaml86.Contains("DonutChart")
        && !timeXaml86.Contains("DonutSegments"));
}

// ===== 第 87 节：2026-12-12 减法 / 补闸门（交接单-2026-12-12）=====
// 六件 P0：委托补时刻、说做完了要真勾、说空话的代码闸门、成就候选停用、
// 记忆不记统计规律、不许描述自己的机制；外加走查里几条界面项。
{
    // ---- ① 回复闸门：说了没做 → 删句 ----
    var lie1_87 = ReplyGuard.Apply("已经帮你勾好了。", hasSuccessfulAction: false, hasPromise: false);
    Check("同一轮没有成功动作时，「已经帮你勾了」被删掉",
        lie1_87.RemovedActionClaim && lie1_87.Reply.Length == 0);

    var truth1_87 = ReplyGuard.Apply("已经帮你勾好了。", hasSuccessfulAction: true, hasPromise: false);
    Check("真勾了的时候，同一句话留着",
        !truth1_87.RemovedActionClaim && truth1_87.Reply.Contains("勾好"));

    var lie2_87 = ReplyGuard.Apply("我盯着钟呢，23:45 叫你。", hasSuccessfulAction: false, hasPromise: false);
    Check("没落委托就说「盯着钟 / 叫你」→ 被删掉",
        lie2_87.RemovedMechanismClaim && lie2_87.Reply.Length == 0);

    var truth2_87 = ReplyGuard.Apply("我盯着钟呢，23:45 叫你。", hasSuccessfulAction: true, hasPromise: true);
    Check("真落了委托的时候，「到点叫你」可以留着",
        !truth2_87.RemovedMechanismClaim && truth2_87.Reply.Length > 0);

    var honest_87 = ReplyGuard.Apply("这个我做不到，没法帮你记。", hasSuccessfulAction: false, hasPromise: false);
    Check("它自己说「做不到 / 没法」的句子不误删", honest_87.RemovedCount == 0);

    var chat_87 = ReplyGuard.Apply("你已经坚持三天了，不错。", hasSuccessfulAction: false, hasPromise: false);
    Check("夸他的「你已经…」不算空话（不误伤）", chat_87.RemovedCount == 0);

    // ---- ② 早晨候选：只按启动门槛排，不按重要性 ----
    static Item Cand(string title, int? est, string? step = null, int actual = 0,
        ItemStatus status = ItemStatus.Pending, VerdictMode mode = VerdictMode.Judged,
        CompletionMode cm = CompletionMode.Once) =>
        new()
        {
            Title = title,
            EstimateMinutes = est,
            MinimalStep = step,
            ActualMinutes = actual,
            Status = status,
            VerdictMode = mode,
            CompletionMode = cm
        };

    var cands_87 = new List<Item>
    {
        Cand("最难最重要的一件", 90),
        Cand("最短的一件", 20),
        Cand("有第一步的一件", 60, "先写三行"),
        Cand("已经做完的", 5, status: ItemStatus.Done),
        Cand("0 点上床睡觉", 5, mode: VerdictMode.Never),
        Cand("阶段性目标壳", 5, cm: CompletionMode.ByChildren)
    };

    var picked_87 = MorningCandidates.Pick(cands_87);
    Check("候选按时长最短优先（20 < 60 < 90）",
        picked_87.Count == 3 && picked_87[0].Title == "最短的一件"
        && picked_87[1].Title == "有第一步的一件"
        && picked_87[2].Title == "最难最重要的一件");
    Check("候选排除做完的 / 不判成败的 / 容器",
        picked_87.All(x => x.Title is not ("已经做完的" or "0 点上床睡觉" or "阶段性目标壳")));
    Check("最多三个", MorningCandidates.Pick(cands_87, 99).Count == 3);

    var sameEst_87 = new List<Item>
    {
        Cand("没动过的", 30),
        Cand("已经动过的", 30, actual: 12)
    };
    Check("同长度时，今天已经动过一点的排前面",
        MorningCandidates.Pick(sameEst_87)[0].Title == "已经动过的");
    Check("什么候选都没有时返回空，不硬凑",
        MorningCandidates.Pick(new List<Item>()).Count == 0);

    // ---- ③ 委托补时刻：有 time 才带钟点，没有就落在日界 ----
    var timed_87 = new Promise
    {
        Content = "提醒我收衣服",
        DueAt = new DateTimeOffset(2026, 12, 12, 23, 45, 0, TimeSpan.FromHours(8))
    };
    Check("委托列表能显示具体时刻", timed_87.DueText == "12-12 23:45");

    var dayOnly_87 = new Promise
    {
        Content = "提醒我交房租",
        DueAt = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.FromHours(8))
    };
    Check("只说「明天」的委托只显示日期，不假装是 0 点",
        dayOnly_87.DueText == "12-13");

    // ---- ④ 接线：提示词 / 记忆蒸馏 / 主动开口 ----
    var src87 = FindSrcRoot();
    string Read87(string rel) => src87 is null ? "" : ReadSource(src87, rel);

    var prompt87 = Read87(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend87 = Read87(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"))
        + Read87(Path.Combine("DayManager.Core", "Modules", "Chat", "ToolRegistry.cs"));
    Check("旧自由 promise 已删除；time 参数归 create_item / update_item（HH:mm，可空）",
        !prompt87.Contains("必须当场发一条 promise") && friend87.Contains("time（HH:mm，可空）")
        && !prompt87.Contains("他说了几点就必须填"));
    Check("工具 schema 给了 set_status 的 done 状态（不再写旧长教程）",
        friend87.Contains("set_status：参数 id（必填）、status（pending / in_progress / done / skipped / abandoned）")
        && !prompt87.Contains("他说某件做完了：直接勾掉"));
    Check("薄提示词禁止提后台词 / 描述自己的机制",
        friend87.Contains("不要提「提示词、系统、工具 schema、actions 为空」这类后台词")
        && !prompt87.Contains("真的发了一条 promise"));

    var agent87 = Read87(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    Check("回复闸门真的接在执行之后",
        agent87.Contains("ReplyGuard.Apply") && agent87.Contains("没办成："));
    Check("勾错 id 失败时，让它问「是哪一件」而不是假装成功",
        agent87.Contains("没找到这条，是哪一件？"));
    Check("委托兜底逻辑已随 promise 摘掉（ParseDelegationDue 不在 AgentService；日界仍在【现在】）",
        !agent87.Contains("ParseDelegationDue") && friend87.Contains("日界 {dayStartHour} 点"));

    var memory87 = Read87(Path.Combine("DayManager.Api", "Modules", "Memory", "MemoryService.cs"));
    Check("记忆蒸馏禁止统计规律",
        memory87.Contains("不记统计规律") && memory87.Contains("他通常"));

    var proactive87 = Read87(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"));
    Check("早晨改成给 2–3 个「最快能开始」的候选",
        proactive87.Contains("MorningCandidates.Pick") && proactive87.Contains("这几个最快能开始"));
    Check("早晨不再点名单件「建议先动」",
        !proactive87.Contains("只挑一件") && !proactive87.Contains("建议他先动"));

    // ---- ⑤ 成就候选停用（不加开关）----
    var paging87 = Read87(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
    Check("勾完成不再弹成就候选",
        !paging87.Contains("OfferAchievement(updated)") && paging87.Contains("2026-12-12 停用"));

    // ---- ⑥ 走查里的界面项 ----
    var mainXaml87 = Read87(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    Check("「10」按钮改成「10′」，提示还是「先做 10 分钟」",
        mainXaml87.Contains("Text=\"10\u2032\"") && mainXaml87.Contains("先做 10 分钟"));
    Check("主页面不再有孤零零的数字 10 按钮",
        !mainXaml87.Contains("Text=\"10\""));

    var meXaml87 = Read87(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
    Check("「我」页展柜排在最前",
        meXaml87.IndexOf("做成的（成就展柜 v1）") >= 0
        && meXaml87.IndexOf("做成的（成就展柜 v1）") < meXaml87.IndexOf("AI 记忆"));
    Check("记忆条目带「什么时候记的」",
        Read87(Path.Combine("DayManager.Core", "Entities", "AiMemory.cs")).Contains("CreatedText")
        && meXaml87.Contains("CreatedText"));

    Check("记忆默认只显示最近五条（3–10 之间）",
        Read87(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"))
            .Contains("CollapsedCount = 5"));

    var timeXaml87 = Read87(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml"));
    var timeVm87 = Read87(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
    var usageRepo87 = Read87(Path.Combine("DayManager.Core", "Modules", "Time", "UsageReport.cs"));
    Check("时间页大数字有说明了（tooltip 里说清什么叫「有记录的时间」）",
        timeXaml87.Contains("有记录的时间"));
    Check("娱乐不再单列（在分类里）：旧「看看娱乐时长」开关 / EntertainmentToggleText / IsEntertainmentShown 已删，归类入口改叫「应用归类」",
        !timeXaml87.Contains("EntertainmentToggleText") && !timeXaml87.Contains("看看娱乐时长")
        && !timeVm87.Contains("IsEntertainmentShown") && !timeVm87.Contains("EntertainmentText")
        && timeXaml87.Contains("应用归类"));

    Check("应用排行过滤掉不到 1 分钟的噪声：UsageReport.BuildRanking 里 a.Seconds >= ShortAppThresholdSeconds（= 60），前 5 + 其余合并",
        usageRepo87.Contains("ShortAppThresholdSeconds = 60")
        && usageRepo87.Contains("a.Seconds >= ShortAppThresholdSeconds")
        && usageRepo87.Contains("BuildRanking"));
}

// ===== 第 88 节：起身提醒「再坐 30 分钟」用了不同阈值（交接单 12-14 P0-7）=====
// 旧 bug：点「再坐 30 分钟」后没多久又弹。根因是按钮用 `30 - 默认阈值` 挪时刻，
// 判定却拿配置阈值去比——设 60 时下一分钟就再次满足；只有默认 90 恰好对。
// 现在判定抽成 Core 的 StandupGate（不碰库/通知/系统时钟），这里把三档阈值全走一遍。
{
    var t0_88 = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.FromHours(8));

    foreach (var threshold in new[] { 60, 90, 120 })
    {
        var gate = new StandupGate();

        // 还没坐够 → 不说
        Check($"阈值 {threshold}：没坐够不说",
            !gate.ShouldFire(threshold - 1, threshold, t0_88));

        // 坐够了 → 说一次
        Check($"阈值 {threshold}：坐够了说一次",
            gate.ShouldFire(threshold, threshold, t0_88));
        gate.OnFired(t0_88);

        // 同一次久坐，哪怕再过 10 小时也不重复（要离开过才重置）
        Check($"阈值 {threshold}：同一次久坐不再重复说",
            !gate.ShouldFire(threshold + 600, threshold, t0_88.AddHours(10)));

        // 点「再坐 30 分钟」：29 分钟内不说，第 30 分钟才说（三档阈值都一样）
        gate.OnSnooze(t0_88);
        Check($"阈值 {threshold}：点「再坐 30 分钟」后 29 分钟内不说",
            !gate.ShouldFire(threshold + 29, threshold, t0_88.AddMinutes(29)));
        Check($"阈值 {threshold}：点「再坐 30 分钟」后到第 30 分钟准时再提醒",
            gate.ShouldFire(threshold + 30, threshold, t0_88.AddMinutes(30)));
        gate.OnFired(t0_88.AddMinutes(30));

        // 再点一次还能再推 30 分钟
        gate.OnSnooze(t0_88.AddMinutes(30));
        Check($"阈值 {threshold}：连着点「再坐 30 分钟」也各管 30 分钟",
            !gate.ShouldFire(threshold + 59, threshold, t0_88.AddMinutes(59))
            && gate.ShouldFire(threshold + 60, threshold, t0_88.AddMinutes(60)));
    }

    // 离开过 → 重置；点过「再坐 30 分钟」但期间离开过 → 回来重新算，不被旧 snooze 压住
    {
        var gate = new StandupGate();
        gate.OnFired(t0_88);
        gate.OnSnooze(t0_88);
        Check("离开过（连续段断了）之后，旧提醒状态清空",
            !gate.ShouldFire(10, 60, t0_88.AddMinutes(5)));
        Check("离开过再坐够一档，会重新提醒（不被之前的 30 分钟压住）",
            gate.ShouldFire(60, 60, t0_88.AddMinutes(10)));
    }

    // 源码断言：服务里不再自己做阈值算术
    var src88 = FindSrcRoot();
    string Read88(string rel) => src88 is null ? "" : ReadSource(src88, rel);

    var standup88 = Read88(Path.Combine("DayManager.App", "Modules", "Proactive", "StandupReminderService.cs"));
    Check("起身提醒的判定交给 Core 状态机（服务里不再有 30 - 阈值 的算术）",
        standup88.Contains("StandupGate") && !standup88.Contains("AddMinutes(30 - DefaultThresholdMinutes)")
        && !standup88.Contains("_lastFiredAt ="));
    Check("「再坐 30 分钟」记的是明确的最早再提醒时刻",
        standup88.Contains("_gate.OnSnooze")
        && Read88(Path.Combine("DayManager.Core", "Modules", "Proactive", "StandupGate.cs")).Contains("now >= until"));
}

// ===== 第 89 节：12-14 续做四件（规矩确认 / 这条别记 / 容量校准 / 标题存量清理）=====
{
    // ---------- C. add_rule 必须用户确认 ----------
    Check("同意：「好」", RuleConfirmGate.UserAgreed("好"));
    Check("同意：「嗯，记吧」", RuleConfirmGate.UserAgreed("嗯，记吧"));
    Check("同意：「可以，记成规矩吧」", RuleConfirmGate.UserAgreed("可以，记成规矩吧"));
    Check("同意：先应下再复述规矩（「好，以后周五别给我排事」）",
        RuleConfirmGate.UserAgreed("好，以后周五别给我排事"));
    Check("不同意：只陈述规矩、没应下 → 不算同意",
        !RuleConfirmGate.UserAgreed("以后周五别给我排事"));
    Check("不同意：「好烦，以后周五别给我排事」不算同意",
        !RuleConfirmGate.UserAgreed("好烦，以后周五别给我排事"));
    Check("不同意：「不用了」「不行」", !RuleConfirmGate.UserAgreed("不用了") && !RuleConfirmGate.UserAgreed("不行"));
    Check("不同意：问句「可以吗」不是答应", !RuleConfirmGate.UserAgreed("可以吗"));
    Check("空话不算同意", !RuleConfirmGate.UserAgreed(null) && !RuleConfirmGate.UserAgreed("  "));

    // ---------- #8 这条别记：匹配规则 ----------
    Check("「别记」：原文相同 → 命中", MemoryExclusion.Matches("他喜欢熬夜", new[] { "他喜欢熬夜" }));
    Check("「别记」：换个标点也算", MemoryExclusion.Matches("他喜欢熬夜！", new[] { "他喜欢熬夜" }));
    Check("「别记」：一条包含另一条 → 命中",
        MemoryExclusion.Matches("他喜欢熬夜写代码", new[] { "他喜欢熬夜" }));
    Check("「别记」：换个说法（字符重合高）→ 命中",
        MemoryExclusion.Matches("他做题的时间常比预计的多", new[] { "他做题或看书的时间常比预计的时长多" }));
    Check("「别记」：不相干的不误伤", !MemoryExclusion.Matches("他喜欢喝咖啡", new[] { "他喜欢熬夜" }));
    Check("「别记」：太短的不按重合度猜（不误伤）",
        !MemoryExclusion.Matches("他爱喝茶", new[] { "他爱喝咖啡" }));
    Check("没有「别记」项时什么都不拦", !MemoryExclusion.Matches("任何内容", new List<string>()));

    // ---------- B 容量校准：纯判定 ----------
    var mon89 = new DateOnly(2026, 12, 14);   // 周一
    Check("2026-12-14 是周一（后面按周算的前提）", mon89.DayOfWeek == DayOfWeek.Monday);

    List<CapacityDay> Make89(DateOnly today, params int[] backToFront) =>
        backToFront.Select((m, i) => new CapacityDay(today.AddDays(-(i + 1)), m)).ToList();

    var weekData89 = Make89(mon89, 120, 240, 240, 240, 240, 240, 240, 240);   // 昨天=120，再往前 7 天各 240

    var window89 = CapacityCalibration.Window(
        weekData89.Concat(new[]
        {
            new CapacityDay(mon89, 9999),             // 今天不算（还没过完）
            new CapacityDay(mon89.AddDays(-15), 9999) // 15 天前在窗口外
        }).ToList(), mon89);
    Check("窗口只取今天之前 14 天（今天和更早的不算）",
        window89.Count == 8 && window89.All(x => x.Day < mon89));

    var median89 = CapacityCalibration.Median(
        new[] { new CapacityDay(mon89.AddDays(-1), 100), new CapacityDay(mon89.AddDays(-2), 200), new CapacityDay(mon89.AddDays(-3), 300) },
        out var sample89);
    Check("中位数：奇数个取中间（100/200/300 → 200）", median89 == 200 && sample89 == 3);

    var medianEven89 = CapacityCalibration.Median(
        new[] { new CapacityDay(mon89.AddDays(-1), 100), new CapacityDay(mon89.AddDays(-2), 200) },
        out _);
    Check("中位数：偶数个取平均（100/200 → 150）", medianEven89 == 150);

    var medianZero89 = CapacityCalibration.Median(
        new[] { new CapacityDay(mon89.AddDays(-1), 0), new CapacityDay(mon89.AddDays(-2), 100), new CapacityDay(mon89.AddDays(-3), 0) },
        out var sampleZero89);
    Check("中位数：没记录的天不算样本", medianZero89 == 100 && sampleZero89 == 1);

    Check("15% 封顶：往下最多降 15%（360 → 目标 200 只到 306）",
        CapacityCalibration.ClampStep(360, 200) == 306);
    Check("15% 封顶：往上最多涨 15%（360 → 目标 600 只到 414）",
        CapacityCalibration.ClampStep(360, 600) == 414);
    Check("目标在范围内就照目标", CapacityCalibration.ClampStep(360, 360) == 360);

    // 最近连续 3 天无记录 → 不调
    var blank3Data89 = Make89(mon89, 0, 0, 0, 240, 240, 240, 240, 240, 240, 240, 240);
    Check("最近连续 3 天没记录 → 不算正常周（补做/放假）",
        CapacityCalibration.TrailingBlankDays(blank3Data89, mon89) == 3);
    Check("最近只有 2 天没记录 → 仍可校准",
        CapacityCalibration.TrailingBlankDays(Make89(mon89, 0, 0, 240, 240, 240, 240, 240, 240, 240), mon89) == 2);

    CapacityInput Input89(int current, int? manual = null, DateOnly? until = null,
        bool fixedMode = false, DateOnly? last = null, IReadOnlyList<CapacityDay>? days = null, DateOnly? today = null) =>
        new(today ?? mon89, current, manual, until, fixedMode, last, days ?? weekData89);

    var dApplied89 = CapacityCalibration.Decide(Input89(360));
    Check("自动校准：样本够、到日子 → 按中位数调、最多 15%（360 → 306）",
        dApplied89.Outcome == CapacityOutcome.Applied && dApplied89.EffectiveMinutes == 306
        && !dApplied89.ClearManualAnchor && dApplied89.SetLastCalibrated);

    var dSameWeek89 = CapacityCalibration.Decide(Input89(360, last: mon89));
    Check("一周只调一次：这周已经校准过 → 不再动",
        dSameWeek89.Outcome == CapacityOutcome.None && dSameWeek89.EffectiveMinutes == 360
        && !dSameWeek89.SetLastCalibrated);

    var dNextWeek89 = CapacityCalibration.Decide(Input89(360, last: mon89, today: mon89.AddDays(7),
        days: Make89(mon89.AddDays(7), 120, 240, 240, 240, 240, 240, 240, 240)));
    Check("下一周（周一起算）又到期 → 再调",
        dNextWeek89.Outcome == CapacityOutcome.Applied && dNextWeek89.EffectiveMinutes == 306);

    var dFew89 = CapacityCalibration.Decide(Input89(360, days: Make89(mon89, 240, 240, 240, 240, 240, 240)));
    Check("样本少于 7 天 → 不调，也不记「本周已校准」",
        dFew89.Outcome == CapacityOutcome.None && !dFew89.SetLastCalibrated);

    var dBlank89 = CapacityCalibration.Decide(Input89(360, days: blank3Data89));
    Check("最近连续 3 天以上无记录 → 不调", dBlank89.Outcome == CapacityOutcome.None);

    var dUnchanged89 = CapacityCalibration.Decide(Input89(240));
    Check("校准后没变 → 不动值，但记下本周已校准",
        dUnchanged89.Outcome == CapacityOutcome.None && dUnchanged89.SetLastCalibrated
        && dUnchanged89.EffectiveMinutes == 240);

    var dFixed89 = CapacityCalibration.Decide(Input89(360, fixedMode: true));
    Check("固定不自动调 → 什么都不做", dFixed89.Outcome == CapacityOutcome.None && !dFixed89.SetLastCalibrated);

    var dUnknown89 = CapacityCalibration.Decide(Input89(0));
    Check("还没问过容量 → 不校准（先走首次询问）", dUnknown89.Outcome == CapacityOutcome.None);

    var dAnchorActive89 = CapacityCalibration.Decide(Input89(360, manual: 360, until: mon89.AddDays(5)));
    Check("手动值在期限内 → 不覆盖", dAnchorActive89.Outcome == CapacityOutcome.None && dAnchorActive89.EffectiveMinutes == 360);

    var dExpiredBig89 = CapacityCalibration.Decide(Input89(360, manual: 360, until: mon89.AddDays(-1)));
    Check("手动值到期且和实际差很多（6h vs 中位数 4h）→ 先问一句，不擅自改",
        dExpiredBig89.Outcome == CapacityOutcome.Ask && dExpiredBig89.AskOldMinutes == 360
        && dExpiredBig89.AskTargetMinutes == 240 && dExpiredBig89.EffectiveMinutes == 360);

    var smallDiffData89 = Make89(mon89, 330, 330, 330, 330, 330, 330, 330, 330);
    var dExpiredSmall89 = CapacityCalibration.Decide(
        Input89(360, manual: 360, until: mon89.AddDays(-1), days: smallDiffData89));
    Check("手动值到期但差得不多（6h vs 5.5h）→ 不问，恢复自动按 15% 内调",
        dExpiredSmall89.Outcome == CapacityOutcome.Applied && dExpiredSmall89.ClearManualAnchor
        && dExpiredSmall89.EffectiveMinutes == 330);

    // ---------- 接线与真库行为：规矩 / 别记 / 容量 / 长标题 ----------
    var src89 = FindSrcRoot();
    string Read89(string rel) => src89 is null ? "" : ReadSource(src89, rel);

    var agentModels89 = Read89(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    Check("add_rule 动作带 userConfirmed 字段", agentModels89.Contains("UserConfirmed"));

    var agentSvc89 = Read89(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    Check("规矩确认门已摘除（RuleConfirmGate 不在 AgentService）；换成高影响确认门",
        !agentSvc89.Contains("RuleConfirmGate")
        && agentSvc89.Contains("HighImpactConfirmGate.PermissionOffDetail")
        && agentSvc89.Contains("HighImpactConfirmGate.AskFirstDetail")
        && agentSvc89.Contains("HighImpactConfirmGate.NotAgreedDetail"));
    Check("高影响被拒统一走 HighImpactConfirmGate 的 Detail + 「没办成：」兜底",
        !agentSvc89.Contains("这条要不要记成规矩？你说了我再记。")
        && agentSvc89.Contains("HighImpactConfirmGate.NotAgreedDetail")
        && agentSvc89.Contains("没办成："));

    var prompt89 = Read89(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
    var friend89 = Read89(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"))
        + Read89(Path.Combine("DayManager.Core", "Modules", "Chat", "ToolRegistry.cs"));
    Check("提示词不再有 add_rule / userConfirmed 规矩流程；高影响确认写在工具 schema",
        !prompt89.Contains("add_rule") && !prompt89.Contains("userConfirmed")
        && !friend89.Contains("add_rule") && friend89.Contains("confirmed=true")
        && friend89.Contains("高影响"));

    var policyRepo89 = Read89(Path.Combine("DayManager.Data", "Modules", "Settings", "PolicyRepository.cs"));
    Check("「这条别记」落在策略库（可去重追加）",
        policyRepo89.Contains("MemoryExclusions") && policyRepo89.Contains("GetMemoryExclusionsAsync")
        && policyRepo89.Contains("AddMemoryExclusionAsync"));

    var memorySvc89 = Read89(Path.Combine("DayManager.Api", "Modules", "Memory", "MemoryService.cs"));
    Check("记忆蒸馏两道拦：提示词写「别记」，代码也再过滤一遍",
        memorySvc89.Contains("GetMemoryExclusionsAsync") && memorySvc89.Contains("MemoryExclusion.Matches")
        && memorySvc89.Contains("这条别记"));

    var meXaml89 = Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
    Check("「我」页记忆行只留 内容 + 日期 + 改 / 删（理由句收 tooltip；「别记」按钮合进删除确认）",
        !meXaml89.Contains("Text=\"别记\"") && !meXaml89.Contains("DismissMemoryCommand")
        && meXaml89.Contains("Text=\"改\"") && meXaml89.Contains("Text=\"删\"")
        && meXaml89.Contains("DeleteMemoryCommand")
        && meXaml89.Contains("ToolTipProperties.Text=\"{Binding Reason}\"")
        && meXaml89.Split("Text=\"{Binding Reason}\"").Length == 2);
    Check("删记忆先确认、二选一：「只删这条」/「以后别再记这类」（后者 = 记排除 + 删这条）",
        Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"))
            .Contains("删掉这条记忆？")
        && Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"))
            .Contains("\"只删这条\"")
        && Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"))
            .Contains("\"以后别再记这类\"")
        && Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"))
            .Contains("DisplayActionSheetAsync"));
    Check("「以后别再记这类」仍 = 记排除 + 删这条",
        Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"))
            .Contains("DismissMemoryAsync")
        && Read89(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"))
            .Contains("AddMemoryExclusionAsync"));

    // 真库：别记去重
    var dbFile89 = Path.Combine(Path.GetTempPath(), $"dm-smoke-89-{Guid.NewGuid():N}.db");
    var factory89 = new TestFactory(dbFile89);
    await using (var db89 = factory89.CreateDbContext())
    {
        await db89.Database.EnsureCreatedAsync();
    }

    var policy89 = new PolicyRepository(factory89);
    await policy89.AddMemoryExclusionAsync("他常熬夜");
    await policy89.AddMemoryExclusionAsync("他常熬夜");
    var exclusions89 = await policy89.GetMemoryExclusionsAsync();
    Check("「这条别记」存得下、同一条不重复", exclusions89.Count == 1 && exclusions89[0] == "他常熬夜");

    // 真库：容量样本（按天汇总完成记录的实际耗时）
    await using (var db89b = factory89.CreateDbContext())
    {
        var at89 = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.FromHours(8));

        db89b.Items.Add(new Item
        {
            Id = Guid.NewGuid(), Title = "a", Status = ItemStatus.Done, CompletedAt = at89,
            ActualMinutes = 40, CreatedAt = at89, UpdatedAt = at89, Version = 1
        });
        db89b.Items.Add(new Item
        {
            Id = Guid.NewGuid(), Title = "b", Status = ItemStatus.Done, CompletedAt = at89.AddHours(2),
            ActualMinutes = 50, CreatedAt = at89, UpdatedAt = at89, Version = 1
        });
        db89b.Items.Add(new Item
        {
            Id = Guid.NewGuid(), Title = "c", Status = ItemStatus.Done, CompletedAt = at89.AddDays(1),
            ActualMinutes = 30, CreatedAt = at89, UpdatedAt = at89, Version = 1
        });
        db89b.Items.Add(new Item
        {
            Id = Guid.NewGuid(), Title = "d", Status = ItemStatus.Pending, ActualMinutes = 20,
            CreatedAt = at89, UpdatedAt = at89, Version = 1
        });
        await db89b.SaveChangesAsync();
    }

    var items89 = new ItemRepository(factory89);
    var byDay89 = await items89.GetCompletedActualMinutesByDayAsync(
        new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 11), 0);
    Check("容量样本：同一天完成的多条相加（40+50=90）",
        byDay89.Any(x => x.Day == new DateOnly(2026, 12, 10) && x.Minutes == 90));
    Check("容量样本：只数完成的（12-11 是 30，不含未完成那条的 20）",
        byDay89.Any(x => x.Day == new DateOnly(2026, 12, 11) && x.Minutes == 30) && byDay89.Count == 2);

    // 容量卡接线
    var settingsXaml89 = Read89(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    Check("设置页有「一天的容量」卡：改、自动校准开关、到期询问两个按钮",
        settingsXaml89.Contains("一天的容量") && settingsXaml89.Contains("EditCapacityCommand")
        && settingsXaml89.Contains("IsCapacityAuto") && settingsXaml89.Contains("AcceptCapacityAskCommand")
        && settingsXaml89.Contains("DismissCapacityAskCommand"));
    Check("容量校准已不再启动（MauiProgram 仍注册、类保留，但 CreateMauiApp 不再调 StartCapacityCalibration）",
        Read89(Path.Combine("DayManager.App", "MauiProgram.cs")).Contains("CapacityCalibrationService")
        && !Read89(Path.Combine("DayManager.App", "MauiProgram.cs")).Contains("StartCapacityCalibration(app.Services)"));
    Check("首次询问也记成手动锚点（默认两周）",
        Read89(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs"))
            .Contains("CapacityManualMinutes") && Read89(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs"))
            .Contains("CapacityManualUntil"));
    Check("容量收起后日程页不再首问/重读容量（EnsureDayLoadAsync 为 no-op）",
        Read89(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs"))
            .Contains("public Task EnsureDayLoadAsync() => Task.CompletedTask;")
        && !Read89(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs"))
            .Contains("每次出现都重读"));

    // ---------- #1 标题存量清理 ----------
    Check("超过 20 字才算长（20 字以内不动）",
        !TitleTidy.IsTooLong(new string('字', 20)) && TitleTidy.IsTooLong(new string('字', 21)));

    var longId89 = Guid.NewGuid();
    var originals89 = new[]
    {
        new TitleTidyItem(longId89, "让一个方块能在屏幕上动起来：做一个角色并接受键盘输入", null)
    };

    var accepted89 = TitleTidy.Accept(originals89,
        new[] { new TitleTidyProposal(longId89, "让方块动起来", "做一个角色并接受键盘输入") });
    Check("拆得合理（短标题 + 细节进备注）→ 收下",
        accepted89.Count == 1 && accepted89[0].Title == "让方块动起来" && accepted89[0].Notes == "做一个角色并接受键盘输入");

    Check("新标题超过 20 字 → 不收",
        TitleTidy.Accept(originals89, new[] { new TitleTidyProposal(longId89, new string('字', 21), "备注") }).Count == 0);

    Check("只截短、没把细节搬进备注 → 不收（不丢信息）",
        TitleTidy.Accept(originals89, new[] { new TitleTidyProposal(longId89, "让方块动起来", null) }).Count == 0);

    Check("标题没变 → 不收",
        TitleTidy.Accept(originals89, new[] { new TitleTidyProposal(longId89, originals89[0].Title, "备注") }).Count == 0);

    Check("不是这批里的 id → 不收",
        TitleTidy.Accept(originals89, new[] { new TitleTidyProposal(Guid.NewGuid(), "短标题", "备注") }).Count == 0);

    Check("新标题+备注比原来短太多（信息丢了）→ 不收",
        TitleTidy.Accept(originals89, new[] { new TitleTidyProposal(longId89, "做", "做") }).Count == 0);

    Check("同一个 id 只收一条",
        TitleTidy.Accept(originals89, new[]
        {
            new TitleTidyProposal(longId89, "让方块动起来", "做一个角色并接受键盘输入"),
            new TitleTidyProposal(longId89, "让方块动起来吧", "做一个角色并接受键盘输入")
        }).Count == 1);

    var mergedOriginals89 = new[]
    {
        new TitleTidyItem(longId89, "看数据库第一章和第二章并且做完课后习题并把错题整理到本子上", "期末考试")
    };
    var merged89 = TitleTidy.Accept(mergedOriginals89,
        new[] { new TitleTidyProposal(longId89, "看数据库第一二章", "期末考试\n做完课后习题并把错题整理到本子上") });
    Check("原来有备注：合并后的新备注收下", merged89.Count == 1);

    // 真库：扫长标题 + 应用
    var short89 = await items89.AddAsync("短标题");
    var long89 = await items89.AddAsync(new string('长', 32));
    var found89 = await items89.GetLongTitleItemsAsync(20);
    Check("只扫出超过 20 字的标题（短的不动）",
        found89.Any(x => x.Id == long89.Id) && found89.All(x => x.Id != short89.Id));

    await items89.UpdateTitleAndNotesAsync(long89.Id, "整理后的短标题", "细节都在备注里");
    var reloaded89 = await items89.GetByIdAsync(long89.Id);
    Check("应用后标题和备注都写进去了（其它字段不动）",
        reloaded89?.Title == "整理后的短标题" && reloaded89?.Notes == "细节都在备注里"
        && reloaded89?.Status == long89.Status);

    // 接线：端点 / 客户端 / 设置页入口 / 逐条确认
    var endpoints89 = Read89(Path.Combine("DayManager.Api", "Program.Endpoints.Ai.cs"));
    Check("后端有 /api/ai/tidy-titles 端点（只给建议、不写库）",
        endpoints89.Contains("/api/ai/tidy-titles") && endpoints89.Contains("TitleTidyService"));
    Check("标题整理服务：提示词要求 ≤20 字 + 细节进备注，且用 TitleTidy.Accept 把不合格建议丢掉",
        Read89(Path.Combine("DayManager.Api", "Modules", "Schedule", "TitleTidyService.cs")).Contains("≤ 20 字")
        && Read89(Path.Combine("DayManager.Api", "Modules", "Schedule", "TitleTidyService.cs")).Contains("TitleTidy.Accept")
        && Read89(Path.Combine("DayManager.Api", "Modules", "Schedule", "TitleTidyService.cs")).Contains("搬进备注"));
    Check("客户端有整理长标题的调用",
        Read89(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs")).Contains("TidyTitlesAsync")
        && Read89(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs")).Contains("/api/ai/tidy-titles"));
    Check("设置页有「整理长标题」入口和逐条确认浮层（采用/跳过 + 应用所选）",
        settingsXaml89.Contains("扫描长标题") && settingsXaml89.Contains("IsTidyTitlesOpen")
        && settingsXaml89.Contains("TidyRows") && settingsXaml89.Contains("ToggleTidyRowCommand")
        && settingsXaml89.Contains("TidyApplyText") && settingsXaml89.Contains("CloseTidyTitlesCommand"));
    Check("逐条确认：默认采用、可点跳过、点「应用所选」才写库",
        Read89(Path.Combine("DayManager.App", "Modules", "Settings", "TidyProposalRow.cs"))
            .Contains("Adopt { get; set; } = true")
        && Read89(Path.Combine("DayManager.App", "Modules", "Settings", "TidyProposalRow.cs"))
            .Contains("Adopt ? \"跳过\" : \"采用\"")
        && Read89(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.TitleTidy.cs"))
            .Contains("UpdateTitleAndNotesAsync"));

    try { File.Delete(dbFile89); } catch { }
}

// ===== 第 90 节：到点没动 + 占时段软压力 + 走查 P3 收尾（2026-12-14 续做第二批）=====
{
    // ---------- A. 到点没动：判据 ----------
    var day90 = new DateOnly(2026, 12, 14);
    var dayStart90 = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.FromHours(8));
    var start1430 = new DateTimeOffset(2026, 12, 14, 14, 30, 0, TimeSpan.FromHours(8));
    var now1450 = new DateTimeOffset(2026, 12, 14, 14, 50, 0, TimeSpan.FromHours(8));

    Item MissedItem90(ItemStatus status = ItemStatus.Pending, DateTimeOffset? start = null,
        VerdictMode mode = VerdictMode.Judged, CompletionMode cm = CompletionMode.Once) => new()
    {
        Title = "写报告",
        Status = status,
        StartAt = start ?? start1430,
        VerdictMode = mode,
        CompletionMode = cm,
        Shape = ItemShape.Timed
    };

    Check("过点 20 分钟、还是待办 → 到点没动", MissedStart.IsMissed(MissedItem90(), now1450, dayStart90));
    Check("刚过点 9 分钟（宽限 10 分钟内）→ 还不算",
        !MissedStart.IsMissed(MissedItem90(), start1430.AddMinutes(9), dayStart90));
    Check("到点后 10 分钟整 → 算",
        MissedStart.IsMissed(MissedItem90(), start1430.AddMinutes(10), dayStart90));
    Check("已经开始了（进行中）→ 不算没动",
        !MissedStart.IsMissed(MissedItem90(ItemStatus.InProgress), now1450, dayStart90));
    Check("做完 / 跳过 / 放弃 → 不算",
        !MissedStart.IsMissed(MissedItem90(ItemStatus.Done), now1450, dayStart90)
        && !MissedStart.IsMissed(MissedItem90(ItemStatus.Skipped), now1450, dayStart90)
        && !MissedStart.IsMissed(MissedItem90(ItemStatus.Abandoned), now1450, dayStart90));
    Check("守住类（0 点上床）→ 不算",
        !MissedStart.IsMissed(MissedItem90(mode: VerdictMode.Never), now1450, dayStart90));
    Check("容器（阶段性目标）→ 不算",
        !MissedStart.IsMissed(MissedItem90(cm: CompletionMode.ByChildren), now1450, dayStart90));
    Check("每天/每次各算的任务 → 不算到点没动（当天封账、不标逾期，不每天弹）",
        !MissedStart.IsMissed(MissedItem90(cm: CompletionMode.PerOccurrence), now1450, dayStart90));
    Check("昨天开始的旧账（逾期）→ 不在「到点没动」里再问",
        !MissedStart.IsMissed(MissedItem90(start: start1430.AddDays(-1)), now1450, dayStart90));
    Check("还没到开始时间 → 不算",
        !MissedStart.IsMissed(MissedItem90(start: now1450.AddHours(1)), now1450, dayStart90));
    Check("没有开始时间（未排时间）→ 不算到点没动",
        !MissedStart.IsMissed(new Item { Title = "没排时间", Status = ItemStatus.Pending, Shape = ItemShape.DayTask }, now1450, dayStart90));

    var collect90 = MissedStart.Collect(
        new[]
        {
            MissedItem90(start: new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.FromHours(8))),
            new Item { Title = "没开始的", Status = ItemStatus.Pending, Shape = ItemShape.DayTask },
            MissedItem90(start: new DateTimeOffset(2026, 12, 14, 13, 0, 0, TimeSpan.FromHours(8)))
        },
        new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.FromHours(8)),
        dayStart90);
    Check("只收到点没动的，并按开始时间从早到晚",
        collect90.Count == 2 && collect90[0].StartAt!.Value.Hour == 13
        && collect90[1].StartAt!.Value.Hour == 15);

    // ---------- 今晚补：几点 ----------
    var tonightMorning90 = MissedStart.TonightTime(
        new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.FromHours(8)), 0);
    Check("还没到 20:00 → 今晚补落在今天 20:00",
        tonightMorning90.Hour == 20 && tonightMorning90.Minute == 0 && tonightMorning90.Day == 14);

    var tonightLate90 = MissedStart.TonightTime(
        new DateTimeOffset(2026, 12, 14, 21, 12, 0, TimeSpan.FromHours(8)), 0);
    Check("已过 20:00 → 从现在往后 30 分钟并向上取整到 5 分钟（21:12 → 21:45）",
        tonightLate90.Hour == 21 && tonightLate90.Minute == 45 && tonightLate90.Day == 14);

    var tonightCap90 = MissedStart.TonightTime(
        new DateTimeOffset(2026, 12, 14, 23, 50, 0, TimeSpan.FromHours(8)), 0);
    Check("很晚了也不越过日界（23:50 → 23:55，不留到明天）",
        tonightCap90.Day == 14 && tonightCap90.Hour == 23 && tonightCap90.Minute == 55);

    var tonightFour90 = MissedStart.TonightTime(
        new DateTimeOffset(2026, 12, 15, 2, 0, 0, TimeSpan.FromHours(8)), 4);
    Check("日界 4 点时，凌晨 2 点仍算「昨天」→ 今晚补落在日界之内（当天 02:30）",
        tonightFour90.Day == 15 && tonightFour90.Hour == 2 && tonightFour90.Minute == 30);

    // ---------- 通知文案 / 被推次数 ----------
    Check("通知标题：1 件 / 多件",
        MissedStart.NotificationTitle(1) == "1 件到点没动"
        && MissedStart.NotificationTitle(3) == "3 件到点没动");
    Check("通知正文：一件点名、两件都点、三件说等 N 件",
        MissedStart.NotificationText(new[] { "写报告" }).Contains("「写报告」")
        && MissedStart.NotificationText(new[] { "A", "B" }).Contains("「A」「B」")
        && MissedStart.NotificationText(new[] { "A", "B", "C" }).Contains("等 3 件"));
    Check("被推次数：第一次直说，推过就说次数",
        MissedStart.DeferNote(0) == "第一次被推" && MissedStart.DeferNote(2) == "已经被推过 2 次");

    var described90 = MissedStart.Describe(new Item
    {
        Title = "写报告", Status = ItemStatus.Pending, StartAt = start1430,
        EstimateMinutes = 60, Shape = ItemShape.Timed, MinimalStep = "先打开文档"
    });
    Check("处理列表行：开始时间 · 预计 · 被推次数 · 第一步",
        described90.Contains("14:30 开始") && described90.Contains("1 小时")
        && described90.Contains("第一次被推") && described90.Contains("第一步：先打开文档"));

    // ---------- 占时段软压力：未排判据 ----------
    Check("未排时段：只有日期没钟点、还没了结 → true",
        DayLoadCalculator.IsUnplaced(new Item
        {
            Title = "写报告", Status = ItemStatus.Pending, Shape = ItemShape.DayTask
        }));
    Check("未排时段：有开始时间 / 只有截止日 / 已完成 / 守住类 → false",
        !DayLoadCalculator.IsUnplaced(MissedItem90())
        && !DayLoadCalculator.IsUnplaced(new Item
        {
            Title = "截止日", Status = ItemStatus.Pending, Shape = ItemShape.DeadlineOnly,
            DueAt = now1450.AddDays(3)
        })
        && !DayLoadCalculator.IsUnplaced(new Item
        {
            Title = "做完了", Status = ItemStatus.Done, Shape = ItemShape.DayTask
        })
        && !DayLoadCalculator.IsUnplaced(new Item
        {
            Title = "0 点上床", Status = ItemStatus.Pending, Shape = ItemShape.DayTask,
            VerdictMode = VerdictMode.Never
        }));

    // ---------- 真库：到点没动两个去处 + 被推次数 + 提前豁免 ----------
    var dbFile90 = Path.Combine(Path.GetTempPath(), $"dm-smoke-90-{Guid.NewGuid():N}.db");
    var factory90 = new TestFactory(dbFile90);
    await using (var db90 = factory90.CreateDbContext())
    {
        await db90.Database.EnsureCreatedAsync();
    }

    var items90 = new ItemRepository(factory90);
    var plan90 = await items90.AddToDayAsync("写报告", day90, new TimeSpan(14, 30, 0));

    var moved90 = await items90.RescheduleAsync(plan90.Id, day90, new TimeSpan(20, 0, 0));
    await items90.BumpDeferCountAsync(plan90.Id);
    var reload90 = await items90.GetByIdAsync(plan90.Id);
    Check("今晚补：改到 20:00 且仍在今天；被推次数 +1",
        reload90?.StartAt is { } movedAt && movedAt.LocalDateTime.Hour == 20
        && DateOnly.FromDateTime(movedAt.LocalDateTime) == day90 && reload90.DeferCount == 1);

    var movedTomorrow90 = await items90.RescheduleAsync(plan90.Id, day90.AddDays(1), new TimeSpan(20, 0, 0));
    Check("明天：挪到明天同一时刻（仍在今天清单之外）",
        movedTomorrow90?.StartAt is { } tomorrowAt
        && DateOnly.FromDateTime(tomorrowAt.LocalDateTime) == day90.AddDays(1)
        && tomorrowAt.LocalDateTime.Hour == 20);

    // 提前豁免：跳过的那条不会进「到点没动」
    var skipped90 = await items90.AddToDayAsync("今天不做的", day90, new TimeSpan(9, 0, 0));
    await items90.SetStatusAsync(skipped90.Id, ItemStatus.Skipped);
    var stillPending90 = await items90.AddToDayAsync("过点没勾的", day90, new TimeSpan(10, 0, 0));

    var list90 = await items90.GetDayListAsync(day90, 0);
    var missedReal90 = MissedStart.Collect(list90,
        new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.FromHours(8)), dayStart90);
    Check("跳过（今天不做）的条目不算到点没动（提前豁免生效）",
        missedReal90.All(x => x.Id != skipped90.Id));
    Check("过点没勾的待办才进处理列表",
        missedReal90.Any(x => x.Id == stillPending90.Id));

    // ---------- 接线：到点没动 ----------
    var src90 = FindSrcRoot();
    string Read90(string rel) => src90 is null ? "" : ReadSource(src90, rel);

    var mainXaml90 = Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    var maui90 = Read90(Path.Combine("DayManager.App", "MauiProgram.cs"));
    Check("「到点没动」提示带移除，统一处理浮层（四个去处）保留但 IsVisible=False（不再绑旧布尔）",
        mainXaml90.Contains("CloseMissedCommand") && mainXaml90.Contains("MissedTonightCommand")
        && mainXaml90.Contains("MissedTomorrowCommand") && mainXaml90.Contains("MissedSplitCommand")
        && mainXaml90.Contains("MissedAbandonCommand")
        && !mainXaml90.Contains("IsVisible=\"{Binding HasMissedStart}\"")
        && !mainXaml90.Contains("IsVisible=\"{Binding IsMissedOpen}\""));

    var missedSvc90 = Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "MissedStartService.cs"));
    Check("到点没动通知：一天只弹一次、系统说事实、按钮是去处理",
        missedSvc90.Contains("MissedNotifiedFor") && missedSvc90.Contains("NotificationTitle")
        && missedSvc90.Contains("NotificationText") && missedSvc90.Contains("NoticeKind.Missed"));
    Check("到点没动通知已停（类/注册保留，CreateMauiApp 不再调 StartMissedStart）；点「去处理」消息链路仍在",
        maui90.Contains("MissedStartService")
        && !maui90.Contains("StartMissedStart(app.Services)")
        && missedSvc90.Contains("OpenMissedMessage") && missedSvc90.Contains("Route == \"MainPage\""));
    Check("通知按钮：到点没动只有一个「去处理」",
        Read90(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"))
            .Contains("NoticeKind.Missed") && Read90(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"))
            .Contains("去处理"));
    Check("MainViewModel 收到「去处理」消息会打开处理列表",
        Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"))
            .Contains("OpenMissedMessage") && Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"))
            .Contains("OpenMissedFromNoticeAsync"));
    Check("被推次数落库：Item.DeferCount + 迁移 + 仓储自增",
        Read90(Path.Combine("DayManager.Core", "Entities", "Item.cs")).Contains("DeferCount")
        && Read90(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Edit.cs")).Contains("BumpDeferCountAsync")
        && Read90(Path.Combine("DayManager.Data", "Migrations", "20261214141541_AddItemDeferCount.cs")).Contains("DeferCount"));

    // ---------- 接线：占时段软压力三处 ----------
    const string notes = "带上电脑\n留好原始数据";
    foreach (var name in new[] { "上午", "中午", "下午", "傍晚", "晚上", "课后" })
    {
        var tagged = DayPeriod.Write(notes, Array.IndexOf(DayPeriod.Choices, name));
        Check($"时段 {name} 保存后能读回且不吞多行备注",
            DayPeriod.Read(tagged) == name && DayPeriod.WithoutPeriod(tagged) == notes);
    }
    Check("未确定时段和指定时刻不会写入时段标记",
        DayPeriod.Write(notes, 0) == notes && DayPeriod.Write(notes, DayPeriod.Choices.Length - 1) == notes);
    Check("旧备注中未知的时段描述保持完整", DayPeriod.WithoutPeriod("时段：另议") == "时段：另议");
    Check("「未排时间」黄标已收起（IsUnscheduled 恒 false；Core 判据仍保留）",
        !mainXaml90.Contains("{Binding IsUnscheduled}")
        && !mainXaml90.Contains("Text=\"未排时间\"")
        && Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"))
            .Contains("IsUnscheduled = false")
        && !Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"))
            .Contains("DayLoadCalculator.IsUnplaced(_item)")
        && Read90(Path.Combine("DayManager.Core", "Modules", "Schedule", "DayLoad.cs")).Contains("IsUnplaced"));
    Check("晚间总结：有没排时段的就提一句（提示词里有这条）",
        Read90(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"))
            .Contains("DayLoadCalculator.IsUnplaced") && Read90(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"))
            .Contains("明天给这几件定个时间"));

    // ---------- 走查 P3 收尾 ----------
    Check("卡片小字合成两行：备注收进 tooltip、推进+第一步合并成一行",
        mainXaml90.Contains("ToolTipProperties.Text=\"{Binding NoteTooltip}\"")
        && mainXaml90.Contains("{Binding ExtraText}")
        && !mainXaml90.Contains("{Binding NoteSummary}")
        && Read90(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"))
            .Contains("ExtraText = string.Join(\" · \", extraParts)"));
    Check("大任务/项目说明仍在界面（页面保留）；提示词不再解释大任务（已收起）",
        !Read90(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"))
            .Contains("「大任务」和「项目」是同一个东西")
        && Read90(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectDetailPage.xaml")).Contains("这个大任务还没有任务")
        && Read90(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectsViewModel.cs")).Contains("这个大任务下面还有任务或阶段"));
    Check("接下来按天分组，标题和事项行分开显示",
        mainXaml90.Contains("{Binding Upcoming}") && mainXaml90.Contains("{Binding Heading}")
        && mainXaml90.Contains("{Binding Rows}") && mainXaml90.Contains("OpenRowMenu"));
    Check("图标按钮补 tooltip（上一周 / 下一周 / 展开收起）；时间页翻段已随翻页去掉（往前/往后翻一段不再出现）",
        mainXaml90.Contains("ToolTipProperties.Text=\"上一周\"") && mainXaml90.Contains("ToolTipProperties.Text=\"下一周\"")
        && mainXaml90.Contains("ToolTipProperties.Text=\"展开 / 收起\"")
        && !Read90(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml")).Contains("ToolTipProperties.Text=\"往前翻一段\"")
        && !Read90(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml")).Contains("ToolTipProperties.Text=\"往后翻一段\""));

    try { File.Delete(dbFile90); } catch { }
}

// ===== 第 91 节：对话输入区「+」——截图 / 粘贴图片，直接走 DeepSeek 看图（走查 #15，2026-12-14）=====
{
    var src91 = FindSrcRoot();
    string Read91(string rel) => src91 is null ? "" : ReadSource(src91, rel);

    // ---------- 客户端：+ 菜单 / 待发图片 / 发送 ----------
    var chatXaml91 = Read91(Path.Combine("DayManager.App", "Modules", "Chat", "ChatPage.xaml"));
    Check("输入区把「读文件」换成一个「+」（菜单含选图片 / 文件 / 截图 / 粘贴图片）",
        chatXaml91.Contains("Text=\"＋\"") && chatXaml91.Contains("OpenAttachMenuCommand")
        && chatXaml91.Contains("添加内容：选图片 / 文件 / 截图 / 粘贴图片")
        && !chatXaml91.Contains("Text=\"读文件\""));
    Check("输入区上面有「已附图片」条（可移除）：给待发图片一个看得见的位置",
        chatXaml91.Contains("HasPendingImage") && chatXaml91.Contains("PendingImageText")
        && chatXaml91.Contains("RemovePendingImageCommand")
        && chatXaml91.Contains("RowDefinitions=\"Auto,*,Auto,Auto,Auto,Auto\""));

    var chatSend91 = Read91(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.Send.cs"));
    Check("「+」菜单三选一：选图片 / 文件、截图、粘贴图片",
        chatSend91.Contains("OpenAttachMenuAsync") && chatSend91.Contains("DisplayActionSheetAsync")
        && chatSend91.Contains("\"选图片 / 文件\"") && chatSend91.Contains("\"截图\"")
        && chatSend91.Contains("\"粘贴图片\"") && chatSend91.Contains("PickFileOrImageAsync"));
    Check("选图片 / 文件：选到图片（png/jpg/jpeg/webp/gif）直接当图发，不再把 PNG 当文本读成乱码",
        chatSend91.Contains("PickedImageMimes") && chatSend91.Contains("[\".png\"] = \"image/png\"")
        && chatSend91.Contains("[\".jpg\"] = \"image/jpeg\"") && chatSend91.Contains("[\".webp\"] = \"image/webp\"")
        && chatSend91.Contains("[\".gif\"] = \"image/gif\"") && chatSend91.Contains("SendImageAsync(new ChatImageAttachment(bytes, mime))")
        && chatSend91.Contains("PickedImageMimes.TryGetValue(extension, out var mime)"));
    Check("截图 / 粘贴：拿到的是图片、挂到待发位置（不做本地 OCR）",
        chatSend91.Contains("CaptureScreenshotImageAsync") && chatSend91.Contains("PasteClipboardImageAsync")
        && chatSend91.Contains("AttachImage(") && chatSend91.Contains("_pendingImage")
        && !chatSend91.Contains("OcrText") && !chatSend91.Contains("识别出"));
    Check("发送：只发图不打字也能发（默认让它看图拆任务），气泡/历史标「［图片］」，图随这一轮发",
        chatSend91.Contains("DefaultImagePrompt = \"我发了一张图片，你帮我看看，把里面要做的事拆成任务\"")
        && chatSend91.Contains("［图片］") && chatSend91.Contains("await RunAsync(shown, image);")
        && chatSend91.Contains("await RunAsync(shown, image);"));
    Check("发失败时：原话放回输入框、图片留着——再点一次发送还带图",
        chatSend91.Contains("RestoreAfterFailure") && chatSend91.Contains("上一条没发出去，图片还留着"));
    Check("截图超时/取消有兜底提示；剪贴板没图也提示（文字建议 Ctrl+V）",
        chatSend91.Contains("等你框选截图") && chatSend91.Contains("没等到截图")
        && chatSend91.Contains("剪贴板里没有图片"));

    Check("剪贴板/截图能力走接口（共享 ViewModel 不碰 WinRT）",
        Read91(Path.Combine("DayManager.App", "Modules", "Chat", "IChatAttachmentService.cs")).Contains("ReadClipboardImageAsync")
        && Read91(Path.Combine("DayManager.App", "Modules", "Chat", "IChatAttachmentService.cs")).Contains("CaptureScreenshotAsync")
        && Read91(Path.Combine("DayManager.App", "Modules", "Chat", "IChatAttachmentService.cs")).Contains("ChatImageAttachment(byte[] Bytes, string MimeType)")
        && Read91(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.cs"))
            .Contains("IChatAttachmentService? attachments = null"));

    var winAttach91 = Read91(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsChatAttachmentService.cs"));
    Check("Windows 实现：系统截图 + 剪贴板图片 → 统一重编码成 PNG（缩到 1600 内）",
        winAttach91.Contains("ms-screenclip:") && winAttach91.Contains("GetClipboardSequenceNumber")
        && winAttach91.Contains("StandardDataFormats.Bitmap") && winAttach91.Contains("BitmapEncoder.PngEncoderId")
        && winAttach91.Contains("MaxSide = 1600"));
    Check("Windows 实现不再本地 OCR（看图交给模型）",
        !winAttach91.Contains("OcrEngine") && !winAttach91.Contains("Windows.Media.Ocr"));
    Check("剪贴板里复制的图片文件（资源管理器 Ctrl+C）也能当图贴（StorageItems + 12MB 上限）",
        winAttach91.Contains("StandardDataFormats.StorageItems") && winAttach91.Contains("GetStorageItemsAsync")
        && winAttach91.Contains("MaxFileBytes = 12 * 1024 * 1024"));
    Check("OCR 能力在 Windows 上注册（其它平台注入 null，菜单只剩读文件）",
        Read91(Path.Combine("DayManager.App", "MauiProgram.cs"))
            .Contains("IChatAttachmentService, WindowsChatAttachmentService"));

    // ---------- 客户端 → 后端：图片随这一轮请求发 ----------
    var apiClient91 = Read91(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs"));
    Check("AgentAsync 带上图片：字节 + MIME → data URL（只随这一轮，不进历史）",
        apiClient91.Contains("byte[]? imageBytes = null")
        && apiClient91.Contains("string imageMime = \"image/png\"")
        && apiClient91.Contains("Convert.ToBase64String(imageBytes)")
        && apiClient91.Contains("data:{imageMime};base64,"));
    Check("ChatViewModel.RunAsync 把图一路传到 AgentAsync",
        chatSend91.Contains("RunAsync(string userText, ChatImageAttachment? image = null)")
        && chatSend91.Contains("_api.AgentAsync(history, today, image?.Bytes, image?.MimeType ?? \"image/png\")"));

    // ---------- 后端：挂在最后一条 user 消息上，自动换看图模型 ----------
    Check("agent 请求带 images（data URL 列表）",
        Read91(Path.Combine("DayManager.Api", "Models", "ApiRequests.cs")).Contains("public List<string>? Images"));
    Check("端点把 images 传给 AgentService",
        Read91(Path.Combine("DayManager.Api", "Program.Endpoints.Ai.cs")).Contains("request.Images"));

    var agentSvc91 = Read91(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    Check("AgentService：只收 data:image/，挂在最后一条 user 消息的 ImageUrls 上",
        agentSvc91.Contains("IReadOnlyList<string>? images = null")
        && agentSvc91.Contains("data:image/")
        && agentSvc91.Contains("lastUser.ImageUrls = imageUrls"));
    Check("带图时补一句系统说明：这轮有图、看不清就说看不清别猜",
        agentSvc91.Contains("这一轮他附带了图片") && agentSvc91.Contains("看不清或图里没有的信息就说看不清"));

    Check("ChatMessage 支持 ImageUrls（挂在消息上，AiProxy 才知道给哪条加图）",
        Read91(Path.Combine("DayManager.Api", "Models", "ChatRequest.cs")).Contains("List<string>? ImageUrls"));

    var proxy91 = Read91(Path.Combine("DayManager.Api", "Modules", "Chat", "AiProxy.cs"));
    Check("AiProxy：带图消息 content 拼成块数组（text + image_url）",
        proxy91.Contains("ImageUrls is { Count: > 0 }") && proxy91.Contains("type = \"image_url\"")
        && proxy91.Contains("image_url = new { url }"));
    Check("AiProxy：带图时把不认图的 DeepSeek 模型换成 deepseek-flash（只对官方地址）",
        proxy91.Contains("hasImages") && proxy91.Contains("\"deepseek-flash\"")
        && proxy91.Contains("IsDeepSeekHost") && proxy91.Contains("deepseek.com")
        && proxy91.Contains("deepseek-chat\" or \"deepseek-reasoner\" or \"deepseek-v4-pro\""));
    Check("AiProxy：DeepSeek 官方请求统一关思考模式（保持原来非思考的节奏）",
        proxy91.Contains("payload[\"thinking\"] = new { type = \"disabled\" }")
        && proxy91.Contains("model.StartsWith(\"deepseek-\""));

    // ---------- 模型默认值：旧别名迁到 deepseek-flash ----------
    var aiSettings91 = Read91(Path.Combine("DayManager.App", "Modules", "Settings", "AiSettings.cs"));
    Check("默认模型改成 deepseek-flash",
        aiSettings91.Contains("DefaultModel = \"deepseek-flash\""));
    Check("旧模型名 deepseek-chat / deepseek-reasoner 在 DeepSeek 官方地址下自动迁到 deepseek-flash",
        aiSettings91.Contains("\"deepseek-chat\" or \"deepseek-reasoner\"") && aiSettings91.Contains("IsDeepSeekHost"));
    Check("设置页模型占位提示改成 deepseek-flash",
        Read91(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml")).Contains("留空用 deepseek-flash"));
    Check("Ctrl+V 直接贴图被拦下、改成附到消息上（不再变成乱码文本）",
        Read91(Path.Combine("DayManager.App", "Platforms", "Windows", "ChatPage.Windows.cs"))
            .Contains("box.Paste += OnPaste")
        && Read91(Path.Combine("DayManager.App", "Platforms", "Windows", "ChatPage.Windows.cs"))
            .Contains("StandardDataFormats.Bitmap")
        && Read91(Path.Combine("DayManager.App", "Platforms", "Windows", "ChatPage.Windows.cs"))
            .Contains("PasteClipboardImageCommand"));
    Check("附了图片时，不打字按回车也能发",
        Read91(Path.Combine("DayManager.App", "Platforms", "Windows", "ChatPage.Windows.cs"))
            .Contains("_viewModel.HasPendingImage"));
}

// ===== 第 92 节：2026-12-15 UI 瘦身（A 批文案 + B 批结构，用户已拍板）=====
{
    var src92 = FindSrcRoot();
    string Read92(string rel) => src92 is null ? "" : ReadSource(src92, rel);

    // ---------- 设置页：A1 文案 + B1 三段 tab + B3 页头 ----------
    var settings92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    var settingsVm92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs"));
    var behaviour92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Behaviour.cs"));
    var capacity92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Capacity.cs"));
    var data92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Data.cs"));
    var system92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.System.cs"));
    var titleTidy92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.TitleTidy.cs"));
    var tidyRow92 = Read92(Path.Combine("DayManager.App", "Modules", "Settings", "TidyProposalRow.cs"));
    var settingsAll92 = settingsVm92 + behaviour92 + capacity92 + data92 + system92 + titleTidy92;

    Check("设置页：三段 tab（AI / 提醒与时间 / 数据与系统）+ 记住上次停在哪段",
        settings92.Contains("Text=\"AI 接入\"") && settings92.Contains("Text=\"提醒与时间\"") && settings92.Contains("Text=\"数据与系统\"")
        && settings92.Contains("IsAiTab") && settings92.Contains("IsRemindersTab") && settings92.Contains("IsDataSystemTab")
        && settings92.Contains("SelectTabCommand")
        && settingsVm92.Contains("ui.settingsTab") && settingsVm92.Contains("RestoreTab"));
    Check("设置页：页头交给 Shell（无 Shell.NavBarIsVisible、无页内「AI 设置」）",
        !settings92.Contains("Shell.NavBarIsVisible") && settings92.Contains("Title=\"设置\"")
        && !settings92.Contains("AI 设置"));
    Check("设置页：每段只显示自己的卡",
        settings92.Contains("IsVisible=\"{Binding IsAiTab}\"")
        && settings92.Contains("IsVisible=\"{Binding IsRemindersTab}\"")
        && settings92.Contains("IsVisible=\"{Binding IsDataSystemTab}\""));
    Check("AI 接入：说明缩短 + 三个固定标签（密钥/接口地址/模型）+ placeholder 只留格式；无联网搜索密钥",
        settings92.Contains("只存在这台电脑上，不会发给别人。")
        && settings92.Contains("Text=\"密钥\"") && settings92.Contains("Text=\"接口地址\"")
        && settings92.Contains("Text=\"模型\"")
        && !settings92.Contains("Text=\"联网搜索密钥\"") && !settings92.Contains("选填，不填就不上网查")
        && settings92.Contains("sk- 开头的一长串") && settings92.Contains("留空用 DeepSeek")
        && settings92.Contains("留空用 deepseek-flash")
        && settingsVm92.Contains("已保存（") && !settingsVm92.Contains("回对话页说句话就是它在回答"));
    Check("设置页：人设 / 外观 / 后台 / 起身 / 日界 / 容量 / 数据 旧长句已收短（「AI 对你的理解」独立卡已删）",
        settings92.Contains("改完下一句就生效。")
        && !settings92.Contains("AI 对你的理解") && !settings92.Contains("它对你的印象，可以直接改。")
        && settings92.Contains("全局深色。部分页面还没调好，可能不够好看。")
        && settings92.Contains("藏起来后照常记录和提醒；点托盘图标能叫回来。")
        && settings92.Contains("连续坐太久提醒你起身。默认关。")
        && settings92.Contains("凌晨几点前算前一天；日程页的「今天」、完成率、提醒和每日结算都按它。")
        && settings92.Contains("只用来判断今天排不排得下；超载时提醒一句。")
        && data92.Contains("每天自动备份（留 7 份）；导出 CSV，可直接用 Excel 打开。"));
    Check("设置页：后台与开机 = 两个开关行（开机自启 / 关窗口时藏到托盘），删「现在就藏到托盘」",
        settings92.Contains("IsAutoStartOn") && settings92.Contains("IsCloseToTray")
        && settings92.Contains("Text=\"开机自启\"") && settings92.Contains("Text=\"关窗口时藏到托盘\"")
        && !settings92.Contains("现在就藏到托盘")
        && !settingsAll92.Contains("AutoStartText") && !settingsAll92.Contains("CloseToTrayText")
        && !settingsAll92.Contains("HideToTrayCommand"));
    Check("设置页：容量「自动校准」开关（开 = 自动）、规则进 tooltip + 正文短句、「改一下」→「改」",
        settings92.Contains("IsCapacityAuto") && settings92.Contains("自动校准")
        && !settingsAll92.Contains("IsCapacityFixed") && !settings92.Contains("固定，不自动调")
        && settings92.Contains("按最近两周实际用时自动调，最多一周一次。")
        && capacity92.Contains("IsCapacityAuto")
        && !capacity92.Contains("自动校准中（规则见下面那行）")
        && capacity92.Contains("点「改」"));
    Check("设置页：娱乐阈值句不带数字；起身重复句已删；测试按钮收进页底「测试与排查」折叠（默认收起）",
        behaviour92.Contains("同一娱乐应用连续用满阈值就提醒一次")
        && !settingsAll92.Contains("StandupText") && !settings92.Contains("连续坐满 60 分钟")
        && settings92.Contains("测试与排查") && settings92.Contains("IsDiagnosticsOpen")
        && settings92.Contains("ToggleDiagnosticsCommand")
        && settings92.Contains("发一条测试通知") && settings92.Contains("发一条主动开口通知")
        && settings92.Contains("试一句"));
    Check("设置页：AI 主动开口规则压成两行、最晚句收短且不重复",
        settings92.Contains("第一次见你、日程开始前 10 分钟、委托到点、晚间总结、连续三天完成率不到三成时，它会主动开口。")
        && settings92.Contains("同类一天一次，间隔至少一小时。")
        && behaviour92.Contains("（再晚就跨日界）") && !behaviour92.Contains("最晚能设到"));
    Check("设置页：整理长标题说明收短、浮层说明一句、行按钮显示动作（默认「跳过」）、统一「应用所选」",
        settings92.Contains("把超过 20 字的旧标题拆成短标题 + 备注；看建议，点「应用所选」才改。")
        && settings92.Contains("不同意的点掉，确认后一起改。")
        && tidyRow92.Contains("Adopt ? \"跳过\" : \"采用\"")
        && titleTidy92.Contains("再点「应用所选」"));

    // ---------- 日程 / 大任务：A4 + A5 + B5 + B3 ----------
    var main92 = Read92(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    var mainVm92 = Read92(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
    var card92 = Read92(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectCardViewModel.cs"));
    var projects92 = Read92(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectsPage.xaml"));
    var projectsVm92 = Read92(Path.Combine("DayManager.App", "Modules", "Goals", "ProjectsViewModel.cs"));

    Check("日程：页标题改「日程」、左栏标题 今日待办 / 这天待办 动态",
        main92.Contains("Title=\"日程\"") && !main92.Contains("Title=\"DayManager\"")
        && main92.Contains("{Binding TodaySectionTitle}")
        && mainVm92.Contains("IsViewingToday ? \"今日待办\" : \"这天待办\""));
    Check("日程：空日只留一处引导（顶部保留、列表只留后半句）",
        mainVm92.Contains("在下面加一条，哪怕只是「先看两分钟」。")
        && mainVm92.Contains("可以提前把想做的事放进来，那天就自动出现。")
        && !main92.Contains("今天还没有安排。&#10;"));
    Check("日程：折叠且有件时标题旁报「N 件待办已折叠」（0 件不显示）",
        main92.Contains("{Binding CollapsedTodaySummary}") && main92.Contains("IsVisible=\"{Binding ShowCollapsedTodaySummary}\"")
        && mainVm92.Contains("件待办已折叠"));
    Check("日程：到点没动说明收短（四个选项与「今天先跳过」不变）",
        main92.Contains("过了开始时间还没勾；一天只问一次，今天跳过的不会再问。"));
    Check("大任务：空项目不再有第三行、无下一件时整行隐藏、归档只报总数、分组标题只在两类都有时显示、底部留 80",
        !card92.Contains("底下还没有待办") && card92.Contains("HasNext")
        && projects92.Contains("IsVisible=\"{Binding HasNext}\"")
        && projectsVm92.Contains("已归档 · {total} 个")
        && projects92.Contains("IsVisible=\"{Binding ShowArchivedGroupLabels}\"")
        && projects92.Contains("Padding=\"0,0,0,80\""));

    // ---------- 我页：A2 + B2 + B3 ----------
    var me92 = Read92(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
    var meCmd92 = Read92(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"));
    var meLoad92 = Read92(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"));

    Check("我页：页头交给 Shell；四块顺序 做成的 → 我是什么样 → 记忆 → 我设过的规矩",
        !me92.Contains("Shell.NavBarIsVisible") && me92.Contains("Title=\"我\"")
        && me92.IndexOf("做成的（成就展柜 v1）", StringComparison.Ordinal) >= 0
        && me92.IndexOf("做成的（成就展柜 v1）", StringComparison.Ordinal) < me92.IndexOf("Text=\"我是什么样\"", StringComparison.Ordinal)
        && me92.IndexOf("Text=\"我是什么样\"", StringComparison.Ordinal) < me92.IndexOf("Text=\"记忆\"", StringComparison.Ordinal)
        && me92.IndexOf("Text=\"记忆\"", StringComparison.Ordinal) < me92.IndexOf("Text=\"我设过的规矩\"", StringComparison.Ordinal));
    Check("我页：说明句收短 + 足迹「改时间」→「改日期」",
        me92.Contains("记错了就改，不想留就删。")
        && me92.Contains("「以后周五别给我排事」这种话会落在这里，由程序执行。")
        && me92.Contains("改日期") && !me92.Contains("Text=\"改时间\"")
        && !me92.Contains("你报喜时") && !me92.Contains("AI 记下的关于你") && !me92.Contains("跟它说过"));
    Check("我页：记忆默认 5 条；行上 内容+日期+改/删，理由收 tooltip；删有确认二选一",
        meLoad92.Contains("CollapsedCount = 5")
        && me92.Contains("ToolTipProperties.Text=\"{Binding Reason}\"")
        && me92.Split("Text=\"{Binding Reason}\"").Length == 2
        && !me92.Contains("Text=\"别记\"") && !me92.Contains("DismissMemoryCommand")
        && meCmd92.Contains("删掉这条记忆？") && meCmd92.Contains("\"只删这条\"")
        && meCmd92.Contains("\"以后别再记这类\"")
        && meCmd92.Contains("AddMemoryExclusionAsync") && meCmd92.Contains("DismissMemoryAsync"));

    // ---------- 时间页（12-23 轻做）：今天 / 这周两档 + 总时长 / 分类 / 应用排行；旧四档翻页环图趋势画像都已去掉 ----------
    var time92 = Read92(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml"));
    var timeVm92 = Read92(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
    var timeHelps92 = Read92(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.Helpers.cs"));
    var usage92 = Read92(Path.Combine("DayManager.Core", "Modules", "Time", "UsageReport.cs"));

    Check("时间页：页头交给 Shell；只剩今天 / 这周两档 + 总时长 / 分类 / 应用排行；旧「按小时 / 标记 / 跟随 / 默认」、四档翻页、环图、趋势、画像都已去掉",
        !time92.Contains("Shell.NavBarIsVisible") && time92.Contains("Title=\"时间\"")
        && time92.Contains("今天") && time92.Contains("这周")
        && time92.Contains("分类") && time92.Contains("应用归类") && time92.Contains("应用排行")
        && !time92.Contains("按小时") && !time92.Contains("ChartCaption")
        && !time92.Contains("MarkAppCommand") && !time92.Contains("CanMark") && !time92.Contains("Text=\"标记\"")
        && !time92.Contains("Text=\"跟随\"") && !time92.Contains("Text=\"默认\"")
        && !time92.Contains("往前翻一段") && !time92.Contains("往后翻一段")
        && !time92.Contains("DonutChart") && !time92.Contains("TrendRows") && !time92.Contains("ProfileRows")
        && !timeVm92.Contains("PrevCommand") && !timeVm92.Contains("NextCommand") && !timeVm92.Contains("CanGoNext"));
    Check("时间页：新口径句 + tooltip 完整句；「其中任务计时」仅当任务计时 > 0 且 ≠ 总时长；非零但 <1% 写「不到 1%」",
        time92.Contains("只算屏幕前 + 按了计时的时间；连续 3 分钟没操作不算。") && time92.Contains("没开电脑")
        && time92.Contains("TaskTimeNoteText") && time92.Contains("HasTaskTimeNote")
        && usage92.Contains("其中任务计时")
        && usage92.Contains("range.WorkSeconds <= 0 || range.WorkSeconds == range.AccountedSeconds")
        && usage92.Contains("BuildTaskTimeNote") && usage92.Contains("FormatPercent") && usage92.Contains("不到 1%"));
    Check("时间页：应用排行前 5 个 + 其余一行（零头不丢）；归类浮层三选一说明一句（旧「环图、娱乐时长和 AI 都按这里算」已换）",
        usage92.Contains("BuildRanking") && usage92.Contains("TopAppCount = 5") && usage92.Contains("topCount = TopAppCount")
        && usage92.Contains("其余 {rest.Count} 个应用 · ")
        && time92.Contains("IsVisible=\"{Binding HasDuration}\"")
        && time92.Contains("「娱乐」记在娱乐里；「其他」= 不算工作也不算娱乐。")
        && time92.Contains("其他 = 没标成工作 / 娱乐的应用")
        && !time92.Contains("环图、娱乐时长和 AI 都按这里算。"));

    // ---------- 对话 + 错误文案：A6 ----------
    var chat92 = Read92(Path.Combine("DayManager.App", "Modules", "Chat", "ChatPage.xaml"));
    var chatSend92 = Read92(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.Send.cs"));
    var chatUndo92 = Read92(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.Undo.cs"));
    var chatHist92 = Read92(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.History.cs"));
    var nudge92 = Read92(Path.Combine("DayManager.App", "Modules", "Proactive", "ProactiveNudgeService.cs"));
    var guard92 = Read92(Path.Combine("DayManager.App", "Infrastructure", "BackendGuard.cs"));
    var apiInt92 = Read92(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.Internal.cs"));

    Check("对话：「小屿正在想…」只在输入区上方一处；轮次结束状态条回就绪（SetReadyStatus）",
        !chatSend92.Contains("StatusText = \"小屿正在想…\"") && Regex.Matches(chat92, "小屿正在想…").Count == 1 && chat92.Contains("IsRunning=\"{Binding IsBusy}\"")
        && chatSend92.Contains("SetReadyStatus") && chatUndo92.Contains("SetReadyStatus"));
    Check("过期指路统一成「设置 → AI 接入」（对话 / 撤回 / 主动开口）",
        chatSend92.Contains("设置 → AI 接入") && chatUndo92.Contains("设置 → AI 接入") && nudge92.Contains("设置 → AI 接入")
        && !chatSend92.Contains("时间页「AI 接入」") && !chatUndo92.Contains("时间页「AI 接入」")
        && !nudge92.Contains("时间页「AI 接入」"));
    Check("用户可见的「后端」改成「AI 服务 / 服务」（对话 / 撤回 / 主动开口 / 探活 / 客户端错误）",
        chatSend92.Contains("连不上 AI 服务") && !chatSend92.Contains("连不上后端（")
        && chatUndo92.Contains("AI 服务")
        && nudge92.Contains("AI 服务") && !nudge92.Contains("连不上后端")
        && guard92.Contains("AI 服务") && !guard92.Contains("后端没在跑")
        && apiInt92.Contains("AI 服务") && !apiInt92.Contains("连不上服务器（"));
    Check("清空确认说「从界面上清掉」；约定浮层已升级（不再出现旧「说完就结账」）",
        chatHist92.Contains("从界面上清掉") && !chatHist92.Contains("全部收起来")
        && chat92.Contains("约定") && !chat92.Contains("说完就结账"));

    // ---------- 编辑弹窗 / 日期面板：A7 ----------
    var itemEditXaml92 = Read92(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemEditPage.xaml"));
    var itemEditCs92 = Read92(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemEditPage.xaml.cs"));
    var dateSheet92 = Read92(Path.Combine("DayManager.App", "UI", "Controls", "DatePickerSheet.xaml"));

    Check("编辑弹窗：保留「重复与截止」；选项「期限」对齐清单；预计用时加「分钟」；日期统一「1月4日」",
        itemEditXaml92.Contains("Title=\"重复与截止\"")
        && itemEditCs92.Contains("\"一次\", \"期限\", \"每天\", \"工作日\", \"周末\"")
        && !itemEditCs92.Contains("截止日")
        && itemEditXaml92.Contains("Text=\"分钟\"") && itemEditXaml92.Contains("预计用时")
        && itemEditXaml92.Contains("PeriodPicker") && itemEditCs92.Contains("M月d日") && itemEditCs92.Contains("{month.integer}月{day.integer}日"));
    Check("日期面板「还没定」→「不设日期」",
        dateSheet92.Contains("不设日期") && !dateSheet92.Contains("还没定"));
    Check("日期面板的日期也统一成「12月15日」（Windows 平台模板 / Android .NET 格式串）；快速添加的「截止日」→「期限」",
        dateSheet92.Contains("Format=\"yyyy-MM-dd\"")
        && Read92(Path.Combine("DayManager.App", "UI", "Controls", "DatePickerSheet.xaml.cs")).Contains("{month.integer}月{day.integer}日")
        && Read92(Path.Combine("DayManager.App", "UI", "Controls", "DatePickerSheet.xaml.cs")).Contains("M月d日 dddd")
        && Read92(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs")).Contains("AddShape.Deadline => \"期限 v\""));

    // ---------- B3 汇总：六个主页面都用 Shell 标题栏 ----------
    Check("B3 页头统一：设置 / 我 / 大任务 / 时间 去掉 NavBarIsVisible，日程标题改「日程」",
        !settings92.Contains("Shell.NavBarIsVisible")
        && !me92.Contains("Shell.NavBarIsVisible")
        && !time92.Contains("Shell.NavBarIsVisible")
        && !projects92.Contains("Shell.NavBarIsVisible")
        && main92.Contains("Title=\"日程\"")
        && chat92.Contains("Title=\"对话\""));
}

// ===== 第 93 节：2026-12-15 手机端 M0（Android 能编、空壳上真机）=====
{
    var src93 = FindSrcRoot();
    string Read93(string rel) => src93 is null ? "" : ReadSource(src93, rel);

    // 判一个标记是不是落在 #if WINDOWS 块里（只数 #if WINDOWS / 它的 #endif；#if DEBUG 等不影响）。
    static bool InsideWindowsBlock(string text, string marker)
    {
        var idx = text.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return false;
        var depth = 0;
        using var reader = new StringReader(text[..idx]);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var t = line.Trim();
            if (t == "#if WINDOWS") depth++;
            else if (t == "#endif" && depth > 0) depth--;
        }
        return depth > 0;
    }

    var spf93 = Read93(Path.Combine("DayManager.App", "UI", "ShellPageFrame.cs"));
    Check("M0-1：ShellPageFrame 的 MauiWindow 别名提到 #if 外（Android 不再 CS0246）",
        spf93.Contains("using MauiWindow = Microsoft.Maui.Controls.Window;")
        && !InsideWindowsBlock(spf93, "using MauiWindow = Microsoft.Maui.Controls.Window;")
        && spf93.IndexOf("using MauiWindow = Microsoft.Maui.Controls.Window;", StringComparison.Ordinal)
           < spf93.IndexOf("namespace DayManager.App.UI", StringComparison.Ordinal));

    var app93 = Read93(Path.Combine("DayManager.App", "App.xaml.cs"));
    Check("M0-1：App.xaml.cs 的 UI using 提到 #if 外（ThemeService 在 CreateWindow 里 Android 也能解析）",
        app93.Contains("using DayManager.App.UI;")
        && !InsideWindowsBlock(app93, "using DayManager.App.UI;"));

    var maui93 = Read93(Path.Combine("DayManager.App", "MauiProgram.cs"));
    Check("M0-1：日结补算 / 容量校准的定义仍在 #if WINDOWS 外（Android 不再 CS0103），两处启动调用已停",
        maui93.Contains("private static void StartDailyRollup(IServiceProvider services)")
        && maui93.Contains("private static void StartCapacityCalibration(IServiceProvider services)")
        && !InsideWindowsBlock(maui93, "private static void StartDailyRollup")
        && !InsideWindowsBlock(maui93, "private static void StartCapacityCalibration")
        && !InsideWindowsBlock(maui93, "StartDailyRollup(app.Services)")
        && !InsideWindowsBlock(maui93, "StartCapacityCalibration(app.Services)")
        && !maui93.Contains("StartDailyRollup(app.Services)")
        && !maui93.Contains("StartCapacityCalibration(app.Services)"));

    var csproj93 = Read93(Path.Combine("DayManager.App", "DayManager.App.csproj"));
    Check("M0-1：托盘图标 Content 只对 Windows 目标生效（Android 不再 XA0101）",
        csproj93.Contains("<ItemGroup Condition=\"$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)')) == 'windows'\">")
        && csproj93.Contains("Resources\\Tray\\tray-running.ico"));

    var guard93 = Read93(Path.Combine("DayManager.App", "Infrastructure", "BackendGuard.cs"));
    Check("M0-1：BackendGuard 的 onStatus 注释挂回 EnsureAsync（Android 构建 0 警）",
        guard93.IndexOf("<param name=\"onStatus\">", StringComparison.Ordinal)
           > guard93.IndexOf("private readonly SemaphoreSlim _startGate", StringComparison.Ordinal)
        && guard93.IndexOf("<param name=\"onStatus\">", StringComparison.Ordinal)
           < guard93.IndexOf("public async Task<HealthResult> EnsureAsync", StringComparison.Ordinal));

    var tree93 = Read93(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Tree.cs"));
    Check("M0-1：ItemViewModel.Tree 不再留悬空 XML 注释（Android 构建 0 警）",
        !tree93.Contains("每过一小会儿叫一次"));
}

// ===== 第 94 节：12-18 计时 bug 修复（删除即停表 / 软删清理 / 读路径防御 / 启动兜底清扫）=====
// 事故：12-14 22:23:53 启动「看数据库1章/PPT」，3 秒后删除 → RunningSince 没清、开段没闭；
// 软删过滤器让退出/启动/忘停清理都看不见它；读路径把开段一路补到 now →
// 12-18 时间页 21 小时 41 分、晚间总结「任务计时 1290 分钟」、画像被带偏。
// 这节守四件事：F1 删除即停表、F2 清理查询忽略软删、F3 启动兜底清扫幂等、F4 读路径不再盲信 EndAt ?? now。
{
    var now94 = DateTimeOffset.Now;
    var day94 = DateOnly.FromDateTime(now94.LocalDateTime);
    var dayBase94 = new DateTimeOffset(
        day94.ToDateTime(TimeOnly.MinValue),
        TimeZoneInfo.Local.GetUtcOffset(day94.ToDateTime(TimeOnly.MinValue)));
    var dayEnd94 = dayBase94.AddDays(1);

    // ---------- F4 纯函数：OpenSegmentEndResolver 各分支 ----------
    var rStart94 = new DateTimeOffset(2026, 12, 14, 22, 23, 53, TimeSpan.FromHours(8));
    var rDel94 = rStart94.AddSeconds(3);
    var rNow94 = rStart94.AddDays(4);

    Check("F4 读防御：已删任务的残留开段停在 DeletedAt（不是 now）",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { Title = "看数据库1章/PPT", RunningSince = rStart94, DeletedAt = rDel94, UpdatedAt = rDel94 }, rNow94) == rDel94);
    Check("F4 读防御：已删优先于 RunningSince（旧脏数据正是「已删 + RunningSince 仍有值」）",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = rStart94, DeletedAt = rDel94, UpdatedAt = rDel94 }, rNow94) == rDel94);
    Check("F4 读防御：活着且在走 → 才补 now",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = rStart94, UpdatedAt = rStart94 }, rNow94) == rNow94);
    Check("F4 读防御：活着但已停 → 停在 CompletedAt（clamp 到 now）",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = null, CompletedAt = rStart94.AddMinutes(5), UpdatedAt = rStart94.AddMinutes(6) }, rNow94)
            == rStart94.AddMinutes(5));
    Check("F4 读防御：没 CompletedAt 时用 UpdatedAt（暂停/放弃/跳过都会刷新它）",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = null, UpdatedAt = rStart94.AddMinutes(7) }, rNow94) == rStart94.AddMinutes(7));
    Check("F4 读防御：归属缺失 → 0 长（StartAt），绝不补 now",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null, null, rNow94) == rStart94);
    Check("F4 读防御：已闭段原样返回（读路径不改写既有数据）",
        OpenSegmentEndResolver.ResolveEnd(rStart94, rStart94.AddMinutes(10),
            new Item { RunningSince = rStart94, DeletedAt = rDel94, UpdatedAt = rDel94 }, rNow94) == rStart94.AddMinutes(10));
    Check("F4 读防御：边界 clamp —— DeletedAt 早于 StartAt / now 早于 StartAt / 停表晚于 now 都不产生倒挂或膨胀",
        OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = rStart94, DeletedAt = rStart94.AddMinutes(-5), UpdatedAt = rStart94 }, rNow94) == rStart94
        && OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = rStart94, UpdatedAt = rStart94 }, rStart94.AddMinutes(-3)) == rStart94
        && OpenSegmentEndResolver.ResolveEnd(rStart94, null,
            new Item { RunningSince = null, UpdatedAt = rNow94.AddHours(1) }, rNow94) == rNow94);

    // ---------- F1 删除即停表（真实路径：启动 → 删除）----------
    var dbFile94a = Path.Combine(Path.GetTempPath(), $"dm-smoke-timer94a-{Guid.NewGuid():N}.db");
    var factory94a = new TestFactory(dbFile94a);
    await using (var dbA = factory94a.CreateDbContext())
    {
        await dbA.Database.EnsureCreatedAsync();
    }

    var items94a = new ItemRepository(factory94a);
    var work94a = new WorkSegmentRepository(factory94a);
    var usage94a = new UsageRepository(factory94a, work94a);
    var actions94a = new ActionLogRepository(factory94a);

    var delTask94 = await items94a.AddAsync("冒烟94-计时中删除");
    await items94a.ToggleStartPauseAsync(delTask94.Id);
    await Task.Delay(1100);
    await items94a.SoftDeleteAsync(delTask94.Id);

    await using (var db = factory94a.CreateDbContext())
    {
        var row = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == delTask94.Id);
        var segs = await db.WorkSegments.IgnoreQueryFilters().Where(x => x.ItemId == delTask94.Id).ToListAsync();
        Check("F1 删除计时中的任务：墓碑有值 + RunningSince 清空 + 不置 AutoStoppedAt",
            row.DeletedAt is not null && row.RunningSince is null && row.AutoStoppedAt is null);
        Check("F1 删除计时中的任务：段已闭合、没有 EndAt == null 的残留开段",
            segs.Count == 1 && segs.All(x => x.EndAt is not null));
        Check("F1 段停在删除时刻附近（不是删完后继续涨）",
            segs.Count == 1 && segs[0].EndAt is { } end94a && Math.Abs((end94a - row.DeletedAt!.Value).TotalSeconds) < 2
            && (end94a - segs[0].StartAt).TotalSeconds < 10,
            segs.Count == 1 ? $"{segs[0].StartAt:HH:mm:ss}→{segs[0].EndAt:HH:mm:ss}" : "no seg");
        Check("F1 不足一分钟的段：ActualMinutes 不硬编一个 0（沿用 Elapsed/OrNullIfZero → null）",
            row.ActualMinutes is null, row.ActualMinutes?.ToString() ?? "null");
    }

    var delRange94a = await usage94a.GetRangeAsync(day94, day94.AddDays(1));
    await Task.Delay(1200);
    var delRange94b = await usage94a.GetRangeAsync(day94, day94.AddDays(1));
    Check("F1 时间账不因已删任务膨胀：只算删除前那几秒，且不随时间增长",
        delRange94a.WorkSeconds <= 10 && delRange94b.WorkSeconds == delRange94a.WorkSeconds,
        $"{delRange94a.WorkSeconds}s → {delRange94b.WorkSeconds}s");

    // ---- F1 另一条删除路径：改成「每天」时清旧账 ----
    var left94 = await items94a.AddDeadlineAsync("冒烟94-清旧账", day94.AddDays(-2));
    await items94a.ToggleStartPauseAsync(left94.Id);
    var keep94 = await items94a.AddToDayAsync("冒烟94-清旧账", day94);
    var cleared94 = await items94a.SetDailyAsync(keep94.Id, daily: true);
    await using (var db = factory94a.CreateDbContext())
    {
        var row = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == left94.Id);
        var open = await db.WorkSegments.IgnoreQueryFilters().CountAsync(x => x.ItemId == left94.Id && x.EndAt == null);
        Check("F1 改成「每天」清旧账：被连带软删的旧任务也在删前停表（RunningSince 清空、段闭合、不置 AutoStoppedAt）",
            cleared94 == 1 && row.DeletedAt is not null && row.RunningSince is null && row.AutoStoppedAt is null && open == 0,
            $"cleared={cleared94} open={open}");
    }

    // ---- F1 另一条删除路径：撤销「新建」= 软删 ----
    var undoTask94 = await items94a.AddAsync("冒烟94-撤销新建");
    await items94a.ToggleStartPauseAsync(undoTask94.Id);
    Item undoAfter94;
    await using (var db = factory94a.CreateDbContext())
    {
        undoAfter94 = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == undoTask94.Id);
    }

    var undoBatch94 = await actions94a.LogBatchAsync(ActionActor.Ai, new[]
    {
        new ActionLogRepository.ActionEntry(
            ActionType.Create, undoTask94.Id, null, JsonSerializer.Serialize(ItemSnapshot.From(undoAfter94)))
    }, "冒烟94：AI 新建");
    var undoResult94 = await actions94a.UndoBatchAsync(undoBatch94, force: true);
    await using (var db = factory94a.CreateDbContext())
    {
        var row = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == undoTask94.Id);
        var open = await db.WorkSegments.IgnoreQueryFilters().CountAsync(x => x.ItemId == undoTask94.Id && x.EndAt == null);
        Check("F1 撤销「新建」= 软删时：也在删前停表（RunningSince 清空、段闭合、不置 AutoStoppedAt）",
            undoResult94.UndoneCount == 1 && row.DeletedAt is not null && row.RunningSince is null
            && row.AutoStoppedAt is null && open == 0,
            $"undone={undoResult94.UndoneCount} open={open}");
    }

    try { File.Delete(dbFile94a); } catch { }

    // ---------- F4 读路径防御 + F3 启动兜底清扫（造 12-14 同款脏数据）----------
    var dbFile94b = Path.Combine(Path.GetTempPath(), $"dm-smoke-timer94b-{Guid.NewGuid():N}.db");
    var factory94b = new TestFactory(dbFile94b);
    await using (var dbB = factory94b.CreateDbContext())
    {
        await dbB.Database.EnsureCreatedAsync();
    }

    var items94b = new ItemRepository(factory94b);
    var work94b = new WorkSegmentRepository(factory94b);
    var usage94b = new UsageRepository(factory94b, work94b);
    var profile94b = new ProfileRepository(factory94b);

    // 脏数据：今日 01:00:00 启动、01:00:03 删除，RunningSince 没清、开段没闭（和 12-14 那条一模一样，只是日期换今天）
    var dirtyStart94 = dayBase94.AddHours(1);
    var dirtyDeleted94 = dirtyStart94.AddSeconds(3);
    var dirtyItem94 = new Item
    {
        Id = Guid.NewGuid(),
        Title = "冒烟94-脏数据-看数据库",
        Status = ItemStatus.InProgress,
        RunningSince = dirtyStart94,
        DeletedAt = dirtyDeleted94,
        CreatedAt = dirtyStart94,
        UpdatedAt = dirtyDeleted94
    };
    var dirtySeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(),
        ItemId = dirtyItem94.Id,
        StartAt = dirtyStart94,
        EndAt = null,
        CreatedAt = dirtyStart94,
        UpdatedAt = dirtyStart94
    };
    await using (var db = factory94b.CreateDbContext())
    {
        db.Items.Add(dirtyItem94);
        db.WorkSegments.Add(dirtySeg94);
        await db.SaveChangesAsync();
    }

    // 不开清扫，直接读
    var overlap94 = await work94b.GetOverlappingAsync(dayBase94, dayEnd94);
    var overlapRow94 = overlap94.FirstOrDefault(x => x.Id == dirtySeg94.Id);
    Check("F4 GetOverlappingAsync：已删任务的残留开段停在 DeletedAt（不补 now）",
        overlapRow94?.EndAt is { } end94b && Math.Abs((end94b - dirtyDeleted94).TotalSeconds) < 2,
        overlapRow94?.EndAt is { } e94b ? $"{e94b:HH:mm:ss}" : "null");

    var started94 = await work94b.GetStartedInAsync(dayBase94, dayEnd94);
    var startedRow94 = started94.FirstOrDefault(x => x.Id == dirtySeg94.Id);
    Check("F4 GetStartedInAsync：同样停在 DeletedAt",
        startedRow94?.EndAt is { } end94c && Math.Abs((end94c - dirtyDeleted94).TotalSeconds) < 2,
        startedRow94?.EndAt is { } e94c ? $"{e94c:HH:mm:ss}" : "null");

    await using (var db = factory94b.CreateDbContext())
    {
        var raw = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == dirtySeg94.Id);
        Check("F4 读路径只改内存、不写库：库里这条段仍是开段（EndAt == null）", raw.EndAt is null);
    }

    var dirtyRange94a = await usage94b.GetRangeAsync(day94, day94.AddDays(1));
    await Task.Delay(1100);
    var dirtyRange94b = await usage94b.GetRangeAsync(day94, day94.AddDays(1));
    Check("F4 时间账不被脏段撑大：只算删除前的 3 秒、且不再随时间增长",
        dirtyRange94a.WorkSeconds <= 10 && dirtyRange94b.WorkSeconds == dirtyRange94a.WorkSeconds,
        $"{dirtyRange94a.WorkSeconds}s → {dirtyRange94b.WorkSeconds}s");
    Check("F4 只有计时段、没有设备会话的一天：GetRangeAsync 不再抛异常（首末时刻退回计时段）",
        dirtyRange94a.FirstAt is not null && dirtyRange94a.LastAt is not null,
        $"{dirtyRange94a.FirstAt:HH:mm}–{dirtyRange94a.LastAt:HH:mm}");

    var dirtyYesterday94 = await usage94b.GetRangeAsync(day94.AddDays(-1), day94);
    Check("F4 昨天不被这条「已删但仍开着」的段撑大（跨天不泄漏）",
        dirtyYesterday94.WorkSeconds == 0, $"{dirtyYesterday94.WorkSeconds}s");

    var dirtyProfile94 = await profile94b.BuildAsync(day94);
    Check("F4 画像「什么时候在状态」不被已删开段带偏（这段只算 3 秒，够不到出结论的门槛）",
        dirtyProfile94.ActiveHours.Count == 0, $"hours={dirtyProfile94.ActiveHours.Count}");

    // F3 清扫：再造一条「活着但在走」（保留开段）和一条「活着已停但残留开段」（要收）
    var aliveRun94 = new Item
    {
        Id = Guid.NewGuid(),
        Title = "冒烟94-活着在走",
        Status = ItemStatus.InProgress,
        RunningSince = now94.AddMinutes(-5),
        CreatedAt = now94.AddMinutes(-5),
        UpdatedAt = now94.AddMinutes(-5)
    };
    var aliveRunSeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(),
        ItemId = aliveRun94.Id,
        StartAt = now94.AddMinutes(-5),
        EndAt = null,
        CreatedAt = now94.AddMinutes(-5),
        UpdatedAt = now94.AddMinutes(-5)
    };
    // 【为什么用相对 now 的时间】原先固定 dayBase+2h：凌晨 0–2 点跑冒烟时它落在未来，
    // ResolveEnd 会 clamp 成 0 长段，断言随钟点红。改成 now 前 20 分钟，任何时刻都成立。
    var aliveStopStart94 = now94.AddMinutes(-20);
    var aliveStopDone94 = aliveStopStart94.AddMinutes(10);
    var aliveStop94 = new Item
    {
        Id = Guid.NewGuid(),
        Title = "冒烟94-活着已停-孤儿段",
        Status = ItemStatus.Done,
        RunningSince = null,
        CompletedAt = aliveStopDone94,
        CreatedAt = aliveStopStart94,
        UpdatedAt = aliveStopDone94
    };
    var aliveStopSeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(),
        ItemId = aliveStop94.Id,
        StartAt = aliveStopStart94,
        EndAt = null,
        CreatedAt = aliveStopStart94,
        UpdatedAt = aliveStopStart94
    };
    await using (var db = factory94b.CreateDbContext())
    {
        db.Items.AddRange(aliveRun94, aliveStop94);
        db.WorkSegments.AddRange(aliveRunSeg94, aliveStopSeg94);
        await db.SaveChangesAsync();
    }

    // 清扫前先量一次：此刻「脏的已删开段」按读防御只算 3 秒，
    // 另外两条（活着在走 ~5 分钟、活着已停 10 分钟）是正常应该计入的。
    var preSweepRange94 = await usage94b.GetRangeAsync(day94, day94.AddDays(1));

    var sweepAt94 = now94.AddMinutes(1);
    var swept94 = await items94b.SweepOrphanTimersAsync(sweepAt94);
    Check("F3 启动兜底清扫：一次收掉「已删残留 RunningSince/开段」+「活着已停的孤儿开段」，活着在走的不动（改 3 行）",
        swept94 == 3, $"swept={swept94}");

    await using (var db = factory94b.CreateDbContext())
    {
        var dirtyRow = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == dirtyItem94.Id);
        var dirtySeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == dirtySeg94.Id);
        var aliveRunRow = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == aliveRun94.Id);
        var aliveRunSeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == aliveRunSeg94.Id);
        var aliveStopSeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == aliveStopSeg94.Id);
        Check("F3 已删脏数据被收干净：RunningSince 清空、不置 AutoStoppedAt、段闭在 DeletedAt",
            dirtyRow.RunningSince is null && dirtyRow.AutoStoppedAt is null
            && dirtySeg.EndAt is { } dirtyEnd94 && Math.Abs((dirtyEnd94 - dirtyDeleted94).TotalSeconds) < 2,
            $"{dirtySeg.EndAt:HH:mm:ss}");
        Check("F3 活着且在走：开段保留（真在走的不能误伤）",
            aliveRunRow.RunningSince is not null && aliveRunSeg.EndAt is null);
        Check("F3 活着但已停的残留开段：停在 CompletedAt（不是 now）",
            aliveStopSeg.EndAt is { } aliveEnd94 && Math.Abs((aliveEnd94 - aliveStopDone94).TotalSeconds) < 2,
            $"{aliveStopSeg.EndAt:HH:mm:ss}");
    }

    var swept94b = await items94b.SweepOrphanTimersAsync(sweepAt94.AddMinutes(1));
    Check("F3 清扫幂等：再跑一次一行不改（返回 0）", swept94b == 0, $"swept={swept94b}");

    var afterSweepRange94 = await usage94b.GetRangeAsync(day94, day94.AddDays(1));
    Check("F3 清扫前后时间账口径不变：只看得到正常时长（3 秒 + 10 分钟 + 5 分钟），没有 3 小时那种膨胀",
        preSweepRange94.WorkSeconds < 1000
        && afterSweepRange94.WorkSeconds >= preSweepRange94.WorkSeconds
        && afterSweepRange94.WorkSeconds <= preSweepRange94.WorkSeconds + 10,
        $"{preSweepRange94.WorkSeconds}s → {afterSweepRange94.WorkSeconds}s");

    try { File.Delete(dbFile94b); } catch { }

    // ---------- F2 退出结算 / 启动清理 不再被软删过滤器挡住 ----------
    var dbFile94c = Path.Combine(Path.GetTempPath(), $"dm-smoke-timer94c-{Guid.NewGuid():N}.db");
    var factory94c = new TestFactory(dbFile94c);
    await using (var dbC = factory94c.CreateDbContext())
    {
        await dbC.Database.EnsureCreatedAsync();
    }

    var items94c = new ItemRepository(factory94c);

    // ① 退出结算：一条已删但 RunningSince 还在 + 一条活着在走
    var exitDelStart94 = now94.AddHours(-3);
    var exitDelAt94 = exitDelStart94.AddSeconds(5);
    var exitDelItem94 = new Item
    {
        Id = Guid.NewGuid(), Title = "冒烟94-退出结算-已删仍走", Status = ItemStatus.InProgress,
        RunningSince = exitDelStart94, DeletedAt = exitDelAt94, CreatedAt = exitDelStart94, UpdatedAt = exitDelAt94
    };
    var exitDelSeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(), ItemId = exitDelItem94.Id, StartAt = exitDelStart94, EndAt = null,
        CreatedAt = exitDelStart94, UpdatedAt = exitDelStart94
    };
    var exitLiveStart94 = now94.AddMinutes(-10);
    var exitLiveItem94 = new Item
    {
        Id = Guid.NewGuid(), Title = "冒烟94-退出结算-活着在走", Status = ItemStatus.InProgress,
        RunningSince = exitLiveStart94, CreatedAt = exitLiveStart94, UpdatedAt = exitLiveStart94
    };
    var exitLiveSeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(), ItemId = exitLiveItem94.Id, StartAt = exitLiveStart94, EndAt = null,
        CreatedAt = exitLiveStart94, UpdatedAt = exitLiveStart94
    };
    await using (var db = factory94c.CreateDbContext())
    {
        db.Items.AddRange(exitDelItem94, exitLiveItem94);
        db.WorkSegments.AddRange(exitDelSeg94, exitLiveSeg94);
        await db.SaveChangesAsync();
    }

    var exitAt94 = now94.AddMinutes(1);
    var settledExit94 = await items94c.SettleRunningAsync(exitAt94);
    Check("F2 退出结算带 IgnoreQueryFilters：已删仍走的也收（返回 2，含已删项）",
        settledExit94 == 2, $"settled={settledExit94}");

    await using (var db = factory94c.CreateDbContext())
    {
        var delRow = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == exitDelItem94.Id);
        var delSeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == exitDelSeg94.Id);
        var liveRow = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == exitLiveItem94.Id);
        var liveSeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == exitLiveSeg94.Id);
        Check("F2 退出结算：已删项停在 min(退出时刻, DeletedAt)，清 RunningSince、不置 AutoStoppedAt",
            delRow.RunningSince is null && delRow.AutoStoppedAt is null
            && delSeg.EndAt is { } delEnd94 && Math.Abs((delEnd94 - exitDelAt94).TotalSeconds) < 2,
            $"{delSeg.EndAt:HH:mm:ss}");
        Check("F2 退出结算：活项照旧停在退出时刻、不置 AutoStoppedAt",
            liveRow.RunningSince is null && liveRow.AutoStoppedAt is null
            && liveSeg.EndAt is { } liveEnd94 && Math.Abs((liveEnd94 - exitAt94).TotalSeconds) < 2,
            $"{liveSeg.EndAt:HH:mm:ss}");
    }

    // ② 启动清理：一条已删且起点早于本次启动 + 一条活着且起点早于本次启动
    var processStart94 = now94.AddMinutes(2);
    var staleDelStart94 = processStart94.AddHours(-3);
    var staleDelAt94 = staleDelStart94.AddSeconds(5);
    var staleDelItem94 = new Item
    {
        Id = Guid.NewGuid(), Title = "冒烟94-启动清理-已删", Status = ItemStatus.InProgress,
        RunningSince = staleDelStart94, DeletedAt = staleDelAt94, CreatedAt = staleDelStart94, UpdatedAt = staleDelAt94
    };
    var staleDelSeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(), ItemId = staleDelItem94.Id, StartAt = staleDelStart94, EndAt = null,
        CreatedAt = staleDelStart94, UpdatedAt = staleDelStart94
    };
    var staleLiveStart94 = processStart94.AddHours(-10);
    var staleLiveItem94 = new Item
    {
        Id = Guid.NewGuid(), Title = "冒烟94-启动清理-活着", Status = ItemStatus.InProgress,
        RunningSince = staleLiveStart94, ActualMinutes = 20, CreatedAt = staleLiveStart94, UpdatedAt = staleLiveStart94
    };
    var staleLiveSeg94 = new WorkSegment
    {
        Id = Guid.NewGuid(), ItemId = staleLiveItem94.Id, StartAt = staleLiveStart94, EndAt = null,
        CreatedAt = staleLiveStart94, UpdatedAt = staleLiveStart94
    };
    await using (var db = factory94c.CreateDbContext())
    {
        db.Items.AddRange(staleDelItem94, staleLiveItem94);
        db.WorkSegments.AddRange(staleDelSeg94, staleLiveSeg94);
        await db.SaveChangesAsync();
    }

    var lastActivity94 = processStart94.AddHours(-2);
    var settledStale94 = await items94c.SettleStaleRunningAsync(processStart94, lastActivity94);
    Check("F2 启动清理带 IgnoreQueryFilters：已删遗留也收（返回 2，含已删项）",
        settledStale94 == 2, $"settled={settledStale94}");

    await using (var db = factory94c.CreateDbContext())
    {
        var delRow = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == staleDelItem94.Id);
        var delSeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == staleDelSeg94.Id);
        var liveRow = await db.Items.IgnoreQueryFilters().FirstAsync(x => x.Id == staleLiveItem94.Id);
        var liveSeg = await db.WorkSegments.IgnoreQueryFilters().FirstAsync(x => x.Id == staleLiveSeg94.Id);
        Check("F2 启动清理：已删项停在 min(最后活动, DeletedAt)、不置 AutoStoppedAt",
            delRow.RunningSince is null && delRow.AutoStoppedAt is null
            && delSeg.EndAt is { } delStaleEnd94 && Math.Abs((delStaleEnd94 - staleDelAt94).TotalSeconds) < 2,
            $"{delSeg.EndAt:HH:mm:ss}");
        Check("F2 启动清理：活项照旧结到「最后一次在电脑前」并留 AutoStoppedAt 痕迹（20 + 8h = 500 分钟）",
            liveRow.RunningSince is null
            && liveRow.AutoStoppedAt is { } autoStopped94 && Math.Abs((autoStopped94 - lastActivity94).TotalSeconds) < 2
            && liveRow.ActualMinutes == 500
            && liveSeg.EndAt is { } liveStaleEnd94 && Math.Abs((liveStaleEnd94 - lastActivity94).TotalSeconds) < 2,
            $"Actual={liveRow.ActualMinutes} AutoStopped={liveRow.AutoStoppedAt:HH:mm}");
    }

    try { File.Delete(dbFile94c); } catch { }

    // ---------- 接线守卫 ----------
    var src94 = FindSrcRoot();
    string Read94(string rel) => src94 is null ? "" : ReadSource(src94, rel);

    var misc94 = Read94(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Misc.cs"));
    var daily94 = Read94(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Daily.cs"));
    var timer94 = Read94(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Timer.cs"));
    var status94 = Read94(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Status.cs"));
    var undo94 = Read94(Path.Combine("DayManager.Data", "Common", "ActionLogRepository.cs"));
    var maui94 = Read94(Path.Combine("DayManager.App", "MauiProgram.cs"));
    var workRepo94 = Read94(Path.Combine("DayManager.Data", "Modules", "Timer", "WorkSegmentRepository.cs"));
    var profileRepo94 = Read94(Path.Combine("DayManager.Data", "Modules", "Profile", "ProfileRepository.cs"));
    var usageRepo94 = Read94(Path.Combine("DayManager.Data", "Modules", "Time", "UsageRepository.cs"));

    Check("F1 接线：SoftDeleteAsync 两处（链上 + 当前）/ SetDailyAsync leftovers / ActionLog 撤销 都走停表 helper",
        misc94.Contains("StopTimerIfRunningAsync") && misc94.Split("StopTimerIfRunningAsync").Length == 3
        && daily94.Contains("StopTimerIfRunningAsync")
        && undo94.Contains("StopTimerIfRunningAsync"));
    Check("F1 接线：StopTimerIfRunningAsync 存在；CloseSegmentsAsync 忽略软删过滤器（被软删的开段也一起收）",
        timer94.Contains("StopTimerIfRunningAsync(")
        && status94.Contains("CloseSegmentsAsync")
        && status94.Contains("IgnoreQueryFilters"));
    Check("F2 接线：SettleRunningAsync / SettleStaleRunningAsync 都带 IgnoreQueryFilters",
        timer94.Contains("SettleRunningAsync") && timer94.Contains("SettleStaleRunningAsync")
        && Regex.Matches(timer94, @"IgnoreQueryFilters").Count >= 2);
    Check("F3 接线：MauiProgram.SettleStaleTimers 在启动结算之后调 SweepOrphanTimersAsync（独立 catch、有日志）",
        maui94.Contains("SweepOrphanTimersAsync")
        && maui94.IndexOf("SettleStaleRunningAsync", StringComparison.Ordinal) >= 0
        && maui94.IndexOf("SweepOrphanTimersAsync", StringComparison.Ordinal)
           > maui94.IndexOf("SettleStaleRunningAsync", StringComparison.Ordinal)
        && maui94.Contains("启动清扫孤儿计时"));
    Check("F4 接线：WorkSegmentRepository / ProfileRepository 都走 OpenSegmentEndResolver，UsageRepository 不再回退 now",
        workRepo94.Contains("OpenSegmentEndResolver")
        && profileRepo94.Contains("OpenSegmentEndResolver")
        && !usageRepo94.Contains("EndAt ?? DateTimeOffset.Now")
        && usageRepo94.Contains("s.EndAt ?? s.StartAt"));
}

// ===== 第 95 节：2026-12-19「朋友核心第一刀」验收 =====
// 薄提示词 / 九工具 / 高影响权限门 / undo_last / 记忆读写 / UI 与服务收起 / 旧数据还在。
// 旧断言里被换掉的「550 行提示词 / 十种旧操作 / 项目视野 / 委托 / 规则 / 成就」已在上面对应节
// 改成「不再注入 / 不再有该工具 / 已停已隐藏」；这里做第一刀本身的正面验收。
{
    Console.WriteLine();
    Console.WriteLine("=== 95. 朋友核心第一刀：薄提示词 / 九工具 / 权限门 / 收起 / 旧数据还在 ===");

    var day95 = new DateOnly(2026, 12, 19);
    var now95 = new DateTimeOffset(2026, 12, 19, 21, 30, 0, TimeSpan.FromHours(8));
    var persona95 = new string('暖', 500);
    // 2026-12-22 修稳单 §2 / §4：FriendPrompt.Build 少了 tone / understanding 两个参数（语气三档、手写理解都删了）。
    var plain95 = FriendPrompt.Build(null, day95, now95, 4);
    var full95 = FriendPrompt.Build(persona95, day95, now95, 4);
    var otherDay95 = FriendPrompt.Build(null, new DateOnly(2026, 12, 18), now95, 4);
    var schema95 = FriendPrompt.BuildToolSchema();

    var plainLines95 = plain95.Split('\n').Length;
    var fullLines95 = full95.Split('\n').Length;
    var schemaLines95 = schema95.Split('\n').Length;
    Console.WriteLine($"  （信息）FriendPrompt 行数：无人设 {plainLines95} 行；500 字单行人设 {fullLines95} 行；工具 schema {schemaLines95} 行");
    Check("FriendPrompt 默认（无人设）≤ 100 行", plainLines95 <= 100, $"{plainLines95} 行");
    Check("FriendPrompt 带 500 字单行人设 ≤ 100 行", fullLines95 <= 100, $"{fullLines95} 行");
    Check("人设 500 字真的进了提示词（单行不额外涨行数）",
        full95.Contains(persona95) && full95.Contains("用户写的人设开始"));
    Check("空人设时落到默认风格，不空着", plain95.Contains("他没写人设：按默认风格来"));
    Check("语气三档已删：提示词里没有【语气】；没人设仍落到默认风格（删语气 ≠ 删默认风格）",
        !plain95.Contains("【语气】") && !full95.Contains("【语气】")
        && plain95.Contains("他没写人设：按默认风格来"));
    Check("「AI 对你的理解」已删：提示词里没有【他对你的理解】（有人设也不注入）",
        !full95.Contains("【他对你的理解") && !plain95.Contains("【他对你的理解"));
    Check("薄提示词含 人设 / 底线 / 现在 / 尊重停止 / 聊天是聊天 / 输出格式 / think / reply / actions",
        plain95.Contains("【人设】") && plain95.Contains("【底线") && plain95.Contains("【现在】")
        && plain95.Contains("尊重停止") && plain95.Contains("聊天是聊天")
        && plain95.Contains("【输出格式】") && plain95.Contains("think") && plain95.Contains("reply")
        && plain95.Contains("actions"));
    Check("【现在】含日期 / 时刻 / 星期 / 日界（按传入值算，不读系统钟）",
        plain95.Contains("【现在】2026-12-19") && plain95.Contains("现在 21:30")
        && plain95.Contains("日界 4 点") && plain95.Contains("凌晨 4 点前仍算前一天"));
    Check("【现在】不是今天时不硬写「现在 HH:mm」", otherDay95.Contains("【现在】2026-12-18")
        && !otherDay95.Contains("现在 21:30"));
    Check("日界设置跟着传（dayStartHour=5 → 日界 5 点）",
        FriendPrompt.Build(null, day95, now95, 5).Contains("日界 5 点"));

    var oldMarkers95 = new[] { "【今天的清单】", "【过去", "【接下来", "【一直悬着", "【阶段性目标", "【大任务（项目）】",
        "【关于他的记忆】", "【他做成的", "【他委托你的事", "【他此刻在干什么】", "【生效的规矩】",
        "suggestions", "add_rule", "record_growth", "promise", "search", "weather", "usage", "拆成 3~8", "25~90", "project" };
    var promptBoth95 = plain95 + "\n" + full95;
    var leakedMarkers95 = oldMarkers95.Where(m => promptBoth95.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
    Check("薄提示词不含旧注入标记 / 旧工具 / 旧规则 / 旧数值（21 个标记全无）",
        leakedMarkers95.Count == 0, string.Join(",", leakedMarkers95));

    Check("工具 schema 列 ≥18 个工具（第一刀 9 个 + query_goals + 7 个目标写工具 + update_memory + Phase 1 新增工具）",
        Regex.Matches(schema95, @"(?m)^- ").Count >= 18
        && schema95.Contains("- query_items：") && schema95.Contains("- recall_memory：")
        && schema95.Contains("- query_goals：")
        && schema95.Contains("- create_item：") && schema95.Contains("- update_item：")
        && schema95.Contains("- set_status：") && schema95.Contains("- undo_last：")
        && schema95.Contains("- save_memory：") && schema95.Contains("- update_memory：") && schema95.Contains("- delete_item：")
        && schema95.Contains("- delete_memory：")
        && schema95.Contains("- create_goal：") && schema95.Contains("- update_goal：")
        && schema95.Contains("- set_goal_milestones：") && schema95.Contains("- set_goal_next_step：")
        && schema95.Contains("- schedule_next_step：") && schema95.Contains("- complete_next_step：")
        && schema95.Contains("- delete_goal："));
    var oldOps95 = new[] { "search", "weather", "usage", "promise", "cancel_promise", "add_rule", "record_growth",
        "reschedule", "rename", "create", "delete", "query", "project", "isStage", "parentTitle", "projectTarget" };
    var leakedOps95 = oldOps95.Where(n => Regex.IsMatch(schema95, @"(?m)^- " + Regex.Escape(n) + @"(\s|：|$)")).ToList();
    Check("工具 schema 不再列旧工具 / 旧 project 参数", leakedOps95.Count == 0, string.Join(",", leakedOps95));
    Check("工具 schema 不含旧参数名 project / isStage / parentTitle / projectTarget",
        !schema95.Contains("project") && !schema95.Contains("isStage")
        && !schema95.Contains("parentTitle") && !schema95.Contains("projectTarget"));
    Check("工具 schema 含高影响说明与 confirmed=true（默认关 + 两轮确认）",
        schema95.Contains("高影响（默认关闭") && schema95.Contains("设置 → AI → AI 权限")
        && schema95.Contains("confirmed=true") && schema95.Contains("**必须两轮**")
        && schema95.Contains("这一轮不要发 delete 工具") && schema95.Contains("不能自己开权限")
        && schema95.Contains("ok=false 就是没删成")
        && schema95.Contains("绝不能说他同意了或已经删了"));
    Check("工具 schema 写明 id 规矩：跨轮不记得 id，改/勾/删前先 query_items 查真实 id（不编、不用旧 id）",
        schema95.Contains("**id 的规矩**") && schema95.Contains("跨轮的工具结果不会留在你的对话里")
        && schema95.Contains("必须在本轮先发 query_items 查真实 id")
        && schema95.Contains("id 绝不能编，也不要用历史里的旧 id"));
    Check("底线写清删除默认关 + 第一轮只问不发工具 + 不能改权限/确认/底线",
        plain95.Contains("删除类默认没开；开了也要先问一轮（第一轮只问、不发工具），他明确同意才能删")
        && plain95.Contains("你不能改自己的权限、不能关闭确认、不能改底线"));
    Check("工具 schema 没有任何改权限 / 设置的工具",
        !schema95.Contains("permission") && !schema95.Contains("set_permission")
        && !schema95.Contains("settings") && !schema95.Contains("toggle_")
        && !schema95.Contains("set_high_impact"));

    // ---------- 权限门：HighImpactConfirmGate ----------
    var yesCases95 = new[] { "确认", "确定", "删吧", "好", "好的", "可以", "嗯嗯", "删了吧", "确认删除", "同意删除", "那就删吧", "OK" };
    var noCases95 = new[] { "不要删", "别删了", "算了", "先不删", "取消", "不同意", "不用了", "留着吧",
        "帮我删掉这条", "确认一下是哪一条", "确认一下", "再想想", "", "   " };
    var yesBad95 = yesCases95.Where(t => !HighImpactConfirmGate.UserConfirmed(t)).ToList();
    var noBad95 = noCases95.Where(t => HighImpactConfirmGate.UserConfirmed(t)).ToList();
    Check("确认门：常见同意（确认 / 确定 / 删吧 / 好 / 删了吧 / 同意删除 / OK…）都判 true",
        yesBad95.Count == 0, string.Join(",", yesBad95));
    Check("确认门：否定 / 只是提要求 / 问澄清 / 空都判 false（不吃「帮我删掉这条」「确认一下是哪一条」）",
        noBad95.Count == 0, string.Join(",", noBad95));
    Check("确认门：null 也判 false", !HighImpactConfirmGate.UserConfirmed(null));

    var details95 = new[] { HighImpactConfirmGate.PermissionOffDetail, HighImpactConfirmGate.AskFirstDetail, HighImpactConfirmGate.NotAgreedDetail };
    Check("高影响三个 Detail 都非空、互不相同，并说清「没有删」",
        details95.All(d => !string.IsNullOrWhiteSpace(d)) && details95.Distinct().Count() == 3
        && details95.All(d => d.Contains("没有删")));
    Check("三个 Detail 分别对应：没开权限 / 没带 confirmed / 用户没同意",
        HighImpactConfirmGate.PermissionOffDetail.Contains("默认关")
        && HighImpactConfirmGate.PermissionOffDetail.Contains("设置 → AI → AI 权限")
        && HighImpactConfirmGate.AskFirstDetail.Contains("confirmed=true")
        && HighImpactConfirmGate.NotAgreedDetail.Contains("没有明确同意"));
    Check("PolicyKeys.AiHighImpactAllowed == \"ai.permission.high_impact\"",
        PolicyKeys.AiHighImpactAllowed == "ai.permission.high_impact");

    var src95 = FindSrcRoot();
    string Read95(string rel) => src95 is null ? "" : ReadSource(src95, rel);
    string Text95(string rel) => src95 is null ? "" : File.ReadAllText(Path.Combine(src95, rel));
    string CodeOnly95(string s) => Regex.Replace(s, @"(?m)^\s*//.*\r?$", string.Empty);
    bool HiddenWithin95(string xaml, string marker, int lookBack = 25)
    {
        var lines = xaml.Replace("\r\n", "\n").Split('\n');
        var at = Array.FindIndex(lines, l => l.Contains(marker, StringComparison.Ordinal));
        if (at < 0) return false;
        for (var i = at - 1; i >= Math.Max(0, at - lookBack); i--)
        {
            if (lines[i].Contains("IsVisible=\"False\"", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    var agent95 = Read95(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    var agentCode95 = CodeOnly95(agent95);
    var models95 = Read95(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var tools95 = Read95(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
    var toolsCode95 = CodeOnly95(tools95);
    var pb95 = Read95(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));

    Check("AgentService 先读 AiHighImpactAllowed（默认 false）",
        agent95.Contains("_policy.GetBoolAsync(PolicyKeys.AiHighImpactAllowed, false, ct)"));
    Check("AgentService 高影响门（GateHighImpactAsync）：没开权限 / 没带 confirmed / 用户这轮不算同意 / 这一轮还没问过",
        agent95.Contains("if (!highAllowed)") && agent95.Contains("PermissionOffUserText, HighImpactConfirmGate.PermissionOffDetail")
        && agent95.Contains("if (a.Confirmed != true)") && agent95.Contains("AskFirstUserText, HighImpactConfirmGate.AskFirstDetail")
        && agent95.Contains("HighImpactConfirmGate.UserConfirmed(currentUserText)")
        && agent95.Contains("NotAgreedUserText, HighImpactConfirmGate.NotAgreedDetail")
        && agent95.Contains("HighImpactConfirmGate.NotAskedDetail")
        && agent95.Contains("WasAskedInPreviousTurn"));
    var gatePos95 = agent95.IndexOf("await GateHighImpactAsync(actions", StringComparison.Ordinal);
    var execPos95 = agent95.IndexOf("await _tools.ExecuteAsync(", StringComparison.Ordinal);
    Check("高影响门在写操作执行之前（先 GateHighImpactAsync 过滤 allowed，再交给 _tools.ExecuteAsync）",
        gatePos95 > 0 && execPos95 > gatePos95);
    Check("AI 不能自己改权限：AgentService 只读 AiHighImpactAllowed、不写它；Api 里只有这一处引用",
        !agent95.Contains("SetAsync(PolicyKeys.AiHighImpactAllowed")
        && !agent95.Contains("SetBoolAsync(PolicyKeys.AiHighImpactAllowed")
        && Regex.Matches(agent95, "AiHighImpactAllowed").Count == 1
        && src95 is not null && Directory.GetFiles(Path.Combine(src95, "DayManager.Api"), "*.cs", SearchOption.AllDirectories)
            .Count(f => File.ReadAllText(f).Contains("AiHighImpactAllowed", StringComparison.Ordinal)) == 1);
    Check("不认识的 op 明确报错并列出全部可用工具（清单来自注册表 KnownOpsForError；含 query_goals / 目标写工具 / update_memory）",
        agent95.Contains("不认识这个操作「") && agent95.Contains("_registry.KnownOpsForError()")
        && ToolRegistry.CreateCore().KnownOpsForError().Contains("query_items / recall_memory / query_goals")
        && ToolRegistry.CreateCore().KnownOpsForError().Contains("create_item / update_item")
        && ToolRegistry.CreateCore().KnownOpsForError().Contains("create_goal / update_goal / set_goal_milestones / set_goal_next_step / schedule_next_step / ")
        && ToolRegistry.CreateCore().KnownOpsForError().Contains("complete_next_step / delete_item / delete_memory / delete_goal"));
    Check("高影响只圈定 delete_item / delete_memory / delete_goal（读 + 日常写不受影响）",
        agentCode95.Contains("IsHighImpactDelete(a)") && agentCode95.Contains("IsDeleteItem(a) || IsDeleteMemory(a) || IsDeleteGoal(a)")
        && agentCode95.Contains("if (!IsHighImpactDelete(a))"));

    // ---------- 工具 / 撤销 / 记忆接线 ----------
    var oldDeps95 = new[] { "_projects", "_profile", "_achievements", "_rules", "_usage", "_weather", "_search",
        "RunSearchesAsync", "RunWeathersAsync", "RunUsagesAsync", "RuleConfirmGate",
        "IsAddRule", "IsRecordGrowth", "IsFulfillPromise" };
    var leakedDeps95 = oldDeps95.Where(n => agentCode95.Contains(n, StringComparison.Ordinal)).ToList();
    Check("AgentService 无旧服务依赖 / 旧只读分支 / 旧确认门（旧符号全无）",
        leakedDeps95.Count == 0, string.Join(",", leakedDeps95));
    Check("AgentService 只读回喂循环：MaxToolRounds=3 / IsReadTool / RunQueryItems / RunRecallMemories",
        agent95.Contains("MaxToolRounds = 3") && agent95.Contains("IsReadTool")
        && agent95.Contains("RunQueryItemsAsync") && agent95.Contains("RunRecallMemoriesAsync")
        && agent95.Contains("IsQueryItems") && agent95.Contains("IsRecallMemory"));
    Check("同轮写动作不执行：只跑 reads，最终才过滤 !IsReadTool 再执行",
        agent95.Contains("var reads = parsed.Actions.Where(IsReadTool).ToList();")
        && agent95.Contains("if (reads.Count == 0 || round == MaxToolRounds)")
        && agent95.Contains("var actions = reply!.Actions.Where(a => !IsReadTool(a)).ToList();"));
    Check("Suggestions 不再生成（AgentResult.Suggestions = null；没有 Suggestions.Add/new）",
        agent95.Contains("Suggestions = null") && !agent95.Contains("Suggestions = new")
        && !agent95.Contains("Suggestions.Add") && !schema95.Contains("suggestions"));
    Check("ReplyGuard.Apply 仍接在执行之后；hasTimedReminder 只认真排/改了带钟点任务（dueDate+time 不算提醒；schedule_next_step 带 time 算）",
        agent95.Contains("var hasTimedReminder = hasSuccess")
        && agent95.Contains("(OpOf(a) is \"create_item\" or \"update_item\")")
        && agent95.Contains("!string.IsNullOrWhiteSpace(a.Time)")
        && agent95.Contains("string.IsNullOrWhiteSpace(a.DueDate)")
        && agent95.Contains("(OpOf(a) == \"schedule_next_step\" && !string.IsNullOrWhiteSpace(a.Time))")
        && agent95.Contains("ReplyGuard.Apply(said, hasSuccess, hasPromise: hasTimedReminder, hasSuccessfulRead: hasReadSuccess)")
        && !agent95.Contains("ReplyGuard.Apply(said, hasSuccess, hasPromise: false)"));
    var rgRemoved95 = ReplyGuard.Apply("删了，那条记忆没了。", false, false);
    var rgQuestion95 = ReplyGuard.Apply("确定删掉吗？", false, false);
    var rgNegated95 = ReplyGuard.Apply("不要删", false, false);
    var rgDont95 = ReplyGuard.Apply("别删了", false, false);
    var rgRemoved2_95 = ReplyGuard.Apply("已删掉了。", false, false);
    var rgQuestion2_95 = ReplyGuard.Apply("已删了吗？", false, false);
    Check("ReplyGuard 补闸：没做成却说「删了」→ 删句；问句「确定删掉吗？」不误删；否定「不要删」保留",
        rgRemoved95.RemovedCount == 1 && rgRemoved95.RemovedActionClaim && rgRemoved95.Reply.Length == 0
        && rgQuestion95.RemovedCount == 0 && rgQuestion95.Reply == "确定删掉吗？"
        && rgNegated95.RemovedCount == 0 && rgNegated95.Reply == "不要删");
    Check("ReplyGuard 新词表：「别删了」是明确否定，保留；「已删掉了」算空话被删；问句「已删了吗？」保留",
        rgDont95.RemovedCount == 0 && rgDont95.Reply == "别删了"
        && rgRemoved2_95.RemovedCount == 1 && rgRemoved2_95.RemovedActionClaim
        && rgQuestion2_95.RemovedCount == 0 && rgQuestion2_95.Reply == "已删了吗？");
    Check("ReplyGuard 旧行为仍在：成功写后说「已经帮你勾好了」保留；没做成说同一句被删",
        ReplyGuard.Apply("已经帮你勾好了。", true, false).RemovedCount == 0
        && ReplyGuard.Apply("已经帮你勾好了。", false, false).RemovedCount == 1);
    Check("高影响被拒的兜底回复按原因分开：没开权限说去设置；没确认问「还没删——先确认一下」",
        agent95.Contains("这次没删。删除类操作默认没开——要删的话，得你自己去「设置 → AI → AI 权限」里打开「高影响操作」。")
        && agent95.Contains("还没删——先确认一下：真的要删掉吗？")
        && agent95.Contains("detail == HighImpactConfirmGate.PermissionOffDetail")
        && agent95.Contains("detail == HighImpactConfirmGate.AskFirstDetail")
        && agent95.Contains("|| detail == HighImpactConfirmGate.NotAgreedDetail"));
    Check("旧兜底仍在：「没找到这条，是哪一件？」且普通失败走「没办成：」",
        agent95.Contains("没找到这条，是哪一件？") && agent95.Contains("\"没办成：\" + failure.Detail"));
    Check("空 reply 先重说一次（round==0 且空 reply → retryMessages / retryEmpty；不改主 messages，仍空才兜底）",
        agent95.Contains("你刚才的 reply 是空的")
        && agent95.Contains("round == 0 && string.IsNullOrWhiteSpace(parsed.Reply)")
        && agent95.Contains("var retryMessages = new List<ChatMessage>(messages)")
        && agent95.Contains("var retryEmpty = await CallOnceAsync(request, ct)")
        && agent95.Contains("request.Messages = messages;"));
    Check("声称做了但 actions 为空 → 执行前重说一次（retriedClaim；预检 hasSuccessfulAction:false / hasPromise:false / hasSuccessfulRead 传本轮已成立的 hasReadSuccess）",
        agent95.Contains("var retriedClaim = false;")
        && agent95.Contains("回复声称做了但 actions 为空，重说一次")
        && agent95.Contains("ReplyGuard.Apply(CleanReply(parsed.Reply!")
        && agent95.Contains("hasSuccessfulAction: false, hasPromise: false, hasSuccessfulRead: hasReadSuccess)"));
    Check("写动作执行前核对 id：缺失/查不到 → 先让它 query_items 查真实 id（不执行；retriedBadId 只一次）",
        agent95.Contains("var retriedBadId = false;")
        && agent95.Contains("【系统先核对了一下 id】")
        && agent95.Contains("await _items.GetByIdAsync(a.Id.Value, ct) is null")
        && agent95.Contains("retriedBadId = true;"));
    Check("ReplyGuard 新词表（E2E 第二轮）：这就删 / 正在删 / 删好了 被删；否定「别删了」保留",
        ReplyGuard.Apply("好，这就删。", false, false).RemovedCount == 1
        && ReplyGuard.Apply("好的，正在删除「写周报」。", false, false).RemovedCount == 1
        && ReplyGuard.Apply("删好了，「不吃香菜」这条记忆没了。", false, false).RemovedCount == 1
        && ReplyGuard.Apply("别删了", false, false).RemovedCount == 0);
    Check("Core 的 SuggestionCleaner / ReplyGuard 仍在（旧清洗测试保留）",
        File.Exists(Path.Combine(src95!, "DayManager.Core", "Modules", "Chat", "SuggestionCleaner.cs"))
        && File.Exists(Path.Combine(src95!, "DayManager.Core", "Modules", "Chat", "ReplyGuard.cs")));
    Check("AgentPromptBuilder 读设置（人设 / 日界 / 记忆摘要）→ FriendPrompt.Build(..., summary)；不再读语气/理解；工具 schema 走注入的注册表",
        pb95.Contains("FriendPrompt.Build(persona, day, now, dayStartHour, summary)")
        && pb95.Contains("PolicyKeys.AiMemorySummary")
        && pb95.Contains("_tools.BuildSchema()")
        && !pb95.Contains("FriendPrompt.BuildToolSchema()")
        && !pb95.Contains("AiTone") && !pb95.Contains("AiUnderstanding")
        && !pb95.Contains("GetDayReviewAsync") && !pb95.Contains("GetFloatingDeadlinesAsync"));

    Check("undo_last 接线：IsUndoLast / GetUndoableBatchesAsync(1) / UndoBatchAsync(force:false)",
        agent95.Contains("IsUndoLast") && agent95.Contains("GetUndoableBatchesAsync(1, ct)")
        && agent95.Contains("UndoBatchAsync(batch.BatchId, force: false, ct)"));
    var undoStart95 = agent95.IndexOf("private async Task<List<ActionOutcome>> RunUndoLastAsync", StringComparison.Ordinal);
    var undoBody95 = undoStart95 < 0 ? "" : agent95.Substring(undoStart95, Math.Min(1600, agent95.Length - undoStart95));
    Check("undo_last 不另建批次（不走 _tools / 不 LogBatch），只撤已有批次",
        undoStart95 >= 0 && !undoBody95.Contains("_tools") && !undoBody95.Contains("LogBatch"));

    Check("save_memory：排除表 + 重复不重复记 + 主体解析 + 出处写「用户原话：」+ 新建写 memories 日志（可撤）",
        agent95.Contains("GetMemoryExclusionsAsync")
        && agent95.Contains("这条之前已经记过，没有重复记。")
        && agent95.Contains("用户说过这类事别记，这条没有记。")
        && agent95.Contains("\"用户原话：\" + source")
        && agent95.Contains("MemorySubjectText.Parse(a.Subject)")
        && agent95.Contains("_memories.AddAsync(") && agent95.Contains("subject: subject, ct: ct")
        && agent95.Contains("ActionType.Create") && agent95.Contains("\"memories\""));
    Check("save_memory 剥掉 source 开头的「用户原话」（带/不带冒号/只有四字都剥；剥空用用户这轮原话兜底）；墓碑要用户明确说「记住…」才重记",
        agent95.Contains("StripSourcePrefix")
        && agent95.Contains("foreach (var prefix in new[] { \"用户原话：\", \"用户原话:\", \"用户原话\", \"他的原话：\", \"他的原话:\", \"他的原话\" })")
        && agent95.Contains("source = source[prefix.Length..].TrimStart('：', ':', ' ', '\\t');")
        && agent95.Contains("GenericSourceWords.Contains(source.Trim())")
        && agent95.Contains("source = currentUserText.Trim();")
        && agent95.Contains("SaveMemoryAsync(a, currentUserText, batchId, ct)")
        && agent95.Contains("GetAllIncludingDeletedAsync")
        && agent95.Contains("ExplicitlyAskedToRemember"));
    Check("delete_memory 走 MemoryRepository.DeleteAsync（高影响门之后）",
        agent95.Contains("await _memories.DeleteAsync(a.Id.Value, ct)"));

    Check("ItemTools 只认 4 个写工具：create_item / update_item / set_status / delete_item",
        tools95.Contains("case \"create_item\":") && tools95.Contains("case \"update_item\":")
        && tools95.Contains("case \"set_status\":") && tools95.Contains("case \"delete_item\":")
        && !toolsCode95.Contains("case \"query\"") && !toolsCode95.Contains("case \"search\"")
        && !toolsCode95.Contains("case \"promise\"") && !toolsCode95.Contains("case \"add_rule\"")
        && !toolsCode95.Contains("case \"record_growth\""));
    Check("ItemTools 未知 op 拒绝文案列出新四工具、不猜",
        tools95.Contains("不认识这个操作。可用的只有：create_item / update_item / set_status / delete_item。"));
    var oldToolWords95 = new[] { "AddContainerAsync", "ResolveProjectAsync", "ResolveParentTaskAsync", "ParentTitle",
        "IsStage", "ProjectTarget", "Project", "RepeatsDaily" };
    var leakedToolWords95 = oldToolWords95.Where(n => toolsCode95.Contains(n, StringComparison.Ordinal)).ToList();
    Check("ItemTools 代码里不含旧 project / 容器 / 阶段 / repeatsDaily（注释除外）",
        leakedToolWords95.Count == 0, string.Join(",", leakedToolWords95));
    Check("create_item 写 MinimalStep / Priority / VerdictMode / Notes / EstimateMinutes（与编辑弹窗等价）",
        toolsCode95.Contains("entity.MinimalStep") && toolsCode95.Contains("entity.Priority")
        && toolsCode95.Contains("VerdictMode.Never") && toolsCode95.Contains("entity.Notes")
        && toolsCode95.Contains("entity.EstimateMinutes")
        && toolsCode95.Contains("AddDeadlineAsync") && toolsCode95.Contains("AddToDayAsync"));
    Check("update_item 存在（ItemTools.Update.cs）：部分字段更新 + 走 SaveScheduleAsync",
        Read95(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Update.cs")).Contains("UpdateAsync")
        && Read95(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Update.cs")).Contains("SaveScheduleAsync"));
    var update95 = Read95(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Update.cs"));
    Check("update_item 形态约束与 create 一致：改完仍是截止日时 repeat(non-none) / noVerdict=true 都 Fail（含当前 DeadlineOnly 单独传 noVerdict，P2-6）",
        update95.Contains("endsAsDeadline && hasRepeat && parsedRRule is not null")
        && update95.Contains("只有截止日的事不能同时设重复。")
        && update95.Contains("endsAsDeadline && action.NoVerdict == true")
        && update95.Contains("只有截止日的事不能设不判成败。")
        && update95.Contains("var staysDeadline = current.Shape == ItemShape.DeadlineOnly;"));
    Check("update_item 改成 dueDate 时清掉重复（daily=false、rrule=null，不留脏组合）",
        Regex.IsMatch(update95, @"shape = ItemShape\.DeadlineOnly;\s*daily = false;\s*rrule = null;"));

    // ---------- 真库：undo_last 语义（只撤最近一批 AI 改动）+ 记忆出处 / 软删 ----------
    var dbFile95 = Path.Combine(Path.GetTempPath(), $"dm-smoke-firstcut-{Guid.NewGuid():N}.db");
    var factory95 = new TestFactory(dbFile95);
    await using (var db95 = factory95.CreateDbContext())
    {
        await db95.Database.EnsureCreatedAsync();
    }
    var repo95 = new ItemRepository(factory95);
    var undoRepo95 = new ActionLogRepository(factory95);
    var u95a = await repo95.AddAsync("第一刀-撤销测试一");
    var u95b = await repo95.AddAsync("第一刀-撤销测试二");
    var u95aBefore = ItemSnapshot.From(u95a);
    var u95bBefore = ItemSnapshot.From(u95b);
    var u95aDone = (await repo95.SetStatusAsync(u95a.Id, ItemStatus.Done))!;
    var batchA95 = await undoRepo95.LogBatchAsync(ActionActor.Ai, new[]
    {
        new ActionLogRepository.ActionEntry(ActionType.StatusChange, u95a.Id,
            JsonSerializer.Serialize(u95aBefore), JsonSerializer.Serialize(ItemSnapshot.From(u95aDone)))
    }, "第一批");
    var u95bDone = (await repo95.SetStatusAsync(u95b.Id, ItemStatus.Done))!;
    var batchB95 = await undoRepo95.LogBatchAsync(ActionActor.Ai, new[]
    {
        new ActionLogRepository.ActionEntry(ActionType.StatusChange, u95b.Id,
            JsonSerializer.Serialize(u95bBefore), JsonSerializer.Serialize(ItemSnapshot.From(u95bDone)))
    }, "第二批");
    var latest95 = await undoRepo95.GetUndoableBatchesAsync(1);
    Check("undo_last 取到的是最近一批 AI 改动（GetUndoableBatchesAsync(1)）",
        latest95.Count == 1 && latest95[0].BatchId == batchB95 && latest95[0].BatchId != batchA95);
    var undoResult95 = await undoRepo95.UndoBatchAsync(latest95[0].BatchId, force: false);
    var after95a = await repo95.GetByIdAsync(u95a.Id);
    var after95b = await repo95.GetByIdAsync(u95b.Id);
    Check("undo_last 只撤最近一批：第二批回待办、第一批保持完成",
        undoResult95.Success && undoResult95.UndoneCount == 1
        && after95a?.Status == ItemStatus.Done && after95b?.Status == ItemStatus.Pending);

    var memRepo95 = new MemoryRepository(factory95);
    var mem95 = await memRepo95.AddAsync("他喜欢下雨天", "用户原话：我喜欢下雨天");
    Check("记忆带「用户原话：」出处存得进、读得到",
        (await memRepo95.GetAllAsync()).Any(x => x.Id == mem95.Id && x.Reason == "用户原话：我喜欢下雨天"));
    await memRepo95.DeleteAsync(mem95.Id);
    Check("delete_memory 走的 DeleteAsync 与「我」页同效（软删后默认查不到）",
        (await memRepo95.GetAllAsync()).All(x => x.Id != mem95.Id));

    await using (var db95c = factory95.CreateDbContext())
    {
        var oldRows95 = await db95c.Projects.CountAsync() + await db95c.Achievements.CountAsync()
            + await db95c.UserRules.CountAsync() + await db95c.Promises.CountAsync();
        Check("旧功能表仍可查（Projects / Achievements / UserRules / Promises 都在，未删表）", oldRows95 == 0);
    }
    try { File.Delete(dbFile95); } catch { }

    // ---------- UI / 后台服务收起（按最终 App 源码） ----------
    var shell95 = Text95(Path.Combine("DayManager.App", "AppShell.xaml"));
    var shellCs95 = Text95(Path.Combine("DayManager.App", "AppShell.xaml.cs"));
    var shellCode95 = CodeOnly95(shellCs95);
    Check("侧栏日程、对话、时间、我、扩展、设置，目标从日程进入",
        shell95.Contains("x:Name=\"NavChat\"") && shell95.Contains("x:Name=\"NavSchedule\"")
        && Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml")).Contains("Clicked=\"GoGoals\"") && shell95.Contains("x:Name=\"NavTime\"")
        && shell95.Contains("x:Name=\"NavMe\"") && shell95.Contains("x:Name=\"NavPlugins\"")
        && shell95.Contains("x:Name=\"NavSettings\"")
        && shell95.IndexOf("x:Name=\"NavSchedule\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"NavChat\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"NavChat\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"NavTime\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"NavTime\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"NavMe\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"NavMe\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"NavPlugins\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"NavPlugins\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"NavSettings\"", StringComparison.Ordinal)
        && !shell95.Contains("x:Name=\"NavProjects\"") && !shell95.Contains("Tapped=\"OnNavProjects\"")
        && !shellCs95.Contains("OnNavProjects"));
    Check("FlyoutItem：时间恢复可见（TimeItem 不再 IsVisible=False、Route=TimePage）；大任务仍隐藏但路由保留；顺序 日程→对话→目标→时间→我→插件→设置",
        !Regex.IsMatch(shell95, @"<FlyoutItem x:Name=""TimeItem""[^>]*IsVisible=""False""")
        && Regex.IsMatch(shell95, @"<FlyoutItem x:Name=""ProjectsItem""[^>]*IsVisible=""False""")
        && shell95.Contains("Route=\"TimePage\"") && shell95.Contains("Route=\"ProjectsPage\"")
        && shell95.IndexOf("x:Name=\"ScheduleItem\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"ChatItem\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"ChatItem\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"GoalsItem\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"GoalsItem\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"TimeItem\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"TimeItem\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"MeItem\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"MeItem\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"PluginsItem\"", StringComparison.Ordinal)
        && shell95.IndexOf("x:Name=\"PluginsItem\"", StringComparison.Ordinal) < shell95.IndexOf("x:Name=\"SettingsItem\"", StringComparison.Ordinal));
    Check("时间 / 扩展侧栏点击与高亮接回：OnNavTime → CurrentItem = TimeItem、SetNav(NavTime, …)；OnNavPlugins 保留",
        shellCs95.Contains("void OnNavTime") && shellCs95.Contains("CurrentItem = TimeItem;")
        && shellCs95.Contains("SetNav(NavTime, NavTimeText, CurrentItem == TimeItem);")
        && shellCs95.Contains("void OnNavPlugins") && shellCs95.Contains("CurrentItem = PluginsItem;")
        && shellCs95.Contains("SetNav(NavPlugins, NavPluginsText, CurrentItem == PluginsItem);"));
    Check("打开默认仍落日程：显式设 CurrentItem = ScheduleItem（在 InitializeComponent 之后；不再靠第一个可见 FlyoutItem——现在第一位是对话）",
        shellCode95.Contains("CurrentItem = ScheduleItem;")
        && shellCode95.IndexOf("CurrentItem = ScheduleItem;", StringComparison.Ordinal) > shellCode95.IndexOf("InitializeComponent();", StringComparison.Ordinal)
        && shellCode95.IndexOf("CurrentItem = ScheduleItem;", StringComparison.Ordinal) < shellCode95.IndexOf("Routing.RegisterRoute(\"ProjectDetailPage\"", StringComparison.Ordinal));

    var me95 = Text95(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
    var meVm95 = Read95(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.cs"));
    Check("「我」页：我是什么样 / 我设过的规矩 仍 IsVisible=False；记忆与足迹（WP5）可见",
        HiddenWithin95(me95, "Text=\"我是什么样\"")
        && HiddenWithin95(me95, "Text=\"我设过的规矩\"")
        && !HiddenWithin95(me95, "Text=\"记忆\"")
        && !HiddenWithin95(me95, "Text=\"足迹\"")
        && Regex.Matches(me95, "IsVisible=\"False\"").Count >= 2);
    Check("「我」页保留「记忆」（旧名「它记的你」已删），空态文案提到「记住」并可自己添，「现在提炼」按钮已删",
        me95.Contains("Text=\"记忆\"") && !me95.Contains("它记的你")
        && me95.Contains("还没有记忆。跟它说一句『记住…』，或者自己添一条。")
        && me95.Contains("＋ 添一条") && me95.Contains("AddMemoryCommand")
        && !me95.Contains("现在提炼") && !me95.Contains("DistillNowCommand"));
    Check("MeViewModel*.cs 不直接触发蒸馏（每日蒸馏在 DailyMemoryService）；打开「我」页只读记忆 + 读摘要缓存 + 后台刷摘要（注入 ApiClient）",
        !meVm95.Contains("DistillMemoriesAsync") && !meVm95.Contains("DistillNow")
        && meVm95.Contains("private readonly ApiClient _api;") && meVm95.Contains("LoadMePageAsync")
        && meVm95.Contains("LoadMemoriesAsync") && meVm95.Contains("LoadSummaryFromCacheAsync")
        && meVm95.Contains("RefreshMemorySummaryAsync"));

    var settings95 = Text95(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
    var settingsVm95 = Read95(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs"));
    Check("设置页新增「AI 权限」卡（AI 权限 / 高影响操作 / IsHighImpactAllowed 开关，本身不隐藏）",
        settings95.Contains("Text=\"AI 权限\"") && settings95.Contains("Text=\"高影响操作\"")
        && settings95.Contains("IsToggled=\"{Binding IsHighImpactAllowed}\"")
        && settings95.Contains("权限只能在这里改，AI 自己改不了")
        && !HiddenWithin95(settings95, "Text=\"AI 权限\""));
    Check("设置页旧卡片 6 张全部 IsVisible=False（娱乐超时 / 起身 / 主动开口 / 容量 / 长标题 / 测试与排查）",
        HiddenWithin95(settings95, "Text=\"娱乐超时提醒\"") && HiddenWithin95(settings95, "Text=\"起身提醒\"")
        && HiddenWithin95(settings95, "Text=\"AI 主动开口\"") && HiddenWithin95(settings95, "Text=\"一天的容量\"")
        && HiddenWithin95(settings95, "Text=\"整理长标题\"") && HiddenWithin95(settings95, "Text=\"测试与排查\"")
        && Regex.Matches(settings95, "IsVisible=\"False\"").Count >= 6);
    Check("SettingsViewModel 含 IsHighImpactAllowed（读、写、落 AiHighImpactAllowed）",
        settingsVm95.Contains("IsHighImpactAllowed")
        && settingsVm95.Contains("GetBoolAsync(PolicyKeys.AiHighImpactAllowed, false")
        && settingsVm95.Contains("OnIsHighImpactAllowedChanged(bool value)")
        && Regex.IsMatch(settingsVm95, @"SavePolicyAsync\(\s*PolicyKeys\.AiHighImpactAllowed,\s*value \? ""true"" : ""false"""));

    var main95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    var mainCs95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml.cs"));
    var itemVm95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
    var skin95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"));
    var focus95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Focus.cs"));
    var paging95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
    var load95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs"));
    var missed95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Missed.cs"));
    Check("卡片 Tap 恢复绑 ToggleStartPauseCommand（清单行，常驻带走菜单；左右滑保留）",
        Regex.Matches(main95, "ToggleStartPauseCommand").Count == 1 && main95.Contains("OpenRowMenu")
        && main95.Contains("OnCardPanUpdated") && main95.Contains("PanGestureRecognizer")
        && main95.Contains("Path=StartFocusCommand"));
    Check("计时行恢复显示 / FocusSessions 恢复真实会话集合；CanFocus / IsCounting 恢复旧判据（不再恒 false）",
        !HiddenWithin95(main95, "{Binding FocusSessions}", 20) && main95.Contains("FocusSessions")
        && focus95.Contains("FocusSessions => _focus?.Sessions ?? _noFocusSessions;")
        && skin95.Contains("CanFocus = ItemAxes.IsLeaf(_item)")
        && !skin95.Contains("CanFocus = false")
        && itemVm95.Contains("_item.Status == ItemStatus.InProgress && _item.RunningSince is not null")
        && !itemVm95.Contains("IsCounting => false;"));
    Check("未排 / 超载 / 到点没动 入口保持隐藏；大任务分组也不再露出",
        !main95.Contains("IsVisible=\"{Binding HasUnplaced}\"")
        && !main95.Contains("IsVisible=\"{Binding IsOverloaded}\"")
        && !main95.Contains("IsVisible=\"{Binding HasMissedStart}\"")
        && !main95.Contains("IsVisible=\"{Binding IsMissedOpen}\"")
        && !main95.Contains("{Binding ProjectGroups}") && main95.Contains("MissedTonightCommand"));
    Check("ItemViewModel.Skin：IsUnscheduled 恒 false；未排判据仍留在 Core",
        skin95.Contains("IsUnscheduled = false;")
        && !skin95.Contains("DayLoadCalculator.IsUnplaced(_item)")
        && File.Exists(Path.Combine(src95!, "DayManager.Core", "Modules", "Schedule", "DayLoad.cs")));
    Check("MainPage.xaml.cs 不再调 EnsureDayLoadAsync；StartFocus / ToggleStartPause 恢复真实现（不再 no-op）",
        !mainCs95.Contains("EnsureDayLoadAsync")
        && paging95.Contains("private async Task ToggleStartPauseAsync(ItemViewModel item)")
        && paging95.Contains("await _itemRepository.ToggleStartPauseAsync(item.Id);")
        && focus95.Contains("private async Task StartFocusAsync(ItemViewModel item)")
        && focus95.Contains("await _focus.StartAsync(item.Id, item.Title);")
        && !paging95.Contains("=> Task.CompletedTask;")
        && !focus95.Contains("=> Task.CompletedTask;"));
    Check("容量 / 到点没动 VM 状态恒关（EnsureDayLoadAsync no-op；MissedRows / HasMissedStart 清空）",
        load95.Contains("public Task EnsureDayLoadAsync() => Task.CompletedTask;")
        && missed95.Contains("HasMissedStart = false;") && missed95.Contains("MissedRows.Clear();"));

    var maui95 = Text95(Path.Combine("DayManager.App", "MauiProgram.cs"));
    var mauiCode95 = CodeOnly95(maui95);
    var createAt95 = mauiCode95.IndexOf("public static MauiApp CreateMauiApp()", StringComparison.Ordinal);
    var createEnd95 = createAt95 < 0 ? -1 : mauiCode95.IndexOf("return app;", createAt95, StringComparison.Ordinal);
    var create95 = createAt95 < 0 || createEnd95 < 0 ? "" : mauiCode95.Substring(createAt95, createEnd95 - createAt95);
    var oldStarts95 = new[] { "StartIntervention", "StartProactive",
        "StartStandup", "StartMissedStart", "StartDailyRollup", "StartCapacityCalibration" };
    var leakedStarts95 = oldStarts95.Where(n => create95.Contains(n + "(", StringComparison.Ordinal)).ToList();
    Check("MauiProgram.CreateMauiApp 仍不启动 6 个旧后台服务（干预 / 主动开口 / 起身 / 到点没动 / 日结 / 容量校准；方法定义还在、没被调用）",
        leakedStarts95.Count == 0, string.Join(",", leakedStarts95));
    Check("MauiProgram 恢复启动按应用记使用时长 + 忘停保护（StartUsageTracking / StartRunawayGuard，各调一次）",
        create95.Contains("StartUsageTracking(app.Services)")
        && create95.Contains("StartRunawayGuard(app.Services)")
        && Regex.Matches(create95, @"StartUsageTracking\(").Count == 1
        && Regex.Matches(create95, @"StartRunawayGuard\(").Count == 1);
    Check("MauiProgram 注册并启动 BeforeReminder；不再注册 ProactiveNudgeService",
        create95.Contains("AddSingleton<BeforeReminderService>()")
        && create95.Contains("StartBeforeReminder(app.Services)")
        && !create95.Contains("AddSingleton<ProactiveNudgeService>"));

    var br95 = Text95(Path.Combine("DayManager.App", "Modules", "Schedule", "BeforeReminderService.cs"));
    var brCode95 = CodeOnly95(br95);
    Check("BeforeReminderService：日程前 10 分钟的 UpcomingTask / ai.before: / Before 键 / delay. 都在",
        br95.Contains("NoticeKind.UpcomingTask") && brCode95.Contains("TagPrefix = \"ai.before:\"")
        && brCode95.Contains("PolicyKeys.ProactiveBeforePrefix") && brCode95.Contains("DelayKeyPrefix = \"delay.\""));
    var coreAt95 = brCode95.IndexOf("private async Task CheckCoreAsync()", StringComparison.Ordinal);
    var coreEnd95 = brCode95.IndexOf("private async Task NotifyAsync(", StringComparison.Ordinal);
    var core95 = coreAt95 >= 0 && coreEnd95 > coreAt95 ? brCode95[coreAt95..coreEnd95] : "";
    Check("P2-2 BeforeReminderService.CheckCoreAsync 一轮全发：循环内无 break（break; 只剩按钮 switch 的 2 个）",
        core95.Length > 0 && !core95.Contains("break;") && Regex.Matches(brCode95, @"break;").Count == 2);
    Check("P2-2 固定文案迁到 Core 纯函数；对象豁免走 RuleFilter.IsObjectExempt + RuleRepository.GetActiveAsync；_rules 可选注入",
        brCode95.Contains("BeforeReminderRules.Decide(") && brCode95.Contains("BeforeReminderRules.BodyFor(")
        && brCode95.Contains("RuleFilter.IsObjectExempt(activeRules, item.Title)")
        && brCode95.Contains("_rules.GetActiveAsync()") && brCode95.Contains("RuleRepository? rules = null")
        && brCode95.Contains("items.OrderBy(x => x.StartAt)"));
    Check("12-23 接回 BeforeReminderService 开始 = EnsureCountingAsync(itemId)（开表）；不再只改状态 MarkInProgressOnlyAsync / 不走 SetStatusAsync(InProgress) / ToggleStartPauseAsync",
        brCode95.Contains("EnsureCountingAsync(itemId)")
        && !brCode95.Contains("MarkInProgressOnlyAsync")
        && !brCode95.Contains("SetStatusAsync(itemId, ItemStatus.InProgress)")
        && !brCode95.Contains("ToggleStartPauseAsync"));
    Check("BeforeReminderService 不调 AI / 不写聊天 / 不依赖主动开口服务（只注释提到旧名）",
        !brCode95.Contains("ProactiveAsync") && !brCode95.Contains("ApiClient")
        && !brCode95.Contains("ChatRepository") && !brCode95.Contains("ProactiveNudgeService")
        && !brCode95.Contains("ProactiveService") && !brCode95.Contains("ProactiveDraftService")
        && !brCode95.Contains("BackendGuard"));

    // ---------- 旧数据还在：迁移只加列（第二刀 AddGoalFields）+ DbSet 一个没删 ----------
    var migrationFiles95 = Directory.GetFiles(Path.Combine(src95!, "DayManager.Data", "Migrations"), "*.cs");
    var migrationMains95 = migrationFiles95
        .Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal)
                    && !f.EndsWith("AppDbContextModelSnapshot.cs", StringComparison.Ordinal))
        .ToList();
    Check("旧数据不删：历史迁移全部保留（≥45 个 cs / ≥22 个本体），AddMemorySubject 只加列；无删表迁移",
        migrationFiles95.Length >= 45 && migrationMains95.Count >= 22
        && migrationMains95.Any(f => Path.GetFileName(f) == "20261223133000_NormalizeLegacyPolicyIds.cs")
        && migrationMains95.Any(f => Path.GetFileName(f) == "20261223122051_AddMemorySubject.cs")
        && migrationMains95.Any(f => Path.GetFileName(f) == "20261220090026_AddGoalFields.cs")
        && migrationMains95.Any(f => Path.GetFileName(f) == "20261214141541_AddItemDeferCount.cs"));
    var migGoal95 = Text95(Path.Combine("DayManager.Data", "Migrations", "20261220090026_AddGoalFields.cs"));
    var u95 = migGoal95.IndexOf("protected override void Up", StringComparison.Ordinal);
    var d95 = u95 > 0 ? migGoal95.IndexOf("protected override void Down", u95, StringComparison.Ordinal) : -1;
    var migUp95 = u95 > 0 ? migGoal95[u95..(d95 > 0 ? d95 : migGoal95.Length)] : "";
    Check("AddGoalFields.Up 只 AddColumn 4 列（GoalMilestonesJson / GoalNextStepItemId / GoalNextStepJson / GoalWalkedJson），没有 DropTable/DropColumn/DeleteData",
        Regex.Matches(migUp95, "migrationBuilder.AddColumn").Count == 4
        && !migUp95.Contains("DropColumn") && !migGoal95.Contains("DropTable") && !migGoal95.Contains("DeleteData")
        && migGoal95.Contains("GoalMilestonesJson") && migGoal95.Contains("GoalWalkedJson")
        && migGoal95.Contains("GoalNextStepJson") && migGoal95.Contains("GoalNextStepItemId"));
    var ctx95 = Text95(Path.Combine("DayManager.Data", "AppDbContext.cs"));
    var dbSets95 = new[] { "DbSet<Item> Items", "DbSet<Project> Projects", "DbSet<UsageSession> UsageSessions",
        "DbSet<DailyContext> DailyContexts", "DbSet<ActionLog> ActionLogs", "DbSet<PolicySetting> PolicySettings",
        "DbSet<AppRule> AppRules", "DbSet<ChatMessage> ChatMessages", "DbSet<WorkSegment> WorkSegments",
        "DbSet<AiMemory> AiMemories", "DbSet<UserRule> UserRules", "DbSet<Achievement> Achievements",
        "DbSet<Promise> Promises" };
    var missingSets95 = dbSets95.Where(s => !ctx95.Contains(s, StringComparison.Ordinal)).ToList();
    Check("旧数据还在：AppDbContext 13 个 DbSet 一个没删（大任务 / 时间 / 成就 / 规矩 / 委托 / 记忆都保留）",
        missingSets95.Count == 0, string.Join(",", missingSets95));

    // ---------- 2026-12-23 记忆轮：AddMemorySubject 只加一列、默认 0 ----------
    var migMem95 = Text95(Path.Combine("DayManager.Data", "Migrations", "20261223122051_AddMemorySubject.cs"));
    var uM = migMem95.IndexOf("protected override void Up", StringComparison.Ordinal);
    var dM = uM > 0 ? migMem95.IndexOf("protected override void Down", uM, StringComparison.Ordinal) : -1;
    var migMemUp95 = uM > 0 ? migMem95[uM..(dM > 0 ? dM : migMem95.Length)] : "";
    Check("AddMemorySubject.Up 只 AddColumn Subject（int，默认 0 = 你）；不删表 / 不删列 / 不动旧行",
        migMemUp95.Contains("name: \"Subject\"") && migMemUp95.Contains("table: \"memories\"")
        && migMemUp95.Contains("defaultValue: 0") && migMemUp95.Contains("nullable: false")
        && Regex.Matches(migMemUp95, "migrationBuilder.AddColumn").Count == 1
        && !migMemUp95.Contains("DropColumn") && !migMemUp95.Contains("DropTable") && !migMemUp95.Contains("DeleteData"));
}

// ===== 第 96 节：2026-12-20 第二刀验收（第一刀评审 P1 修复 + P2 点正文/漏发 + 日程月历 + 目标 / 目标 AI 工具）=====
{
    Console.WriteLine();
    Console.WriteLine("=== 96. 第二刀：P1 修复 / 日程月历 / 目标页 / 目标 AI 工具 ===");

    var src96 = FindSrcRoot();
    string Read96(string rel) => src96 is null ? "" : ReadSource(src96, rel);
    string Text96(string rel) => src96 is null ? "" : File.ReadAllText(Path.Combine(src96, rel));
    var agent96 = Read96(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.cs"));
    var models96 = Read96(Path.Combine("DayManager.Api", "Models", "AgentModels.cs"));
    var brCode96 = Text96(Path.Combine("DayManager.App", "Modules", "Schedule", "BeforeReminderService.cs"));
    var day96 = new DateOnly(2026, 12, 20);
    var now96 = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.FromHours(8));
    var schema96 = FriendPrompt.BuildToolSchema();
    var plain96 = FriendPrompt.Build(null, day96, now96, 4);
    var full96 = FriendPrompt.Build(new string('暖', 500), day96, now96, 4);

    // ---------- P1-2 高影响确认门：问句 / 否定 / 上一轮问过 ----------
    var gateNo96 = new[] { "确定要删吗？", "删掉？", "可以删吗？", "你确定要删掉这条吗", "我没同意删除", "我还没确认要删",
        "不要删", "别删了", "算了", "先不删", "取消", "不同意", "帮我删掉这条", "确认一下是哪一条？", "再想想", "", "   " };
    var gateYes96 = new[] { "确认", "确定", "删吧", "好", "好的", "可以", "嗯嗯", "确认删除", "同意删除", "那就删吧", "OK", "好的，删吧", "没问题", "没问题，删吧" };
    var gateLeak96 = gateNo96.Where(HighImpactConfirmGate.UserConfirmed).ToList();
    Check("P1-2 UserConfirmed：问句 / 否定 / 只是提要求 全判 false（「确定要删吗？」「删掉？」「我没同意删除」「我还没确认要删」…）",
        gateLeak96.Count == 0, string.Join(",", gateLeak96));
    var gateMiss96 = gateYes96.Where(t => !HighImpactConfirmGate.UserConfirmed(t)).ToList();
    Check("P1-2 UserConfirmed：短同意 / 明确确认删除 / 「没问题」仍判 true", gateMiss96.Count == 0, string.Join(",", gateMiss96));

    // 注意：Api.Models.ChatMessage 是「给模型的请求消息」（Content）；Core.Entities.ChatMessage 是落库的对话记录（Text）。
    // 确认门吃的是后者，这里必须写全名，否则两个 using 会歧义。
    DayManager.Core.Entities.ChatMessage Chat96(string role, string text) => new() { Role = role, Text = text };
    var askH96 = new List<DayManager.Core.Entities.ChatMessage> { Chat96("user", "把买猫粮删了"), Chat96("assistant", "确定要删掉「买猫粮」这条吗？"), Chat96("user", "确认") };
    var noAskStmt96 = new List<DayManager.Core.Entities.ChatMessage> { Chat96("user", "把买猫粮删了"), Chat96("assistant", "好的，已经删掉了。"), Chat96("user", "确认") };
    var noAskOtherQ96 = new List<DayManager.Core.Entities.ChatMessage> { Chat96("user", "记一下"), Chat96("assistant", "要我帮你记下来吗？"), Chat96("user", "好") };
    var noAskEmpty96 = new List<DayManager.Core.Entities.ChatMessage> { Chat96("user", "确认") };
    Check("P1-2 WasAskedInPreviousTurn：上一轮 assistant 是删除确认问句 → true",
        HighImpactConfirmGate.WasAskedInPreviousTurn(askH96));
    Check("P1-2 WasAskedInPreviousTurn：上一轮是陈述 / 别的问句 / 没有 assistant → false（「好」不能给任意删除授权）",
        !HighImpactConfirmGate.WasAskedInPreviousTurn(noAskStmt96)
        && !HighImpactConfirmGate.WasAskedInPreviousTurn(noAskOtherQ96)
        && !HighImpactConfirmGate.WasAskedInPreviousTurn(noAskEmpty96)
        && !HighImpactConfirmGate.WasAskedInPreviousTurn(null));
    Check("P1-2 确认门文案拆分：用户侧不含内部指令（「请告诉用户 / confirmed=true / 你不能」）；模型侧保留",
        new[] { HighImpactConfirmGate.PermissionOffUserText, HighImpactConfirmGate.AskFirstUserText,
                HighImpactConfirmGate.NotAgreedUserText, HighImpactConfirmGate.NotAskedUserText }
            .All(t => !string.IsNullOrWhiteSpace(t) && !t.Contains("请告诉用户") && !t.Contains("confirmed=true") && !t.Contains("你不能"))
        && HighImpactConfirmGate.PermissionOffDetail.Contains("请告诉用户")
        && HighImpactConfirmGate.AskFirstDetail.Contains("confirmed=true")
        && HighImpactConfirmGate.AskFirstUserText == HighImpactConfirmGate.NotAskedUserText);

    // ---------- P1-4 outcome 内外分离 ----------
    Check("P1-4 outcome 内外分离：ActionOutcome.ModelDetail 是 modelDetail JSON 字段；回喂/日志用 ModelDetail ?? Detail，门失败 Detail=用户话、ModelDetail=内部原文",
        models96.Contains("[JsonPropertyName(\"modelDetail\")]") && models96.Contains("public string? ModelDetail")
        && agent96.Contains("o.ModelDetail ?? o.Detail")
        && agent96.Contains("PermissionOffUserText, HighImpactConfirmGate.PermissionOffDetail")
        && agent96.Contains("AskFirstUserText, HighImpactConfirmGate.AskFirstDetail")
        && agent96.Contains("NotAgreedUserText, HighImpactConfirmGate.NotAgreedDetail")
        && agent96.Contains("NotAskedUserText, HighImpactConfirmGate.NotAskedDetail")
        && agent96.Contains("var detail = failure?.ModelDetail ?? failure?.Detail;"));
    Check("P1-4 任何 HighImpact 用户侧文案 / 兜底都不含「请告诉用户 / confirmed=true / 你不能」",
        !HighImpactConfirmGate.PermissionOffUserText.Contains("请告诉用户") && !HighImpactConfirmGate.PermissionOffUserText.Contains("你不能")
        && !HighImpactConfirmGate.AskFirstUserText.Contains("confirmed=true")
        && !HighImpactConfirmGate.NotAgreedUserText.Contains("confirmed=true")
        && !HighImpactConfirmGate.NotAskedUserText.Contains("confirmed=true"));

    // ---------- P1-5 ReplyGuard：问句不误删 / 「帮你」收窄 / 读成功放行 ----------
    var rgHelpAsk96 = ReplyGuard.Apply("要我帮你删吗？", false, false);
    var rgHelpRemember96 = ReplyGuard.Apply("要我帮你记下来吗？", false, false);
    var rgReadYes96 = ReplyGuard.Apply("我帮你查了，今天两件事。", false, false, hasSuccessfulRead: true);
    var rgReadNo96 = ReplyGuard.Apply("我帮你查了，今天两件事。", false, false);
    var rgLookYes96 = ReplyGuard.Apply("我帮你看了下。", false, false, hasSuccessfulRead: true);
    var rgLookNo96 = ReplyGuard.Apply("我帮你看了下。", false, false);
    var rgReadWritesNotRead96 = ReplyGuard.Apply("我帮你查了，今天两件事。", true, false);
    Check("P1-5 ReplyGuard：含「帮你」的问句不再被误删（「要我帮你删吗？」「要我帮你记下来吗？」都保留）",
        rgHelpAsk96.RemovedCount == 0 && rgHelpAsk96.Reply == "要我帮你删吗？"
        && rgHelpRemember96.RemovedCount == 0 && rgHelpRemember96.Reply == "要我帮你记下来吗？");
    Check("P1-5 ReplyGuard：读成功 → 「我帮你查了…」「我帮你看了下。」保留；读没成功 → 删空；写成功不能给读空话背书",
        rgReadYes96.RemovedCount == 0 && rgReadYes96.Reply.Contains("我帮你查了")
        && rgLookYes96.RemovedCount == 0 && rgLookYes96.Reply.Contains("我帮你看了下")
        && rgReadNo96.RemovedCount == 1 && rgReadNo96.Reply.Length == 0
        && rgLookNo96.RemovedCount == 1 && rgLookNo96.Reply.Length == 0
        && rgReadWritesNotRead96.RemovedCount == 1);
    Check("P1-5 ReplyGuard 旧行为仍在：写成功说「已经帮你勾好了」保留；没写成功被删；读成功也不能给写空话背书",
        ReplyGuard.Apply("已经帮你勾好了。", true, false).RemovedCount == 0
        && ReplyGuard.Apply("已经帮你勾好了。", false, false).RemovedCount == 1
        && ReplyGuard.Apply("已经帮你勾好了。", false, false, hasSuccessfulRead: true).RemovedCount == 1);

    // ---------- 临时 SQLite：P1-1 / P2-2 / P1-3 / 月历 / 目标行为测试 ----------
    var db96 = Path.Combine(Path.GetTempPath(), $"dm-smoke-secondcut-{Guid.NewGuid():N}.db");
    var fac96 = new TestFactory(db96);
    await using (var db96c = fac96.CreateDbContext()) { await db96c.Database.EnsureCreatedAsync(); }
    var repo96 = new ItemRepository(fac96);
    var logs96 = new ActionLogRepository(fac96);
    var policy96 = new PolicyRepository(fac96);
    var tools96 = new ItemTools(fac96, repo96, logs96, policy96);
    var goalRepo96 = new GoalRepository(fac96, repo96);
    var goalTools96 = new GoalTools(goalRepo96, repo96, logs96);

    async Task<Item?> Reload96(Guid id)
    {
        await using var db = fac96.CreateDbContext();
        return await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
    }
    async Task<int> Segs96(Guid id)
    {
        await using var db = fac96.CreateDbContext();
        return await db.WorkSegments.CountAsync(x => x.ItemId == id);
    }
    async Task<int> OpenSegs96(Guid id)
    {
        await using var db = fac96.CreateDbContext();
        return await db.WorkSegments.CountAsync(x => x.ItemId == id && x.EndAt == null);
    }

    // ---------- 12-23 接回：EnsureCountingAsync = 「进行中 = 开始计时」统一入口 ----------
    // 12-22 P1-1 / Q1 的「只改状态、不开表」口径按设计稿回退；仍守：只放行 Pending / 暂停中继续、
    // 已了结不复活、已在计时不重复开段。
    var t96 = DateTimeOffset.Now;
    var md96 = await repo96.AddAsync("P1-1-Pending", t96.AddMinutes(30));
    var mdRes96 = await repo96.EnsureCountingAsync(md96.Id);
    var mdAfter96 = (await Reload96(md96.Id))!;
    Check("12-23 EnsureCountingAsync(Pending)：→ InProgress 且开表（StartedAt/RunningSince 写入、1 个开段）；CompletedAt/ActualMinutes/AutoStoppedAt 仍 null",
        mdRes96 is not null && mdAfter96.Status == ItemStatus.InProgress
        && mdAfter96.StartedAt is not null && mdAfter96.RunningSince is not null
        && mdAfter96.CompletedAt is null && mdAfter96.ActualMinutes is null && mdAfter96.AutoStoppedAt is null
        && await Segs96(md96.Id) == 1 && await OpenSegs96(md96.Id) == 1,
        $"status={mdAfter96.Status}; running={mdAfter96.RunningSince}; segs={await Segs96(md96.Id)}");
    var mdStarted96 = mdAfter96.StartedAt;
    var mdRunning96 = mdAfter96.RunningSince;
    await Task.Delay(30);
    var mdAgain96 = await repo96.EnsureCountingAsync(md96.Id);
    var mdAfterAgain96 = (await Reload96(md96.Id))!;
    Check("12-23 EnsureCountingAsync(已在计时) 幂等：返回条目、RunningSince/StartedAt 原样不动、仍 1 段（不重复开段）",
        mdAgain96 is not null
        && mdAfterAgain96.RunningSince == mdRunning96 && mdAfterAgain96.StartedAt == mdStarted96
        && await Segs96(md96.Id) == 1 && await OpenSegs96(md96.Id) == 1,
        $"running={mdAfterAgain96.RunningSince}; started={mdAfterAgain96.StartedAt}; segs={await Segs96(md96.Id)}");

    // 暂停中（InProgress + RunningSince 空，且带着「超时自动停」痕迹）→ 继续：重设 RunningSince、开新段、清 AutoStoppedAt、StartedAt 不覆盖。
    var pz96 = await repo96.AddAsync("P1-1-暂停中", t96.AddMinutes(30));
    await repo96.EnsureCountingAsync(pz96.Id);
    var pzStarted96 = (await Reload96(pz96.Id))!.StartedAt;
    await Task.Delay(30);
    var pzStoppedAt96 = DateTimeOffset.Now;
    var pzPaused96 = await repo96.AutoPauseAsync(pz96.Id, pzStoppedAt96);
    var pzPausedBefore96 = (await Reload96(pz96.Id))!;
    var pzResumedRes96 = await repo96.EnsureCountingAsync(pz96.Id);
    var pzResumed96 = (await Reload96(pz96.Id))!;
    Check("12-23 EnsureCountingAsync(暂停中)：继续计时——InProgress 保持、RunningSince 重设非空、AutoStoppedAt 清掉、StartedAt 不覆盖；关旧段开新段（1 个开段）",
        pzPaused96?.RunningSince is null
        && pzPausedBefore96.AutoStoppedAt is not null
        && (pzPausedBefore96.AutoStoppedAt!.Value - pzStoppedAt96).Duration() < TimeSpan.FromSeconds(1)
        && pzResumedRes96 is not null && pzResumed96.Status == ItemStatus.InProgress
        && pzResumed96.RunningSince is not null
        && pzResumed96.StartedAt == pzStarted96
        && pzResumed96.AutoStoppedAt is null
        && await OpenSegs96(pz96.Id) == 1,
        $"autoStopped={pzResumed96.AutoStoppedAt:O}; open={await OpenSegs96(pz96.Id)}");

    foreach (var (status96, title96) in new[]
             {
                 (ItemStatus.Done, "P1-1-Done"), (ItemStatus.Abandoned, "P1-1-Abandoned"), (ItemStatus.Skipped, "P1-1-Skipped")
             })
    {
        var it96 = await repo96.AddAsync(title96, t96.AddMinutes(30));
        await repo96.SetStatusAsync(it96.Id, status96);
        var before96 = (await Reload96(it96.Id))!;
        var res96 = await repo96.EnsureCountingAsync(it96.Id);
        var after96 = (await Reload96(it96.Id))!;
        Check($"12-23 EnsureCountingAsync({status96})：返回 null、不复活、时间戳不变、不产生计时段",
            res96 is null && after96.Status == status96
            && after96.CompletedAt == before96.CompletedAt
            && after96.AbandonedAt == before96.AbandonedAt
            && after96.SkippedAt == before96.SkippedAt && after96.RunningSince is null
            && await Segs96(it96.Id) == 0);
    }

    Check("12-23 EnsureCountingAsync(不存在)：返回 null、不产生计时段",
        await repo96.EnsureCountingAsync(Guid.NewGuid()) is null);

    // ---------- P2-2 BeforeReminderRules 纯函数：窗口 / 补偿 / delay / 豁免 ----------
    var brNow96 = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.FromHours(8));
    BeforeReminderDecision Br96(ItemStatus s, TimeSpan? off, bool already = false, TimeSpan? delay = null)
        => BeforeReminderRules.Decide(s, off is { } o ? brNow96 + o : null, brNow96, already,
            delay is { } d ? brNow96 + d : null);

    Check("P2-2 到点提醒普通窗口 (0,10min] → Before(ceil，至少 1)；+10m 含、+10m01s 不含",
        Br96(ItemStatus.Pending, TimeSpan.FromMinutes(10)) is { Kind: BeforeReminderDecisionKind.Before, Minutes: 10 }
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(7)) is { Kind: BeforeReminderDecisionKind.Before, Minutes: 7 }
        && Br96(ItemStatus.Pending, TimeSpan.FromSeconds(10)) is { Kind: BeforeReminderDecisionKind.Before, Minutes: 1 }
        && Br96(ItemStatus.Pending, TimeSpan.FromSeconds(9 * 60 + 5)) is { Kind: BeforeReminderDecisionKind.Before, Minutes: 10 }
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1)).Kind == BeforeReminderDecisionKind.None);
    Check("P2-2 固定文案「还有 N 分钟开始」/「推后到点了」/「到点了」；None → null",
        BeforeReminderRules.BodyFor(Br96(ItemStatus.Pending, TimeSpan.FromMinutes(7))) == "还有 7 分钟开始"
        && BeforeReminderRules.BodyFor(Br96(ItemStatus.Pending, TimeSpan.FromMinutes(20), delay: TimeSpan.FromMinutes(-1))) == "推后到点了"
        && BeforeReminderRules.BodyFor(Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-2))) == "到点了"
        && BeforeReminderRules.BodyFor(Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-6))) is null);
    Check("P2-2 补偿窗口：正好到点 / -4m59s / -5m → CatchUp；-5m01s → None（超 5 分钟不补）",
        Br96(ItemStatus.Pending, TimeSpan.Zero).Kind == BeforeReminderDecisionKind.CatchUp
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-4) - TimeSpan.FromSeconds(59)).Kind == BeforeReminderDecisionKind.CatchUp
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-5)).Kind == BeforeReminderDecisionKind.CatchUp
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-5) - TimeSpan.FromSeconds(1)).Kind == BeforeReminderDecisionKind.None);
    Check("P2-2 before=1 不重复（普通窗口 / 补偿窗口都不发）；非 Pending / 无 StartAt 不提醒",
        Br96(ItemStatus.Pending, TimeSpan.FromMinutes(5), already: true).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-2), already: true).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.InProgress, TimeSpan.FromMinutes(5)).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Done, TimeSpan.FromMinutes(5)).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Skipped, TimeSpan.FromMinutes(5)).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Abandoned, TimeSpan.FromMinutes(5)).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Pending, null).Kind == BeforeReminderDecisionKind.None);
    Check("P2-2 delay 优先：到点 → Delayed；未到点 → None（普通窗口内 / 已到点 1 分钟都不提前响）",
        Br96(ItemStatus.Pending, TimeSpan.FromMinutes(20), delay: TimeSpan.FromMinutes(-1)).Kind == BeforeReminderDecisionKind.Delayed
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(20), delay: TimeSpan.Zero).Kind == BeforeReminderDecisionKind.Delayed
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(5), delay: TimeSpan.FromMinutes(1)).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-1), delay: TimeSpan.FromMinutes(1)).Kind == BeforeReminderDecisionKind.None
        && Br96(ItemStatus.Done, TimeSpan.FromMinutes(20), delay: TimeSpan.FromMinutes(-1)).Kind == BeforeReminderDecisionKind.None);
    Check("P2-2 delay 到点优先于 before=1；delay 已到点很久不设 5 分钟上限（沿用旧逻辑）",
        Br96(ItemStatus.Pending, TimeSpan.FromMinutes(20), already: true, delay: TimeSpan.FromMinutes(-1)).Kind == BeforeReminderDecisionKind.Delayed
        && Br96(ItemStatus.Pending, TimeSpan.FromMinutes(-30), delay: TimeSpan.FromMinutes(-1)).Kind == BeforeReminderDecisionKind.Delayed);

    var exempt96 = new UserRule { Kind = RuleKind.ObjectExempt, Scope = RuleScope.Project, ScopeValue = "开题报告", Status = RuleStatus.Active, SourceText = "别催开题报告" };
    var exemptOff96 = new UserRule { Kind = RuleKind.ObjectExempt, Scope = RuleScope.Project, ScopeValue = "开题报告", Status = RuleStatus.Disabled, SourceText = "别催开题报告" };
    Check("P2-2 对象豁免：RuleFilter.IsObjectExempt 命中标题 → true；无关 / 停用 → false",
        RuleFilter.IsObjectExempt([exempt96], "写开题报告初稿")
        && !RuleFilter.IsObjectExempt([exempt96], "买菜")
        && !RuleFilter.IsObjectExempt([exemptOff96], "写开题报告初稿"));

    // ---------- P2-1 WindowsNotifier 顶层 app 参数（点正文也能到 Dismissed → OpenItemAsync） ----------
    var wn96 = Text96(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));
    var wnTop96 = wn96.IndexOf("var builder = new AppNotificationBuilder()", StringComparison.Ordinal);
    var wnUp96 = wn96.IndexOf("if (kind == NoticeKind.UpcomingTask)", StringComparison.Ordinal);
    var wnHead96 = wnTop96 >= 0 && wnUp96 > wnTop96 ? wn96[wnTop96..wnUp96] : "";
    Check("P2-1 WindowsNotifier.Show：builder 顶层（按钮之前）带 .AddArgument(\"app\", appId)，点正文也有 app（16 处 = 15 按钮 + 1 顶层；含 FocusDone 的 打开/知道了 两按钮）",
        wnHead96.Contains(".AddArgument(\"app\", appId)")
        && Regex.Matches(wn96, @"\.AddArgument\(""app"", appId\)").Count == 16
        && wn96.Contains("NoticeKind.FocusDone")
        && wn96.Contains("new AppNotificationButton(\"打开\")") && wn96.Contains("new AppNotificationButton(\"知道了\")")
        && wn96.Contains("_ => NoticeAction.Dismissed")
        && brCode96.Contains("action == NoticeAction.Dismissed") && brCode96.Contains("OpenItemAsync(itemId)"));

    // ---------- P1-3 update_item date-only 保钟点 / dueDate+time（真 ItemTools + 临时库） ----------
    var today96 = DayBoundary.Resolve(DateTimeOffset.Now, 0);
    var d96 = today96.AddDays(3);
    async Task<(ActionOutcome O, Item? I)> RunTool96(AiAction a)
    {
        var (outs, _) = await tools96.ExecuteAsync(new[] { a }, "smoke-96");
        var o = outs[0];
        return (o, o.Id is { } oid ? await repo96.GetByIdAsync(oid) : null);
    }

    var (p13o1, p13i1) = await RunTool96(new AiAction { Op = "create_item", Title = "P1-3-定时", Date = d96.ToString("yyyy-MM-dd"), Time = "15:00" });
    Check("P1-3 基线：create date+time → Timed 15:00", p13o1.Ok && p13i1 is not null && p13i1.Shape == ItemShape.Timed
        && p13i1.StartAt?.ToLocalTime() == d96.ToDateTime(new TimeOnly(15, 0)));
    var (p13o2, p13i2) = await RunTool96(new AiAction { Op = "update_item", Id = p13i1!.Id, Date = d96.AddDays(2).ToString("yyyy-MM-dd") });
    Check("P1-3 update_item 只给 date：原来有 StartAt（Timed）→ 保留 15:00、仍 Timed（只换日期）",
        p13o2.Ok && p13i2 is not null && p13i2.Shape == ItemShape.Timed
        && p13i2.StartAt?.ToLocalTime() == d96.AddDays(2).ToDateTime(new TimeOnly(15, 0))
        && p13i2.DueAt is null, p13o2.Detail);
    var (p13o3, p13i3) = await RunTool96(new AiAction { Op = "create_item", Title = "P1-3-定日", Date = d96.ToString("yyyy-MM-dd") });
    var (p13o3b, p13i3b) = await RunTool96(new AiAction { Op = "update_item", Id = p13i3!.Id, Date = d96.AddDays(1).ToString("yyyy-MM-dd") });
    Check("P1-3 update_item 只给 date：原来是无时刻的 DayTask → 仍是 DayTask、无 StartAt（不凭空加钟点）",
        p13o3b.Ok && p13i3b is not null && p13i3b.Shape == ItemShape.DayTask && p13i3b.StartAt is null
        && p13i3b.DueAt?.ToLocalTime() == d96.AddDays(1).ToDateTime(new TimeOnly(23, 59, 59, 999)));
    var (p13o4, p13i4) = await RunTool96(new AiAction { Op = "create_item", Title = "P1-3-截止时刻", DueDate = d96.ToString("yyyy-MM-dd"), Time = "18:00" });
    Check("第二刀 dueDate+time：create → DeadlineOnly、DueAt=18:00、StartAt/EndAt 为 null（可写「周五 18:00 截止」）",
        p13o4.Ok && p13i4 is not null && p13i4.Shape == ItemShape.DeadlineOnly
        && p13i4.DueAt?.ToLocalTime() == d96.ToDateTime(new TimeOnly(18, 0)) && p13i4.StartAt is null && p13i4.EndAt is null,
        p13o4.Detail);
    var (p13o5, p13i5) = await RunTool96(new AiAction { Op = "update_item", Id = p13i2!.Id, DueDate = d96.AddDays(4).ToString("yyyy-MM-dd"), Time = "09:30" });
    Check("第二刀 dueDate+time：Timed 改成截止 → DeadlineOnly 09:30，StartAt/EndAt 清掉",
        p13o5.Ok && p13i5 is not null && p13i5.Shape == ItemShape.DeadlineOnly
        && p13i5.DueAt?.ToLocalTime() == d96.AddDays(4).ToDateTime(new TimeOnly(9, 30)) && p13i5.StartAt is null && p13i5.EndAt is null);
    var (p13o6, p13i6) = await RunTool96(new AiAction { Op = "update_item", Id = p13i4!.Id, DueDate = d96.AddDays(5).ToString("yyyy-MM-dd") });
    Check("第二刀 update dueDate 只改日期（不给 time）：原来 18:00 的截止时刻保留（同 P1-3 口径）",
        p13o6.Ok && p13i6 is not null && p13i6.DueAt?.ToLocalTime() == d96.AddDays(5).ToDateTime(new TimeOnly(18, 0)));
    var (p13o7, p13i7) = await RunTool96(new AiAction { Op = "create_item", Title = "P1-3-无时刻截止", DueDate = d96.ToString("yyyy-MM-dd") });
    Check("dueDate 只给日期 → 只有截止日、DueAt = 当天 23:59:59.999（没具体时刻）",
        p13o7.Ok && p13i7 is not null && p13i7.Shape == ItemShape.DeadlineOnly
        && p13i7.DueAt?.ToLocalTime() == d96.ToDateTime(new TimeOnly(23, 59, 59, 999)));
    var (p13o8, p13i8) = await RunTool96(new AiAction { Op = "update_item", Id = p13i7!.Id, Date = d96.AddDays(1).ToString("yyyy-MM-dd") });
    // 2026-12-22 修稳单 Q3：DeadlineOnly 只给 date = 改截止日期（保截止）：仍 DeadlineOnly、DueAt 换日期、
    // 原 23:59 哨兵保留；不再变成那天的 DayTask。
    Check("P1-3/Q3 DeadlineOnly 改 date → 仍 DeadlineOnly、DueAt 挪到那天 23:59:59.999、StartAt null（保截止）",
        p13o8.Ok && p13i8 is not null && p13i8.Shape == ItemShape.DeadlineOnly && p13i8.StartAt is null
        && p13i8.DueAt?.ToLocalTime() == d96.AddDays(1).ToDateTime(new TimeOnly(23, 59, 59, 999)), p13o8.Detail);
    // 当前 DeadlineOnly 单独传 noVerdict / repeat：P2-6
    // （另建一条仍是 DeadlineOnly 的，互不影响）
    var (p13oDl96, p13iDl96) = await RunTool96(new AiAction { Op = "create_item", Title = "P2-6-截止", DueDate = d96.ToString("yyyy-MM-dd") });
    var (p13o9, _) = await RunTool96(new AiAction { Op = "update_item", Id = p13iDl96!.Id, NoVerdict = true });
    Check("P2-6 update_item 对当前 DeadlineOnly 单独传 noVerdict=true → Fail（不再漏拦）", !p13o9.Ok, p13o9.Detail);
    var (p13o10, _) = await RunTool96(new AiAction { Op = "update_item", Id = p13iDl96!.Id, Repeat = "daily" });
    Check("update_item 对当前 DeadlineOnly 单独传 repeat=daily → Fail", !p13o10.Ok, p13o10.Detail);
    var (p13o11, _) = await RunTool96(new AiAction { Op = "create_item", Title = "x", DueDate = d96.ToString("yyyy-MM-dd"), Time = "18:00", Repeat = "daily" });
    Check("create dueDate+time+repeat → Fail（截止日不能同时设重复）", !p13o11.Ok, p13o11.Detail);
    var (p13o12, p13i12) = await RunTool96(new AiAction { Op = "create_item", Title = "P1-3-有结束", Date = d96.ToString("yyyy-MM-dd"), Time = "10:00" });
    await using (var dbe96 = fac96.CreateDbContext())
    {
        var e96 = await dbe96.Items.FirstAsync(x => x.Id == p13i12!.Id);
        e96.EndAt = new DateTimeOffset(d96.ToDateTime(new TimeOnly(11, 0)));
        await dbe96.SaveChangesAsync();
    }
    var (p13o13, p13i13) = await RunTool96(new AiAction { Op = "update_item", Id = p13i12!.Id, Date = d96.AddDays(2).ToString("yyyy-MM-dd") });
    Check("P1-3 Timed(10:00–11:00) 改 date → 保留 10:00–11:00", p13o13.Ok && p13i13 is not null
        && p13i13.Shape == ItemShape.Timed
        && p13i13.StartAt?.ToLocalTime() == d96.AddDays(2).ToDateTime(new TimeOnly(10, 0))
        && p13i13.EndAt?.ToLocalTime() == d96.AddDays(2).ToDateTime(new TimeOnly(11, 0)));

    // ---------- 第二刀 A：月历纯函数 + 取数 ----------
    var mg96 = MonthGrid.Build(2026, 12);
    Check("MonthGrid.Build(2026,12)：42 格、周一开头（第 0 格 = 11-30 周一）、列号 0..6、InMonth 只 31 天",
        mg96.Length == 42 && mg96[0].Date == new DateOnly(2026, 11, 30) && mg96[0].Date.DayOfWeek == DayOfWeek.Monday
        && mg96[0].Row == 0 && mg96[0].Col == 0 && mg96[6].Col == 6 && mg96[41].Row == 5 && mg96[41].Col == 6
        && mg96.Count(d => d.InMonth) == 31 && mg96[1].Date == new DateOnly(2026, 12, 1) && mg96[1].InMonth
        && mg96[0].InMonth == false && mg96[41].Date == new DateOnly(2027, 1, 10));
    Check("MonthGrid：周一 = 列 0 / 周日 = 列 6；2026-12-01 周二 → 列 1；2027-02 从 2/1 周一开始",
        MonthGrid.MondayIndex(DayOfWeek.Monday) == 0 && MonthGrid.MondayIndex(DayOfWeek.Sunday) == 6
        && MonthGrid.Build(2026, 12)[1].Col == 1
        && MonthGrid.Build(2027, 2)[0].Date == new DateOnly(2027, 2, 1) && MonthGrid.Build(2027, 2)[0].InMonth);
    Check("MonthGrid.MonthTitle：「2026年12月」；DateOnly 重载一致",
        MonthGrid.MonthTitle(2026, 12) == "2026年12月" && MonthGrid.MonthTitle(new DateOnly(2026, 12, 20)) == "2026年12月");

    var ctDay96 = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.FromHours(8));
    var ctDue96 = new DateTimeOffset(2026, 12, 23, 18, 0, 0, TimeSpan.FromHours(8));
    var ctEnd96 = new DateTimeOffset(2026, 12, 24, 23, 59, 59, 999, TimeSpan.FromHours(8));
    Check("CalendarText：定时 HH:mm 标题；无时间待办只标题；只有截止日 ⚑ HH:mm / 23:59 视为无时刻只 ⚑ 标题；目标 ◇ 名称 · HH:mm",
        CalendarText.ItemLabel("组会", ItemShape.Timed, ctDay96, null) == "09:00 组会"
        && CalendarText.ItemLabel("写周报", ItemShape.DayTask, null, ctEnd96) == "写周报"
        && CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, ctDue96) == "⚑ 18:00 交报告"
        && CalendarText.ItemLabel("交报告", ItemShape.DeadlineOnly, null, ctEnd96) == "⚑ 交报告"
        && CalendarText.GoalLabel("开题报告", ctDue96) == "◇ 开题报告 · 18:00"
        && CalendarText.HasExplicitTime(ctDue96) && !CalendarText.HasExplicitTime(ctEnd96));

    var mFirst96 = new DateOnly(2026, 12, 1);
    var mEnd96 = new DateOnly(2027, 1, 1);
    await repo96.AddAsync("月历-定时", startAt: new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.FromHours(8)), dueAt: null, shape: ItemShape.Timed);
    await repo96.AddToDayAsync("月历-定日", new DateOnly(2026, 12, 23));
    var mdl96 = await repo96.AddDeadlineAsync("月历-截止", new DateOnly(2026, 12, 24));
    await repo96.SetDeadlineWithTimeAsync(mdl96.Id, new DateOnly(2026, 12, 24), new TimeSpan(18, 0, 0));
    var overdue96 = await repo96.AddToDayAsync("月历-上月逾期", new DateOnly(2026, 11, 30));
    var skip96 = await repo96.AddToDayAsync("月历-已跳过", new DateOnly(2026, 12, 22));
    await repo96.SetStatusAsync(skip96.Id, ItemStatus.Skipped, "今天有事");
    var aban96 = await repo96.AddToDayAsync("月历-已放弃", new DateOnly(2026, 12, 22));
    await repo96.SetStatusAsync(aban96.Id, ItemStatus.Abandoned);
    var doneTimed96 = await repo96.AddAsync("月历-已完成", startAt: new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.FromHours(8)), dueAt: null, shape: ItemShape.Timed);
    await repo96.ToggleDoneAsync(doneTimed96.Id);
    var dec96 = await repo96.GetMonthItemsAsync(mFirst96, mEnd96);
    Check("GetMonthItemsAsync：定时/定日/截止都进月；完成的仍显示；跳过 / 放弃 / 上月逾期不进来（不滚到每天）",
        dec96.Any(x => x.Title == "月历-定时") && dec96.Any(x => x.Title == "月历-定日") && dec96.Any(x => x.Title == "月历-截止")
        && dec96.Any(x => x.Title == "月历-已完成")
        && !dec96.Any(x => x.Title == "月历-已跳过")
        && !dec96.Any(x => x.Title == "月历-已放弃")
        && !dec96.Any(x => x.Title == "月历-上月逾期"));
    Check("GetMonthItemsAsync 落格：定时落 StartAt 那天；定日/截止落 DueAt 那天；截止 18:00 的 DueAt 保留时刻",
        ItemPresence.LocalDay(dec96.First(x => x.Title == "月历-定时").StartAt!.Value) == new DateOnly(2026, 12, 22)
        && ItemPresence.LocalDay(dec96.First(x => x.Title == "月历-定日").DueAt!.Value) == new DateOnly(2026, 12, 23)
        && ItemPresence.LocalDay(dec96.First(x => x.Title == "月历-截止").DueAt!.Value) == new DateOnly(2026, 12, 24)
        && dec96.First(x => x.Title == "月历-截止").DueAt!.Value.ToLocalTime() == new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.FromHours(8)));

    // ---------- 第二刀 B：目标数据层 / GoalTools 行为 ----------
    var gToday96 = DayBoundary.Resolve(DateTimeOffset.Now, 0);
    var gDueDay96 = gToday96.AddDays(4);
    var gDay96 = gToday96.AddDays(1);

    var createGoalAct96 = new AiAction
    {
        Op = "create_goal", Title = "开题报告", Why = "把选题定下来",
        DueDate = gDueDay96.ToString("yyyy-MM-dd"), DueTime = "18:00",
        Milestones = new List<AiMilestone>
        {
            new() { Title = "定题" }, new() { Title = "查文献" }, new() { Title = "写提纲" },
            new() { Title = "初稿" }, new() { Title = "定稿" }
        },
        NextStepTitle = "列出提纲的 3 个要点", NextStepMinutes = 25
    };
    var (gOut196, gBatch196) = await goalTools96.ExecuteAsync(new[] { createGoalAct96 }, "建目标");
    var g196 = gOut196[0].Id is { } gid196 ? await goalRepo96.GetByIdAsync(gid196) : null;
    Check("create_goal：建 Active 目标 + 5 站路标 + 只给第一段下一段；为什么 / DDL 18:00 / 估时 25 都落库",
        gOut196[0].Ok && g196 is not null && g196.Name == "开题报告" && g196.Why == "把选题定下来"
        && g196.Status == ProjectStatus.Active && g196.TotalMilestones == 5 && g196.CurrentStop == 1
        && g196.Milestones.All(m => !m.Done) && g196.NextStep?.Title == "列出提纲的 3 个要点"
        && g196.NextStep.EstimateMinutes == 25
        && g196.Deadline?.ToLocalTime() == gDueDay96.ToDateTime(new TimeOnly(18, 0))
        && gBatch196 is not null);
    var gLine196 = GoalTools.FormatForModel(g196!, gToday96);
    Check("GoalTools.FormatForModel：一行含 id / 名称 / 进行中 / 截止 / 为什么 / 你在这 第 1/5 站 / 路标 ✓○ / 下一段",
        gLine196.Contains($"id={g196!.Id}") && gLine196.Contains("开题报告") && gLine196.Contains("进行中")
        && gLine196.Contains("为什么：把选题定下来") && gLine196.Contains("你在这：第 1/5 站")
        && gLine196.Contains($"1. [id={g196.Milestones[0].Id}] 定题 ○")
        && gLine196.Contains("下一段: 列出提纲的 3 个要点") && gLine196.Contains("约 25 分钟"));
    var qLine196 = await goalTools96.QueryForModelAsync(new AiAction { Op = "query_goals", Keyword = "开题" }, gToday96);
    var qNone196 = await goalTools96.QueryForModelAsync(new AiAction { Op = "query_goals", Keyword = "不存在的目标" }, gToday96);
    Check("query_goals（读）：关键词命中返回目标行；没有就明说没有（不编）",
        qLine196.Contains("开题报告") && qNone196.Contains("没有符合条件的"));

    // 点亮前两站（set_goal_milestones：保留 id / 改 done / 重排）
    var m196 = g196.Milestones;
    var markAct96 = new AiAction
    {
        Op = "set_goal_milestones", Id = g196.Id,
        Milestones = new List<AiMilestone>
        {
            new() { Id = m196[0].Id, Title = "定题", Done = true },
            new() { Id = m196[1].Id, Title = "查文献", Done = true },
            new() { Id = m196[2].Id, Title = "写提纲" },
            new() { Id = m196[3].Id, Title = "初稿" },
            new() { Id = m196[4].Id, Title = "定稿" }
        }
    };
    var (gOut296, _) = await goalTools96.ExecuteAsync(new[] { markAct96 }, "点亮两站");
    var g296 = gOut296[0].Ok ? await goalRepo96.GetByIdAsync(g196.Id) : null;
    Check("set_goal_milestones：点亮前两站 → 已走 2/5、你在这 第 3/5 站；原路标 id 保留、DoneAt 有值",
        gOut296[0].Ok && g296 is not null && g296.DoneMilestoneCount == 2 && g296.CurrentStop == 3
        && g296.Milestones[0].Id == m196[0].Id && g296.Milestones[0].DoneAt is not null
        && g296.Milestones[2].Id == m196[2].Id && !g296.Milestones[2].Done);
    // 调顺序：把「初稿」和「写提纲」换位
    var reorderAct96 = new AiAction
    {
        Op = "set_goal_milestones", Id = g196.Id,
        Milestones = new List<AiMilestone>
        {
            new() { Id = m196[0].Id, Title = "定题", Done = true },
            new() { Id = m196[1].Id, Title = "查文献", Done = true },
            new() { Id = m196[3].Id, Title = "初稿" },
            new() { Id = m196[2].Id, Title = "写提纲" },
            new() { Id = m196[4].Id, Title = "定稿" }
        }
    };
    var (gOut396, _) = await goalTools96.ExecuteAsync(new[] { reorderAct96 }, "重排路标");
    var g396 = gOut396[0].Ok ? await goalRepo96.GetByIdAsync(g196.Id) : null;
    Check("set_goal_milestones 重排：顺序按传入列表；已完成状态跟着 id 保留（你在这仍 第 3/5 站，标题=初稿）",
        gOut396[0].Ok && g396 is not null && g396.Milestones[2].Title == "初稿" && g396.Milestones[3].Title == "写提纲"
        && g396.DoneMilestoneCount == 2 && g396.CurrentStop == 3);

    // update_goal：先放下 → 重新拾起；只改 DDL
    await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "update_goal", Id = g196.Id, Status = "paused" } }, "先放下");
    var paused196 = await goalRepo96.GetByIdAsync(g196.Id);
    await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "update_goal", Id = g196.Id, Status = "active" } }, "重新拾起");
    var resumed196 = await goalRepo96.GetByIdAsync(g196.Id);
    Check("update_goal：paused → 先放下（Archived）；active → 重新拾起；路标 / 已走过都在",
        paused196?.Status == ProjectStatus.Archived && resumed196?.Status == ProjectStatus.Active
        && resumed196?.DoneMilestoneCount == 2 && resumed196?.TotalMilestones == 5);
    var newDueDay96 = gDueDay96.AddDays(1);
    await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "update_goal", Id = g196.Id, DueDate = newDueDay96.ToString("yyyy-MM-dd"), DueTime = "09:00" } }, "改 DDL");
    var dueChanged196 = await goalRepo96.GetByIdAsync(g196.Id);
    Check("update_goal 改 DDL（日期 + 时刻）：12-xx 09:00 落库；路标 / 下一段不动",
        dueChanged196?.Deadline?.ToLocalTime() == newDueDay96.ToDateTime(new TimeOnly(9, 0))
        && dueChanged196?.TotalMilestones == 5 && dueChanged196?.NextStep?.Title == "列出提纲的 3 个要点");

    // set_goal_next_step（换一段 / 拆小一点）
    var (gOut496, _) = await goalTools96.ExecuteAsync(new[]
    {
        new AiAction { Op = "set_goal_next_step", Id = g196.Id, NextStepTitle = "先写三级标题", NextStepMinutes = 15 }
    }, "拆小一点");
    var g496 = await goalRepo96.GetByIdAsync(g196.Id);
    Check("set_goal_next_step：换一段 / 拆小一点 → 下一段换掉、新估时 15 分钟；路标没动",
        gOut496[0].Ok && g496?.NextStep?.Title == "先写三级标题" && g496?.NextStep?.EstimateMinutes == 15
        && g496?.DoneMilestoneCount == 2 && g496?.NextStepItemId is null);

    // schedule_next_step：下一段 → 普通日程（挂 ProjectId、出现今天清单、定时）
    var (gOut596, gBatch596) = await goalTools96.ExecuteAsync(new[]
    {
        new AiAction { Op = "schedule_next_step", Id = g196.Id, Date = gDay96.ToString("yyyy-MM-dd"), Time = "09:00" }
    }, "排下一段");
    var g596 = await goalRepo96.GetByIdAsync(g196.Id);
    var stepItem96 = g596?.NextStepItemId is { } sid96 ? await repo96.GetByIdAsync(sid96) : null;
    Check("schedule_next_step：把下一段排成普通日程（Timed 09:00、挂 ProjectId、带备注/估时）；目标记下 NextStepItemId",
        gOut596[0].Ok && g596?.NextStepItemId is not null && stepItem96 is not null
        && stepItem96.Title == "先写三级标题" && stepItem96.ProjectId == g196.Id
        && stepItem96.Shape == ItemShape.Timed && stepItem96.StartAt?.ToLocalTime() == gDay96.ToDateTime(new TimeOnly(9, 0))
        && stepItem96.EstimateMinutes == 15);
    var dayList96 = await repo96.GetDayListAsync(gDay96, 0);
    Check("下一段排进日程后出现在那天的今天清单（GetDayListAsync）；月历取数也取得到",
        dayList96.Any(x => x.Id == stepItem96!.Id)
        && (await repo96.GetMonthItemsAsync(new DateOnly(gDay96.Year, gDay96.Month, 1), new DateOnly(gDay96.Year, gDay96.Month, 1).AddMonths(1))).Any(x => x.Id == stepItem96!.Id));
    var qSched196 = await goalTools96.QueryForModelAsync(new AiAction { Op = "query_goals", Id = g196.Id }, gToday96);
    // 2026-12-31 00:07 跨年跑烟暴露：DayText 对「跨年」的日期写 yyyy-MM-dd（2027-01-01），
    // 旧断言只写 MM-dd；按 DayText 的跨年口径算期望，别再依赖“明天还在同年”。
    var gDay96Text = gDay96.Year == gToday96.Year ? gDay96.ToString("MM-dd") : gDay96.ToString("yyyy-MM-dd");
    Check("query_goals 带 id：回喂文本写明「已排到 12-xx 09:00」而不是只说已排",
        qSched196.Contains("已排到") && qSched196.Contains($"已排到 {gDay96Text} 09:00"));

    // 改期：再 schedule 一次应复用同一条日程（不重复建）
    await goalTools96.ExecuteAsync(new[]
    {
        new AiAction { Op = "schedule_next_step", Id = g196.Id, Date = gDay96.AddDays(1).ToString("yyyy-MM-dd"), Time = "10:30" }
    }, "改期下一段");
    var g696 = await goalRepo96.GetByIdAsync(g196.Id);
    var stepItem2_96 = g696?.NextStepItemId is { } sid296 ? await repo96.GetByIdAsync(sid296) : null;
    Check("schedule_next_step 再次调用：复用挂着的同一条日程（改期 10:30），不重复建",
        stepItem2_96?.Id == stepItem96!.Id && stepItem2_96?.StartAt?.ToLocalTime() == gDay96.AddDays(1).ToDateTime(new TimeOnly(10, 30)));

    // complete_next_step：下一段进已走过、挂着的日程也勾完成
    var (gOut796, _) = await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "complete_next_step", Id = g196.Id } }, "做完了");
    var g796 = await goalRepo96.GetByIdAsync(g196.Id);
    var stepItemDone96 = await repo96.GetByIdAsync(stepItem96!.Id);
    Check("complete_next_step：下一段 → 已走过（Kind=step）；清空 NextStep；挂着的日程也勾完成",
        gOut796[0].Ok && g796?.NextStep is null && g796?.NextStepItemId is null
        && g796!.Walked.Any(w => w.Title == "先写三级标题" && w.Kind == GoalWalkedStep.StepKind)
        && stepItemDone96?.Status == ItemStatus.Done);
    var gLineDone96 = GoalTools.FormatForModel(g796!, gToday96);
    Check("做完一段后 FormatForModel：已走过含「先写三级标题」；下一段: 无（等 AI 拆下一段 / 用户自己写）",
        gLineDone96.Contains("已走过:") && gLineDone96.Contains("先写三级标题") && gLineDone96.Contains("下一段: 无"));

    // 旧 9 个项目归类：旧 Archived → 先放下；旧 Active → 进行中（无路标，不编进度）
    await using (var dbLegacy96 = fac96.CreateDbContext())
    {
        dbLegacy96.Projects.Add(new Project { Name = "旧目标-已归档", Status = ProjectStatus.Archived, TargetDate = null });
        dbLegacy96.Projects.Add(new Project { Name = "旧目标-进行中", Status = ProjectStatus.Active, TargetDate = null });
        await dbLegacy96.SaveChangesAsync();
    }
    var allGoals96 = await goalRepo96.GetAllAsync();
    var legacyPaused96 = allGoals96.FirstOrDefault(x => x.Name == "旧目标-已归档");
    var legacyActive96 = allGoals96.FirstOrDefault(x => x.Name == "旧目标-进行中");
    Check("旧 Project 复用：Archived 旧目标 → 先放下；Active 旧目标 → 进行中（无路标，TotalMilestones=0，不编进度）",
        legacyPaused96?.Status == ProjectStatus.Archived && legacyActive96?.Status == ProjectStatus.Active
        && legacyActive96?.TotalMilestones == 0 && legacyActive96?.NextStep is null
        && GoalTools.FormatForModel(legacyActive96!, gToday96).Contains("路标: 无"));

    // 状态：已达成；删除目标（高影响：未带 confirmed 拒绝；带了软删、日程保留）；撤销
    var (gOut896, _) = await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "update_goal", Id = g196.Id, Status = "achieved" } }, "已达成");
    var g896 = await goalRepo96.GetByIdAsync(g196.Id);
    Check("update_goal achieved → 已达成（「就这样，够了」）；不是必须走完所有站", gOut896[0].Ok && g896?.Status == ProjectStatus.Achieved);

    var gDelNoConf96 = await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "delete_goal", Id = g196.Id } }, "删目标未确认");
    var gAfterNoConf96 = await goalRepo96.GetByIdAsync(g196.Id);
    Check("delete_goal 纵深防御：没带 confirmed=true → Fail、目标还在（AgentService 的高影响门之外再兜一道）",
        !gDelNoConf96.Outcomes[0].Ok && gAfterNoConf96 is not null);
    var (gDelOut96, gDelBatch96) = await goalTools96.ExecuteAsync(new[] { new AiAction { Op = "delete_goal", Id = g196.Id, Confirmed = true } }, "删目标");
    Check("delete_goal（confirmed=true）：软删目标；挂着的日程保留（不偷偷删已排日程）",
        gDelOut96[0].Ok && await goalRepo96.GetByIdAsync(g196.Id) is null
        && await repo96.GetByIdAsync(stepItem96.Id) is not null);
    var undoDel96 = await logs96.UndoBatchAsync(gDelBatch96!.Value, force: false);
    Check("undo 撤 delete_goal：目标回来（墓碑清掉）、状态/路标/已走过都在；日程还在",
        undoDel96.Success && await goalRepo96.GetByIdAsync(g196.Id) is not null
        && (await goalRepo96.GetByIdAsync(g196.Id))!.Status == ProjectStatus.Achieved
        && (await goalRepo96.GetByIdAsync(g196.Id))!.Walked.Any(w => w.Title == "先写三级标题")
        && await repo96.GetByIdAsync(stepItem96.Id) is not null);

    // 同批次撤销：删目标后紧接着把一条日程勾完成的自动推进也撤回来
    // 用一个新目标走「schedule_next_step（item+goal 同一批）→ undo 该批」：
    var g298Act96 = new AiAction
    {
        Op = "create_goal", Title = "小游戏", Milestones = new List<AiMilestone> { new() { Title = "想玩法" }, new() { Title = "做原型" } },
        NextStepTitle = "写一页玩法说明", NextStepMinutes = 20
    };
    var (g298Out96, _) = await goalTools96.ExecuteAsync(new[] { g298Act96 }, "建目标2");
    var g298Id96 = g298Out96[0].Id!.Value;
    var (gSched296, gSchedBatch296) = await goalTools96.ExecuteAsync(new[]
    {
        new AiAction { Op = "schedule_next_step", Id = g298Id96, Date = gDay96.AddDays(2).ToString("yyyy-MM-dd"), Time = "20:00" }
    }, "排下一段2");
    var g298IdItem96 = (await goalRepo96.GetByIdAsync(g298Id96))!.NextStepItemId!.Value;
    var undoMixed96 = await logs96.UndoBatchAsync(gSchedBatch296!.Value, force: false);
    var g298AfterUndo96 = await goalRepo96.GetByIdAsync(g298Id96);
    Check("同批次撤销（goals + items 混用）：撤 schedule_next_step 这一批 → 目标 NextStepItemId 回空、新建的日程被软删（一起撤）",
        gSched296[0].Ok && undoMixed96.Success && undoMixed96.UndoneCount == 2
        && g298AfterUndo96?.NextStepItemId is null && g298AfterUndo96?.NextStep?.Title == "写一页玩法说明"
        && await repo96.GetByIdAsync(g298IdItem96) is null);
    // 上面的混批已撤过；此刻最近可撤的一批就是目标2 的 create 批次（下一句撤它）。
    var latest96 = await logs96.GetUndoableBatchesAsync(1);
    var undoCreateG296 = latest96.Count > 0 ? await logs96.UndoBatchAsync(latest96[0].BatchId, force: false) : null;
    Check("undo 撤 create_goal：目标软删（GetByIdAsync 查不到）；不再出现在 GetAllAsync",
        undoCreateG296 is { Success: true } && await goalRepo96.GetByIdAsync(g298Id96) is null
        && (await goalRepo96.GetAllAsync()).All(x => x.Id != g298Id96));

    // 界面自动推进（MainViewModel 勾完成 → OnItemCompletedAsync）
    var g398Act96 = new AiAction
    {
        Op = "create_goal", Title = "期末复习", Milestones = new List<AiMilestone> { new() { Title = "过一遍" } },
        NextStepTitle = "看第一章", NextStepMinutes = 30
    };
    var (g398Out96, _) = await goalTools96.ExecuteAsync(new[] { g398Act96 }, "建目标3");
    var g398Id96 = g398Out96[0].Id!.Value;
    await goalTools96.ExecuteAsync(new[]
    {
        new AiAction { Op = "schedule_next_step", Id = g398Id96, Date = gDay96.AddDays(3).ToString("yyyy-MM-dd"), Time = "19:00" }
    }, "排下一段3");
    var g398Item96 = (await goalRepo96.GetByIdAsync(g398Id96))!.NextStepItemId!.Value;
    await repo96.ToggleDoneAsync(g398Item96);
    var adv96 = await goalRepo96.OnItemCompletedAsync(g398Item96);
    var g398After96 = await goalRepo96.GetByIdAsync(g398Id96);
    Check("OnItemCompletedAsync（界面勾完成下一段日程）：自动把下一段记入已走过、清空下一段；返回 before/after 给调用方",
        adv96.Count == 1 && adv96[0].Before.NextStep?.Title == "看第一章"
        && g398After96?.NextStep is null && g398After96?.NextStepItemId is null
        && g398After96!.Walked.Any(w => w.Title == "看第一章"));

    var autoBatch96 = await goalTools96.LogNextStepAutoCompletedAsync(g398Item96, null, default, null);
    Check("LogNextStepAutoCompletedAsync：已推进过（无命中目标）→ 不写空日志、原样返回传入 batchId",
        autoBatch96 is null);

    // AgentService 目标接线（源码断言）
    Check("AgentService 接目标：GoalTools 注入 / query_goals 进读回喂 / IsGoalWrite 路由 / delete_goal 过高影响门 / schedule_next_step 带 time 算提醒 / set_status done 自动推进",
        agent96.Contains("private readonly GoalTools _goalTools;") && agent96.Contains("GoalTools goalTools")
        && agent96.Contains("RunQueryGoalsAsync(goalQueries, day, ct)") && agent96.Contains("IsQueryGoals(a)")
        && agent96.Contains("else if (IsGoalWrite(a)) goalActions.Add(a);")
        && agent96.Contains("IsDeleteGoal(a)")
        && agent96.Contains("var sharedBatch = itemActions.Count > 0 && goalActions.Count > 0 ? Guid.NewGuid() : (Guid?)null;")
        && agent96.Contains("itemActions, Summarize(itemActions), ct, sharedBatch)")
        && agent96.Contains("_goalTools.ExecuteAsync(")
        && agent96.Contains("_goalTools.LogNextStepAutoCompletedAsync(")
        && agent96.Contains("(OpOf(a) == \"schedule_next_step\" && !string.IsNullOrWhiteSpace(a.Time))")
        && agent96.Contains("await _goals.GetByIdAsync(a.Id.Value, ct) is null")
        && agent96.Contains("or \"set_goal_next_step\" or \"schedule_next_step\" or \"complete_next_step\" or \"delete_goal\"")
        && agent96.Contains("query_goals（可带 keyword）查出真实的 id"));
    var helpers96 = Read96(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
    Check("Helpers：IsReadTool 含 query_goals；IsHighImpactDelete 含 delete_goal；RunQueryGoalsAsync 走 GoalTools.QueryForModelAsync",
        helpers96.Contains("IsQueryItems(a) || IsRecallMemory(a) || IsQueryGoals(a)")
        && helpers96.Contains("IsDeleteItem(a) || IsDeleteMemory(a) || IsDeleteGoal(a)")
        && helpers96.Contains("RunQueryGoalsAsync") && helpers96.Contains("_goalTools.QueryForModelAsync(q, today, ct)")
        && helpers96.Contains("IsGoalWrite"));

    // 提示词：目标工具 + 滚动拆解指引 + 薄上下文不注入目标
    Check("FriendPrompt：目标工具进 schema（query_goals + 7 写工具）；「3–5 个粗路标 + 只给第一段」滚动拆解指引；不默认注入目标列表",
        schema96.Contains("- query_goals：") && schema96.Contains("- create_goal：") && schema96.Contains("- delete_goal：")
        && schema96.Contains("3–5 个粗路标") && schema96.Contains("只给第一段")
        && plain96.Contains("create_goal") && plain96.Contains("query_goals")
        && !plain96.Contains("【目标") && !plain96.Contains("【他的目标") && !plain96.Contains("目标清单")
        && !full96.Contains("【目标") && !full96.Contains("【他的目标"));

    // 界面：4 标签 / 目标页 / 月历（源码断言）
    var shell96 = Text96(Path.Combine("DayManager.App", "AppShell.xaml"));
    var shellCs96 = Text96(Path.Combine("DayManager.App", "AppShell.xaml.cs"));
    Check("侧栏和日程内的目标按钮可达，设置保留齿轮",
        shell96.Contains("x:Name=\"NavSchedule\"") && Text96(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml")).Contains("Clicked=\"GoGoals\"")
        && shell96.Contains("x:Name=\"NavChat\"") && shell96.Contains("x:Name=\"NavMe\"")
        && shell96.Contains("x:Name=\"NavTime\"") && shell96.Contains("x:Name=\"NavPlugins\"")
        && shell96.Contains("x:Name=\"GoalsItem\"") && shell96.Contains("Route=\"GoalsPage\"")
        && shell96.Contains("x:Name=\"TimeItem\"") && shell96.Contains("Route=\"TimePage\"")
        && shell96.Contains("x:Name=\"NavSettings\"") && shell96.Contains("&#xE713;"));
    var schedAt96 = shell96.IndexOf("x:Name=\"ScheduleItem\"", StringComparison.Ordinal);
    var goalsAt96 = shell96.IndexOf("x:Name=\"GoalsItem\"", StringComparison.Ordinal);
    var chatAt96 = shell96.IndexOf("x:Name=\"ChatItem\"", StringComparison.Ordinal);
    var meAt96 = shell96.IndexOf("x:Name=\"MeItem\"", StringComparison.Ordinal);
    var timeAt96 = shell96.IndexOf("x:Name=\"TimeItem\"", StringComparison.Ordinal);
    var pluginsAt96 = shell96.IndexOf("x:Name=\"PluginsItem\"", StringComparison.Ordinal);
    Check("日程排在对话前，保留目标跳转",
        schedAt96 > 0 && chatAt96 > schedAt96 && goalsAt96 > chatAt96
        && timeAt96 > goalsAt96 && meAt96 > timeAt96 && pluginsAt96 > meAt96
        && shellCs96.Contains("CurrentItem = ScheduleItem;")
        && shellCs96.Contains("CurrentItem = shell.GoalsItem") && shellCs96.Contains("GoGoals()"));

    var goalsXaml96 = Text96(Path.Combine("DayManager.App", "Modules", "Goals", "GoalsPage.xaml"));
    Check("GoalsPage：进行中 / 已达成 / 先放下 三段；路标 / 你在这 / 已走过 / 下一段 / 排到… / 换一段 / 拆小一点 / 做完了 / 编辑 / 重排",
        goalsXaml96.Contains("进行中") && goalsXaml96.Contains("已达成") && goalsXaml96.Contains("先放下")
        && goalsXaml96.Contains("路标") && goalsXaml96.Contains("你在这")
        && goalsXaml96.Contains("已走过") && goalsXaml96.Contains("下一段")
        && goalsXaml96.Contains("排到") && goalsXaml96.Contains("换一段") && goalsXaml96.Contains("拆小一点")
        && goalsXaml96.Contains("做完了") && goalsXaml96.Contains("编辑") && goalsXaml96.Contains("重排"));
    var goalsVm96 = Text96(Path.Combine("DayManager.App", "Modules", "Goals", "GoalsViewModel.cs"));
    Check("GoalsPage：空态 / 没下一段提示（让 AI 拆一下）/ 新建目标入口都在",
        goalsXaml96.Contains("还没定下一段") && goalsXaml96.Contains("新目标")
        && goalsXaml96.Contains("ActiveEmptyTitle") && goalsVm96.Contains("还没有目标"));
    var goalEdit96 = Text96(Path.Combine("DayManager.App", "Modules", "Goals", "GoalEditPage.xaml"));
    Check("GoalEditPage：名称 / 为什么 / 截止（日期+时刻）/ 路标增删改与上移下移 / 删除目标",
        goalEdit96.Contains("Name, Mode=TwoWay") && goalEdit96.Contains("Why, Mode=TwoWay") && goalEdit96.Contains("DeadlinePicker")
        && goalEdit96.Contains("路标") && goalEdit96.Contains("上移") && goalEdit96.Contains("下移")
        && goalEdit96.Contains("删除这个目标"));

    var main96 = Text96(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
    Check("MainPage 月历：今天清单 ｜ 月历 切换；月历月份标题 / 今天 / 月历网格 / +N；点日期 → 清单、点条目 → 编辑 / 目标 DDL → 目标页",
        main96.Contains("今天清单") && main96.Contains("月历") && main96.Contains("MonthTitle")
        && main96.Contains("CalendarDays") && main96.Contains("MoreText")
        && main96.Contains("OpenCalendarDayCommand") && main96.Contains("OpenCalendarEntryCommand"));
    var calVm96 = Text96(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Calendar.cs"));
    Check("MainViewModel.Calendar：冷启动进入今日；月历取数用 GetMonthItemsAsync + 目标 DDL 用 GoalRepository",
        calVm96.Contains("InitializeCalendarView()") && calVm96.Contains("IsMonthView = false;") && calVm96.Contains("_clock.Today")
        && calVm96.Contains("GetMonthItemsAsync") && calVm96.Contains("_goals.GetAllAsync") && calVm96.Contains("GoalsRoute"));
    var paging96 = Text96(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
    Check("勾完成下一段日程 → 自动推进目标（_goals.OnItemCompletedAsync）；月历视图下 Load 后刷月历",
        paging96.Contains("_goals.OnItemCompletedAsync(item.Id)")
        && Read96(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs")).Contains("if (IsMonthView)"));

    try { File.Delete(db96); } catch { }
}

// ===== 第 97 节：2026-12-22 第一单（修稳 + 功能精简 + 月历）新验收 =====
// 各包的新行为测试放在独立文件 tools/SmokeTest/Fix20261222.<Pkg>.cs（Run(Action<string,bool,string?>)）。
// 这里是入口；Check 闭包会把每个 PASS/FAIL 计入总账。
Console.WriteLine();
Console.WriteLine("=== 97. 2026-12-22 修稳与功能精简：复审 P1-A~F / P2 / 删语气 / 删搜索 / 理解并入记忆 / 月历压缩跟日界 ===");
Fix20261222FeatureTrim.Run(Check);
Fix20261222AiGate.Run(Check);
Fix20261222GoalTools.Run(Check);
Fix20261222ItemUndo.Run(Check);
Fix20261222Calendar.Run(Check);
Fix20261222Lead.Run(Check);
Fix20261223OldDebts.Run(Check);

// ===== 第 98 节：2026-12-23 第 2 轮「记忆」（三主体 / 自己记 / 摘要 / 自动想起 / 留痕撤销 / 注册表 / 蒸馏）=====
Console.WriteLine();
Console.WriteLine("=== 98. 2026-12-23 第 2 轮：记忆（三主体 / 自己记 / 摘要常驻 / 自动想起 / recall 全量 / 留痕可撤 / 工具注册表 / 蒸馏）===");
Fix20261223Memory.Run(Check);
Fix20261223MemoryApp.Run(Check);

// ===== 第 99 节：2026-12-23 21:00 现场修复「外观切深浅存不进去」（policy_settings 旧格式 Id）=====
Console.WriteLine();
Console.WriteLine("=== 99. 2026-12-23 现场修复：外观切深浅（app.theme 旧 32 位 Id → 迁移规范化）===");
Fix20261223ThemeFix.Run(Check);

// ===== 第 100 节：2026-12-23 晚「时间轻做 + 计时 / 先做 10 分钟接回 + 导航顺序」=====
Console.WriteLine();
Console.WriteLine("=== 100. 2026-12-23 晚：使用时间轻做（时间页）+ 计时 / 先做 10 分钟 / 忘停保护接回 + 导航顺序 ===");
Fix20261223TimerRestore.Run(Check);
Fix20261223TimePage.Run(Check);

// ===== 第 101 节：2027-01-01 Phase 1 代码侧开工单验收（WP1–WP6）=====
Console.WriteLine();
Console.WriteLine("=== 101. Phase 1 · WP1 记忆系统升级 ===");
Phase1WP1.Run(Check);
Console.WriteLine("=== 102. Phase 1 · WP2 约定与 WakeupPipeline 主动触发引擎 ===");
Phase1WP2.Run(Check);
Console.WriteLine("=== 103. Phase 1 · WP3 长对话 4 层上下文、碎片确认卡与极简焦点条 ===");
Phase1WP3.Run(Check);
Console.WriteLine("=== 104. Phase 1 · WP4 日程粗排、逾期重复、5 类建议与零摩擦计时 ===");
Phase1WP4.Run(Check);
Console.WriteLine("=== 105. Phase 1 · WP5 目标动态拆解与足迹周日自动写入 ===");
Phase1WP5.Run(Check);
Console.WriteLine("=== 106. Phase 1 · WP6 多用户账号隔离与一键可读导出 ===");
Phase1WP6.Run(Check);
Console.WriteLine("=== 107. Phase 1.5 · W1-W3 端到端接线、粗排程三分边界与五条全局铁律 ===");
Phase15Checks.Run(Check);
Console.WriteLine("=== 108. Phase 2 · P2-1~P2-5 开放扩展宿主、0-token 预检、北邮云邮与 L3 主题包 ===");
Phase2Checks.Run(Check);
Console.WriteLine("=== 109. Phase 4 · P4-1~P4-4 L2 WebView 模块、双通道 AI 写扩展与双模型路由 ===");
Phase4Checks.Run(Check);
Console.WriteLine("=== 110. Phase 3 · P3-1~P3-4 云端增量同步、离线计时冲突裁决与部署加固 ===");
Phase3Checks.Run(Check);
Console.WriteLine("=== 111. 全阶段审查收口 · 路径统一、约定周期、三类时间分离、L3 主题草稿与目标同步 ===");
Phase5AuditFixes.Run(Check);

Console.WriteLine();
Console.WriteLine($"===== 结果：通过 {passed} 项，失败 {failed} 项 =====");

try { File.Delete(dbFile); } catch { }

return failed == 0 ? 0 : 1;

internal class TestFactory(string dbFile) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbFile}")
            .Options;
        return new AppDbContext(options);
    }
}
