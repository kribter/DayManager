using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Common;
using DayManager.Core.Modules.Time;
using DayManager.Data.Modules.Time;

namespace DayManager.App.Modules.Time;

/// <summary>
/// 时间页的大脑（2026-12-23 轻做：今天 / 这周 两档）。
///
/// 【这一页要回答的问题，以及刻意没做的事】
/// 要回答的是"我的时间到底去哪了"。数字照实给，评价不给：只摆事实，不下结论，不给人打分。
/// 这轮只把「今天 / 这周」的总时长、分类、应用排行看回来，别的都不带。
///
/// 【为什么两档共用一套加载逻辑】
/// 只是区间不同。各写一套的话，切换档位时数字对不上，而没人能看出是哪一套错了。
/// 区间由 <see cref="UsageReport.PeriodRange"/> 按日界算：今天 = [今天日界, now)，
/// 这周 = [本周一 04:00, now)；数据层走按时刻取数的 UsageRepository 重载。
///
/// 【为什么纯计算不在这个类里】
/// 三段拆法、排行合并零头、占比、副行日期这些最容易写错的规则都在 Data 的
/// <see cref="UsageReport"/> 里（纯函数，冒烟直接真跑）；这里只管状态、命令、刷新与浮层。
/// </summary>
public partial class TimeViewModel : ObservableObject
{
    // 【文件地图】2026-12-23 轻做后按职责分三份：
    //   本文件                       —— 状态、命令、自动刷新、应用归类浮层
    //   TimeViewModel.Load.cs        —— 刷新与一次装载（取数 → 行 / 文案）
    //   TimeViewModel.Helpers.cs     —— 把纯函数结果映射成界面行（颜色 / 徽章 / 细条）
    // 三段拆法等纯计算在 Data 的 UsageReport（纯函数，冒烟可直接真跑）。

    private readonly UsageRepository _usage;
    private readonly AppRuleRepository _rules;

    /// <summary>「今天从几点算起」的唯一出处（全系统同一个日界；默认 0 点，用户可设到 4 点）。</summary>
    private readonly DayClock _clock;

    /// <summary>
    /// 自动刷新间隔。
    ///
    /// 【为什么是 20 秒，而不是跟着采集的 5 秒】
    /// 采集每 5 秒写一次库，但刷新一次要重新聚合一整段数据、再算一遍分类。
    /// 5 秒刷一次人眼也看不出差别，只是白白多跑几倍查询。
    /// 20 秒是"切完应用回头就能看见数字动了"和"别让电脑一直算"之间的平衡；
    /// 跨日界 / 跨周一时，也是最多 20 秒内自动跟到新的一天 / 新的一周。
    /// </summary>
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(20);

    /// <summary>同一时刻只允许一次刷新在跑（切档点快了、自动刷新撞上手动刷新都会撞车）。</summary>
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // 【为什么不是 readonly】页面离开要停、回来自动重启；只 Cancel 一次的话回不来了。
    private CancellationTokenSource _autoRefreshCts = new();
    private bool _autoRefreshStarted;

    /// <summary>上一次见到的"今天"（按日界）。用来发现跨过了日界 / 周一（见 FollowTodayIfFollowing）。</summary>
    private DateOnly _lastSeenToday;

    /// <summary>当前在用的规则（进程名 → 归类）。标记应用之后要按新规则重算，所以留一份。</summary>
    private Dictionary<string, AppKind> _kindByApp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 这段时间用过的应用（按用时降序，来自本次 range.Apps）。应用归类浮层按它列行：
    /// 用户点开浮层想知道"刚才那个 B 站到底算不算娱乐"，所以只列这段真的用过的，
    /// 不把没见过的应用或没用的旧规则混进来。
    /// </summary>
    private List<AppUsage> _appCatalog = new();

    public TimeViewModel(
        UsageRepository usage,
        AppRuleRepository rules,
        DayClock? clock = null)
    {
        _usage = usage;
        _rules = rules;

        // 日界：时间页的"今天"跟全系统同一个答案（用户设 4 点时，凌晨 1 点仍是昨天）。
        // 可空是因为冒烟/非 Windows 端可能没有注册它；没有就用日历日。
        _clock = clock ?? new DayClock();
        _lastSeenToday = _clock.Today;
    }

    // ================= 绑定集合 =================

    /// <summary>分类卡的三行（工作 / 娱乐 / 其他；占比为 0 的行不放进来）。</summary>
    public ObservableCollection<UsageCategoryRow> Categories { get; } = new();

    /// <summary>应用排行：前 5 名各一行 + 其余汇总一行。</summary>
    public ObservableCollection<AppUsageRow> Apps { get; } = new();

    /// <summary>应用归类浮层里"这段时间用过的应用"。</summary>
    public ObservableCollection<AppRuleRow> AppRules { get; } = new();

    // ================= 状态 =================

    /// <summary>当前档位。默认「今天」；每次进页也回「今天」（不记上次，见 ReturnToToday）。</summary>
    [ObservableProperty]
    public partial UsageSpan Span { get; set; } = UsageSpan.Today;

    /// <summary>总时长，例如「3 小时 12 分」；0 时是「0 分钟」。</summary>
    [ObservableProperty]
    public partial string TotalText { get; set; } = "0 分钟";

    /// <summary>总时长卡副行：今天 → 「12 月 23 日 周三」；这周 → 「本周 · 12 月 21 日至今」。</summary>
    [ObservableProperty]
    public partial string SubtitleText { get; set; } = string.Empty;

    /// <summary>「其中任务计时 X 分」；仅当任务计时 &gt; 0 且 ≠ 总时长时非空。</summary>
    [ObservableProperty]
    public partial string TaskTimeNoteText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasTaskTimeNote { get; set; }

    /// <summary>判空只看 AccountedSeconds == 0（屏幕前 ∪ 任务计时）：只计了时、没开电脑的日子不算空。</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

    [ObservableProperty]
    public partial bool HasCategories { get; set; }

    /// <summary>「其他」&gt; 0 时才显示那句解释。</summary>
    [ObservableProperty]
    public partial bool HasOther { get; set; }

    [ObservableProperty]
    public partial bool HasApps { get; set; }

    /// <summary>「应用归类」浮层是否打开。</summary>
    [ObservableProperty]
    public partial bool IsAppRulesOpen { get; set; }

    [ObservableProperty]
    public partial bool HasAppRules { get; set; }

    [ObservableProperty]
    public partial bool HasNoAppRules { get; set; } = true;

    /// <summary>档位按钮高亮（XAML 用 DataTrigger 绑这两个）。</summary>
    public bool IsToday => Span == UsageSpan.Today;

    public bool IsWeek => Span == UsageSpan.Week;

    // ================= 自动刷新 =================

    /// <summary>
    /// 开始自动刷新（幂等，重复调用没有副作用）。
    ///
    /// 【为什么必须自己定时，不能只靠 OnAppearing】
    /// Shell 切 Tab 时**并不保证**触发 `OnAppearing`（M6 就栽过一次：
    /// 改完数据切回列表页还是旧的）。而采集是后台一直在跑的——
    /// 人停在时间页上什么都不点，数字也该自己长起来。
    /// 靠"什么时候会变"的约定去猜，不如定时重查：
    /// 一个人用的数据量，多查一次不值得省。
    /// </summary>
    public void StartAutoRefresh()
    {
        if (_autoRefreshStarted)
        {
            return;
        }

        _autoRefreshStarted = true;

        // 停过的那次 CTS 已经取消，重开一个（见 StopAutoRefresh）。
        if (_autoRefreshCts.IsCancellationRequested)
        {
            _autoRefreshCts = new CancellationTokenSource();
        }

        _ = Task.Run(async () =>
        {
            while (!_autoRefreshCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(AutoRefreshInterval, _autoRefreshCts.Token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }

                // 【为什么整个刷新都要切回主线程，而不是只把"改属性"那几行切过去】
                // 这里曾经直接在后台线程跑 RefreshAsync，结果界面纹丝不动：
                // MAUI 的 ObservableCollection 和绑定属性只能由 UI 线程改，
                // 后台线程改集合要么不渲染、要么当场抛异常——
                // 而 quiet 模式又把异常吞了（"自动刷新失败不该弹框"是对的），
                // 于是每次刷新都在无声地失败，看日志才找得到。
                // 顺带的取舍：把查库也放进主线程。单人用的 SQLite 查询是毫秒级，
                // 20 秒一次，不值得为它把"取数"和"上屏"拆成两半各管各的线程。
                try
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        // 跨过日界 / 周一那一刻：两档都只指"当前"，刷新里用新的 now 现算区间，
                        // 就会自动跟到新的一天 / 新的一周。这里先把日界变化记下来。
                        FollowTodayIfFollowing();
                        return RefreshAsync(quiet: true);
                    });
                }
                catch (Exception ex)
                {
                    // 调度本身失败（理论上只有线程模型被破坏才会走到这）也落日志，
                    // 别再让一次刷新无声无息地消失。
                    CrashLogger.Write("时间页自动刷新调度失败", ex);
                }
            }
        });
    }

    /// <summary>
    /// 发现跨过了日界（也覆盖跨周一）：只记录"上次见到的今天"变了没有。
    ///
    /// 【和旧 FollowTodayIfFollowing 的区别】
    /// 旧页面能翻到过去某天，所以跨零点时要判断"他是不是本来就在看今天"，别把翻的页吃掉。
    /// 现在两档都是"当前"（没有翻历史），区间和副行每次刷新都用新的 now / 日界现算，
    /// 跨日界、跨周一自动跟上，不存在需要保留的锚点。
    /// </summary>
    private bool FollowTodayIfFollowing()
    {
        var today = _clock.Today;
        if (today == _lastSeenToday)
        {
            return false;
        }

        _lastSeenToday = today;
        return true;
    }

    /// <summary>
    /// 停止自动刷新（页面离开时调）。
    ///
    /// 【为什么现在真的会调】以前这里是死代码：页面和程序一样长命，
    /// 但 Shell 切走之后这个定时器还在每 20 秒查一次库。
    /// 页面回来时 <see cref="StartAutoRefresh"/> 会重新起一轮。
    /// </summary>
    public void StopAutoRefresh()
    {
        _autoRefreshCts.Cancel();
        _autoRefreshStarted = false;
    }

    /// <summary>
    /// 每次进页默认看「今天」（不记上次选的档）。
    /// 只切档、不刷新；OnAppearing 紧接着会 Load 一次，避免连查两遍库。
    /// </summary>
    public void ReturnToToday()
    {
        if (Span == UsageSpan.Today)
        {
            return;
        }

        Span = UsageSpan.Today;
        OnPropertyChanged(nameof(IsToday));
        OnPropertyChanged(nameof(IsWeek));
    }

    // ================= 命令 =================

    /// <summary>切「今天 / 这周」：切完立即刷新（不沿用旧档的数据）。</summary>
    [RelayCommand]
    private async Task SetSpan(string span)
    {
        if (!Enum.TryParse<UsageSpan>(span, out var parsed) || parsed == Span)
        {
            return;
        }

        Span = parsed;
        OnPropertyChanged(nameof(IsToday));
        OnPropertyChanged(nameof(IsWeek));
        await RefreshAsync(quiet: false);
    }

    [RelayCommand]
    private async Task LoadAsync() => await RefreshAsync(quiet: false);

    /// <summary>
    /// 打开「应用归类」浮层。
    ///
    /// 【为什么改分类只在这一层】
    /// 2026-12-15 UI 瘦身之前，应用行里还有一个「标记」按钮；它和这里重复，
    /// 又把每一行都撑得很高，所以删了。现在这里是唯一的入口。
    /// 2026-12-23 轻做后只列"这段时间用过的应用"（按用时降序，带时长），每个三选一：
    /// 工作 / 娱乐 / 其他；「其他」就是不算工作也不算娱乐。
    /// </summary>
    [RelayCommand]
    private async Task OpenAppRulesAsync()
    {
        // 规则表一个应用一行，几十条顶天了；每次打开重读一遍，换来"刚改完立刻是对的"。
        _kindByApp = (await _rules.GetAllAsync())
            .ToDictionary(x => x.AppId, x => x.Kind, StringComparer.OrdinalIgnoreCase);
        RebuildAppRules(_kindByApp);
        IsAppRulesOpen = true;
    }

    [RelayCommand]
    private void CloseAppRules() => IsAppRulesOpen = false;

    [RelayCommand]
    private Task SetAppWorkAsync(AppRuleRow row) => SetAppKindFromListAsync(row, AppKind.Work);

    [RelayCommand]
    private Task SetAppEntertainmentAsync(AppRuleRow row) =>
        SetAppKindFromListAsync(row, AppKind.Entertainment);

    /// <summary>
    /// 「其他」= 不算工作也不算娱乐（= 旧「不算」/ Neutral）。
    ///
    /// 【为什么写 Neutral 而不是删规则】
    /// 三选一里的「其他」是用户明确表了态：它是"其他"这一类的归属，要压过内置名单和快照，
    /// 且对全部历史生效。删规则会退回"没表态、按名单猜"——三选一里没有那个选项。
    /// </summary>
    [RelayCommand]
    private Task SetAppOtherAsync(AppRuleRow row) => SetAppKindFromListAsync(row, AppKind.Neutral);

    private async Task SetAppKindFromListAsync(AppRuleRow row, AppKind kind)
    {
        if (row is null || row.Kind == kind)
        {
            // 高亮的那个就是当前生效的分类：再点一次不写库。
            // （也避免把"没标过、按快照算娱乐"的历史会话因为一次重复点击改成另一套口径。）
            return;
        }

        try
        {
            // 对全部历史生效：规则写进 app_rules，UsageRepository 每次汇总都先查它。
            await _rules.SetKindAsync(row.AppId, row.Name, kind);

            // 立即重算这一页（分类、排行徽章、时长都跟着变）；浮层开着时 LoadCore 会顺手重列，
            // 选中态跟着落到新分类上。顺序有讲究：先写规则 → 再重算，不能反过来。
            await LoadCoreAsync(quiet: true);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 按当前生效的归类重列浮层：这段用过的应用（按用时降序），每个给出
    /// 生效 Kind 与是否手动标过（Marked）。
    ///
    /// 【高亮为什么看 Kind 而不是 Marked】
    /// 三选一里没有"跟随名单"这一项：没标过的应用现在也归在 工作 / 娱乐 / 其他 某一类里
    /// （按名单 / 记录时快照），高亮必须等于它此刻真正被算进去的那一类，
    /// 才和分类卡、排行徽章对得上。
    /// </summary>
    private void RebuildAppRules(IReadOnlyDictionary<string, AppKind> rules)
    {
        AppRules.Clear();

        foreach (var app in _appCatalog)
        {
            if (string.IsNullOrEmpty(app.AppId))
            {
                continue;
            }

            var kind = UsageReport.ResolveKind(app, rules);
            AppKind? ownMark = rules.TryGetValue(app.AppId, out var marked) ? marked : null;
            AppRules.Add(new AppRuleRow(
                app.AppId,
                app.DisplayName,
                UsageReport.FormatDuration(app.Seconds),
                kind,
                ownMark));
        }

        HasAppRules = AppRules.Count > 0;
        HasNoAppRules = !HasAppRules;
    }
}

/// <summary>
/// 分类卡里的一行（工作 / 娱乐 / 其他）。
/// Ratio 是该段 / 总时长（细横条满格 = 100%）；Color 沿用旧分类三段的颜色。
/// </summary>
public record UsageCategoryRow(string Label, string DurationText, string PercentText, double Ratio, Color Color);

/// <summary>
/// 应用排行里的一行。
///
/// 【为什么 Ratio 是按第一名归一，不是按总时长】
/// 按总时长归一的话，前几名加起来如果是总时长的七成，
/// 所有条都会被压到很短，粗细差别看不出来——那就失去了"扫一眼"的作用。
/// 汇总行（"其余 N 个应用 · X 分钟"）没有序号、时长列、徽章和细条。
/// </summary>
public record AppUsageRow(
    string AppId,
    string Name,
    string DurationText,
    double Ratio,
    AppKind Kind,
    int Rank,
    bool IsRest)
{
    /// <summary>
    /// 徽章颜色和分类里"工作 / 娱乐"那两段一致，不跟主色走：
    /// 否则深色主题下会出现"分类里是钢蓝、徽章是浅蓝"。
    /// </summary>
    private static readonly Color WorkColor = Color.FromArgb("#3F6FB5");

    private static readonly Color EntertainmentColor = Color.FromArgb("#E3A857");

    public string RankText => IsRest ? string.Empty : Rank.ToString();

    public string BadgeText => IsRest
        ? string.Empty
        : Kind switch
        {
            AppKind.Entertainment => "娱乐",
            AppKind.Work => "工作",
            _ => string.Empty
        };

    public bool HasBadge => BadgeText.Length > 0;

    public bool HasDuration => !IsRest;

    public bool HasBar => !IsRest;

    /// <summary>汇总行只有一行字，给矮一点；普通行留出细条的位置。行高写死不抖。</summary>
    public double RowHeight => IsRest ? 24 : 32;

    /// <summary>徽章文字和描边用这个色。</summary>
    public Color BadgeColor => Kind switch
    {
        AppKind.Work => WorkColor,
        AppKind.Entertainment => EntertainmentColor,
        _ => Colors.Gray
    };

    /// <summary>徽章描边要 Brush（不依赖框架的隐式转换）。</summary>
    public Brush BadgeBrush => new SolidColorBrush(BadgeColor);
}

/// <summary>
/// 「应用归类」浮层里的一行：这段时间用过的一个应用，现在算什么。
///
/// 【高亮为什么看 Kind】
/// 三选一没有"跟随名单"这一项：没手动标过的应用也按名单 / 快照归进三类之一，
/// 高亮就是它现在真正被计入的那一类（与分类卡 / 排行徽章同一口径）。
/// <paramref name="Marked"/> 保留"是否手动标过"（null = 没标过、按快照），便于之后排查；
/// 界面与判定都不再需要旧的「跟随名单」按钮。
/// </summary>
public record AppRuleRow(string AppId, string Name, string DurationText, AppKind Kind, AppKind? Marked)
{
    public bool IsWork => Kind == AppKind.Work;

    public bool IsEntertainment => Kind == AppKind.Entertainment;

    /// <summary>「其他」：不算工作也不算娱乐（旧 Neutral）。</summary>
    public bool IsOther => Kind == AppKind.Neutral;
}
