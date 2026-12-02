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

/// <summary>
/// TimeViewModel 的一部分（装载：画像 / 趋势 / 记忆 / 承诺 / 刷新）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class TimeViewModel
{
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

}
