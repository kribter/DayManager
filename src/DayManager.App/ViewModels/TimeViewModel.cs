using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Planning;
using DayManager.Core.Profile;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>时间页看的是哪一段。</summary>
public enum UsageSpan
{
    Day,
    Week,
    Month,
    Year
}

/// <summary>
/// 时间页的大脑：使用统计。
///
/// 【这一页要回答的问题，以及刻意没做的事】
/// 要回答的是"我的时间到底去哪了"，顺带让人看到自己几点最在状态。
/// 刻意没做排行榜式的比较、没有"你比昨天差"这类文案——
/// 这个软件的用户是来对抗逃避的，不是来被一个统计页面再骂一遍的。
/// 所以：数字照实给，评价不给。
///
/// 【为什么四个跨度共用一套加载逻辑】
/// 只是区间长短不同。各写一套的话，切换跨度时数字对不上（日视图 3 小时、
/// 周视图里那天 2.5 小时），而没人能看出是哪一套错了。见 UsageRepository.GetRangeAsync。
/// </summary>
public partial class TimeViewModel : ObservableObject
{
    // 【文件地图】2026-12-02 拆分（这个类一度 1623 行）：
    //   本文件                       —— 状态、命令、装载与刷新
    //   TimeViewModel.Helpers.cs     —— 区间与标题 / 柱状图 / 应用排行 / 格式化
    //   TimeViewModel.Donut.cs       —— 环图分段（工作 / 娱乐 / 其他的拆法）
    // 分部类不改调用点，只是为了「改哪一块就开哪个文件」。


    private readonly UsageRepository _usage;
    private readonly PolicyRepository _policy;
    private readonly AppRuleRepository _rules;

    /// <summary>
    /// 干预引擎。**可空**：它依赖采集器和系统通知，而这两样只有 Windows 端有。
    /// Android 早期还没有这一块，构造时注入 null，界面上的设置区就不显示。
    ///
    /// 【为什么不抽一个接口出来】
    /// 这一页只用到它的两样东西：一句话状态、一个"发测试通知"的按钮。
    /// 为一个只读属性 + 一个按钮抽接口，多出来的抽象比省下的代码还多。
    /// 等 Android 真的要做时再抽，那时才知道两边共同的部分到底是什么。
    /// </summary>
    private readonly InterventionService? _intervention;

    /// <summary>
    /// AI 主动开口。可空：它要连后端和模型，Android 端早期没有。
    /// 为 null 时这一块设置不显示。
    ///
    /// 【为什么它留在时间页而没搬进设置页】
    /// 它有心跳，还带着"现在让它说一句"——是每天会瞄一眼的东西，
    /// 不是"填一次就忘"的设置。
    /// </summary>
    private readonly ProactiveNudgeService? _proactive;

    /// <summary>「今天从几点算起」的唯一出处（2026-12-05 统一日界）。</summary>
    private readonly DayClock _clock;

    /// <summary>
    /// 自动刷新间隔。
    ///
    /// 【为什么是 20 秒，而不是跟着采集的 5 秒】
    /// 采集每 5 秒写一次库，但刷新一次要重新聚合一整天的数据、再按小时摊一遍。
    /// 5 秒刷一次人眼也看不出差别，只是白白多跑几倍查询。
    /// 20 秒是"切完应用回头就能看见数字动了"和"别让电脑一直算"之间的平衡。
    /// </summary>
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(20);

    /// <summary>同一时刻只允许一次刷新在跑（翻页点快了、自动刷新撞上手动刷新都会撞车）。</summary>
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // 【为什么不是 readonly】页面离开要停、回来自动重启；只 Cancel 一次的话回不来了。
    private CancellationTokenSource _autoRefreshCts = new();
    private bool _autoRefreshStarted;

    /// <summary>当前看的是哪一天。周/月/年都从它推出来。</summary>
    private DateOnly _anchor;

    /// <summary>上一次见到的"今天"。用来发现跨越了日界（见 FollowTodayIfFollowing）。</summary>
    private DateOnly _lastSeenToday;

    public TimeViewModel(
        UsageRepository usage,
        PolicyRepository policy,
        AppRuleRepository rules,
        InterventionService? intervention = null,
        ProactiveNudgeService? proactive = null,
        DayClock? clock = null)
    {
        _usage = usage;
        _policy = policy;
        _rules = rules;
        _intervention = intervention;
        _proactive = proactive;

        // 日界：时间页的"今天"跟全系统同一个答案（用户设 4 点时，凌晨 1 点仍是昨天）。
        // 可空是因为冒烟/非 Windows 端可能没有注册它；没有就用日历日。
        _clock = clock ?? new DayClock();
        _anchor = _clock.Today;
        _lastSeenToday = _anchor;

        if (_proactive is not null)
        {
            // 服务那边状态一变就同步过来。它是定时跑的，
            // 平时完全静默——界面上没有这句话，用户没法区分"还没到点儿"和"坏了"。
            _proactive.StatusChanged += () =>
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    ProactiveStatusText = _proactive.StatusText;
                    OnPropertyChanged(nameof(ProactiveStatusText));
                });
        }
    }

    /// <summary>当前在用的规则（进程名 → 归类）。标记应用之后要重查一次列表，所以留一份。</summary>
    private Dictionary<string, AppKind> _kindByApp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 这段时间用过的应用（进程名 + 显示名，按用时降序）。
    ///
    /// 【为什么要留这一份】
    /// 「应用名单」浮层要把"这段时间真的用过的"排在前面——用户点开它是想知道
    /// "刚才那个 B 站到底算不算娱乐"，而不是先翻一遍全库的规则表。
    /// 只在内存里留名字，不留时长，避免和 Apps 那份显示数据产生两个真值。
    /// </summary>
    private List<(string AppId, string Name)> _appCatalog = new();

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

        // 干预设置从库里读一次。放在这里而不是构造里：
        // 构造函数里不能 await，而用 _ = 硬起一个任务又会让"界面已经能点、设置还没到"中间那一下闪烁。
        _ = LoadPolicyAsync();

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
                        // 跨过日界那一刻：本来在看"今天"的，就跟着翻到新的一天。
                        // 手动翻到旧日期的不要强拉（那是他主动在回看）。
                        FollowTodayIfFollowing();
                        return RefreshAsync(quiet: true);
                    });
                }
                catch (Exception ex)
                {
                    // 调度本身失败（理论上只有线程模型被破坏才会走到这）也落日志，
                    // 别再让一次刷新无声无息地消失。
                    Services.CrashLogger.Write("时间页自动刷新调度失败", ex);
                }
            }
        });
    }

    /// <summary>
    /// 跨过日界时把锚点翻到新的一天——只对"本来就在看今天"的人生效。
    ///
    /// 【为什么不能直接把 _anchor 设成今天】他可能正翻到上周某天看历史；
    /// 跨零点时把他弹回今天，等于"我翻的页被吃掉"。
    /// </summary>
    private void FollowTodayIfFollowing()
    {
        var today = _clock.Today;

        if (today == _lastSeenToday)
        {
            return;
        }

        var wasOnToday = _anchor == _lastSeenToday;
        _lastSeenToday = today;

        if (wasOnToday && Span == UsageSpan.Day)
        {
            _anchor = today;
        }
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
    /// 当前显示用的应用名单（「应用名单」浮层的内容）。
    /// </summary>
    public ObservableCollection<AppRuleRow> AppRules { get; } = new();

    /// <summary>
    /// 环图里有没有"其他"那一段。
    ///
    /// 【为什么要有这个标记】"其他"是最容易被误解的一格：
    /// 用户会问"我这一小时三十八分的其他到底是什么"。有这一段时下面补一句说明，
    /// 没有就别占位置。
    /// </summary>
    [ObservableProperty]
    public partial bool HasOtherSegment { get; set; }

    /// <summary>「应用名单」浮层是否打开。</summary>
    [ObservableProperty]
    public partial bool IsAppRulesOpen { get; set; }

    [ObservableProperty]
    public partial bool HasAppRules { get; set; }

    [ObservableProperty]
    public partial bool HasNoAppRules { get; set; } = true;

    [ObservableProperty]
    public partial UsageSpan Span { get; set; } = UsageSpan.Day;

    [ObservableProperty]
    public partial string RangeTitle { get; set; } = string.Empty;

    /// <summary>总时长，例如「3 小时 12 分」。</summary>
    [ObservableProperty]
    public partial string TotalText { get; set; } = "0 分钟";

    /// <summary>副标题：记录了几段、从几点到几点。</summary>
    [ObservableProperty]
    public partial string NoteText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EntertainmentText { get; set; } = string.Empty;

    /// <summary>
    /// 娱乐时长是否展开。
    ///
    /// 【为什么默认收起来】
    /// 回顾界面的第一原则是正反馈优先（需求 2.9）。
    /// 一进来就把"你今天刷了两小时"摆在最显眼的位置，
    /// 结果是人不敢打开这一页——而不看的统计等于没做。
    /// 想看的人点一下就在，不用藏得更深。
    /// </summary>
    [ObservableProperty]
    public partial bool IsEntertainmentShown { get; set; } = true;

    /// <summary>折叠按钮上的字。展开后才看得见具体数字。</summary>
    public string EntertainmentToggleText => IsEntertainmentShown ? "收起" : "看看娱乐时长";

    partial void OnIsEntertainmentShownChanged(bool value) =>
        OnPropertyChanged(nameof(EntertainmentToggleText));

    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

    [ObservableProperty]
    public partial bool HasApps { get; set; }

    /// <summary>时间分配环图的分段（工作/娱乐/其他）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DonutSegment> DonutSegments { get; set; } = Array.Empty<DonutSegment>();

    // ================= 干预设置（M9） =================

    /// <summary>
    /// 干预引擎本身，直接暴露给界面绑它的状态文字。
    ///
    /// 【为什么把服务对象直接摆出来，而不是每个字段都抄一份到 ViewModel】
    /// 引擎每 60 秒会自己改 StatusText。抄一份就得订阅事件、切线程、再赋值，
    /// 抄三行代码换来的只是"ViewModel 里看起来干净一点"。
    /// 而状态文字本来就是"引擎此刻在想什么"，直接绑过去，说的和做的永远一致。
    /// </summary>
    public InterventionService? Intervention => _intervention;

    /// <summary>娱乐超时提醒开没开。</summary>
    [ObservableProperty]
    public partial bool IsReminderOn { get; set; } = true;

    /// <summary>连续用多久开始提醒（分钟）。</summary>
    [ObservableProperty]
    public partial int ThresholdMinutes { get; set; } = 30;

    public string ThresholdText => $"连续用同一个娱乐应用超过 {ThresholdMinutes} 分钟，弹一条系统通知";

    /// <summary>AI 主动开口开没开。</summary>
    [ObservableProperty]
    public partial bool IsProactiveOn { get; set; } = true;

    /// <summary>它在想什么 / 最近说过什么。</summary>
    [ObservableProperty]
    public partial string ProactiveStatusText { get; set; } = "还没检查过";

    /// <summary>这一块只在有这个能力时显示（要能通知 + 能连后端）。</summary>
    public bool HasProactive => _proactive is not null;

    /// <summary>
    /// 四种场合、各自什么时候会说话。写死在这里，因为它就是当前的规则本身。
    /// </summary>
    public string ProactiveRuleText =>
        "早晨（8–11 点首次启动）说今天的计划；有开始时间的日程提前 10 分钟提醒；"
        + "21 点后说一句晚间总结；连着三天完成率不到三成时会来谈一次。"
        + "同一种一天只说一次，两次之间至少隔一小时。";

    /// <summary>
    /// 现在就让 AI 说一句。
    ///
    /// 【为什么要有这个按钮】
    /// 否则只能干等到晚上九点才知道它到底说得好不好。
    /// 一个"能不能用"的问题如果需要等十二小时才能验证，那就等于没法验证。
    ///
    /// 【为什么不算"今天说过了"】
    /// 它是测试，不该把今天真正的那次开口顶掉。
    /// </summary>
    [RelayCommand]
    private async Task TestProactiveAsync()
    {
        if (_proactive is null)
        {
            return;
        }

        ProactiveStatusText = "正在让 AI 想一句……";

        try
        {
            // 按当前时刻挑一个场合：不指定就不会挑，而挑出来的才接近真实效果。
            var kind = DateTime.Now.Hour is >= 8 and < 11
                ? DayManager.Core.Proactive.ProactiveKind.Morning
                : DateTime.Now.Hour >= 21
                    ? DayManager.Core.Proactive.ProactiveKind.Evening
                    : DayManager.Core.Proactive.ProactiveKind.LowRate;

            var text = await _proactive.SpeakNowAsync(kind, markAsFired: false);

            ProactiveStatusText = string.IsNullOrWhiteSpace(text)
                ? _proactive.StatusText
                : $"说了：{text}";
        }
        catch (Exception ex)
        {
            CrashLogger.Write("试一句主动开口", ex);
            ProactiveStatusText = $"没说出来：{ex.Message}";
        }
    }

    /// <summary>阈值档位的选中态。和顶部日/周/月/年那组按钮用的是同一套高亮做法。</summary>
    public bool IsThreshold15 => ThresholdMinutes == 15;

    public bool IsThreshold30 => ThresholdMinutes == 30;

    public bool IsThreshold45 => ThresholdMinutes == 45;

    public bool IsThreshold60 => ThresholdMinutes == 60;

    /// <summary>时间页上有干预设置区的前提：这个平台注册了干预引擎。</summary>
    public bool HasIntervention => _intervention is not null;

    // ==================== 打开设置页 ====================

    /// <summary>
    /// 去设置页（外观、AI 怎么说话、AI 密钥、开机与托盘）。
    ///
    /// 【为什么这些原来在这一页，现在搬走了】
    /// 它们跟"我的时间去了哪"毫无关系，却占着这一页一大半的高度——
    /// 每天想看今天的时长，得先滚过密钥输入框和一堆开关。
    /// 详见 SettingsViewModel 的说明。
    ///
    /// 【为什么这里不再要有入口】
    /// 时间页底部那张「设置 >」卡片已经换成窗口右上角的齿轮了，
    /// 命令留着不删只是为了防止将来有别的页面还要跳过去；界面上没有它在的位置了。
    /// </summary>
    [RelayCommand]
    private async Task OpenSettingsAsync() => await Shell.Current.GoToAsync("SettingsPage");

    /// <summary>
    /// 正在把库里的值写进界面。
    ///
    /// 【为什么需要它】
    /// 开关是双向绑定：读库赋值时也会触发"值变了 → 保存"，于是刚读完就原样写回去一遍。
    /// 更糟的是自动刷新每 20 秒可能来一次，等于每 20 秒往库里写一行。
    /// 用一个标志把"这是加载"和"这是用户点的"分开，是处理双向绑定最简单可靠的办法。
    /// </summary>
    private bool _suppressPolicySave;

    /// <summary>干预设置只从库里读一次，之后由用户操作和引擎状态接管。</summary>
    private bool _policyLoaded;

    partial void OnIsReminderOnChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.InterventionEnabled, value ? "true" : "false");
    }

    partial void OnIsProactiveOnChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.ProactiveEnabled, value ? "true" : "false");
    }

    partial void OnThresholdMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(ThresholdText));
        OnPropertyChanged(nameof(IsThreshold15));
        OnPropertyChanged(nameof(IsThreshold30));
        OnPropertyChanged(nameof(IsThreshold45));
        OnPropertyChanged(nameof(IsThreshold60));

        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.ThresholdMinutes, value.ToString());
    }

    private async Task SavePolicyAsync(string key, string value)
    {
        try
        {
            // Source 写 User：需求 2.7 定了用户手动改过的参数 AI 不得再自动覆盖。
            await _policy.SetAsync(key, value, PolicySource.User);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("保存干预设置", ex);
        }
    }

    /// <summary>从库里读一次干预设置。</summary>
    private async Task LoadPolicyAsync()
    {
        if (_policyLoaded)
        {
            return;
        }

        _policyLoaded = true;

        try
        {
            var enabled = await _policy.GetBoolAsync(PolicyKeys.InterventionEnabled, true);
            var threshold = await _policy.GetIntAsync(PolicyKeys.ThresholdMinutes, 30);
            var proactive = await _policy.GetBoolAsync(PolicyKeys.ProactiveEnabled, true);

            _suppressPolicySave = true;
            IsReminderOn = enabled;
            ThresholdMinutes = threshold;
            IsProactiveOn = proactive;
            _suppressPolicySave = false;

            if (_proactive is not null)
            {
                ProactiveStatusText = _proactive.StatusText;
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取干预设置", ex);
        }
    }

    /// <summary>点阈值档位。</summary>
    [RelayCommand]
    private void SetThreshold(string raw)
    {
        if (int.TryParse(raw, out var minutes) && minutes > 0 && minutes != ThresholdMinutes)
        {
            ThresholdMinutes = minutes;
        }
    }

    /// <summary>
    /// 打开「应用名单」浮层。
    ///
    /// 【为什么还要有这一层，明明每行都能"标记"】
    /// 行内那个按钮是"看的时候顺手改一个"；而"我把什么算成了娱乐"是个全局问题——
    /// 用户需要能一次看到整份名单，知道自己标过哪些、还漏了哪些。
    /// 只在行内标记的话，三个月前标错的那一条（今天恰好没用）就永远看不见了。
    /// </summary>
    [RelayCommand]
    private async Task OpenAppRulesAsync()
    {
        await ReloadAppRulesAsync();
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
    /// 「不算」：用户明确说这个应用不参与娱乐统计（也不计工作）。
    ///
    /// 【和「跟随名单」的区别（2026-12-05 定）】
    /// 写进去的都是某种状态，但含义完全不同：
    ///   - 不算 → 落一条 Neutral 规则，**不再问内置名单**；
    ///   - 跟随名单 → 删掉规则，回到"没见过这个应用"的状态，由内置名单猜。
    /// 以前两者在判定里被抹平，于是「清空」既不能表达"别管它"，也说不清自己是什么。
    /// </summary>
    [RelayCommand]
    private Task SetAppNotCountedAsync(AppRuleRow row) => SetAppKindFromListAsync(row, AppKind.Neutral);

    /// <summary>「跟随名单」：删掉手动规则，回到按内置名单猜。</summary>
    [RelayCommand]
    private async Task SetAppFollowListAsync(AppRuleRow row)
    {
        if (row is null || row.Marked is null)
        {
            return;
        }

        try
        {
            await _rules.ClearAsync(row.AppId);
            await LoadCoreAsync(quiet: true);
            await ReloadAppRulesAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    private async Task SetAppKindFromListAsync(AppRuleRow row, AppKind kind)
    {
        if (row is null || row.Marked == kind)
        {
            return;
        }

        try
        {
            await _rules.SetKindAsync(row.AppId, row.Name, kind);

            // 顺序有讲究：先重算这一页（环图、娱乐时长、行徽章都跟着变），
            // 再刷名单。反过来的话，名单会按旧规则重算一遍，闪一下才变。
            await LoadCoreAsync(quiet: true);
            await ReloadAppRulesAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 重新拼一份名单：这段时间用过的应用排前面，其余标过的应用按名字排在后面。
    ///
    /// 【为什么两段都要】
    /// 只列用过的：三个月前标成娱乐的应用今天没开，用户就找不到它、也改不回来。
    /// 只列规则的：新装的软件从没标过，而这恰恰是最需要现在标的那一类。
    /// </summary>
    private async Task ReloadAppRulesAsync()
    {
        AppRules.Clear();

        var rules = await _rules.GetAllAsync();
        var marked = rules.ToDictionary(x => x.AppId, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (appId, name) in _appCatalog)
        {
            if (string.IsNullOrEmpty(appId))
            {
                continue;
            }

            // 没标过的应用也要显示，而且给出内置名单当前的判法——
            // "B 站现在算娱乐"这件事本来就该在名单里看得见，而不是只体现在环图上。
            var kind = ResolveKindByName(appId, _kindByApp);
            var ownMark = marked.TryGetValue(appId, out var r) ? r.Kind : (AppKind?)null;
            AppRules.Add(new AppRuleRow(appId, name, kind, ownMark));
            seen.Add(appId);
        }

        foreach (var rule in rules
                     .Where(r => !seen.Contains(r.AppId))
                     .OrderBy(r => r.AppName, StringComparer.CurrentCulture))
        {
            AppRules.Add(new AppRuleRow(
                rule.AppId, rule.AppName, rule.Kind, rule.Kind));
        }

        HasAppRules = AppRules.Count > 0;
        HasNoAppRules = !HasAppRules;
    }

    /// <summary>
    /// 把一个应用标成娱乐 / 工作 / 不标记。
    ///
    /// 【为什么这个入口必须在这儿，而不是只在对话里让 AI 改】
    /// 看到"B 站 1 小时 20 分"这一刻，才最可能想起"对了，这个得管一下"。
    /// 要他去对话页描述"把 B 站标成娱乐"，是把一个两次点击的动作变成一次输入。
    /// </summary>
    [RelayCommand]
    private async Task MarkAppAsync(AppUsageRow row)
    {
        if (row is null || !row.CanMark)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var choice = await page.DisplayActionSheetAsync(
            row.Name, "取消", null, "算娱乐", "算工作", "不标记");

        AppKind? kind = choice switch
        {
            "算娱乐" => AppKind.Entertainment,
            "算工作" => AppKind.Work,
            "不标记" => AppKind.Neutral,
            _ => null
        };

        if (kind is null)
        {
            return;
        }

        try
        {
            await _rules.SetKindAsync(row.AppId, row.Name, kind.Value);

            // 重算一次这一页：徽章和娱乐时长都要跟着变。
            await LoadCoreAsync(quiet: true);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 发一条测试通知。
    ///
    /// 【为什么这个按钮值得摆出来】
    /// 系统通知能不能显示，取决于 Windows 的通知总开关、专注助手、以及应用有没有被静音。
    /// 这些都发生在程序外面——程序自己不弹一次，永远不知道自己是不是被系统吞了。
    /// 没有它，"为什么一条提醒都没有"要从三四个方向一个个排除。
    /// </summary>
    [RelayCommand]
    private async Task SendTestNoticeAsync()
    {
        if (_intervention?.SendTestNotice() == true)
        {
            return;
        }

        var page = CurrentPage;
        if (page is not null)
        {
            await page.DisplayAlertAsync(
                "没发出去",
                "系统通知被拦住了。到 Windows 设置 → 系统 → 通知里看看 DayManager 是不是被关掉或静音了。",
                "好");
        }
    }

    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

    [ObservableProperty]
    public partial bool CanGoNext { get; set; }

    /// <summary>柱状图的说明文字（"按小时"/"按天"/"按月"）。</summary>
    [ObservableProperty]
    public partial string ChartCaption { get; set; } = string.Empty;

    /// <summary>柱子数据。界面拿到它之后要重画，见 TimePage.xaml.cs。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<BarItem> Bars { get; set; } = Array.Empty<BarItem>();

    /// <summary>四个跨度按钮的高亮状态。XAML 用 DataTrigger 绑它们。</summary>
    public bool IsDay => Span == UsageSpan.Day;
    public bool IsWeek => Span == UsageSpan.Week;
    public bool IsMonth => Span == UsageSpan.Month;
    public bool IsYear => Span == UsageSpan.Year;

    [RelayCommand]
    private void SetSpan(string span)
    {
        if (!Enum.TryParse<UsageSpan>(span, out var parsed) || parsed == Span)
        {
            return;
        }

        Span = parsed;

        // 切换跨度时不改"看的是哪一天"：从"10月27日"切到"周"应该落在本周，
        // 而不是跳回今天。这个行为符合"我现在在看 27 号"的心理模型。
        _ = RefreshAsync(quiet: false);
    }

    [RelayCommand]
    private async Task PrevAsync()
    {
        _anchor = Span switch
        {
            UsageSpan.Day => _anchor.AddDays(-1),
            UsageSpan.Week => _anchor.AddDays(-7),
            UsageSpan.Month => _anchor.AddMonths(-1),
            _ => _anchor.AddYears(-1)
        };

        await RefreshAsync(quiet: false);
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        if (!CanGoNext)
        {
            return;
        }

        _anchor = Span switch
        {
            UsageSpan.Day => _anchor.AddDays(1),
            UsageSpan.Week => _anchor.AddDays(7),
            UsageSpan.Month => _anchor.AddMonths(1),
            _ => _anchor.AddYears(1)
        };

        await RefreshAsync(quiet: false);
    }

    [RelayCommand]
    private void ToggleEntertainment() => IsEntertainmentShown = !IsEntertainmentShown;

    [RelayCommand]
    private async Task LoadAsync() => await RefreshAsync(quiet: false);

    /// <summary>真正干活的那一段。手动刷新走 `LoadAsync`，自动刷新直接调这里。</summary>
    private async Task LoadCoreAsync(bool quiet)
    {
        try
        {
            var (from, to) = Range();
            RangeTitle = BuildTitle(from, to);
            CanGoNext = CanMoveNext();

            // 四个跨度按钮的高亮要跟着变。
            OnPropertyChanged(nameof(IsDay));
            OnPropertyChanged(nameof(IsWeek));
            OnPropertyChanged(nameof(IsMonth));
            OnPropertyChanged(nameof(IsYear));

            var range = await _usage.GetRangeAsync(from, to);

            // 规则表一个应用一行，几十条顶天了。每次刷新读一遍，
            // 换来的是"刚标记完，徽章立刻变"——比加一层缓存再想办法失效简单得多。
            _kindByApp = (await _rules.GetAllAsync())
                .ToDictionary(x => x.AppId, x => x.Kind, StringComparer.OrdinalIgnoreCase);

            // 【为什么总时长看的是 AccountedSeconds，不是 TotalSeconds】
            // TotalSeconds 只统计"坐在屏幕前"的时间。
            // 你在纸上做题、出门办事的那两小时在它里面等于不存在，
            // 于是分母偏小、娱乐占比被系统性高估——
            // 明明做了事，却被算成"今天都在玩"。
            // AccountedSeconds 把"没开电脑但计了时的"那部分也算进来（重叠只算一次），
            // 这才是"这一天有多少时间是有着落的"。
            TotalText = FormatDuration(range.AccountedSeconds);
            IsEmpty = range.AccountedSeconds == 0;

            NoteText = range.SessionCount == 0
                ? string.Empty
                : $"记录 {range.SessionCount} 段 · {range.FirstAt:HH:mm} 开始 · {range.LastAt:HH:mm} 结束";

            // 总时长里有一部分是"没开电脑也在做"的，说清楚它有多少，
            // 否则明细里各应用加起来对不上总数，看着像算错了。
            if (range.WorkSeconds > 0)
            {
                NoteText += $" · 任务计时 {FormatDuration(range.WorkSeconds)}";
            }

            EntertainmentText = range.AccountedSeconds == 0
                ? string.Empty
                : $"娱乐 {FormatDuration(range.EntertainmentSeconds)}"
                  + $"（占有记录时间的 {range.EntertainmentSeconds * 100 / range.AccountedSeconds}%）";

            Apps.Clear();
            foreach (var row in BuildAppRows(range, _kindByApp))
            {
                Apps.Add(row);
            }

            // 名单浮层用得上：这段时间真的用过的应用，按用时排好。
            _appCatalog = range.Apps
                .Select(a => (a.AppId, a.DisplayName))
                .ToList();

            HasApps = Apps.Count > 0;
            DonutSegments = BuildDonutSegments(range, _kindByApp);
            HasOtherSegment = DonutSegments.Any(x => x.Label == "其他");

            Bars = Span == UsageSpan.Day
                ? await BuildHourlyBarsAsync(from)
                : BuildDayBars(range, from, to);

            ChartCaption = Span switch
            {
                UsageSpan.Day => "按小时",
                UsageSpan.Week => "按天",
                UsageSpan.Month => "按天",
                _ => "按月"
            };

            // 【2026-12-04】画像 / 记忆 / 成就 / 承诺账都不在这一页了：
            // 前两块搬去了「我」页（MeViewModel），后两块本来就不显示在这里。
            // 以前每次刷新都顺手重算一遍，纯属白干——画像要读一千多条屏幕会话。
        }
        catch (Exception ex)
        {
            if (!quiet)
            {
                await ReportErrorAsync(ex);
            }
            else
            {
                // 自动刷新不弹框是对的（每 20 秒弹一个框会把人赶离这一页），
                // 但"吞掉 + 不留痕"意味着失败永远找不到——这次的
                // "数字不动"就是这样查出来的。落一行日志，代价几乎为零。
                Services.CrashLogger.Write("时间页自动刷新失败", ex);
            }

            // 数字暂时停在旧值是可以接受的，下一轮还会再试。
        }
    }

}

/// <summary>
/// 应用排行里的一行。
///
/// 【为什么 Ratio 是按第一名归一，不是按总时长】
/// 按总时长归一的话，前八名加起来如果是总时长的 70%，
/// 所有条都会被压到很短，粗细差别看不出来——那就失去了"扫一眼"的作用。
/// </summary>
/// <param name="AppId">进程名。汇总行（"其余 N 个"）没有对应的进程，为空。</param>
/// <param name="Kind">现在算娱乐、工作还是没标记。徽章和"标记"按钮都看它。</param>
public record AppUsageRow(string AppId, string Name, string DurationText, double Ratio, AppKind Kind)
{
    /// <summary>
    /// 和应用行、环图里"工作"那一段同色。
    /// 【为什么不用 AppColors.Primary】环图那段是写死的 #3F6FB5，
    /// 徽章跟着主色走的话，深色主题下会出现"环图里是钢蓝、徽章是浅蓝"。
    /// </summary>
    private static readonly Color WorkColor = Color.FromArgb("#3F6FB5");

    private static readonly Color EntertainmentColor = Color.FromArgb("#E3A857");

    public string BadgeText => Kind switch
    {
        AppKind.Entertainment => "娱乐",
        AppKind.Work => "工作",
        _ => string.Empty
    };

    public bool HasBadge => Kind != AppKind.Neutral;

    /// <summary>徽章文字和描边用这个色。</summary>
    public Color BadgeColor => Kind switch
    {
        AppKind.Work => WorkColor,
        AppKind.Entertainment => EntertainmentColor,
        _ => Colors.Gray
    };

    /// <summary>徽章描边要 Brush，见 StatusBrush 那段说明——不依赖框架的隐式转换。</summary>
    public Brush BadgeBrush => new SolidColorBrush(BadgeColor);

    /// <summary>汇总行不能标记，按钮要藏起来——点它没有对象可改。</summary>
    public bool CanMark => !string.IsNullOrEmpty(AppId);
}

/// <summary>
/// 「应用名单」里的一行：一个应用现在算什么。
///
/// 【为什么把三个"是不是"也带上，而不是在 XAML 里比较枚举】
/// 界面上那三个按钮要把"当前生效的那个"画成实心。
/// XAML 里既写不了枚举比较，也放不下 Converter 以外的判断逻辑；
/// 三个 bool 是最省事、也最不会写错的做法。
/// </summary>
/// <param name="Kind">最终算什么（已经过 Classify：用户标记优先，没标记才问内置名单）。环图/徽章看它。</param>
/// <param name="Marked">
/// 用户亲手标的那个值。<c>null</c> = 没标过（跟随内置名单）；
/// <see cref="AppKind.Neutral"/> = 用户说过"不算"。
/// 名单浮层四个按钮看它，不看 Kind——否则"跟随名单"的行会因为内置名单判成娱乐
/// 而错误地把「娱乐」按钮点亮。
/// </param>
public record AppRuleRow(string AppId, string Name, AppKind Kind, AppKind? Marked)
{
    public bool IsWork => Marked == AppKind.Work;

    public bool IsEntertainment => Marked == AppKind.Entertainment;

    /// <summary>用户明确说过"不算"（显式中性，不再问内置名单）。</summary>
    public bool IsNotCounted => Marked == AppKind.Neutral;

    /// <summary>没手动标过，按内置名单走。</summary>
    public bool IsFollowed => Marked is null;

    /// <summary>用户亲手标过的才有这个标记：让人分得清"我定的"和"它猜的"。</summary>
    public bool HasOwnMark => Marked is not null;
}

/// <summary>柱状图里的一根柱子。</summary>
public record BarItem(string Label, int Seconds);

/// <summary>时间分配环图的一段。</summary>
public record DonutSegment(Color Color, int Seconds, string Label, string Text);

partial class TimeViewModel
{
}
