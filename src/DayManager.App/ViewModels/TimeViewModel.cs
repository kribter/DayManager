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

    /// <summary>
    /// 每日上下文。趋势从这里读——它是已经固化下来的历史，
    /// 不会因为后来改了一条旧任务就自己变。
    /// </summary>
    private readonly DailyContextRepository _contexts;

    /// <summary>
    /// 画像。和后端用的是同一个装配（<see cref="ProfileRepository"/>），
    /// 所以页面上这几个数就是 AI 手里那几个数，不会各说各的。
    /// </summary>
    private readonly ProfileRepository _profiles;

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

    private readonly CancellationTokenSource _autoRefreshCts = new();
    private bool _autoRefreshStarted;

    /// <summary>
    /// 画像多久重算一次。
    ///
    /// 【为什么不跟着 20 秒的刷新跑】
    /// 上面的数字（用了多久、谁占大头）是分钟级的，值得常刷；
    /// 画像看的是最近 30 天，一天最多变一层。每 20 秒重算一遍，
    /// 等于每 20 秒把一千多条屏幕会话读出来再加权，白花的力气。
    /// 十分钟一次，够它跟上"我今天用了一会儿"的变化。
    /// </summary>
    private static readonly TimeSpan ProfileRefreshInterval = TimeSpan.FromMinutes(10);

    /// <summary>上次算画像的时刻。默认值表示还没算过，第一次一定算。</summary>
    private DateTime _profileLoadedAt = DateTime.MinValue;

    /// <summary>当前看的是哪一天。周/月/年都从它推出来。</summary>
    private DateOnly _anchor = DateOnly.FromDateTime(DateTime.Today);

    private readonly MemoryRepository _memories;
    private readonly PromiseRepository _promises;
    private readonly ApiClient _api;

    public TimeViewModel(
        UsageRepository usage,
        PolicyRepository policy,
        AppRuleRepository rules,
        DailyContextRepository contexts,
        ProfileRepository profiles,
        MemoryRepository memories,
        PromiseRepository promises,
        ApiClient api,
        InterventionService? intervention = null,
        ProactiveNudgeService? proactive = null)
    {
        _usage = usage;
        _policy = policy;
        _rules = rules;
        _contexts = contexts;
        _profiles = profiles;
        _memories = memories;
        _promises = promises;
        _api = api;
        _intervention = intervention;
        _proactive = proactive;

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
                    await MainThread.InvokeOnMainThreadAsync(() => RefreshAsync(quiet: true));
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

    /// <summary>停止自动刷新。目前只有程序退出才需要（页面和程序一样长命）。</summary>
    public void StopAutoRefresh() => _autoRefreshCts.Cancel();

    /// <summary>
    /// 刷新一次。`quiet` 表示"后台自动刷的"，出错也不弹框——
    /// 每 20 秒弹一个错误框，比数字暂时停留在旧值烦人得多。
    /// </summary>
    /// <summary>
    /// 刷新「我是什么样」和趋势这两块。
    ///
    /// 【为什么以前只有趋势，现在加了画像】
    /// 画像算出来只喂给 AI 的时候，用户自己是看不到的——
    /// 而"看见自己真实的样子"这件事本身就有用，不必等它变成一句建议。
    /// 现在这几行和 AI 手里那几条出自同一个装配（ProfileRepository）。
    ///
    /// 【为什么直接从库里读，而不是绕后端】
    /// 算法和数据都在本地。绕后端要多一次网络往返，
    /// 还要处理它没起来时的降级——没有理由。
    ///
    /// 【为什么失败要静默】
    /// 它跑在刷新路径上。失败了最多是这一块空着，
    /// 抛上去会把整个时间页的刷新打断，那才是真的坏了。
    /// </summary>
    private async Task LoadProfileAsync(bool force = false)
    {
        try
        {
            // "今天"用日结那套边界（凌晨 5 点算新一天），
            // 否则凌晨一点活跃的这段时间会被算到第二天去。
            var today = DayBoundary.Resolve(DateTimeOffset.Now);

            await LoadSelfFactsAsync(today, force);
            await LoadTrendAsync(today);
        }
        catch (Exception ex)
        {
            Services.CrashLogger.Write("画像/趋势加载失败", ex);
        }
    }

    /// <summary>
    /// 「我是什么样」那几行。
    ///
    /// 【为什么没攒够的那条也要显示】
    /// 一个整块空着的功能等于不存在。说清"再记 2 次就有"，
    /// 他才知道这些数字是从哪儿长出来的。
    /// 但只挑最接近攒够的那一条——整块都写成"还差几次"，
    /// 就变成进度条了，那不是画像。
    /// </summary>
    private async Task LoadSelfFactsAsync(DateOnly today, bool force)
    {
        if (!force && DateTime.Now - _profileLoadedAt < ProfileRefreshInterval)
        {
            return;
        }

        var profile = await _profiles.BuildAsync(today);
        var facts = ProfileLines.DescribeForSelf(profile);

        var known = facts.Where(x => !x.IsPending).Take(3).ToList();
        var closest = facts
            .Where(x => x.IsPending)
            .OrderBy(x => x.Remaining)
            .FirstOrDefault();

        ProfileRows.Clear();

        foreach (var fact in known)
        {
            ProfileRows.Add(new TrendRow(fact.Label, fact.Text));
        }

        if (closest is not null && known.Count < 3)
        {
            ProfileRows.Add(new TrendRow(closest.Label, closest.Text));
        }

        HasProfile = ProfileRows.Count > 0;
        _profileLoadedAt = DateTime.Now;
    }

    /// <summary>加载 AI 关于用户的记忆。和画像一样，跟当前跨度无关。</summary>
    private async Task LoadMemoriesAsync()
    {
        var list = await _memories.GetRecentAsync(50);

        // 冷启动、记忆还是空的：把最近几天的对话筛一遍，让「它记的你」立刻有内容。
        // 只在有密钥时才触发（没密钥调模型也是白调）。
        if (list.Count == 0 && _api.HasKey)
        {
            await _api.DistillMemoriesAsync(7);
            list = await _memories.GetRecentAsync(50);
        }

        Memories.Clear();
        foreach (var m in list)
        {
            Memories.Add(m);
        }

        HasMemories = Memories.Count > 0;
        HasNoMemories = !HasMemories;

        // 重新读了一遍之后折叠状态保持不变（刚点开就被自动刷新收起会很难受），
        // 只是把显示的前 N 条按新数据重算一次。
        RebuildVisibleMemories();
    }

    /// <summary>
    /// 按折叠状态重算"显示哪几条记忆"。
    ///
    /// 【为什么收成一个方法】
    /// 三个地方会改这一块：加载完、删掉一条、点展开/收起。
    /// 各写一遍的话，只要漏掉一处，就会出现"删到只剩两条，按钮还写着展开全部（5）"。
    /// </summary>
    private void RebuildVisibleMemories()
    {
        const int CollapsedCount = 3;

        VisibleMemories.Clear();
        var take = IsMemoriesExpanded
            ? Memories.Count
            : Math.Min(CollapsedCount, Memories.Count);

        for (var i = 0; i < take; i++)
        {
            VisibleMemories.Add(Memories[i]);
        }

        HasMoreMemories = Memories.Count > CollapsedCount;
        OnPropertyChanged(nameof(MemoriesToggleText));
    }

    [RelayCommand]
    private void ToggleMemories() => IsMemoriesExpanded = !IsMemoriesExpanded;

    /// <summary>加载承诺账（AI 答应过、还没兑现的事）。</summary>
    private async Task LoadPromisesAsync()
    {
        var list = await _promises.GetRecentAsync(50);

        Promises.Clear();
        foreach (var p in list)
        {
            Promises.Add(p);
        }

        HasPromises = Promises.Count > 0;
        HasNoPromises = !HasPromises;
    }

    /// <summary>删一条记忆（用户纠正：这条记错了或不该记）。</summary>
    [RelayCommand]
    private async Task DeleteMemoryAsync(AiMemory memory)
    {
        if (memory is null)
        {
            return;
        }

        await _memories.DeleteAsync(memory.Id);
        Memories.Remove(memory);
        HasMemories = Memories.Count > 0;
        HasNoMemories = !HasMemories;
        RebuildVisibleMemories();
    }

    /// <summary>删一条承诺（这条不算数了）。</summary>
    [RelayCommand]
    private async Task DeletePromiseAsync(Promise promise)
    {
        if (promise is null)
        {
            return;
        }

        await _promises.DeleteAsync(promise.Id);
        Promises.Remove(promise);
        HasPromises = Promises.Count > 0;
        HasNoPromises = !HasPromises;
    }

    /// <summary>改一条记忆（用户纠正：这条记得不对，改成对的）。</summary>
    [RelayCommand]
    private async Task EditMemoryAsync(AiMemory memory)
    {
        if (memory is null)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        // DisplayPromptAsync 点取消返回 null；空或没变化也不落库。
        var newContent = await page.DisplayPromptAsync("改记忆", "这条改成什么样？", initialValue: memory.Content);
        if (newContent is null)
        {
            return;
        }

        newContent = newContent.Trim();
        if (newContent.Length == 0 || newContent == memory.Content)
        {
            return;
        }

        await _memories.UpdateAsync(memory.Id, newContent, memory.Reason);
        await LoadMemoriesAsync();
    }

    /// <summary>手动触发一次提炼（筛最近 7 天），然后刷新记忆列表。</summary>
    [RelayCommand]
    private async Task DistillNowAsync()
    {
        await _api.DistillMemoriesAsync(7);
        await LoadMemoriesAsync();
    }

    /// <summary>
    /// 最近七天对比前七天；两个周期凑不齐时，改成把最近七天的事实说出来。
    ///
    /// 【为什么凑不齐也要有内容】
    /// 这个对比要求两个周期各有三天以上有安排。刚开始用的那两周，
    /// 前一个周期一天都没有——于是这一块只能写"还在攒"，
    /// 而且**必然要空等一周**（日结是今天才开始写的）。
    /// 与其摆一个注定空着的区块，不如先把这一周到底怎么样说出来。
    /// </summary>
    private async Task LoadTrendAsync(DateOnly today)
    {
        var span = TrendCalculator.PeriodDays;

        var thisEnd = today.AddDays(-1);
        var thisStart = thisEnd.AddDays(-(span - 1));
        var lastEnd = thisStart.AddDays(-1);
        var lastStart = lastEnd.AddDays(-(span - 1));

        var rows = await _contexts.ListAsync(lastStart, thisEnd);

        var rollups = rows
            .Where(x => x.RolledUpAt is not null)
            .Select(x => new DailyRollupRow(
                x.Date,
                x.PlannedCount,
                x.CompletedCount,
                x.AverageStartDelayMinutes,
                x.FocusMinutes))
            .ToList();

        var before = TrendCalculator.BuildPeriod(
            lastStart, rollups.Where(x => x.Day >= lastStart && x.Day <= lastEnd).ToList());

        var after = TrendCalculator.BuildPeriod(
            thisStart, rollups.Where(x => x.Day >= thisStart && x.Day <= thisEnd).ToList());

        var items = TrendCalculator.Compare(before, after);

        TrendRows.Clear();

        if (items.Any(x => x.EnoughData))
        {
            // 有变化的排前面。这一块的意义是"看见自己在动"，
            // 排在第一行的应该是能给人正反馈的那条。
            foreach (var item in items.OrderByDescending(x => x.Improved))
            {
                TrendRows.Add(new TrendRow(item.Label, ProfileLines.DescribeForUser(item)));
            }

            IsTrendCompared = true;
        }
        else
        {
            // 凑不齐对比：一行说清这七天。此时不再另起小标题——
            // 这一行自己就带着"最近七天"的标签，否则页面上会连着出现两个"最近七天"。
            TrendRows.Add(new TrendRow("最近七天", ProfileLines.DescribeRecentWeek(after)));
            IsTrendCompared = false;
        }

        HasTrend = TrendRows.Count > 0;
    }

    private async Task RefreshAsync(bool quiet)
    {
        // 已经有刷新在跑就直接跳过：这次错过没关系，20 秒后还有一轮。
        if (!await _refreshGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            await LoadCoreAsync(quiet);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public ObservableCollection<AppUsageRow> Apps { get; } = new();

    /// <summary>
    /// 「我是什么样」：从自己记录里算出来的几行事实。
    ///
    /// 【为什么和 TrendRows 分成两个集合】
    /// 一个是"我现在是什么样"，一个是"我在往哪走"。前者看最近 30 天，
    /// 后者是两周对两周的对比——数据来源和更新节奏都不一样，
    /// 塞进同一个集合就得靠标记位去区分，反而更难维护。
    /// </summary>
    public ObservableCollection<TrendRow> ProfileRows { get; } = new();

    /// <summary>
    /// 「看着自己的变化」：最近七天对比前七天。
    ///
    /// 【为什么这一块放在时间页，而不是单独开一个"我的"页面】
    /// 它是"我这段时间怎么样"的答案，跟使用时长是同一个问题的两面；
    /// 单独开一页的话，人要专门想起来去看它，那就等于没有。
    /// </summary>
    public ObservableCollection<TrendRow> TrendRows { get; } = new();

    /// <summary>AI 关于用户的记忆（语义条目）。可看、可删。</summary>
    public ObservableCollection<AiMemory> Memories { get; } = new();

    /// <summary>
    /// 「它记的你」实际显示的那几条。
    ///
    /// 【为什么另开一个集合，而不是给每条记忆加一个"隐藏"标记】
    /// 折叠只是显示层的事，记忆本身没有"该不该显示"的语义。
    /// 分成两份之后，展开/收起就是重建前 N 条，不需要碰数据也不需要通知每一项。
    /// </summary>
    public ObservableCollection<AiMemory> VisibleMemories { get; } = new();

    /// <summary>
    /// 「它记的你」展开了没有。默认收起，只显示前三条。
    ///
    /// 【为什么默认前三条】
    /// 这一块是"AI 记下的关于我的事"，条目只会越来越多（一天一条，半年一百多）。
    /// 全部铺开的话，时间页会变成一面字墙，把上面真正的统计挤到看不见——
    /// 而用户来这一页是想看"时间去哪了"，不是读档案。
    /// 三条足够让人确认"它确实记着东西"，想细看的再点一下。
    /// </summary>
    [ObservableProperty]
    public partial bool IsMemoriesExpanded { get; set; }

    /// <summary>记忆多于三条才需要那个"展开"按钮。</summary>
    [ObservableProperty]
    public partial bool HasMoreMemories { get; set; }

    /// <summary>折叠按钮上的字。</summary>
    public string MemoriesToggleText => IsMemoriesExpanded
        ? "收起"
        : $"展开全部（{Memories.Count}）";

    partial void OnIsMemoriesExpandedChanged(bool value) => RebuildVisibleMemories();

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

    /// <summary>承诺账（AI 答应过的事）。可看、可删。</summary>
    public ObservableCollection<Promise> Promises { get; } = new();

    /// <summary>「我是什么样」有没有内容（一行都没有时整块不占地方）。</summary>
    [ObservableProperty]
    public partial bool HasProfile { get; set; }

    /// <summary>「它记的你」有没有内容。</summary>
    [ObservableProperty]
    public partial bool HasMemories { get; set; }

    /// <summary>「它记的你」还是空的。</summary>
    [ObservableProperty]
    public partial bool HasNoMemories { get; set; } = true;

    /// <summary>「承诺账」有没有内容。</summary>
    [ObservableProperty]
    public partial bool HasPromises { get; set; }

    /// <summary>「承诺账」还是空的。</summary>
    [ObservableProperty]
    public partial bool HasNoPromises { get; set; } = true;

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
    public partial bool IsEntertainmentShown { get; set; }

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

    /// <summary>「看着自己的变化」这一块有没有内容。</summary>
    [ObservableProperty]
    public partial bool HasTrend { get; set; }

    /// <summary>
    /// 趋势是不是真的在对比（两个周期都攒够了）。
    ///
    /// 【为什么要单独记这一位】
    /// 没攒够时那一行自己写着"最近七天"；这时再显示"最近七天对前七天"的小标题，
    /// 页面上就会连着两个"最近七天"，读起来像坏掉了。
    /// </summary>
    [ObservableProperty]
    public partial bool IsTrendCompared { get; set; }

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

    [RelayCommand]
    private Task SetAppNeutralAsync(AppRuleRow row) => SetAppKindFromListAsync(row, AppKind.Neutral);

    private async Task SetAppKindFromListAsync(AppRuleRow row, AppKind kind)
    {
        if (row is null || row.Kind == kind)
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
            var kind = ResolveKind(appId, _kindByApp);
            AppRules.Add(new AppRuleRow(appId, name, kind, marked.ContainsKey(appId)));
            seen.Add(appId);
        }

        foreach (var rule in rules
                     .Where(r => !seen.Contains(r.AppId))
                     .OrderBy(r => r.AppName, StringComparer.CurrentCulture))
        {
            AppRules.Add(new AppRuleRow(rule.AppId, rule.AppName, rule.Kind, true));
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

            // 画像和趋势跟"当前跨度"无关：它们永远是最近一段时间的。
            // 翻到上个月看历史时，这一块不该跟着变成上个月的对比——
            // 它是"我现在怎么样"，不是"那时候怎么样"。
            await LoadProfileAsync();
            await LoadMemoriesAsync();
            await LoadPromisesAsync();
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

    // ================= 区间与标题 =================

    private (DateOnly From, DateOnly To) Range() => Span switch
    {
        UsageSpan.Day => (_anchor, _anchor.AddDays(1)),
        // 周一为一周之首：中国习惯，而且"这周做了多少"的问题里，
        // 周末属于刚刚过去的那一周，不是新一周的开头。
        UsageSpan.Week => (WeekStart(_anchor), WeekStart(_anchor).AddDays(7)),
        UsageSpan.Month => (new DateOnly(_anchor.Year, _anchor.Month, 1),
                            new DateOnly(_anchor.Year, _anchor.Month, 1).AddMonths(1)),
        _ => (new DateOnly(_anchor.Year, 1, 1), new DateOnly(_anchor.Year + 1, 1, 1))
    };

    private static DateOnly WeekStart(DateOnly day)
    {
        // DayOfWeek 里周日是 0，要先挪成"周一 = 0"再回退。
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }

    private string BuildTitle(DateOnly from, DateOnly to)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);

        switch (Span)
        {
            case UsageSpan.Day:
                var name = from == today ? "今天" : WeekdayName(from.DayOfWeek);
                return $"{from.Month}月{from.Day}日 {name}";

            case UsageSpan.Week:
                var end = to.AddDays(-1);
                return $"{from.Month}月{from.Day}日 – {end.Month}月{end.Day}日";

            case UsageSpan.Month:
                return $"{from.Year}年{from.Month}月";

            default:
                return $"{from.Year}年";
        }
    }

    private static string WeekdayName(DayOfWeek day) => day switch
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
    /// 能不能往后翻。
    ///
    /// 【为什么不让翻到未来】
    /// 未来的时间是 0，翻过去只有一片空白和"你今天什么都没做"的错觉。
    /// 一个统计页面不该能制造出这种画面。
    /// </summary>
    private bool CanMoveNext()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);

        return Span switch
        {
            UsageSpan.Day => _anchor < today,
            UsageSpan.Week => WeekStart(_anchor).AddDays(7) <= today,
            UsageSpan.Month => new DateOnly(_anchor.Year, _anchor.Month, 1) < new DateOnly(today.Year, today.Month, 1),
            _ => _anchor.Year < today.Year
        };
    }

    // ================= 图表 =================

    private async Task<IReadOnlyList<BarItem>> BuildHourlyBarsAsync(DateOnly day)
    {
        var hourly = await _usage.GetHourlyAsync(day);

        var bars = new List<BarItem>(24);
        for (var hour = 0; hour < 24; hour++)
        {
            // 24 根柱子如果每根都标数字会糊成一片，每三小时标一个。
            var label = hour % 3 == 0 ? hour.ToString() : string.Empty;
            bars.Add(new BarItem(label, hourly[hour]));
        }

        return bars;
    }

    /// <summary>
    /// 按天/按月的柱子。区间里没有记录的那些天要补 0，
    /// 否则柱子会挤在一起，看着像"这几天连在一起用了很久"。
    /// </summary>
    private IReadOnlyList<BarItem> BuildDayBars(UsageRange range, DateOnly from, DateOnly to)
    {
        // 柱子画的也是"有着落的时间"，和上面的总时长同一个口径：
        // 否则某天只做了纸质作业、没开电脑，柱子上会是 0，
        // 看着像那天什么都没干。
        var byDay = range.Days.ToDictionary(x => x.Day, x => x.AccountedSeconds);

        if (Span == UsageSpan.Year)
        {
            var months = new List<BarItem>(12);
            for (var month = 1; month <= 12; month++)
            {
                var seconds = range.Days
                    .Where(x => x.Day.Month == month)
                    .Sum(x => x.AccountedSeconds);

                months.Add(new BarItem($"{month}", seconds));
            }

            return months;
        }

        var bars = new List<BarItem>();
        var isWeek = Span == UsageSpan.Week;

        for (var day = from; day < to; day = day.AddDays(1))
        {
            var seconds = byDay.TryGetValue(day, out var s) ? s : 0;

            // 周视图标周一/周三…，月视图每五天标一个日子。
            var label = isWeek
                ? (day.DayOfWeek == DayOfWeek.Monday ? "一" : string.Empty)
                : (day.Day == 1 || day.Day % 5 == 0 ? day.Day.ToString() : string.Empty);

            bars.Add(new BarItem(label, seconds));
        }

        // 周视图只标了"一"，太孤单，把最后一天补成"日"当刻度终点。
        if (isWeek && bars.Count > 0)
        {
            bars[^1] = bars[^1] with { Label = "日" };
        }

        return bars;
    }

    // ================= 应用排行 =================

    private static IEnumerable<AppUsageRow> BuildAppRows(
        UsageRange range,
        IReadOnlyDictionary<string, AppKind> rules)
    {
        const int TopCount = 8;

        var top = range.Apps.Take(TopCount).ToList();
        if (top.Count == 0)
        {
            yield break;
        }

        // 条形长度按"第一名"归一：这里要表达的是"谁占大头"，
        // 而不是"你用了百分之几的时间"——后者会把所有条都压得很短，看不出差别。
        var max = top[0].Seconds;

        foreach (var app in top)
        {
            yield return new AppUsageRow(
                app.AppId,
                app.DisplayName,
                FormatDuration(app.Seconds),
                max == 0 ? 0 : (double)app.Seconds / max,
                ResolveKind(app.AppId, rules));
        }

        if (range.Apps.Count > TopCount)
        {
            var rest = range.Apps.Skip(TopCount).ToList();
            yield return new AppUsageRow(
                // 这一行是汇总，不对应任何进程，所以 AppId 留空、不能标记。
                string.Empty,
                $"其余 {rest.Count} 个应用",
                FormatDuration(rest.Sum(x => x.Seconds)),
                max == 0 ? 0 : (double)rest.Sum(x => x.Seconds) / max,
                AppKind.Neutral);
        }
    }

    /// <summary>
    /// 这个应用现在算什么。规则表里有的以用户标记为准，否则问内置名单。
    ///
    /// 【为什么判断本身写在 Core 里，这里只做一次查表】
    /// 干预引擎用的是同一个判断（<see cref="EntertainmentApps.Classify"/>）。
    /// 两处各写一遍的话，会出现"时间页标着娱乐、干预却不拦"，
    /// 而且两边都不报错——只能靠人拿两个页面对比才发现。
    /// </summary>
    internal static AppKind ResolveKind(string appId, IReadOnlyDictionary<string, AppKind> rules)
    {
        var marked = rules.TryGetValue(appId, out var kind) ? kind : AppKind.Neutral;
        return EntertainmentApps.Classify(appId, marked);
    }

    // ================= 格式化 =================

    /// <summary>
    /// 把秒数说成人话。
    ///
    /// 【为什么不是「3.2 小时」】
    /// "3.2 小时"要心算才知道是 3 小时 12 分，而人对自己时间的记忆是"三个多小时"。
    /// 分钟级的数字看得见、对得上，也更容易和自己的感受比对。
    /// </summary>
    internal static string FormatDuration(int seconds)    {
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

    /// <summary>弹一句话给主人看（和错误提示同一套习惯，别一个用 Alert 一个用别的东西）。</summary>
    private static async Task ShowMessageAsync(string title, string message)
    {
        var page = Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
        if (page is not null)
        {
            await page.DisplayAlertAsync(title, message, "好");
        }
    }

    private static async Task ReportErrorAsync(Exception ex)
    {
        var page = Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
        if (page is not null)
        {
            await page.DisplayAlertAsync("出错了", ex.Message, "好");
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
public record AppRuleRow(string AppId, string Name, AppKind Kind, bool IsMarkedByUser)
{
    public bool IsWork => Kind == AppKind.Work;

    public bool IsEntertainment => Kind == AppKind.Entertainment;

    /// <summary>没标过、内置名单也认不出来（或用户显式标成"不标记"）。</summary>
    public bool IsNeutral => Kind == AppKind.Neutral;

    /// <summary>用户亲手标过的才有这个标记：让人分得清"我定的"和"它猜的"。</summary>
    public bool HasOwnMark => IsMarkedByUser && Kind != AppKind.Neutral;
}

/// <summary>柱状图里的一根柱子。</summary>
public record BarItem(string Label, int Seconds);

/// <summary>时间分配环图的一段。</summary>
public record DonutSegment(Color Color, int Seconds, string Label, string Text);

partial class TimeViewModel
{
    /// <summary>
    /// 把应用按分类汇总成环图分段。
    /// 工作 = 任务计时 + 标记为工作的应用；娱乐 = 娱乐应用；其余算"其他"。
    /// </summary>
    private static IReadOnlyList<DonutSegment> BuildDonutSegments(
        UsageRange range, IReadOnlyDictionary<string, AppKind> rules)
    {
        var workApps = 0;
        var entertainmentApps = 0;
        foreach (var app in range.Apps)
        {
            switch (ResolveKind(app.AppId, rules))
            {
                case AppKind.Work:
                    workApps += app.Seconds;
                    break;
                case AppKind.Entertainment:
                    entertainmentApps += app.Seconds;
                    break;
            }
        }

        // 三段严格拆 AccountedSeconds（"有记录的总时间"），加起来正好等于总计。
        //
        // 【工作为什么要取 max(任务计时, 工作应用时长)】
        // 以前只算任务计时（按下"开始"到"停"），于是出现一种很刺眼的结果：
        // 明明四个工作应用挂了 80 分钟，"工作"那段却只有不到 1 分钟，
        // 剩下 80 分钟全掉进"其他"——用户看到的是一大块说不清来历的灰。
        // 但也不能直接相加：边开着编辑器边计时，同一分钟会被算两遍。
        // 两段取大的那个，既不重复计，也不会把干活的时间藏进"其他"。
        var work = Math.Max(range.WorkSeconds, workApps);
        var entertainment = Math.Max(range.EntertainmentSeconds, entertainmentApps);
        var other = Math.Max(0, range.AccountedSeconds - work - entertainment);

        var list = new List<DonutSegment>();
        if (work > 0)
        {
            list.Add(new DonutSegment(Color.FromArgb("#3F6FB5"), work, "工作", FormatDuration(work)));
        }

        if (entertainment > 0)
        {
            list.Add(new DonutSegment(Color.FromArgb("#E3A857"), entertainment, "娱乐", FormatDuration(entertainment)));
        }

        if (other > 0)
        {
            list.Add(new DonutSegment(Color.FromArgb("#C9D2DC"), other, "其他", FormatDuration(other)));
        }

        return list;
    }
}

/// <summary>
/// "看着自己的变化"里的一行。
///
/// 【为什么只有 Label 和 Text 两个字段，没有颜色/图标】
/// 这一块最怕做成成绩单。不带颜色、不带箭头、不带符号，
/// 就只是一句"20 分钟 → 15 分钟，快了"——陈述方向，不打分。
/// </summary>
public record TrendRow(string Label, string Text);
