using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Modules.Memory;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Memory;

/// <summary>
/// MeViewModel 的一部分（记忆轮：摘要只读区 + 按主体分三块 + 每块折叠）。
///
/// 【为什么另开一个文件】MeViewModel 原来按「状态 / 装载 / 命令」分；
/// 2026-12-23 记忆轮加的东西（摘要刷新、三块分组与每块折叠）是一套独立的小机制，
/// 塞回哪个文件都会让那一块突然变长。放这里，改记忆展示只开这一个文件。
/// </summary>
public partial class MeViewModel
{
    /// <summary>当前展开着的块（按主体记）。重读列表 / 添删改后按它还原展开状态，不把用户刚展开的收回去。</summary>
    private readonly HashSet<MemorySubject> _expandedMemorySubjects = new();

    /// <summary>摘要刷新序号：每次发起 +1。响应回来时序号不是最新的就丢掉，免得慢的旧响应盖掉新摘要。</summary>
    private int _summaryRefreshVersion;

    /// <summary>
    /// 记忆三块（只包含有内容的块）。顺序固定按 <see cref="MemorySubjectText.DisplayOrder"/>：
    /// 你 → 你们 → 它；小标题由 <see cref="MemorySubjectText.GroupTitle"/> 给，不在这里另抄文案。
    ///
    /// 【为什么用分组对象，不把 72 条摊平】每块要各自折叠、各自记「展开全部（N）」，
    /// 摊平之后还得给每种行加标记，反而绕。三块 = 三个 <see cref="MemoryGroup"/>，
    /// XAML 里一层外层模板 + 一层条目模板就够，和主界面「项目分组 → 条目」同一套写法。
    /// </summary>
    public ObservableCollection<MemoryGroup> MemoryGroups { get; } = new();

    /// <summary>
    /// 顶部只读摘要「它现在眼里的你」的正文。
    /// 来源：先读 PolicyKeys.AiMemorySummary 缓存（秒开），再等 API 刷新成最新的一份。
    /// 不是手写、界面不提供编辑；想纠就改 / 删下面的条目，摘要会跟着重算。
    /// </summary>
    [ObservableProperty]
    public partial string SummaryText { get; set; } = string.Empty;

    /// <summary>有没有摘要。没有时整块隐藏（不摆一个空框）。</summary>
    [ObservableProperty]
    public partial bool HasSummary { get; set; }

    /// <summary>把一份摘要放到界面上；空 / 纯空白 = 没有摘要。</summary>
    private void ApplySummary(string? text)
    {
        var clean = (text ?? string.Empty).Trim();
        SummaryText = clean;
        HasSummary = clean.Length > 0;
    }

    /// <summary>
    /// 先从本地策略库读缓存（后端算好的摘要也存这里）。读失败静默——摘要区先空着，等 API。
    /// </summary>
    private async Task LoadSummaryFromCacheAsync()
    {
        try
        {
            ApplySummary(await _policy.GetRawAsync(PolicyKeys.AiMemorySummary));
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取记忆摘要缓存", ex);
        }
    }

    /// <summary>
    /// 向 API 要一份最新摘要，拿到就更新界面。
    ///
    /// 【为什么一律不 await 它】刷新可能触发一次模型重算（几十秒），而它不该拖住
    /// 「打开我页」或「添 / 改 / 删」这些动作——尤其添一条的按钮是 AsyncRelayCommand，
    /// 命令跑着的时候按钮是禁用的；为了等摘要把「＋ 添一条」锁半分钟是不可接受的。
    /// 所以列表先刷、摘要在后台回填；本方法内部吞掉所有异常，fire-and-forget 也不会炸。
    ///
    /// 【为什么成功返回 "" 也要应用】那是后端明确说「现在没有摘要」（比如刚删光记忆），
    /// 这时要把旧摘要藏掉；只有 null（没拿到）才保持当前显示不动。
    /// </summary>
    private async Task RefreshMemorySummaryAsync()
    {
        var version = Interlocked.Increment(ref _summaryRefreshVersion);

        try
        {
            var summary = await _api.RefreshMemorySummaryAsync();
            if (summary is null)
            {
                return;
            }

            // 期间又发起了更新的一次刷新（比如刚添 / 改 / 删完）：旧响应丢掉，别用旧摘要盖新摘要。
            if (version != Volatile.Read(ref _summaryRefreshVersion))
            {
                return;
            }

            ApplySummary(summary);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("刷新记忆摘要", ex);
        }
    }

    /// <summary>WP1：当前选中的分类筛选（null = 全部；否则按偏好/规矩/近况筛选）。</summary>
    [ObservableProperty]
    public partial MemoryCategory? SelectedMemoryCategory { get; set; }

    public string SelectedCategoryFilterText => SelectedMemoryCategory is { } c
        ? $"当前筛选：{c.Label()}"
        : "全部";

    [RelayCommand]
    private void FilterMemoryCategory(string? key)
    {
        SelectedMemoryCategory = string.IsNullOrWhiteSpace(key) || key == "all"
            ? null
            : MemoryLifecycleRules.ParseCategory(key);
        OnPropertyChanged(nameof(SelectedCategoryFilterText));
        RebuildMemoryGroups();
    }

    /// <summary>
    /// 按当前 <see cref="Memories"/> 重算分组：支持 WP1 三分类筛选，同时保留原三主体分组折叠。
    /// 展开状态按 <see cref="_expandedMemorySubjects"/> 还原。
    /// </summary>
    private void RebuildMemoryGroups()
    {
        MemoryGroups.Clear();

        IEnumerable<AiMemory> source = Memories;
        if (SelectedMemoryCategory is { } filter)
        {
            source = source.Where(m => m.Category == filter);
        }

        var filtered = source.ToList();
        foreach (var subject in MemorySubjectText.DisplayOrder)
        {
            var items = filtered.Where(m => m.Subject == subject).ToList();
            if (items.Count == 0)
            {
                continue;
            }

            MemoryGroups.Add(new MemoryGroup(
                subject,
                items,
                _expandedMemorySubjects.Contains(subject),
                CollapsedCount));
        }
    }

    /// <summary>展开 / 收起某一块；记住状态，重读后还原。</summary>
    [RelayCommand]
    private void ToggleMemoryGroup(MemoryGroup? group)
    {
        if (group is null)
        {
            return;
        }

        group.IsExpanded = !group.IsExpanded;

        if (group.IsExpanded)
        {
            _expandedMemorySubjects.Add(group.Subject);
        }
        else
        {
            _expandedMemorySubjects.Remove(group.Subject);
        }
    }
}

/// <summary>
/// 记忆卡里的一块（三主体之一）：标题 + 当前要显示的条目 + 折叠按钮。
///
/// 【为什么折叠状态在这一层、不放在 MeViewModel 里】每块各管各的展开；
/// 列表重读时 MeViewModel 用记忆着的展开主体把新对象还原成同样状态。
/// <see cref="Items"/> 只装"现在显示的那几条"：折叠时前 5 条，展开时全部——
/// 和以前「另开一个集合只装显示的那几条」是同一个思路，不碰数据本身。
/// </summary>
public sealed partial class MemoryGroup : ObservableObject
{
    private readonly IReadOnlyList<AiMemory> _all;
    private readonly int _collapsedCount;

    public MemoryGroup(MemorySubject subject, IReadOnlyList<AiMemory> items, bool isExpanded, int collapsedCount)
    {
        Subject = subject;
        // 小标题和 ActionSheet 的选项都从这里取，别在界面里另抄一份文案。
        Title = subject.GroupTitle();
        _all = items;
        _collapsedCount = collapsedCount;

        if (isExpanded)
        {
            // 触发 OnIsExpandedChanged → Rebuild（后面统一再 Rebuild 一次，两次都只是清空重填，无副作用）。
            IsExpanded = true;
        }

        Rebuild();
    }

    /// <summary>这块是哪个主体（重读后按它还原展开状态）。</summary>
    public MemorySubject Subject { get; }

    /// <summary>块的小标题（来自 <see cref="MemorySubjectText.GroupTitle"/>，三主体各一句）。</summary>
    public string Title { get; }

    /// <summary>这块一共有多少条（折叠按钮上的 N 是它，不是当前显示条数）。</summary>
    public int TotalCount => _all.Count;

    /// <summary>折叠时显示的那几条（展开时 = 全部）。</summary>
    public ObservableCollection<AiMemory> Items { get; } = new();

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>超过默认条数才需要折叠按钮；只有两三条的块不摆「展开全部」。</summary>
    public bool HasMore => _all.Count > _collapsedCount;

    /// <summary>折叠按钮上的字：默认「展开全部（N）」，展开后「收起」。</summary>
    public string ToggleText => IsExpanded ? "收起" : $"展开全部（{TotalCount}）";

    partial void OnIsExpandedChanged(bool value)
    {
        Rebuild();
        OnPropertyChanged(nameof(ToggleText));
    }

    private void Rebuild()
    {
        Items.Clear();

        var take = IsExpanded ? _all.Count : Math.Min(_collapsedCount, _all.Count);
        for (var i = 0; i < take; i++)
        {
            Items.Add(_all[i]);
        }
    }
}
