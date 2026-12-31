// 2026-12-23 晚「使用时间轻做 + 时间页 + 导航顺序」接回（设计稿 2026-12-23-使用时间-轻做设计稿.md）。
//
// 这里只测本轮新口径：
//   A-xx  —— App / Data 源码与接线（导航顺序、默认落日程、两档页面、三选一浮层、文案表、旧东西清掉）。
//   TP-xx —— 行为：日界（4 点）/ 周一起点 / 跨日界跨周；并集去重与 AccountedSeconds；三段拆法；
//            AppRule 三态（工作 / 娱乐 / 其他=Neutral）立即重算且历史跟着变；排行前 5 + 其余合并零头；
//            「其中任务计时」条件；FormatDuration / FormatPercent 口径。
//
// 关键行为全部走临时 SQLite + 真 UsageRepository / AppRuleRepository / WorkSegmentRepository，
// 不碰真库、不启动真 App。纯计算（区间 / 拆法 / 排行 / 文案）在 Data 的 UsageReport，可直接真跑。

using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Time;
using DayManager.Data.Modules.Time;
using DayManager.Data.Modules.Timer;

namespace DayManager.SmokeTest;

internal static class Fix20261223TimePage
{
    public static void Run(Action<string, bool, string?> check)
    {
        RunAsync(check).GetAwaiter().GetResult();
    }

    private sealed class TempFactory(string dbFile) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbFile}")
                .Options;
            return new AppDbContext(options);
        }
    }

    private static string? FindSrcRoot()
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

    private static string ReadExact(string srcRoot, string rel)
    {
        var full = Path.Combine(srcRoot, rel);
        return File.Exists(full) ? File.ReadAllText(full) : string.Empty;
    }

    /// <summary>读一个类的全部 partial 文件（TimeViewModel*.cs），约定同名族一起读。</summary>
    private static string ReadFamily(string srcRoot, string rel)
    {
        var full = Path.Combine(srcRoot, rel);
        var dir = Path.GetDirectoryName(full);
        var stem = Path.GetFileNameWithoutExtension(full);
        var ext = Path.GetExtension(full);
        if (dir is null || !Directory.Exists(dir))
        {
            return string.Empty;
        }

        var files = Directory.GetFiles(dir, stem + "*" + ext).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        return files.Length == 0 ? string.Empty : string.Join(Environment.NewLine, files.Select(File.ReadAllText));
    }

    /// <summary>本地墙上时间（避免受机器时区影响：一律用 DateTimeKind.Local 构造）。</summary>
    private static DateTimeOffset At(int year, int month, int day, int hour, int minute = 0, int second = 0)
        => new(new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local));

    private static UsageSession Session(
        string appId, string name, DateTimeOffset start, DateTimeOffset end, int seconds, bool isEnt)
        => new()
        {
            Platform = DevicePlatform.Windows,
            AppId = appId,
            AppName = name,
            StartAt = start,
            EndAt = end,
            DurationSeconds = seconds,
            IsEntertainment = isEnt
        };

    private static WorkSegment Segment(Guid itemId, DateTimeOffset start, DateTimeOffset end)
        => new() { ItemId = itemId, StartAt = start, EndAt = end };

    private static AppUsage App(string id, int seconds, bool fun = false) => new(id, id, seconds, fun);

    private static UsageRange FakeRange(int accounted, int work, int ent, params AppUsage[] apps)
        => new(
            apps.Sum(a => a.Seconds),
            ent,
            work,
            accounted,
            apps.Length,
            null,
            null,
            Array.Empty<UsageSlice>(),
            apps.ToList());

    private static IReadOnlyDictionary<string, AppKind> Rules(params (string Id, AppKind Kind)[] items)
        => items.ToDictionary(x => x.Id, x => x.Kind, StringComparer.OrdinalIgnoreCase);

    private static async Task<Dictionary<string, AppKind>> LoadRulesAsync(AppRuleRepository repo)
        => (await repo.GetAllAsync()).ToDictionary(x => x.AppId, x => x.Kind, StringComparer.OrdinalIgnoreCase);

    private static async Task RunAsync(Action<string, bool, string?> check)
    {
        // 通过时不打印 detail（避免把"失败提示语"跟在 PASS 后面）；失败时给出实测值便于定位。
        void C(string name, bool ok, string? detail = null) => check(name, ok, ok ? null : detail);

        // =====================================================================
        // 一、App / Data 源码断言（A-xx）
        // =====================================================================
        var src = FindSrcRoot();
        if (src is null)
        {
            C("A-00 找到 src 目录（源码断言前提）", false, "找不到 src");
            return;
        }

        string X(string rel) => ReadExact(src, rel);

        var shellXaml = X(Path.Combine("DayManager.App", "AppShell.xaml"));
        var shellCs = X(Path.Combine("DayManager.App", "AppShell.xaml.cs"));
        var timeXaml = X(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml"));
        var timeCs = X(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml.cs"));
        var timeVmAll = ReadFamily(src, Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
        var timeVmMain = X(Path.Combine("DayManager.App", "Modules", "Time", "TimeViewModel.cs"));
        var usageRepo = X(Path.Combine("DayManager.Data", "Modules", "Time", "UsageRepository.cs"));
        var usageReport = X(Path.Combine("DayManager.Core", "Modules", "Time", "UsageReport.cs"));
        var mauiProgram = X(Path.Combine("DayManager.App", "MauiProgram.cs"));

        bool Ordered(string text, params string[] markers)
        {
            var prev = -1;
            foreach (var marker in markers)
            {
                var at = text.IndexOf(marker, StringComparison.Ordinal);
                if (at <= prev)
                {
                    return false;
                }

                prev = at;
            }

            return true;
        }

        // ---------- A-01 ~ A-03：导航顺序 / TimeItem 可见 / 默认落日程 ----------
        C("A-01 侧栏顺序 = 对话 → 日程 → 目标 → 时间 → 我 → 插件 → 设置（齿轮在底部）；NavTime/NavTimeText「时间」/Tap OnNavTime 都在",
            Ordered(shellXaml,
                "x:Name=\"NavChat\"", "x:Name=\"NavSchedule\"", "x:Name=\"NavGoals\"",
                "x:Name=\"NavTime\"", "x:Name=\"NavMe\"", "x:Name=\"NavPlugins\"", "x:Name=\"NavSettings\"")
            && shellXaml.Contains("x:Name=\"NavTimeText\" Text=\"时间\"")
            && shellXaml.Contains("Tapped=\"OnNavTime\"")
            && shellXaml.IndexOf("x:Name=\"NavTime\"", StringComparison.Ordinal) < shellXaml.IndexOf("Tapped=\"OnNavTime\"", StringComparison.Ordinal)
            && shellXaml.Contains("&#xE713;"),
            "Nav* 顺序或 NavTime 元素不齐");

        C("A-02 FlyoutItem 顺序同导航（Chat→Schedule→Goals→Time→Me→Plugins→Settings）；TimeItem 重新可见、ProjectsItem 仍 IsVisible=False；路由一个不少",
            Ordered(shellXaml,
                "x:Name=\"ChatItem\"", "x:Name=\"ScheduleItem\"", "x:Name=\"GoalsItem\"",
                "x:Name=\"TimeItem\"", "x:Name=\"MeItem\"", "x:Name=\"PluginsItem\"", "x:Name=\"SettingsItem\"")
            && System.Text.RegularExpressions.Regex.IsMatch(shellXaml, @"<FlyoutItem x:Name=""TimeItem"" Title=""时间"" Route=""TimePage"">")
            && !System.Text.RegularExpressions.Regex.IsMatch(shellXaml, @"<FlyoutItem x:Name=""TimeItem""[^>]*IsVisible=""False""")
            && System.Text.RegularExpressions.Regex.IsMatch(shellXaml, @"<FlyoutItem x:Name=""ProjectsItem""[^>]*IsVisible=""False""")
            && shellXaml.Contains("Route=\"MainPage\"") && shellXaml.Contains("Route=\"ChatPage\"")
            && shellXaml.Contains("Route=\"GoalsPage\"") && shellXaml.Contains("Route=\"TimePage\"")
            && shellXaml.Contains("Route=\"MePage\"") && shellXaml.Contains("Route=\"PluginsPage\"")
            && shellXaml.Contains("Route=\"SettingsPage\""),
            "FlyoutItem 顺序 / 可见性 / 路由不符");

        var ctorAt = shellCs.IndexOf("public AppShell()", StringComparison.Ordinal);
        var initAt = ctorAt < 0 ? -1 : shellCs.IndexOf("InitializeComponent();", ctorAt, StringComparison.Ordinal);
        var currentAt = initAt < 0 ? -1 : shellCs.IndexOf("CurrentItem = ScheduleItem;", initAt, StringComparison.Ordinal);
        var routeAt = initAt < 0 ? -1 : shellCs.IndexOf("Routing.RegisterRoute", initAt, StringComparison.Ordinal);
        var firstVisibleIsChat = shellXaml.IndexOf("x:Name=\"ChatItem\"", StringComparison.Ordinal)
            < shellXaml.IndexOf("x:Name=\"ScheduleItem\"", StringComparison.Ordinal);
        C("A-03 打开默认落「日程」：AppShell 构造函数 InitializeComponent 之后显式 CurrentItem = ScheduleItem（不靠第一个可见 FlyoutItem，而第一位是 ChatItem）；OnNavTime 用 CurrentItem=TimeItem（非 GoToAsync）、UpdateNavSelection 加 NavTime、GoGoals 保留；无过时「默认 4 标签/时间收起」注释",
            initAt >= 0 && currentAt > initAt && currentAt < routeAt
            && firstVisibleIsChat
            && shellCs.Contains("void OnNavTime(object? sender, TappedEventArgs e) => CurrentItem = TimeItem;")
            && shellCs.Contains("SetNav(NavTime, NavTimeText, title == \"时间\");")
            && shellCs.Contains("public static void GoGoals()") && shellCs.Contains("CurrentItem = GoalsItem")
            && !shellCs.Contains("await GoToAsync") && !shellCs.Contains("= GoToAsync")
            && !shellCs.Contains("默认 4 个标签")
            && !shellCs.Contains("时间」两项先收起")
            && !shellCs.Contains("时间收起"),
            $"ctor={ctorAt} init={initAt} current={currentAt} route={routeAt} firstVisibleIsChat={firstVisibleIsChat}");

        // ---------- A-04 ~ A-06：时间页两档 / 文案表 / 三选一浮层 ----------
        C("A-04 页面只有两档今天/这周（SetSpanCommand Today/Week、IsToday/IsWeek 高亮）；没有四档参数、翻页命令、环图/Donut、旧应用名单命令、娱乐单列绑定、旧「记录 N 段」副行",
            timeXaml.Contains("Title=\"时间\"")
            && timeXaml.Contains("Text=\"今天\"") && timeXaml.Contains("Text=\"这周\"")
            && timeXaml.Contains("Command=\"{Binding SetSpanCommand}\"")
            && timeXaml.Contains("CommandParameter=\"Today\"") && timeXaml.Contains("CommandParameter=\"Week\"")
            && timeXaml.Contains("Binding=\"{Binding IsToday}\"") && timeXaml.Contains("Binding=\"{Binding IsWeek}\"")
            && !timeXaml.Contains("CommandParameter=\"Day\"") && !timeXaml.Contains("CommandParameter=\"Month\"")
            && !timeXaml.Contains("CommandParameter=\"Year\"")
            && !timeXaml.Contains("PrevCommand") && !timeXaml.Contains("NextCommand") && !timeXaml.Contains("RangeTitle")
            && !timeXaml.Contains("DonutChart") && !timeXaml.Contains("DonutSegments")
            && !timeXaml.Contains("EntertainmentText") && !timeXaml.Contains("IsEntertainmentShown")
            && !timeXaml.Contains("SetAppNotCountedCommand") && !timeXaml.Contains("SetAppFollowListCommand")
            && !timeXaml.Contains("MarkAppCommand") && !timeXaml.Contains("CanMark")
            && !timeXaml.Contains("应用名单") && !timeXaml.Contains("时间分配") && !timeXaml.Contains("用在哪")
            && !timeXaml.Contains("往前翻一段") && !timeXaml.Contains("往后翻一段")
            && !timeXaml.Contains("记录 {") && !timeXaml.Contains("Text=\"{Binding NoteText}\"")
            && !timeXaml.Contains("Text=\"{Binding RangeTitle}\""),
            "两档或旧控件清理不完整");

        var otherNoteAt = timeXaml.IndexOf("其他 = 没标成工作 / 娱乐的应用", StringComparison.Ordinal);
        var otherNoteVisible = false;
        if (otherNoteAt >= 0)
        {
            var visAt = timeXaml.IndexOf("IsVisible=\"{Binding HasOther}\"", otherNoteAt, StringComparison.Ordinal);
            otherNoteVisible = visAt > otherNoteAt && visAt - otherNoteAt < 300;
        }

        C("A-05 文案表齐全：口径小字 + tooltip 全文、分类/应用归类/应用排行、其他解释（仅 HasOther）、浮层说明、空态两行+共用行（空态标题按 IsToday/IsWeek 对应，整块 IsEmpty）",
            timeXaml.Contains("只算屏幕前 + 按了计时的时间；连续 3 分钟没操作不算。")
            && timeXaml.Contains("上面是「有记录的时间」：屏幕前 + 你按了启动的任务计时。没开电脑、也没计时的时段不在这里。")
            && timeXaml.Contains("Text=\"分类\"") && timeXaml.Contains("Text=\"应用归类\"") && timeXaml.Contains("Text=\"应用排行\"")
            && timeXaml.Contains("其他 = 没标成工作 / 娱乐的应用") && otherNoteVisible
            && timeXaml.Contains("「娱乐」记在娱乐里；「其他」= 不算工作也不算娱乐。")
            && timeXaml.Contains("Text=\"今天还没有记录。\"") && timeXaml.Contains("Text=\"这周还没有记录。\"")
            && timeXaml.Contains("程序开着就会自动记，用一会儿再回来看。")
            && System.Text.RegularExpressions.Regex.IsMatch(timeXaml, @"Text=""今天还没有记录。""\s+IsVisible=""\{Binding IsToday\}""")
            && System.Text.RegularExpressions.Regex.IsMatch(timeXaml, @"Text=""这周还没有记录。""\s+IsVisible=""\{Binding IsWeek\}""")
            && timeXaml.Contains("IsVisible=\"{Binding IsEmpty}\""),
            $"otherNoteAt={otherNoteAt}");

        C("A-06 应用归类浮层三选一：工作/娱乐/其他（SetAppWork/SetAppEntertainment/SetAppOther，高亮 IsWork/IsEntertainment/IsOther）；遮罩可点外关；说明小字在；旧的「不算」「默认」两键与命令已删",
            timeXaml.Contains("Text=\"工作\"") && timeXaml.Contains("Text=\"娱乐\"") && timeXaml.Contains("Text=\"其他\"")
            && timeXaml.Contains("Path=SetAppWorkCommand") && timeXaml.Contains("Path=SetAppEntertainmentCommand")
            && timeXaml.Contains("Path=SetAppOtherCommand")
            && timeXaml.Contains("Binding=\"{Binding IsWork}\"") && timeXaml.Contains("Binding=\"{Binding IsEntertainment}\"")
            && timeXaml.Contains("Binding=\"{Binding IsOther}\"")
            && timeXaml.Contains("IsVisible=\"{Binding IsAppRulesOpen}\"")
            && timeXaml.Contains("CloseAppRulesCommand") && timeXaml.Contains("<BoxView Color=\"#66000000\">")
            && !timeXaml.Contains("SetAppNotCountedCommand") && !timeXaml.Contains("SetAppFollowListCommand")
            && !timeXaml.Contains("Text=\"不算\"") && !timeXaml.Contains("Text=\"默认\"")
            && !timeXaml.Contains("IsNotCounted") && !timeXaml.Contains("IsFollowed"),
            "三选一按钮 / 命令 / 旧两键未清");

        // ---------- A-07 ~ A-11：ViewModel / code-behind / 数据层接线 / 旧文件清理 / 绑定 ----------
        C("A-07 ViewModel：归类三命令（其他写 Neutral、不删规则不写回默认）；FollowTodayIfFollowing + _clock.Today 仍在；自动刷新可停可重启（_autoRefreshStarted=false）；旧四档/环图/娱乐单列属性已删",
            timeVmAll.Contains("SetAppWorkAsync") && timeVmAll.Contains("SetAppEntertainmentAsync")
            && timeVmAll.Contains("SetAppOtherAsync") && timeVmAll.Contains("AppKind.Neutral")
            && timeVmAll.Contains("await _rules.SetKindAsync(row.AppId, row.Name, kind);")
            && timeVmAll.Contains("LoadCoreAsync(quiet: true)")
            && !timeVmAll.Contains("SetAppFollowList") && !timeVmAll.Contains("SetAppNotCounted")
            && !timeVmAll.Contains("ClearAsync")
            && timeVmMain.Contains("FollowTodayIfFollowing") && timeVmMain.Contains("_clock.Today")
            && timeVmMain.Contains("_autoRefreshStarted = false;")
            && timeVmAll.Contains("StartAutoRefresh") && timeVmAll.Contains("StopAutoRefresh")
            && timeVmAll.Contains("ReturnToToday")
            && !timeVmAll.Contains("DonutSegments") && !timeVmAll.Contains("CanGoNext")
            && !timeVmAll.Contains("PrevAsync") && !timeVmAll.Contains("NextAsync")
            && !timeVmAll.Contains("EntertainmentText") && !timeVmAll.Contains("IsEntertainmentShown")
            && !timeVmAll.Contains("UsageSpan.Month") && !timeVmAll.Contains("UsageSpan.Year")
            && !timeVmAll.Contains("SetAppFollowListAsync"),
            "VM 状态/命令/清理不符");

        C("A-08 后台代码：OnAppearing → ReturnToToday（进页默认今天）+ StartAutoRefresh + LoadCommand；OnDisappearing → StopAutoRefresh；不再订阅 PropertyChanged / 不碰 Donut/Drawable",
            timeCs.Contains("OnAppearing") && timeCs.Contains("_viewModel.ReturnToToday();")
            && timeCs.Contains("_viewModel.StartAutoRefresh();") && timeCs.Contains("LoadCommand.ExecuteAsync(null)")
            && timeCs.Contains("OnDisappearing") && timeCs.Contains("_viewModel.StopAutoRefresh();")
            && !timeCs.Contains("PropertyChanged") && !timeCs.Contains("Donut") && !timeCs.Contains("Drawable"),
            "code-behind 生命周期 / 旧环图清理不符");

        C("A-09 数据层：旧 GetRangeAsync(DateOnly,DateOnly) 保留；新增 GetRangeAsync(DateTimeOffset,DateTimeOffset)；两重载共用 GetRangeCoreAsync（并集/规则优先/快照兜底只有一份）；纯函数在 UsageReport（SplitCategories 含 Math.Min 上限、ResolveKind 含 app.IsEntertainment、BuildRanking 含 >=60 与其余合并、BuildTaskTimeNote 含 !=）",
            usageRepo.Contains("public async Task<UsageRange> GetRangeAsync(DateOnly from, DateOnly toExclusive")
            && usageRepo.Contains("public async Task<UsageRange> GetRangeAsync(DateTimeOffset from, DateTimeOffset toExclusive")
            && usageRepo.Contains("GetRangeCoreAsync(")
            && usageRepo.Contains("includeNaturalDaySlices: true") && usageRepo.Contains("includeNaturalDaySlices: false")
            && usageReport.Contains("public static class UsageReport")
            && usageReport.Contains("public static UsageCategorySplit SplitCategories(")
            && usageReport.Contains("Math.Min(entertainment, Math.Max(0, range.AccountedSeconds - work))")
            && usageReport.Contains("return app.IsEntertainment ? AppKind.Entertainment : AppKind.Neutral;")
            && usageReport.Contains("public static IReadOnlyList<AppRankRow> BuildRanking(")
            && usageReport.Contains("$\"其余 {rest.Count} 个应用 · {FormatDuration(restSeconds)}\"")
            && usageReport.Contains("public static string BuildTaskTimeNote(UsageRange range)")
            && usageReport.Contains("range.WorkSeconds <= 0 || range.WorkSeconds == range.AccountedSeconds")
            && usageReport.Contains("ShortAppThresholdSeconds = 60")
            && usageReport.Contains("a.Seconds >= ShortAppThresholdSeconds")
            && usageReport.Contains("TopAppCount = 5")
            && usageReport.Contains("topCount = TopAppCount"),
            "数据层重载 / 纯函数口径缺失");

        System.Text.RegularExpressions.Match spanEnum;
        try
        {
            spanEnum = System.Text.RegularExpressions.Regex.Match(
                usageReport, @"enum UsageSpan\s*\{\s*Today,\s*Week\s*\}");
        }
        catch
        {
            spanEnum = System.Text.RegularExpressions.Match.Empty;
        }

        C("A-10 旧文件与旧枚举清理：TimeViewModel.Donut.cs 已删；UsageSpan 只剩 Today/Week（Data 一份，VM 家族不再自声明/不含 Month/Year）；MauiProgram 仍注册 Transient TimeViewModel 且保留 StartUsageTracking 接线（未被本轮改坏）",
            !File.Exists(Path.Combine(src, "DayManager.App", "Modules", "Time", "TimeViewModel.Donut.cs"))
            && File.Exists(Path.Combine(src, "DayManager.App", "Modules", "Time", "TimeViewModel.Load.cs"))
            && File.Exists(Path.Combine(src, "DayManager.App", "Modules", "Time", "TimeViewModel.Helpers.cs"))
            && spanEnum.Success
            && !timeVmAll.Contains("enum UsageSpan")
            && !timeVmAll.Contains("Month =") && !timeVmAll.Contains("Year =")
            && mauiProgram.Contains("AddTransient<TimeViewModel>()")
            && mauiProgram.Contains("StartUsageTracking(app.Services)"),
            $"donutExists={File.Exists(Path.Combine(src, "DayManager.App", "Modules", "Time", "TimeViewModel.Donut.cs"))} spanEnum={spanEnum.Success}");

        C("A-11 绑定接线：分类/排行/浮层三个集合 + 总时长/副行/其中任务计时（HasTaskTimeNote）/空态/其他说明/卡片显隐；排行行绑 RankText、HasDuration、HasBadge、HasBar、RowHeight；浮层行绑 IsOther；其他行只在 HasOther 时出现",
            timeXaml.Contains("ItemsSource=\"{Binding Categories}\"")
            && timeXaml.Contains("ItemsSource=\"{Binding Apps}\"")
            && timeXaml.Contains("ItemsSource=\"{Binding AppRules}\"")
            && timeXaml.Contains("Text=\"{Binding TotalText}\"") && timeXaml.Contains("Text=\"{Binding SubtitleText}\"")
            && timeXaml.Contains("Text=\"{Binding TaskTimeNoteText}\"") && timeXaml.Contains("IsVisible=\"{Binding HasTaskTimeNote}\"")
            && timeXaml.Contains("IsVisible=\"{Binding HasCategories}\"") && timeXaml.Contains("IsVisible=\"{Binding HasApps}\"")
            && timeXaml.Contains("IsVisible=\"{Binding HasOther}\"")
            && timeXaml.Contains("Text=\"{Binding RankText}\"") && timeXaml.Contains("Text=\"{Binding BadgeText}\"")
            && timeXaml.Contains("IsVisible=\"{Binding HasDuration}\"") && timeXaml.Contains("IsVisible=\"{Binding HasBadge}\"")
            && timeXaml.Contains("IsVisible=\"{Binding HasBar}\"") && timeXaml.Contains("HeightRequest=\"{Binding RowHeight}\"")
            && timeXaml.Contains("程序开着就会自动记，用一会儿再回来看。")
            && timeXaml.Contains("Binding=\"{Binding IsOther}\"")
            && timeVmAll.Contains("public ObservableCollection<UsageCategoryRow> Categories")
            && timeVmAll.Contains("public ObservableCollection<AppUsageRow> Apps")
            && timeVmAll.Contains("public ObservableCollection<AppRuleRow> AppRules"),
            "界面绑定或集合缺失");

        // =====================================================================
        // 二、纯函数：日界 / 周起点 / 跨日界跨周（TP-01 ~ TP-06）
        // =====================================================================
        var clock4 = new DayClock();
        clock4.Set(4);
        var now23 = At(2026, 12, 23, 15, 0); // 周三 15:00

        var (todayStart, todayEnd) = UsageReport.PeriodRange(UsageSpan.Today, clock4, now23);
        C("TP-01 日界 4 点：今天 = [今天 04:00, now)（起点正好 04:00，终点 = 此刻）",
            todayStart == At(2026, 12, 23, 4, 0) && todayEnd == now23,
            $"{todayStart:MM-dd HH:mm} → {todayEnd:MM-dd HH:mm}");

        var early = At(2026, 12, 23, 3, 30); // 周三凌晨 3:30，日界 4 点 → 仍算周二
        var (earlyStart, earlyEnd) = UsageReport.PeriodRange(UsageSpan.Today, clock4, early);
        C("TP-02 凌晨 03:30 打开，今天仍是前一天：区间 = [12-22 04:00, 03:30)，副行 = 12 月 22 日 周二",
            earlyStart == At(2026, 12, 22, 4, 0) && earlyEnd == early
            && UsageReport.BuildSubtitle(UsageSpan.Today, clock4, early) == "12 月 22 日 周二",
            $"start={earlyStart:MM-dd HH:mm} sub={UsageReport.BuildSubtitle(UsageSpan.Today, clock4, early)}");

        C("TP-03 副行文案：今天 → 「12 月 23 日 周三」（实际日期+周几，不是「今天」二字）；这周 → 「本周 · 12 月 21 日至今」；默认 0 点日界时今天仍是 12-23",
            UsageReport.BuildSubtitle(UsageSpan.Today, clock4, now23) == "12 月 23 日 周三"
            && UsageReport.BuildSubtitle(UsageSpan.Week, clock4, now23) == "本周 · 12 月 21 日至今"
            && UsageReport.BuildSubtitle(UsageSpan.Today, new DayClock(), now23) == "12 月 23 日 周三"
            && UsageReport.WeekdayName(DayOfWeek.Wednesday) == "周三" && UsageReport.WeekdayName(DayOfWeek.Sunday) == "周日",
            $"today={UsageReport.BuildSubtitle(UsageSpan.Today, clock4, now23)} week={UsageReport.BuildSubtitle(UsageSpan.Week, clock4, now23)}");

        var (weekStart23, weekEnd23) = UsageReport.PeriodRange(UsageSpan.Week, clock4, now23);
        C("TP-04 这周 = [本周一（按日界归天后）04:00, now)：周三 15:00 → 起点 12-21 04:00（周一为一周之首，不是最近 7 天、也不是周一 00:00）；周日归上一周",
            weekStart23 == At(2026, 12, 21, 4, 0) && weekEnd23 == now23
            && weekStart23 != now23.AddDays(-7)
            && UsageReport.WeekStart(new DateOnly(2026, 12, 21)) == new DateOnly(2026, 12, 21)
            && UsageReport.WeekStart(new DateOnly(2026, 12, 27)) == new DateOnly(2026, 12, 21) // 周日
            && UsageReport.WeekStart(new DateOnly(2026, 12, 23)) == new DateOnly(2026, 12, 21),
            $"{weekStart23:MM-dd HH:mm} → {weekEnd23:MM-dd HH:mm}");

        var monBefore = At(2026, 12, 21, 3, 30); // 周一 4 点前 → 还算上周
        var monAt = At(2026, 12, 21, 4, 0);
        C("TP-05 周一 04:00 前 → 算上周：周一 03:30 的今天 = 12-20 周日（起点 12-20 04:00），这周起点 = 上周一 12-14 04:00、副行「本周 · 12 月 14 日至今」；04:00 整 → 新一周起点 12-21 04:00",
            UsageReport.PeriodRange(UsageSpan.Today, clock4, monBefore).Start == At(2026, 12, 20, 4, 0)
            && UsageReport.PeriodRange(UsageSpan.Week, clock4, monBefore).Start == At(2026, 12, 14, 4, 0)
            && UsageReport.BuildSubtitle(UsageSpan.Week, clock4, monBefore) == "本周 · 12 月 14 日至今"
            && UsageReport.BuildSubtitle(UsageSpan.Today, clock4, monBefore) == "12 月 20 日 周日"
            && UsageReport.PeriodRange(UsageSpan.Today, clock4, monAt).Start == At(2026, 12, 21, 4, 0)
            && UsageReport.PeriodRange(UsageSpan.Week, clock4, monAt).Start == At(2026, 12, 21, 4, 0)
            && UsageReport.BuildSubtitle(UsageSpan.Week, clock4, monAt) == "本周 · 12 月 21 日至今",
            $"monBefore week={UsageReport.PeriodRange(UsageSpan.Week, clock4, monBefore).Start:MM-dd HH:mm}");

        var beforeBoundary = At(2026, 12, 23, 3, 59);
        var afterBoundary = At(2026, 12, 23, 4, 1);
        var sunNight = At(2026, 12, 21, 3, 59); // 周一凌晨（仍上周）
        var monMorning = At(2026, 12, 21, 4, 1); // 周一过 4 点（新一周）
        C("TP-06 跨日界 / 跨周一自动跟（每次用新 now 现算）：03:59→04:01 今天起点从 12-22 04:00 变 12-23 04:00；周一 03:59→04:01 这周起点从 12-14 04:00 变 12-21 04:00、今天从 12-20 变 12-21",
            UsageReport.PeriodRange(UsageSpan.Today, clock4, beforeBoundary).Start == At(2026, 12, 22, 4, 0)
            && UsageReport.PeriodRange(UsageSpan.Today, clock4, afterBoundary).Start == At(2026, 12, 23, 4, 0)
            && UsageReport.BuildSubtitle(UsageSpan.Today, clock4, beforeBoundary) == "12 月 22 日 周二"
            && UsageReport.BuildSubtitle(UsageSpan.Today, clock4, afterBoundary) == "12 月 23 日 周三"
            && UsageReport.PeriodRange(UsageSpan.Week, clock4, sunNight).Start == At(2026, 12, 14, 4, 0)
            && UsageReport.PeriodRange(UsageSpan.Week, clock4, monMorning).Start == At(2026, 12, 21, 4, 0)
            && UsageReport.PeriodRange(UsageSpan.Today, clock4, sunNight).Start == At(2026, 12, 20, 4, 0)
            && UsageReport.PeriodRange(UsageSpan.Today, clock4, monMorning).Start == At(2026, 12, 21, 4, 0),
            $"today 03:59={UsageReport.PeriodRange(UsageSpan.Today, clock4, beforeBoundary).Start:MM-dd HH:mm}; week monBefore={UsageReport.PeriodRange(UsageSpan.Week, clock4, sunNight).Start:MM-dd HH:mm}");

        // =====================================================================
        // 三、真仓库：日界取数 / 并集去重 / 旧重载不变 / 只有计时不算空（TP-07 ~ TP-11）
        // =====================================================================
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-timepage-{Guid.NewGuid():N}.db");
        try
        {
            var fac = new TempFactory(dbFile);
            await using (var db = fac.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
            }

            // ---- 夹具 A：2026-12-23（周三）前后，日界 4 点 ----
            // 周日 22:00 的 3600s：上周，不在这周 / 今天。
            // 周一 05:00 的 1800s：在这周、不在今天。
            // 周三 03:30 的 1200s（bilibili 娱乐）：按日界归周二 → 不在今天、但在这周（周一 04:00 之后）。
            // 周三 04:30–05:30 code 3600s；05:30–06:10 bilibili 2400s；06:10–06:40 notepad 1800s → 今天屏幕 7800s。
            // 计时 W1 05:00–05:30（与 code 完全重叠）1800s；W2 07:00–08:00（没开电脑）3600s。
            //   → 今天并集 Accounted = 7800 + 3600 = 11400；Work = 1800 + 3600 = 5400；重叠的 1800 只算一次。
            // 另：12-16 只有一段计时 W3 10:00–10:30（1800s）→ "只有计时不算空"。
            await using (var db = fac.CreateDbContext())
            {
                db.UsageSessions.AddRange(
                    Session("sunday-app", "Sunday App", At(2026, 12, 20, 22, 0), At(2026, 12, 20, 23, 0), 3600, false),
                    Session("monday-app", "Monday App", At(2026, 12, 21, 5, 0), At(2026, 12, 21, 5, 30), 1800, false),
                    Session("bilibili", "哔哩哔哩", At(2026, 12, 23, 3, 30), At(2026, 12, 23, 3, 50), 1200, true),
                    Session("code", "Visual Studio Code", At(2026, 12, 23, 4, 30), At(2026, 12, 23, 5, 30), 3600, false),
                    Session("bilibili", "哔哩哔哩", At(2026, 12, 23, 5, 30), At(2026, 12, 23, 6, 10), 2400, true),
                    Session("notepad", "记事本", At(2026, 12, 23, 6, 10), At(2026, 12, 23, 6, 40), 1800, false),
                    // ---- 夹具 B：2026-12-10（周四）归类三态；三个应用各 1800s，无计时 ----
                    Session("alpha", "Alpha", At(2026, 12, 10, 12, 0), At(2026, 12, 10, 12, 30), 1800, false),
                    Session("beta", "Beta", At(2026, 12, 10, 12, 30), At(2026, 12, 10, 13, 0), 1800, true),
                    Session("gamma", "Gamma", At(2026, 12, 10, 13, 0), At(2026, 12, 10, 13, 30), 1800, false));
                await db.SaveChangesAsync();

                // 计时段有指向 items 的外键（ItemId）：先落三条任务，再挂计时段。
                var itemW1 = new Item { Title = "冒烟-边做边计时" };
                var itemW2 = new Item { Title = "冒烟-纸上做题" };
                var itemW3 = new Item { Title = "冒烟-只有计时的一天" };
                db.Items.AddRange(itemW1, itemW2, itemW3);
                await db.SaveChangesAsync();
                db.WorkSegments.AddRange(
                    Segment(itemW1.Id, At(2026, 12, 23, 5, 0), At(2026, 12, 23, 5, 30)),
                    Segment(itemW2.Id, At(2026, 12, 23, 7, 0), At(2026, 12, 23, 8, 0)),
                    Segment(itemW3.Id, At(2026, 12, 16, 10, 0), At(2026, 12, 16, 10, 30)));
                await db.SaveChangesAsync();
            }

            var workRepo = new WorkSegmentRepository(fac);
            var usage = new UsageRepository(fac, workRepo);
            var ruleRepo = new AppRuleRepository(fac);

            // ---- 今天：[12-23 04:00, 15:00) ----
            var todayA = await usage.GetRangeAsync(At(2026, 12, 23, 4, 0), now23);
            C("TP-07 真库·今天：只含日界后的记录（03:30 的 1200s 被排除、04:30 后的计入）；并集去重：Accounted=11400 = 屏幕 7800 + 仅计时 3600；Work=5400（W1 1800 与 code 重叠只算一次 + W2 3600）；按时刻重载不产出自然日 Days",
                todayA.AccountedSeconds == 11400 && todayA.TotalSeconds == 7800 && todayA.WorkSeconds == 5400
                && todayA.SessionCount == 3
                && todayA.Apps.All(a => a.AppId != "sunny-app" && a.AppId != "sunday-app" && a.AppId != "monday-app")
                && todayA.Apps.First(a => a.AppId == "bilibili").Seconds == 2400 // 只有 05:30 那段，不含 03:30
                && todayA.Days.Count == 0,
                $"acc={todayA.AccountedSeconds} total={todayA.TotalSeconds} work={todayA.WorkSeconds} apps={todayA.Apps.Count} days={todayA.Days.Count}");

            // ---- 这周：[12-21 04:00, 12-23 15:00) ----
            var weekA = await usage.GetRangeAsync(At(2026, 12, 21, 4, 0), now23);
            C("TP-08 真库·这周：本周一 04:00 起至今——含周一 05:00(1800) 与周三 03:30(1200)，不含周日 22:00(3600)；Accounted=14400 / Total=10800 / Work=5400；bilibili 这周合计 3600（两段）",
                weekA.AccountedSeconds == 14400 && weekA.TotalSeconds == 10800 && weekA.WorkSeconds == 5400
                && weekA.SessionCount == 5
                && weekA.Apps.Any(a => a.AppId == "monday-app" && a.Seconds == 1800)
                && weekA.Apps.All(a => a.AppId != "sunday-app")
                && weekA.Apps.First(a => a.AppId == "bilibili").Seconds == 3600
                && weekA.EntertainmentSeconds == 3600,
                $"acc={weekA.AccountedSeconds} total={weekA.TotalSeconds} work={weekA.WorkSeconds} ent={weekA.EntertainmentSeconds}");

            // ---- 旧重载语义不变 ----
            var natural23 = await usage.GetRangeAsync(new DateOnly(2026, 12, 23), new DateOnly(2026, 12, 24));
            C("TP-09 旧 GetRangeAsync(DateOnly,DateOnly) 语义未变：自然日 12-23 = 12600（含 03:30 的 1200s）、Total=9000、Days 仍按自然日给出 1 个 12-23 切片；与按日界的今天 11400 不同（证明时间页不是按自然日取数）",
                natural23.AccountedSeconds == 12600 && natural23.TotalSeconds == 9000 && natural23.WorkSeconds == 5400
                && natural23.Days.Count == 1
                && natural23.Days[0].Day == new DateOnly(2026, 12, 23)
                && natural23.Days[0].AccountedSeconds == 12600
                && natural23.Days[0].TotalSeconds == 9000
                && natural23.AccountedSeconds != todayA.AccountedSeconds,
                $"natural={natural23.AccountedSeconds} today={todayA.AccountedSeconds} days={natural23.Days.Count}");

            // ---- 只有计时不算空 + 完全空区间 ----
            var onlyTimer = await usage.GetRangeAsync(At(2026, 12, 16, 4, 0), At(2026, 12, 16, 20, 0));
            var emptyDay = await usage.GetRangeAsync(At(2026, 12, 15, 4, 0), At(2026, 12, 15, 20, 0));
            C("TP-10 只有任务计时不算空：12-16 仅 10:00–10:30 计时 → Accounted=Work=1800、Total=0、Apps 空（IsEmpty 判 Accounted==0 → 非空）；无记录日 → Empty(0)；只有计时时 Work==Accounted → 不出「其中任务计时」",
                onlyTimer.AccountedSeconds == 1800 && onlyTimer.WorkSeconds == 1800
                && onlyTimer.TotalSeconds == 0 && onlyTimer.Apps.Count == 0
                && emptyDay.AccountedSeconds == 0 && emptyDay.WorkSeconds == 0 && emptyDay.Apps.Count == 0
                && UsageReport.BuildTaskTimeNote(onlyTimer).Length == 0,
                $"onlyTimer acc={onlyTimer.AccountedSeconds} total={onlyTimer.TotalSeconds}; empty acc={emptyDay.AccountedSeconds}");

            // =====================================================================
            // 四、真仓库：三段拆法 / 归类三态（TP-11 ~ TP-18）
            // =====================================================================
            var noRules = new Dictionary<string, AppKind>(StringComparer.OrdinalIgnoreCase);

            var splitToday = UsageReport.SplitCategories(todayA, noRules);
            C("TP-11 真库三段拆法（今天，无规则）：工作 = max(计时 5400, 工作应用 0) = 5400；娱乐 = max(记录 2400, 娱乐应用 2400) = 2400；其他 = 3600；合计 11400 = 总时长；占比 47% / 21% / 31%；其他 > 0 才显示解释",
                splitToday.WorkSeconds == 5400 && splitToday.EntertainmentSeconds == 2400 && splitToday.OtherSeconds == 3600
                && splitToday.TotalSeconds == todayA.AccountedSeconds
                && UsageReport.FormatPercent(splitToday.WorkSeconds, todayA.AccountedSeconds) == "47%"
                && UsageReport.FormatPercent(splitToday.EntertainmentSeconds, todayA.AccountedSeconds) == "21%"
                && UsageReport.FormatPercent(splitToday.OtherSeconds, todayA.AccountedSeconds) == "31%"
                && splitToday.OtherSeconds > 0,
                $"work={splitToday.WorkSeconds} ent={splitToday.EntertainmentSeconds} other={splitToday.OtherSeconds} sum={splitToday.TotalSeconds}");

            var rulesC = Rules(("w", AppKind.Work), ("e", AppKind.Entertainment), ("n", AppKind.Neutral));
            var cNoTimer = UsageReport.SplitCategories(
                FakeRange(1800, 0, 300, App("w", 600), App("e", 300, true), App("n", 900)), rulesC);
            var cOnlyTimer = UsageReport.SplitCategories(FakeRange(3600, 3600, 0), rulesC);
            var cTimerWins = UsageReport.SplitCategories(
                FakeRange(3000, 2400, 0, App("w", 1200), App("n", 600)), rulesC);
            C("TP-12 拆法边界①：无计时 → 工作=工作应用 600 / 娱乐=300 / 其他=900（合计 1800）；只有计时 → 3600/0/0；计时 > 工作应用 → 工作取 2400、其他 600（合计 3000）",
                cNoTimer.WorkSeconds == 600 && cNoTimer.EntertainmentSeconds == 300 && cNoTimer.OtherSeconds == 900
                && cNoTimer.TotalSeconds == 1800
                && cOnlyTimer.WorkSeconds == 3600 && cOnlyTimer.EntertainmentSeconds == 0 && cOnlyTimer.OtherSeconds == 0
                && cOnlyTimer.TotalSeconds == 3600
                && cTimerWins.WorkSeconds == 2400 && cTimerWins.EntertainmentSeconds == 0 && cTimerWins.OtherSeconds == 600
                && cTimerWins.TotalSeconds == 3000,
                $"noTimer={cNoTimer.WorkSeconds}/{cNoTimer.EntertainmentSeconds}/{cNoTimer.OtherSeconds}; timerWins={cTimerWins.WorkSeconds}/{cTimerWins.EntertainmentSeconds}/{cTimerWins.OtherSeconds}");

            var cCap = UsageReport.SplitCategories(FakeRange(3000, 2000, 1500, App("e", 1500, true)), rulesC);
            var cZero = UsageReport.SplitCategories(UsageRange.Empty, rulesC);
            C("TP-13 拆法边界②：娱乐被上限截——Accounted 3000、计时 2000、娱乐 1500 → 娱乐截到 1000、其他 0、工作 2000，合计仍 3000；全 0 → 0/0/0",
                cCap.WorkSeconds == 2000 && cCap.EntertainmentSeconds == 1000 && cCap.OtherSeconds == 0
                && cCap.TotalSeconds == 3000
                && cZero.WorkSeconds == 0 && cZero.EntertainmentSeconds == 0 && cZero.OtherSeconds == 0
                && cZero.TotalSeconds == 0,
                $"cap={cCap.WorkSeconds}/{cCap.EntertainmentSeconds}/{cCap.OtherSeconds} sum={cCap.TotalSeconds}");

            // ---- 夹具 B（12-10）：alpha 快照非娱乐 / beta 快照娱乐 / gamma 快照非娱乐；均未标过 ----
            var bStart = At(2026, 12, 10, 4, 0);
            var bEnd = At(2026, 12, 10, 20, 0);
            var rulesB0 = await LoadRulesAsync(ruleRepo);
            var b0 = await usage.GetRangeAsync(bStart, bEnd);
            var splitB0 = UsageReport.SplitCategories(b0, rulesB0);
            C("TP-14 归类基线：没标过按记录时快照（beta IsEntertainment=true → 娱乐；alpha/gamma false → 其他）；假应用不在内置名单也不影响；三段 = 0 / 1800 / 3600，合计 5400",
                b0.AccountedSeconds == 5400 && b0.WorkSeconds == 0 && b0.EntertainmentSeconds == 1800
                && b0.Apps.First(a => a.AppId == "beta").IsEntertainment
                && !b0.Apps.First(a => a.AppId == "alpha").IsEntertainment
                && !b0.Apps.First(a => a.AppId == "gamma").IsEntertainment
                && UsageReport.ResolveKind(b0.Apps.First(a => a.AppId == "beta"), rulesB0) == AppKind.Entertainment
                && UsageReport.ResolveKind(b0.Apps.First(a => a.AppId == "alpha"), rulesB0) == AppKind.Neutral
                && splitB0.WorkSeconds == 0 && splitB0.EntertainmentSeconds == 1800 && splitB0.OtherSeconds == 3600
                && splitB0.TotalSeconds == 5400
                && rulesB0.Count == 0,
                $"b0 acc={b0.AccountedSeconds} ent={b0.EntertainmentSeconds}; split={splitB0.WorkSeconds}/{splitB0.EntertainmentSeconds}/{splitB0.OtherSeconds}; rules={rulesB0.Count}");

            async Task<(int Rows, int Seconds)> BRowsAsync()
            {
                await using var db = fac.CreateDbContext();
                var rows = await db.UsageSessions
                    .Where(x => x.StartAt >= bStart && x.StartAt < bEnd)
                    .Select(x => x.DurationSeconds)
                    .ToListAsync();
                return (rows.Count, rows.Sum());
            }

            // alpha → 工作
            await ruleRepo.SetKindAsync("alpha", "Alpha", AppKind.Work);
            var rulesB1 = await LoadRulesAsync(ruleRepo);
            var b1 = await usage.GetRangeAsync(bStart, bEnd);
            var splitB1 = UsageReport.SplitCategories(b1, rulesB1);
            var rowsB1 = await BRowsAsync();
            C("TP-15 标 alpha=工作：同一时段立即重算为 工作 1800 / 娱乐 1800 / 其他 1800（合计 5400）；历史跟着变——usage_sessions 仍只有 3 行、总秒数仍 5400 未被改写；规则落库 Kind=Work",
                splitB1.WorkSeconds == 1800 && splitB1.EntertainmentSeconds == 1800 && splitB1.OtherSeconds == 1800
                && splitB1.TotalSeconds == 5400
                && b1.WorkSeconds == 0 // 任务计时这一路仍是 0，「工作」来自工作应用
                && rulesB1.TryGetValue("alpha", out var alphaKind) && alphaKind == AppKind.Work
                && rowsB1.Rows == 3 && rowsB1.Seconds == 5400,
                $"split={splitB1.WorkSeconds}/{splitB1.EntertainmentSeconds}/{splitB1.OtherSeconds}; rows={rowsB1.Rows} sec={rowsB1.Seconds}");

            // gamma → 娱乐
            await ruleRepo.SetKindAsync("gamma", "Gamma", AppKind.Entertainment);
            var rulesB2 = await LoadRulesAsync(ruleRepo);
            var b2 = await usage.GetRangeAsync(bStart, bEnd);
            var splitB2 = UsageReport.SplitCategories(b2, rulesB2);
            C("TP-16 标 gamma=娱乐：娱乐 1800 → 3600（工作 1800 不变），其他被压到 0；合计仍 5400；规则落库 Kind=Entertainment；其他=0 → 不显示其他解释/行",
                splitB2.WorkSeconds == 1800 && splitB2.EntertainmentSeconds == 3600 && splitB2.OtherSeconds == 0
                && splitB2.TotalSeconds == 5400
                && b2.EntertainmentSeconds == 3600
                && rulesB2.TryGetValue("gamma", out var gammaKind) && gammaKind == AppKind.Entertainment
                && splitB2.OtherSeconds == 0,
                $"split={splitB2.WorkSeconds}/{splitB2.EntertainmentSeconds}/{splitB2.OtherSeconds}");

            // beta → 其他（Neutral）
            await ruleRepo.SetKindAsync("beta", "Beta", AppKind.Neutral);
            var rulesB3 = await LoadRulesAsync(ruleRepo);
            var b3 = await usage.GetRangeAsync(bStart, bEnd);
            var splitB3 = UsageReport.SplitCategories(b3, rulesB3);
            var betaRule = await ruleRepo.GetAsync("beta");
            C("TP-17 标 beta=其他（Neutral）：beta 不再算娱乐 → 娱乐回到 1800（仅 gamma）、工作 1800、其他 1800；规则表里是一条 Neutral（不是删规则、不写回默认）；ResolveKind(beta)=Neutral 且 AppUsage.IsEntertainment=false",
                splitB3.WorkSeconds == 1800 && splitB3.EntertainmentSeconds == 1800 && splitB3.OtherSeconds == 1800
                && splitB3.TotalSeconds == 5400
                && b3.EntertainmentSeconds == 1800
                && !b3.Apps.First(a => a.AppId == "beta").IsEntertainment
                && UsageReport.ResolveKind(b3.Apps.First(a => a.AppId == "beta"), rulesB3) == AppKind.Neutral
                && rulesB3.TryGetValue("beta", out var betaKind) && betaKind == AppKind.Neutral
                && betaRule is not null && betaRule.Kind == AppKind.Neutral,
                $"split={splitB3.WorkSeconds}/{splitB3.EntertainmentSeconds}/{splitB3.OtherSeconds} betaRule={betaRule?.Kind}");

            // 清掉 beta 规则 → 回记录时快照（旧口径：没标过按当时记下的，不按内置名单重算历史）
            await ruleRepo.ClearAsync("beta");
            var rulesB4 = await LoadRulesAsync(ruleRepo);
            var b4 = await usage.GetRangeAsync(bStart, bEnd);
            var splitB4 = UsageReport.SplitCategories(b4, rulesB4);
            C("TP-18 清掉 beta 规则后回到记录时快照（旧口径：不按内置名单重算历史）：beta 又算娱乐 → 娱乐 3600、其他 0、工作 1800；规则表里不再有 beta",
                splitB4.WorkSeconds == 1800 && splitB4.EntertainmentSeconds == 3600 && splitB4.OtherSeconds == 0
                && b4.EntertainmentSeconds == 3600
                && !rulesB4.ContainsKey("beta"),
                $"split={splitB4.WorkSeconds}/{splitB4.EntertainmentSeconds}/{splitB4.OtherSeconds} rules={string.Join(",", rulesB4.Keys)}");

            // =====================================================================
            // 五、排行纯函数：前 5 / 其余合并 / 零头 / 全部 <1 分钟 / 徽章（TP-19 ~ TP-23）
            // =====================================================================
            var rulesR = Rules(("a", AppKind.Work), ("b", AppKind.Entertainment), ("d", AppKind.Work), ("e", AppKind.Entertainment));
            var r1 = UsageReport.BuildRanking(
                FakeRange(3000, 0, 240,
                    App("a", 300), App("b", 240), App("c", 180), App("d", 120), App("e", 90), App("f", 45), App("g", 20)),
                rulesR);
            var topR1 = r1.Where(x => !x.IsRest).ToList();
            var restR1 = r1.LastOrDefault(x => x.IsRest);
            C("TP-19 排行结构：按用时降序前 5 名各一行（序号 1–5；细条按第 1 名归一 1.0/0.8/0.6/0.4/0.3）；第 6 名起 + 不到 1 分钟零头合并「其余 2 个应用 · 1 分钟」；零头不丢：前 5 共 930s + 其余 65s = 全部应用 995s，且 995 < 总时长 3000 → 排行只算屏幕前应用时长",
                topR1.Count == 5
                && topR1.Select(x => x.Name).SequenceEqual(new[] { "a", "b", "c", "d", "e" })
                && topR1.Select(x => x.Rank).SequenceEqual(new[] { 1, 2, 3, 4, 5 })
                && Math.Abs(topR1[0].Ratio - 1.0) < 1e-9
                && Math.Abs(topR1[1].Ratio - 0.8) < 1e-9
                && Math.Abs(topR1[2].Ratio - 0.6) < 1e-9
                && Math.Abs(topR1[4].Ratio - 0.3) < 1e-9
                && restR1 is not null && restR1.IsRest && restR1.Name == "其余 2 个应用 · 1 分钟"
                && restR1.Rank == 0 && restR1.Seconds == 65
                && topR1.Sum(x => x.Seconds) + restR1.Seconds == 995
                && 995 < 3000
                && topR1[0].DurationText == "5 分钟" && topR1[1].DurationText == "4 分钟" && topR1[4].DurationText == "1 分钟",
                $"top={topR1.Count} rest={restR1?.Name} sum={topR1.Sum(x => x.Seconds) + (restR1?.Seconds ?? 0)}");

            C("TP-20 排行徽章：工作/娱乐有标记（a=工作、b=娱乐、d=工作、e=娱乐），其他不标（c 无徽章）；汇总行无徽章、无时长列、无细条（IsRest）",
                topR1.First(x => x.Name == "a").BadgeText == "工作" && topR1.First(x => x.Name == "a").HasBadge
                && topR1.First(x => x.Name == "b").BadgeText == "娱乐" && topR1.First(x => x.Name == "b").HasBadge
                && topR1.First(x => x.Name == "c").BadgeText == "" && !topR1.First(x => x.Name == "c").HasBadge
                && topR1.First(x => x.Name == "d").BadgeText == "工作"
                && topR1.First(x => x.Name == "e").BadgeText == "娱乐"
                && restR1 is not null && restR1.BadgeText == "" && !restR1.HasBadge && !restR1.HasDuration
                && topR1[0].HasDuration,
                $"a={topR1.First(x => x.Name == "a").BadgeText} c='{topR1.First(x => x.Name == "c").BadgeText}' restBadge='{restR1?.BadgeText}'");

            var rAllShort = UsageReport.BuildRanking(FakeRange(100, 0, 0, App("x", 40), App("y", 20)), rulesR);
            var rTiny = UsageReport.BuildRanking(FakeRange(100, 0, 0, App("x", 40), App("y", 10)), rulesR);
            C("TP-21 全部应用都不到 1 分钟：不出前 5 名，但必须出「其余 2 个应用 · 1 分钟」（40+20=60s）——零碎时间不消失、整块不消失；合计不到 1 分钟写「不到 1 分钟」",
                rAllShort.Count == 1 && rAllShort[0].IsRest && rAllShort[0].Name == "其余 2 个应用 · 1 分钟"
                && rAllShort[0].Seconds == 60
                && rTiny.Count == 1 && rTiny[0].IsRest && rTiny[0].Name == "其余 2 个应用 · 不到 1 分钟"
                && rTiny[0].Seconds == 50,
                $"allShort={rAllShort.FirstOrDefault()?.Name}; tiny={rTiny.FirstOrDefault()?.Name}");

            var r6 = UsageReport.BuildRanking(
                FakeRange(2000, 0, 0, App("a", 300), App("b", 240), App("c", 180), App("d", 120), App("e", 90), App("f", 70)), rulesR);
            var r5 = UsageReport.BuildRanking(
                FakeRange(2000, 0, 0, App("a", 300), App("b", 240), App("c", 180), App("d", 120), App("e", 90)), rulesR);
            var r0 = UsageReport.BuildRanking(FakeRange(0, 0, 0), rulesR);
            C("TP-22 第 6 名起合并：6 个都 ≥1 分钟 → 前 5 + 「其余 1 个应用 · 1 分钟」（70s）；恰好 5 个 → 没有其余行；0 个应用 → 空排行",
                r6.Count == 6 && r6[5].IsRest && r6[5].Name == "其余 1 个应用 · 1 分钟" && r6[5].Seconds == 70
                && r5.Count == 5 && r5.All(x => !x.IsRest)
                && r0.Count == 0,
                $"r6={r6.Count} rest='{r6.LastOrDefault()?.Name}' r5={r5.Count} r0={r0.Count}");

            var rMix = UsageReport.BuildRanking(
                FakeRange(1000, 0, 0,
                    App("a", 300), App("s1", 50), App("b", 200), App("s2", 40), App("c", 90), App("d", 70), App("e", 65)),
                rulesR);
            C("TP-23 不到 1 分钟的零头不挤进前 5：300/50/200/40/90/70/65 → 前 5 = 300,200,90,70,65，其余 2 个（50+40=90s → 1 分钟）；若按原顺序截前 5 会把 s1/s2 当头部，这里证明先过滤 <60s 再取前 5",
                rMix.Count == 6
                && rMix.Take(5).Select(x => x.Name).SequenceEqual(new[] { "a", "b", "c", "d", "e" })
                && rMix[5].IsRest && rMix[5].Name == "其余 2 个应用 · 1 分钟" && rMix[5].Seconds == 90,
                $"top={string.Join(",", rMix.Take(5).Select(x => x.Name))} rest='{rMix.LastOrDefault()?.Name}'");

            // =====================================================================
            // 六、格式 / 占比 / 「其中任务计时」条件（TP-24 ~ TP-26）
            // =====================================================================
            C("TP-24 FormatDuration 口径：0 →「0 分钟」；30s →「不到 1 分钟」；42 分 →「42 分钟」；3 小时 12 分 →「3 小时 12 分」；整 3 小时 →「3 小时」",
                UsageReport.FormatDuration(0) == "0 分钟"
                && UsageReport.FormatDuration(-5) == "0 分钟"
                && UsageReport.FormatDuration(30) == "不到 1 分钟"
                && UsageReport.FormatDuration(42 * 60) == "42 分钟"
                && UsageReport.FormatDuration(3 * 3600 + 12 * 60) == "3 小时 12 分"
                && UsageReport.FormatDuration(3 * 3600) == "3 小时",
                $"{UsageReport.FormatDuration(42 * 60)} / {UsageReport.FormatDuration(3 * 3600 + 12 * 60)} / {UsageReport.FormatDuration(3 * 3600)}");

            C("TP-25 FormatPercent 口径（向下取整，沿用旧占比）：5400/11400 → 47%、2400/11400 → 21%、3600/11400 → 31%；非零但不足 1% →「不到 1%」；0 →「0%」；满格 →「100%」",
                UsageReport.FormatPercent(5400, 11400) == "47%"
                && UsageReport.FormatPercent(2400, 11400) == "21%"
                && UsageReport.FormatPercent(3600, 11400) == "31%"
                && UsageReport.FormatPercent(1, 1000) == "不到 1%"
                && UsageReport.FormatPercent(0, 11400) == "0%"
                && UsageReport.FormatPercent(11400, 11400) == "100%",
                $"{UsageReport.FormatPercent(5400, 11400)} / {UsageReport.FormatPercent(2400, 11400)} / {UsageReport.FormatPercent(3600, 11400)} / {UsageReport.FormatPercent(1, 1000)}");

            C("TP-26 「其中任务计时」仅当 WorkSeconds > 0 且 != AccountedSeconds：今天 5400 vs 11400 →「其中任务计时 1 小时 30 分」；相等（只有计时 1800/1800）或 0 → 不写；有计时但恰好等于总时长也不写",
                UsageReport.BuildTaskTimeNote(todayA) == "其中任务计时 1 小时 30 分"
                && UsageReport.BuildTaskTimeNote(onlyTimer) == ""
                && UsageReport.BuildTaskTimeNote(emptyDay) == ""
                && UsageReport.BuildTaskTimeNote(FakeRange(1800, 1800, 0)) == ""
                && UsageReport.BuildTaskTimeNote(FakeRange(1800, 0, 0)) == ""
                && UsageReport.BuildTaskTimeNote(FakeRange(1800, 900, 0)) == "其中任务计时 15 分钟",
                $"today='{UsageReport.BuildTaskTimeNote(todayA)}' onlyTimer='{UsageReport.BuildTaskTimeNote(onlyTimer)}'");
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }
}
