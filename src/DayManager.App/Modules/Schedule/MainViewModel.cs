using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Services;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;
using DayManager.App.Services.Data;

namespace DayManager.App.ViewModels;

/// <summary>
/// 底部输入框「这一条要建成什么形态」。
///
/// 【为什么是界面层自己的枚举，不复用 Core 的 ItemShape】
/// ItemShape 是落库之后的数据契约，描述一条记录**是什么**；
/// 这里描述的是用户此刻**想建哪一种**，只活到「加入」按钮按下去为止。
/// 两者刻意不同名：万一以后把「容器 / 不判成败」也开放给用户，
/// 界面这边加一个取值不会影响数据库那三根轴。
/// 取值没有容器和「不判成败」——那两样还没定案，本轮明确不给入口。
/// </summary>
public enum AddShape
{
    Day = 0,        // 今天做（默认）：定日待办
    Timed = 1,      // 定点：带开始时间
    Deadline = 2,   // 只有截止日：常驻带
    Daily = 3       // 每天：每次各算（RRule 展开仍留白，只建这一条）
}

/// <summary>「每天」这一类下的重复规则（填事实，系统生成 RRule）。</summary>
public enum RepeatRuleKind
{
    Daily = 0,      // 每天
    Workday = 1,    // 工作日（周一~周五）
    Weekend = 2,    // 周末（周六日）
    Monthly = 3     // 每月某天
}

/// <summary>
/// 今日清单页面的大脑。
///
/// 【为什么要有这一层，而不是把逻辑写在 MainPage.xaml.cs 里】
/// 写在界面代码（xaml.cs）里的业务逻辑是没法测试的，而且会和具体控件死死绑在一起。
/// 举个例子：如果"标记完成"写在按钮的 Clicked 事件里，
/// 那么将来想把「左滑删除」「长按标记」改成另一种操作方式，逻辑就得重写一遍。
/// 放在 ViewModel 里，它只是一个叫 ToggleCompleteCommand 的动作，
/// 不管界面用按钮、手势还是快捷键触发，这段逻辑都不用动。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    // 【文件地图】2026-12-02 拆分（这个类一度 1168 行）：
    //   本文件                    —— 状态、命令、清单装载
    //   MainViewModel.Paging.cs   —— 翻页与「回到今天」
    //   MainViewModel.Focus.cs    —— 「先做 10 分钟」（可同时开多条）与杂项辅助
    // 分部类不改调用点，只是为了「改哪一块就开哪个文件」。


    private readonly IItemStore _itemRepository;

    /// <summary>
    /// "更多"菜单的实现。
    ///
    /// 【为什么不写在这个类里】
    /// 大任务详情页要对子任务用同一套菜单，写在这就得复制一份。
    /// 抽出去之后两边共用，加一个菜单项只改一处。见 ItemActionService 的说明。
    /// </summary>
    private readonly ItemActionService _actions;

    /// <summary>
    /// 「先做 10 分钟」的计时器。
    ///
    /// 【为什么是可选参数，而不是直接注入】
    /// 它要用系统通知，而通知只有 Windows 有实现——Android 上压根没注册这个服务。
    /// 写成必填的话，那一边一构造这个 ViewModel 就崩。
    /// 可空 + 每个对外属性都判空，是没有这个能力时最省事的安静降级
    /// （时间页的 InterventionService 也是这么做的）。
    /// </summary>
    private readonly FocusSessionService? _focus;

    /// <summary>大任务（项目）仓库：给「以后」栏算"还没排日期的叶子"。</summary>
    private readonly IProjectStore _projects;

    /// <summary>
    /// 「今天从几点算起」（2026-12-05）。日程页所有"今天"都问它，
    /// 不再自己写 DateOnly.FromDateTime(DateTime.Now)——
    /// 那正是"0:10 完成的事，日程页算今天、画像算昨天"的来源。
    /// </summary>
    private readonly DayClock _clock;

    private const string KeyFloatingExpanded = "ui.floatingExpanded";
    private const string KeyDoneExpanded = "ui.doneExpanded";

    private const string KeySkippedExpanded = "ui.skippedExpanded";

    private const string KeyTodayExpanded = "ui.todayExpanded";

    public MainViewModel(
        IItemStore itemRepository,
        ItemActionService actions,
        IProjectStore projects,
        DayClock clock,
        FocusSessionService? focus = null,
        AchievementRepository? achievements = null,
        PolicyRepository? policy = null,
        GoalRepository? goals = null,
        ItemRepository? items = null)
    {
        _itemRepository = itemRepository;
        _actions = actions;
        _projects = projects;
        _clock = clock;
        _focus = focus;
        _achievements = achievements;
        _policy = policy;

        // 月历的目标 DDL（只读）和「勾完成 → 目标下一段记入已走过」都靠它。
        // 可空：没有目标能力（或旧测试直接 new）时安静降级，不因一个可选功能把日程页带崩。
        _goals = goals;

        // 月历的整月取数（GetMonthItemsAsync）只挂在 ItemRepository 上，没进 IItemStore 的窄接口；
        // 和 BeforeReminderService 直接注入 ItemRepository 同一个做法（DI 里已是单例）。
        // 可空只是防御：真没有时月历只显示日期格，不让整页崩。
        _calendarItems = items;

        // 【为什么在这里赋值而不是写在字段初始值里】字段初始值拿不到 DI 注入的 DayClock。
        // 用"日界算出来的今天"而不是 DateTime.Today：日界 4 点时，凌晨 1 点打开的
        // 第一屏就该是前一天（用户认为那还是今天）。
        SelectedDate = _clock.Today.ToDateTime(TimeOnly.MinValue);
        _lastSeenToday = _clock.Today;

        // 折叠状态记住用户上次的选择（默认展开）。
        IsFloatingExpanded = Preferences.Default.Get(KeyFloatingExpanded, true);
        IsDoneExpanded = Preferences.Default.Get(KeyDoneExpanded, true);
        IsSkippedExpanded = Preferences.Default.Get(KeySkippedExpanded, true);
        IsTodayExpanded = Preferences.Default.Get(KeyTodayExpanded, true);

        // 多会话后，界面直接绑 FocusSession 的 ObservableProperty（每条会话自己通知自身变化），
        // 这里不再需要把 FocusSessionService 的状态转发成 MainViewModel 的属性。

        //
        // 订阅"日程变了"这个消息：拆解页写入完成之后会发一条过来。
        //
        // 【为什么要订阅，光靠 OnAppearing 不够吗】
        // 不够。MAUI 的 Shell 在底部 Tab 之间切换时，ContentPage 的 OnAppearing
        // 并不保证触发，结果就是：拆解页明明写了 10 条任务，切回「今天」还是空的。
        // 这条消息把"什么时候该刷新"的决定权交给改数据的那一方——
        // 谁改的谁知道要刷，比让读的人去猜可靠。
        //
        // 【为什么在构造函数里注册，而不是页面 OnAppearing 里】
        // 消息可能在页面还没显示时就到了（拆解页就在隔壁 Tab），
        // 注册晚了这条消息就丢了。构造时就挂上，任何时候到达都能收到。
        //
        WeakReferenceMessenger.Default.Register<ItemsChangedMessage>(
            this,
            (_, _) => _ = LoadCommand.ExecuteAsync(null));

        // 换主题后要重读：每一行的标题色、徽章色是 Refresh 那一刻算出来的，
        // 不重读它们就停在旧主题的值上，界面变成深浅混搭。
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(
            this,
            (_, _) => _ = LoadCommand.ExecuteAsync(null));

        // 日界改了（设置页保存后发出来）：立刻按新日界重算"今天"。
        // 不处理的话，界面还停在旧今天上、而逾期滚入已经按新边界算了——
        // 那正是这次要消灭的两套口径。
        // 到点没动通知上点了「去处理」：切到今天、打开处理列表（2026-12-14）。
        WeakReferenceMessenger.Default.Register<OpenMissedMessage>(
            this,
            (_, _) => _ = OpenMissedFromNoticeAsync());

        WeakReferenceMessenger.Default.Register<DayBoundaryChangedMessage>(
            this,
            (_, _) =>
            {
                var wasViewingToday = SelectedDay == _lastSeenToday;
                _lastSeenToday = _clock.Today;

                if (wasViewingToday)
                {
                    SelectedDate = _lastSeenToday.ToDateTime(TimeOnly.MinValue);
                }

                _ = LoadCommand.ExecuteAsync(null);
            });

        StartElapsedTicker();
        LoadSplitRatio();

        // 视图偏好要在绑定建立之前定下来：上次停在月历就直接是月历，不先闪一下清单。
        InitializeCalendarView();
    }

    /// <summary>
    /// 每 20 秒把所有正在走表的条目的"已进行 N 分钟"刷一遍。
    ///
    /// 【为什么非要有这个节拍】
    /// 一个不会自己走的数字不是计时，只是快照。
    /// 它存在的意义是让"已经投入了多少"随时可见——要人自己去点一下
    /// 才更新，那就等于没有。
    ///
    /// 【为什么是 20 秒而不是每秒】
    /// 这个数字人的眼睛读到的是"二十几分钟"这种量级，
    /// 每秒刷要平白重排六十倍的布局；二十秒最慢也就差二十秒，看不出来。
    ///
    /// 【为什么只看 IsCounting 的那几条】
    /// 暂停中的、没开始的，它们的值不会自己变，重算是白算。
    ///
    /// 【为什么用 Application 的 Dispatcher 起，而不是 new Timer】
    /// Dispatcher.StartTimer 是在 UI 线程上调回来的，
    /// 改那些被绑定的属性是安全的；普通 Timer 的回调在线程池里，
    /// 直接改 ObservableCollection 绑定的属性会炸。缺点是程序一关它就停了，
    /// 而这正好是我们要的——它本来只服务于屏幕上的那个数字。
    /// </summary>
    private void StartElapsedTicker()
    {
        Application.Current?.Dispatcher.StartTimer(
            TimeSpan.FromSeconds(20),
            () =>
            {
                // 两个集合都要刷：常驻项点了「10 分钟」也会走进行中、走表，
                // 只刷 TodayItems 的话，常驻带上那个「已进行 N 分钟」会一直停在旧数字上。
                foreach (var item in TodayItems.Concat(FloatingItems).Where(x => x.IsCounting).ToList())
                {
                    item.RefreshElapsed();
                }

                // 跨过日界那一刻时把"今天"翻过来。
                // 20 秒一拍：4:00 整到下一次 tick 之间最多差 20 秒，
                // 用户那一秒看到的还是"4 号的清单"，4:00:20 就变成 5 号了——
                // 而且改的是同一个集合的数据，不会闪一个空列表。
                CheckDayRollover();

                // 返回 true = 还要下一次；返回 false 这个定时器就结束了。
                return true;
            });
    }

    /// <summary>
    /// 日界跨过了就自动翻到新的一天（只对"本来就在看今天"的人）。
    ///
    /// 【为什么不能只靠 DateTime.Now.Date 判断】
    /// 日界是 0–6 点可调的。后台定时器跑的这一刻只该问 DayClock：
    /// 它才是"今天算到哪"的唯一答案。用户手动翻到别的日子时，
    /// 跨界不该把他弹回今天——那会像是"我翻页翻丢了"。
    /// </summary>
    private void CheckDayRollover()
    {
        var today = _clock.Today;

        if (today == _lastSeenToday)
        {
            return;
        }

        var wasViewingToday = SelectedDay == _lastSeenToday;
        _lastSeenToday = today;

        if (wasViewingToday)
        {
            // 先换日期再重新加载：列表里"逾期 N 天"、跳过态都按这一天的口径算。
            SelectedDate = today.ToDateTime(TimeOnly.MinValue);
        }

        _ = LoadCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// 界面上显示的那串列表。
    ///
    /// 【为什么用 ObservableCollection 而不是 List】
    /// ObservableCollection 会在内容增删时自动通知界面刷新（底层实现了 INotifyCollectionChanged）。
    /// 换成 List 的话，调用 Add/Remove 之后界面纹丝不动，必须手动告诉控件"数据变了"。
    /// 这是新手最容易卡住的一处：数据明明加了，界面却没反应。
    /// </summary>
    public ObservableCollection<ItemViewModel> TodayItems { get; } = new();

    /// <summary>
    /// 「一直悬着、还没到截止日的事」—— 独立一带，不并进 TodayItems。
    ///
    /// 【为什么必须是两个集合，而不是往 TodayItems 里塞一种特殊行】
    /// 完成率的分母是「今天一共安排了几件」，不含常驻项（见 UpdateSummary）。
    /// 常驻项一旦混进去，就会天天被算成「今天又没做完的一件」，
    /// 正好是 5.2 里最要避免的那一串欠账。分开装，分母一行都不用改。
    /// 它们也不滚动在主清单里，是靠 BindableLayout 列在清单上方的一小带。
    /// </summary>
    public ObservableCollection<ItemViewModel> FloatingItems { get; } = new();

    /// <summary>「以后」栏的大任务分组：大任务名 + 还没排日期的叶子（默认折叠，露前三条）。</summary>
    public ObservableCollection<ProjectGroupViewModel> ProjectGroups { get; } = new();

    /// <summary>
    /// 「今天做完的事」—— 和上面那一带对称，挂在清单底部（CollectionView.Footer）。
    ///
    /// 【为什么不再让完成的行留在主清单里】
    /// 这正是用户 11-22 22:00 问的「ddl 完成了之后去哪里了」：
    /// 完成的行混在未完成中间，只靠灰字和删除线区分；排序按 DueAt 走，
    /// 一条提前完成的「只有截止日」记录会掉到整张清单最末尾——
    /// 从最显眼的常驻带跳到最不显眼的位置，看起来就像"点完就没了"。
    /// 分成两段之后，做完的有一个固定去处，勾错了也能在原处勾回来。
    ///
    /// 【为什么用独立集合，而不是在同一条上加个"已完成"标记】
    /// 完成率的分母 = TodayItems.Count + DoneItems.Count（今天一共安排了几件），
    /// 分子就是 DoneItems.Count。两个数各自干净，不用在一个集合里挑拣。
    /// </summary>
    public ObservableCollection<ItemViewModel> DoneItems { get; } = new();

    /// <summary>底部那段只在真有做完的事时出现。</summary>
    public bool ShowDoneSection => DoneItems.Count > 0;

    /// <summary>
    /// 「今天跳过的事」。
    ///
    /// 【为什么它必须单独列一段】
    /// 跳过靠"藏起来"实现：点完跳过，那行当场从今日清单里消失。
    /// 于是跳过的结果在界面上是**不可见**的——用户看不到自己跳过什么，
    /// 也没法反悔（那一行根本点不着）。
    /// 单独列出来之后，"今天跳过的事"才是一个能被看见、被推翻的决定。
    ///
    /// 【为什么它不算完成率】
    /// 跳过 = 今天明确不做了，不该进分母（那是"放弃"才有的事）。
    /// 这段只负责显示，不参与任何统计。
    /// </summary>
    public ObservableCollection<ItemViewModel> SkippedItems { get; } = new();

    public bool ShowSkippedSection => SkippedItems.Count > 0;

    /// <summary>这一段是不是展开的。默认展开：藏起来就又看不见了。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SkippedToggleText))]
    public partial bool IsSkippedExpanded { get; set; } = true;

    public string SkippedSectionTitle => $"今天跳过的事 · {SkippedItems.Count} 件";

    public string SkippedToggleText => IsSkippedExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;

    /// <summary>
    /// 整张清单真的空了才提示"下一步怎么加"（空日引导）。
    ///
    /// 【为什么要单独判一次】
    /// EmptyView 只看 CollectionView 的主集合。把完成的挪走之后，
    /// "今天全做完了"会让主集合为空、于是弹出空日引导——
    /// 明明刚做完十件事，界面却说今天空着，这是最伤人的一句话。
    /// （顶部 SummaryText 已经说了"今天还没有安排"，这里只留加一条的引导，不重复。）
    /// </summary>
    // 跳过段也算"今天有安排过"：今天全跳过时不该同时说"今天还没有安排"。
    public bool ShowEmptyHint => TodayItems.Count == 0 && DoneItems.Count == 0
                                 && SkippedItems.Count == 0;

    /// <summary>
    /// 常驻带只在看「今天」时出现。翻到别的日子看的是那天发生过/该做什么，
    /// 不该混进「现在还悬着的事」——那是相对此刻说的，不是相对那一天。
    /// </summary>
    public bool ShowFloatingBand => IsViewingToday && FloatingItems.Count > 0;

    /// <summary>常驻带是否展开。默认展开，记住用户的选择。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FloatingToggleText))]
    public partial bool IsFloatingExpanded { get; set; } = true;

    /// <summary>
    /// 「今日待办 / 这天待办」这一栏是否展开。默认展开。
    ///
    /// 【为什么它也值得一个折叠】
    /// 这一页是三段竖向堆叠（今日待办 / 做完的事 / 跳过的事），
    /// 一天排十几条的时候，光今日待办就要滚两屏，"做完的事"永远在屏幕外。
    /// 想回看一天的结果，得先把待办折起来——那就得让它折得起来。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TodayToggleText))]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedTodaySummary))]
    public partial bool IsTodayExpanded { get; set; } = true;

    public string TodayToggleText => IsTodayExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;

    /// <summary>
    /// 折叠态摘要：「N 件待办已折叠」。
    ///
    /// 【为什么要有】
    /// 折叠状态会被记住（ui.todayExpanded）。下次打开时左栏只剩"今日待办 + 小箭头"，
    /// 顶部却还写着"已完成 0/4"——列表明明有东西，界面却像空的（走查时看到整片空白）。
    /// 标题旁报一句件数，至少说明"东西还在，只是收起来了"。
    /// 0 件时不显示（见 ShowCollapsedTodaySummary）。
    /// </summary>
    public string CollapsedTodaySummary => $"{TodayItems.Count} 件待办已折叠";

    /// <summary>折叠且当前这一天真有件时才显示摘要；展开着或 0 件都不显示。</summary>
    public bool ShowCollapsedTodaySummary => !IsTodayExpanded && TodayItems.Count > 0;

    /// <summary>「今天做完的事」是否展开。默认展开，记住用户的选择。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DoneToggleText))]
    public partial bool IsDoneExpanded { get; set; } = true;

    public string FloatingToggleText => IsFloatingExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;
    public string DoneToggleText => IsDoneExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;

    [RelayCommand]
    private void ToggleFloatingExpanded()
    {
        IsFloatingExpanded = !IsFloatingExpanded;
        Preferences.Default.Set(KeyFloatingExpanded, IsFloatingExpanded);
    }

    [RelayCommand]
    private void ToggleTodayExpanded()
    {
        IsTodayExpanded = !IsTodayExpanded;
        Preferences.Default.Set(KeyTodayExpanded, IsTodayExpanded);
    }

    [RelayCommand]
    private void ToggleDoneExpanded()
    {
        IsDoneExpanded = !IsDoneExpanded;
        Preferences.Default.Set(KeyDoneExpanded, IsDoneExpanded);
    }

    [RelayCommand]
    private void ToggleSkippedExpanded()
    {
        IsSkippedExpanded = !IsSkippedExpanded;
        Preferences.Default.Set(KeySkippedExpanded, IsSkippedExpanded);
    }

    // ================= 搜索 =================

    /// <summary>是否在搜索模式。</summary>
    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    /// <summary>搜索词。</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>搜索结果（跨日期）。</summary>
    public ObservableCollection<ItemViewModel> SearchResults { get; } = new();

    /// <summary>有没有搜出结果。</summary>
    [ObservableProperty]
    public partial bool HasSearchResults { get; set; }

    /// <summary>搜索过了但没结果。</summary>
    [ObservableProperty]
    public partial bool HasNoSearchResults { get; set; }

    [RelayCommand]
    private void OpenSearch()
    {
        IsSearchOpen = true;
        SearchText = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
    }

    [RelayCommand]
    private void CloseSearch()
    {
        IsSearchOpen = false;
        SearchText = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
    }

    [RelayCommand]
    private async Task RunSearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            SearchResults.Clear();
            HasSearchResults = false;
            return;
        }

        var items = await _itemRepository.SearchAsync(SearchText);
        SearchResults.Clear();
        foreach (var item in items)
        {
            SearchResults.Add(new ItemViewModel(item));
        }
        HasSearchResults = SearchResults.Count > 0;
        HasNoSearchResults = !HasSearchResults;
    }

    // ================= 当前查看的那一天 =================

    /// <summary>
    /// 当前正在看哪一天。
    ///
    /// 【为什么要能翻到其他日子，而不是只给"今天"】
    /// 只显示今天有两个实际后果：
    ///   1. 提前往某天放一件事后，在那一天到来之前根本找不到它，
    ///      等于"排好的计划在系统里是隐形的"；
    ///   2. 想回头看看昨晚做完什么，也没有地方可看——
    ///      而这个软件的正反馈恰恰建立在"看见自己做到过"这件事上。
    /// 所以翻日期不是锦上添花，是让"计划"这个词真正成立的前提。
    ///
    /// 【为什么默认是今天，而不是"上次看到的那天"】
    /// 记着上次的日子会导致某天打开软件看到的是三天前，
    /// 第一反应是"我的今天怎么空的"。这个软件的入口必须是"此刻"。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DayLabelText))]
    [NotifyPropertyChangedFor(nameof(RelativeDayText))]
    [NotifyPropertyChangedFor(nameof(IsViewingToday))]
    [NotifyPropertyChangedFor(nameof(IsNotViewingToday))]
    [NotifyPropertyChangedFor(nameof(TodaySectionTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    [NotifyPropertyChangedFor(nameof(DoneSectionTitle))]
    [NotifyPropertyChangedFor(nameof(AddPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowFloatingBand))]
    public partial DateTime SelectedDate { get; set; } = DateTime.Today; // 构造里会按日界重设

    /// <summary>日期选择器能用上的最早日期（防止误点到 1900 年那种无意义的位置）。</summary>
    public DateTime EarliestDate => new(2020, 1, 1);

    private DateOnly SelectedDay => DateOnly.FromDateTime(SelectedDate);

    /// <summary>中间那行大字："10月26日 星期一"。</summary>
    public string DayLabelText => SelectedDay.ToString("M月d日 dddd", new CultureInfo("zh-CN"));

    /// <summary>
    /// 紧跟着的相对说法：今天 / 明天 / 昨天 / 3 天后。
    ///
    /// 【为什么非要写这一句】
    /// 用户看日期时要自己在心里换算"11月2日离今天还有几天"，
    /// 多一次心算就多一点摩擦。而且这种换算很容易出错，
    /// 出错了就变成"我以为还有很久"——正是要防治的错觉。
    /// </summary>
    public string RelativeDayText
    {
        get
        {
            // 基准是「日界算出来的今天」：日界 4 点时，凌晨 1 点看前一天仍然写"今天"。
            var offset = SelectedDay.DayNumber - _clock.Today.DayNumber;
            return offset switch
            {
                0 => "今天",
                1 => "明天",
                2 => "后天",
                -1 => "昨天",
                > 0 => $"{offset} 天后",
                _ => $"{-offset} 天前"
            };
        }
    }

    public bool IsViewingToday => SelectedDay == _clock.Today;

    public bool IsNotViewingToday => !IsViewingToday;

    /// <summary>
    /// 左栏标题：看今天写「今日待办」，翻到别的日子写「这天待办」。
    ///
    /// 【为什么不能写死】翻到 13 日还写「今日待办」是在说错话——
    /// 那一栏列的是 13 日的待办，不是今天的。
    /// </summary>
    public string TodaySectionTitle => IsViewingToday ? "今日待办" : "这天待办";

    /// <summary>
    /// 列表为空时说的话，在看别的日子时会跟着变。
    ///
    /// 【为什么不再重复"今天还没有安排"】
    /// 顶部 SummaryText 已经写了"今天还没有安排"（非今天写"这一天还没有安排"），
    /// 列表里再说一遍就是同一件事说两遍。这里只留"下一步怎么做"那一句引导。
    /// </summary>
    public string EmptyHint => IsViewingToday
        ? "在下面加一条，哪怕只是「先看两分钟」。"
        : "可以提前把想做的事放进来，那天就自动出现。";

    /// <summary>
    /// 底部那一段的标题。
    ///
    /// 【为什么不是写死「今天做完的事」】
    /// 这张清单能翻到过去（看那天做了什么），翻过去再写"今天"就是错的。
    /// 和 DayLabelText 用同一套"今天/那天"的说法，界面上才不会同时出现两个时间口径。
    /// </summary>
    public string DoneSectionTitle => IsViewingToday ? "今天做完的事" : "这天做完的事";

    /// <summary>
    /// 底部输入框的提示语跟着「翻到哪天」和「选了哪种形态」一起变。
    /// 在翻到后天的时候看到"想做点什么？"会让人犹豫（是加到今天还是后天？），
    /// 写清楚"加到 10月28日"就不用猜；选了截止日/每天之后，
    /// 提示语再说一遍当前形态，是防「我以为在建普通待办」的最后一道保险。
    /// </summary>
    public string AddPlaceholder => NewItemShape switch
    {
        AddShape.Timed => $"加到 {SelectedDay:M月d日} 几点？",
        AddShape.Deadline => $"什么事，{DeadlineDate:M月d日} 前？",
        AddShape.Daily => NewRepeatRule switch
        {
            RepeatRuleKind.Workday => "工作日要做的事？",
            RepeatRuleKind.Weekend => "周末要做的事？",
            RepeatRuleKind.Monthly => "每月15号要做的事？",
            _ => "每天要做的事？"
        },
        _ => IsViewingToday ? "想做点什么？" : $"加到 {SelectedDay:M月d日}……"
    };

    [ObservableProperty]
    public partial string SummaryText { get; set; } = "今天还没有安排";

    [ObservableProperty]
    public partial double CompletionRatio { get; set; }

    [ObservableProperty]
    public partial string NewTitle { get; set; } = string.Empty;

    /// <summary>
    /// 这一条要建成哪种形态。默认「今天做」——最高频的动作不该多点一下。
    /// 每次「加入」之后会重置回这里，免得连着录第二条时还停在上一个形态。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShapeButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowTimePicker))]
    [NotifyPropertyChangedFor(nameof(ShowDatePicker))]
    [NotifyPropertyChangedFor(nameof(AddPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowRepeatPicker))]
    public partial AddShape NewItemShape { get; set; } = AddShape.Day;

    /// <summary>「每天」这一类下的重复规则：每天 / 工作日 / 周末 / 每月。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMonthlyDay))]
    [NotifyPropertyChangedFor(nameof(ShapeButtonText))]
    [NotifyPropertyChangedFor(nameof(AddPlaceholder))]
    public partial RepeatRuleKind NewRepeatRule { get; set; } = RepeatRuleKind.Daily;

    /// <summary>「每月」时挑几号，默认 15。</summary>
    [ObservableProperty]
    public partial int MonthlyDay { get; set; } = 15;

    /// <summary>选了「每天」且选择区收起时，显示重复规则的选择。</summary>
    public bool ShowRepeatPicker => !IsShapePickerOpen && NewItemShape == AddShape.Daily;

    /// <summary>重复规则选了「每月」时，再显示挑几号。</summary>
    public bool ShowMonthlyDay => ShowRepeatPicker && NewRepeatRule == RepeatRuleKind.Monthly;

    /// <summary>形态选择区是否展开。收起时第 5 行塌成 0 高，不占清单空间。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimePicker))]
    [NotifyPropertyChangedFor(nameof(ShowDatePicker))]
    [NotifyPropertyChangedFor(nameof(ShowRepeatPicker))]
    public partial bool IsShapePickerOpen { get; set; }

    [ObservableProperty]
    public partial TimeSpan NewTime { get; set; } = new(9, 0, 0);

    /// <summary>定点任务的结束时间（可选）。填了就按「开始–结束」显示，不填就按预计时长。</summary>
    [ObservableProperty]
    public partial TimeSpan NewEndTime { get; set; } = new(10, 0, 0);

    /// <summary>「只有截止日」形态下挑的截止日，默认一周后。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddPlaceholder))]
    public partial DateTime DeadlineDate { get; set; } = DateTime.Today.AddDays(7);

    /// <summary>截止日不许挑过去：新建出来的东西不该一落地就是欠账。</summary>
    public DateTime DeadlineMinDate => DateTime.Today;

    /// <summary>
    /// 形态按钮上那几个字。后缀用小写的 v 当下拉提示，是**故意不用 ▾ / ‹ ›**：
    /// 11-02 真事，界面写了系统字体里没有的字形，两个按钮全空，编译 0 错 0 警。
    /// ASCII 的 v 每个字体都有，长得也够像箭头。
    /// </summary>
    public string ShapeButtonText => NewItemShape switch
    {
        AddShape.Timed => "定点 v",
        AddShape.Deadline => "期限 v",
        AddShape.Daily => NewRepeatRule switch
        {
            RepeatRuleKind.Workday => "工作日 v",
            RepeatRuleKind.Weekend => "周末 v",
            RepeatRuleKind.Monthly => "每月 v",
            _ => "每天 v"
        },
        _ => "今天 v"
    };

    /// <summary>只有「定点」且形态选择区收起时才显示时间选择器。</summary>
    public bool ShowTimePicker => !IsShapePickerOpen && NewItemShape == AddShape.Timed;

    /// <summary>只有「只有截止日」且形态选择区收起时才显示日期选择器。</summary>
    public bool ShowDatePicker => !IsShapePickerOpen && NewItemShape == AddShape.Deadline;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>加载过程中又来了一次加载请求（见 LoadAsync 里的说明）。</summary>
    private bool _reloadPending;

    /// <summary>
    /// 「每天」的实例补到哪一天了。
    ///
    /// 【为什么记在内存里，而不是每次加载都补一遍】
    /// 补是幂等的，但没必要每翻一页查一次库；
    /// 记一个日期，软件开着跨过午夜时它会自动对不上，于是补出新的一条。
    /// </summary>
    private DateOnly _dailyEnsuredFor = DateOnly.MinValue;

    /// <summary>
    /// 上一次"按日界算出来的今天"。用来发现跨越日界那一刻（4:00 整切换）。
    /// 只问 DateTime 是不够的：用户可能手动挑了别的日子在看，
    /// 跨界时该跟着走的只有"本来就在看今天"的那一屏。
    /// </summary>
    private DateOnly _lastSeenToday = DateOnly.MinValue;

    /// <summary>
    /// 把「每天」的记录补到今天。
    ///
    /// 【为什么放在取清单之前，而不是做成一个后台任务】
    /// 少一个后台任务，就少一类"它没跑起来"的故障——
    /// 这个判断在 Item.SkippedAt 的注释里已经立过一次（跳过靠查询判断，不靠改状态）。
    /// 这里是同一个理由：谁要读清单，谁负责先补齐，顺序天然正确。
    ///
    /// 【失败为什么不弹窗】
    /// 补不出来只影响"今天看不到那条每天的事"，而今天的清单本来就在库里。
    /// 为它弹一个错误框，是把小问题放大成"软件坏了"。
    /// 不记 _dailyEnsuredFor，下次加载再试一次就够了。
    /// </summary>
    private async Task EnsureDailyInstancesAsync()
    {
        var today = _clock.Today;

        if (_dailyEnsuredFor == today)
        {
            return;
        }

        try
        {
            await _itemRepository.EnsureDailyInstancesAsync(today);
            _dailyEnsuredFor = today;
        }
        catch
        {
            // 见上面的说明：静默，下次重试。
        }
    }

    // ================= 命令 =================

    /// <summary>
    /// [RelayCommand] 会自动生成一个叫 LoadCommand 的属性（去掉方法名结尾的 Async）。
    /// XAML 里就写 Command="{Binding LoadCommand}"。
    /// 手写这个命令本来需要定义 ICommand 字段、写 CanExecute、还要处理同步异步，二三十行起步。
    /// </summary>
    [RelayCommand]
    private async Task LoadAsync()
    {
        //
        // 【忙的时候为什么不排队，而是记一下"待会儿再来一遍"】
        // 直接 return 会丢掉这次请求：用户连点了两下翻页，
        // 第二次很可能是在第一次加载还没结束时发生的，
        // 被丢掉之后界面显示的就是上一个日期的内容——日期变了、清单没变，
        // 用户会以为数据错了。
        // 记一个标记，等手头这轮跑完再补一次，最后一次的结果总能落到界面上。
        //
        if (IsBusy)
        {
            _reloadPending = true;
            return;
        }

        IsBusy = true;
        try
        {
            do
            {
                _reloadPending = false;
                await LoadForSelectedDayAsync();
            }
            while (_reloadPending);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>按当前选中的那一天读数据。</summary>
    private async Task LoadForSelectedDayAsync()
    {
        try
        {
            // 先补「每天」的实例，再读清单。
            // 顺序反了的话，跨天的第一次加载仍然看不到今天那条每天的事——
            // 要等下一次刷新才出现，用户会以为它又丢了。
            await EnsureDailyInstancesAsync();

            // 【为什么进行中的排最前】进行中的是"现在正在做"的那一件，
            // 最该待在眼睛落下的地方；埋在一堆待办里，扫一眼会以为没在做了。
            var items = (await _itemRepository.GetDayListAsync(SelectedDay))
                .OrderByDescending(i => i.Status == ItemStatus.InProgress)
                .ToList();

            TodayItems.Clear();
            DoneItems.Clear();
            foreach (var item in items)
            {
                // 做完的分到底部那一段，主清单只留还没了结的。
                // 按 Status 判而不是按 IsDone：两者现在一致，但 Status 是数据本身，
                // 少一层"VM 属性有没有同步"的依赖。
                //
                // 带上 SelectedDay：「逾期 N 天」以正在看的那天为基准，
                // 翻回 11-20 看那天到期的任务，不该写「逾期 5 天」。
                var vm = new ItemViewModel(item, listDay: SelectedDay);

                if (item.Status == ItemStatus.Done)
                {
                    DoneItems.Add(vm);
                }
                else
                {
                    TodayItems.Add(vm);
                }
            }

            // 今天跳过的（只对"今天"有意义：昨天跳过的那堆不算今天的事了）
            var skipped = SelectedDay == _clock.Today
                ? await _itemRepository.GetSkippedOnAsync(SelectedDay)
                : new List<Core.Entities.Item>();

            SkippedItems.Clear();
            foreach (var item in skipped)
            {
                SkippedItems.Add(new ItemViewModel(item, listDay: SelectedDay, isSkippedToday: true));
            }

            // 常驻带锚定「真实今天」，不跟 SelectedDay 走：它表达的是
            // 「从现在到截止日这一整段」，跟用户翻到哪一天无关。
            // 翻页时 ShowFloatingBand 会因为 IsViewingToday 变假而收起这一带。
            var today = _clock.Today;
            var floating = await _itemRepository.GetFloatingDeadlinesAsync(today, _clock.StartHour);

            FloatingItems.Clear();
            foreach (var item in floating)
            {
                FloatingItems.Add(new ItemViewModel(item, isFloating: true));
            }

            // 「以后」栏的大任务分组：活动大任务 + 还没排日期的叶子。
            var projectLeaves = await _projects.GetAllWithItemsAsync();
            ProjectGroups.Clear();
            foreach (var (project, projItems) in projectLeaves)
            {
                if (project.Status != ProjectStatus.Active)
                {
                    continue;
                }

                // 容器保留（进度由叶子算），叶子只留未了结的；整棵树交给分组去组装。
                var activeItems = projItems
                    .Where(i => ItemAxes.IsContainer(i)
                                || i.Status is not (ItemStatus.Done or ItemStatus.Abandoned))
                    .ToList();

                if (activeItems.Count > 0)
                {
                    ProjectGroups.Add(new ProjectGroupViewModel(project.Name, activeItems));
                }
            }

            // 到点没动：过了开始时间还挂着的事（只对"今天"有意义）。
            UpdateMissedStart(items);

            UpdateSummary();
            // FloatingItems / DoneItems 都是 ObservableCollection，
            // CollectionChanged 不会自动通知下面这几个计算属性，改完内容得手动喊一声：
            // 不喊的后果分别是——翻回今天常驻带不出现、底部"做完的事"不出现、
            // 以及"今天还没有安排"在该出现/该消失的时候没有动。
            OnPropertyChanged(nameof(ShowFloatingBand));
            OnPropertyChanged(nameof(ShowDoneSection));
            OnPropertyChanged(nameof(ShowSkippedSection));
            OnPropertyChanged(nameof(SkippedSectionTitle));
            OnPropertyChanged(nameof(ShowEmptyHint));
            OnPropertyChanged(nameof(ShowCollapsedTodaySummary));
            OnPropertyChanged(nameof(CollapsedTodaySummary));

            // 月历视图：清单数据这一轮改完之后跟着刷月历。
            // 放在末尾是为了让月历看到写后的数据（例如目标的「下一段」刚被清掉）；
            // 月历自己的异常在 LoadCalendarAsync 里单独兜住，不影响清单。
            if (IsMonthView)
            {
                await LoadCalendarAsync();
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    // ================= 左右分栏的比例（可拖，记住） =================

    /// <summary>
    /// 左栏占多少（0.2–0.8）。默认一半。
    ///
    /// 【为什么存 Preferences 而不是数据库】
    /// 它是"这台机器上这个窗口长什么样"，不是数据；换台机器重新拖一次也不心疼。
    /// 而且它要在页面构建时就可用，读 Preferences 是同步的，读库要等一次异步。
    /// </summary>
    private double _splitRatio = 0.5;

    private const string SplitRatioKey = "ui.splitRatio";

    /// <summary>左栏宽度（绑到 Grid.ColumnDefinitions）。</summary>
    public GridLength LeftColumnWidth => new(_splitRatio, GridUnitType.Star);

    /// <summary>右栏宽度。两边加起来是 1，分隔条本身占固定宽度。</summary>
    public GridLength RightColumnWidth => new(1 - _splitRatio, GridUnitType.Star);

    /// <summary>拖动分隔条时调用：ratio 是新的左栏占比（0–1），会被收进 0.2–0.8。</summary>
    public void SetSplitRatio(double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.2, 0.8);

        if (Math.Abs(clamped - _splitRatio) < 0.002)
        {
            return;
        }

        _splitRatio = clamped;
        OnPropertyChanged(nameof(LeftColumnWidth));
        OnPropertyChanged(nameof(RightColumnWidth));
    }

    /// <summary>松手时把比例存下来，下次打开还是这个样子。</summary>
    public void SaveSplitRatio() =>
        Preferences.Default.Set(SplitRatioKey, _splitRatio);

    private void LoadSplitRatio()
    {
        var saved = Preferences.Default.Get(SplitRatioKey, 0.5);
        _splitRatio = Math.Clamp(saved, 0.2, 0.8);
    }
}
