using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.App.Services;
using DayManager.Core.Entities;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// 「我」页的 ViewModel：展柜（成就）+ 我是什么样（画像 / 变化）+ 它记的你（记忆）+ 我设过的规矩。
///
/// 【为什么从 TimeViewModel 里拆出来（2026-12-04）】
/// 页面早就拆了（时间页只留时间账），但两块还在共用一个 ViewModel：
/// 时间页的类里躺着"记的你/做成的/规矩"的加载与命令，「我」页反过来依赖时间页的字段。
/// 结果是任何一边加东西，另一边都被迫一起编译、一起回归；而"时间页"这个名字
/// 也一直在骗人——它手里的东西有一半根本不显示在时间页上。
///
/// 这是纯搬家：查询、命令、文案、刷新时机全部照旧，只是换了个宿主。
///
/// 【为什么这里没有自动刷新】
/// 「我」页要的是"我记得的那个人现在长什么样"，不是每秒都在变的数字。
/// 页面出现时刷一次就够；真实变化（刚记了一条成就、昨晚蒸馏了记忆）都发生在
/// 离开这一页的时候，回来时那一次刷新就会带上。
/// </summary>
public partial class MeViewModel : ObservableObject
{
    // 【文件地图】2026-12-04 拆分：
    //   本文件                    —— 状态、字段、构造
    //   MeViewModel.Load.cs       —— 装载（画像 / 变化 / 记忆 / 成就 / 规矩）
    //   MeViewModel.Commands.cs   —— 删除、改日期、凭证、停用规矩……
    // 分部类不改调用点，只是为了「改哪一块就开哪个文件」。

    /// <summary>
    /// 每日上下文。变化（趋势）从这里读——它是已经固化下来的历史，
    /// 不会因为后来改了一条旧任务就自己变。
    /// </summary>
    private readonly DailyContextRepository _contexts;

    /// <summary>
    /// 画像。和后端用的是同一个装配（<see cref="ProfileRepository"/>），
    /// 所以页面上这几个数就是 AI 手里那几个数，不会各说各的。
    /// </summary>
    private readonly ProfileRepository _profiles;

    private readonly MemoryRepository _memories;
    private readonly AchievementRepository _achievements;
    private readonly AchievementAttachmentService _attachments;
    private readonly RuleRepository _ruleRepository;
    private readonly PolicyRepository _policy;
    private readonly ApiClient _api;

    /// <summary>「今天从几点算起」的唯一出处（2026-12-05 统一日界）。</summary>
    private readonly DayClock _clock;

    /// <summary>
    /// 画像多久重算一次（只有强制刷新会绕过它）。
    ///
    /// 【为什么不是每次进来都重算】画画像要把最近 30 天的屏幕会话读出来再加权，
    /// 而它一天最多变一层。十分钟的缓存让"来回切两页"不必每次都等它。
    /// 「我」页自己的那次是 force：专门来看自己，用旧画像等于把昨天的自己当今天的。
    /// </summary>
    private static readonly TimeSpan ProfileRefreshInterval = TimeSpan.FromMinutes(10);

    /// <summary>上次算画像的时刻。默认值表示还没算过，第一次一定算。</summary>
    private DateTime _profileLoadedAt = DateTime.MinValue;

    public MeViewModel(
        DailyContextRepository contexts,
        ProfileRepository profiles,
        MemoryRepository memories,
        AchievementRepository achievements,
        AchievementAttachmentService attachments,
        RuleRepository ruleRepository,
        PolicyRepository policy,
        ApiClient api,
        DayClock clock)
    {
        _contexts = contexts;
        _profiles = profiles;
        _memories = memories;
        _achievements = achievements;
        _attachments = attachments;
        _ruleRepository = ruleRepository;
        _policy = policy;
        _api = api;
        _clock = clock;
    }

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
    /// 「看着自己的变化」：最近七天对比前七天。和画像是同一个问题的两半，
    /// 所以放在同一张卡里（上面"现在什么样"，下面"在往哪走"）。
    /// </summary>
    public ObservableCollection<TrendRow> TrendRows { get; } = new();

    /// <summary>「我是什么样」有没有内容（一行都没有时整块不占地方）。</summary>
    [ObservableProperty]
    public partial bool HasProfile { get; set; }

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
    /// 「它记的你」展开了没有。默认收起，只显示前五条。
    ///
    /// 【为什么默认前五条】
    /// 这一块是"AI 记下的关于我的事"，条目只会越来越多（一天一条，半年一百多）。
    /// 全部铺开的话，这一页会变成一面字墙，把「我是什么样」和规矩挤到看不见。
    /// 五条足够让人确认"它确实记着东西"，想细看的再点一下。
    /// </summary>
    [ObservableProperty]
    public partial bool IsMemoriesExpanded { get; set; }

    /// <summary>记忆多于五条才需要那个"展开"按钮。</summary>
    [ObservableProperty]
    public partial bool HasMoreMemories { get; set; }

    /// <summary>折叠按钮上的字。</summary>
    public string MemoriesToggleText => IsMemoriesExpanded
        ? "收起"
        : $"展开全部（{Memories.Count}）";

    partial void OnIsMemoriesExpandedChanged(bool value) => RebuildVisibleMemories();

    /// <summary>「它记的你」有没有内容。</summary>
    [ObservableProperty]
    public partial bool HasMemories { get; set; }

    /// <summary>「它记的你」还是空的。</summary>
    [ObservableProperty]
    public partial bool HasNoMemories { get; set; } = true;

    // ==================== 做成的（成就展柜 v1） ====================

    /// <summary>
    /// 成就。按"事情发生的时间"倒序，最近的在前。
    ///
    /// 【为什么和记忆分开放】记忆是 AI 的工作草稿（会被蒸馏合并），
    /// 成就是用户认定的事实（"我拿过省三"不能被模型改写）。两块数据两张表，界面也分开。
    /// </summary>
    public ObservableCollection<Achievement> Achievements { get; } = new();

    /// <summary>
    /// 展柜要显示的行：主题小标题 + 该主题下的成就。
    ///
    /// 【为什么在 ViewModel 里摊平成行，而不是 XAML 里嵌套分组】
    /// MAUI 没有"分组模板"，嵌套 BindableLayout 会变成"外层模板里再绑一层"，
    /// 滚动和折叠都要自己管。摊平之后只有一种行，XAML 一份模板就够。
    /// </summary>
    public ObservableCollection<AchievementRow> AchievementRows { get; } = new();

    [ObservableProperty]
    public partial bool HasAchievements { get; set; }

    [ObservableProperty]
    public partial bool HasNoAchievements { get; set; } = true;

    // ==================== 我设过的规矩 ====================

    /// <summary>他定过的规矩（含停用的）。</summary>
    public ObservableCollection<UserRule> Rules { get; } = new();

    [ObservableProperty]
    public partial bool HasRules { get; set; }

    [ObservableProperty]
    public partial bool HasNoRules { get; set; } = true;

    /// <summary>弹框用：当前窗口的页面（没有窗口时返回 null，调用方就别弹了）。</summary>
    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

    /// <summary>
    /// 展柜里的一行：要么是主题小标题，要么是一条成就。
    ///
    /// 【为什么合成一个类型】BindableLayout 只有一份模板，
    /// 用 IsHeader 在模板里二选一显示，比给两个 DataTemplate 选来选去简单。
    /// </summary>
    public sealed class AchievementRow
    {
        private AchievementRow(bool isHeader, string header, Achievement? item)
        {
            IsHeader = isHeader;
            Header = header;
            Item = item;
        }

        public bool IsHeader { get; }

        public string Header { get; }

        public Achievement? Item { get; }

        public bool IsItem => !IsHeader;

        /// <summary>是成就时它的标题（模板里少写一层路径）。</summary>
        public string Title => Item?.Title ?? string.Empty;

        public string Meta => Item?.Meta ?? string.Empty;

        public string Note => Item?.Note ?? string.Empty;

        /// <summary>有凭证就显示缩略图。</summary>
        public bool HasReceipt => !string.IsNullOrWhiteSpace(Item?.AttachmentPath);

        public string ReceiptPath => Item?.AttachmentPath ?? string.Empty;

        public Achievement? Achievement => Item;

        public static AchievementRow HeaderRow(string header) => new(true, header, null);

        public static AchievementRow ItemRow(Achievement item) => new(false, string.Empty, item);
    }
}

/// <summary>
/// "看着自己的变化"里的一行。
///
/// 【为什么只有 Label 和 Text 两个字段，没有颜色/图标】
/// 这一块最怕做成成绩单。不带颜色、不带箭头、不带符号，
/// 就只是一句"20 分钟 → 15 分钟，快了"——陈述方向，不打分。
///
/// 【为什么从 TimeViewModel.cs 搬过来】它只被「我」页用（画像 + 变化共用一份模板），
/// 跟着自己的视图模型走，别留在一个已经不认识它的类里。
/// </summary>
public record TrendRow(string Label, string Text);
