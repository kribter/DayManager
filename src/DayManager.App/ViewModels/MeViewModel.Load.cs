using CommunityToolkit.Mvvm.Input;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Planning;
using DayManager.Core.Profile;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// MeViewModel 的一部分（装载：画像 / 变化 / 记忆 / 成就 / 规矩）。
///
/// 【为什么拆】和 TimeViewModel 当初一样：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class MeViewModel
{
    /// <summary>
    /// 只刷新「我」页的四块：我是什么样（画像 + 变化）/ 它记的你 / 做成的 / 规矩。
    ///
    /// 【为什么不复用时间页那套整页 Load】
    /// 那个会重算环图、时间账——在这一页上全是白干，而且会让页面出现"图表闪一下"的噪声。
    /// 这里只读它需要的几张表。
    ///
    /// 【为什么画像 force】这一页是"专门来看自己"的，
    /// 用缓存里的旧画像等于把昨天的自己当成今天的。
    /// </summary>
    [RelayCommand]
    private async Task LoadMePageAsync()
    {
        await LoadProfileAsync(force: true);
        await LoadMemoriesAsync();
        await LoadAchievementsAsync();
        await LoadRulesAsync();
    }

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
    /// 抛上去会把整页的刷新打断，那才是真的坏了。
    /// </summary>
    private async Task LoadProfileAsync(bool force = false)
    {
        try
        {
            // "今天"用日结那套边界（凌晨 5 点算新一天），
            // 否则凌晨一点活跃的这段时间会被算到第二天去。
            // 日界问 DayClock（2026-12-05 统一）：画像的"今天"必须和日程页/完成率同一个答案。
            var today = _clock.Today;

            await LoadSelfFactsAsync(today, force);
            await LoadTrendAsync(today);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("画像/趋势加载失败", ex);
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

        var profile = await _profiles.BuildAsync(today, _clock.StartHour);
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

    /// <summary>加载成就。跟当前跨度无关，永远是最近的。</summary>
    private async Task LoadAchievementsAsync()
    {
        try
        {
            var list = await _achievements.GetRecentAsync(30);

            Achievements.Clear();
            foreach (var a in list)
            {
                Achievements.Add(a);
            }

            HasAchievements = Achievements.Count > 0;
            HasNoAchievements = !HasAchievements;

            RebuildAchievementRows();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("加载成就", ex);
        }
    }

    /// <summary>
    /// 按主题聚合：有主题的各自成组（「算法 · 3 项」），没主题的归到「其它」。
    ///
    /// 【为什么"其它"放最后】成就是"我做成了一件带名字的事"，
    /// 没主题的那些通常是零散的自述型（"学会了用 grep"），
    /// 放在最前面会把有主题的重点挤下去。
    /// </summary>
    private void RebuildAchievementRows()
    {
        AchievementRows.Clear();

        var groups = Achievements
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Topic) ? "其它" : x.Topic!.Trim())
            .OrderBy(g => g.Key == "其它" ? 1 : 0)
            .ThenByDescending(g => g.Max(x => x.AchievedAt));

        foreach (var group in groups)
        {
            var items = group.OrderByDescending(x => x.AchievedAt).ToList();

            // 只有一个主题的时候不写小标题：一行「算法 · 1 项」再跟一条，纯属噪音。
            if (groups.Count() > 1)
            {
                AchievementRows.Add(AchievementRow.HeaderRow($"{group.Key} · {items.Count} 项"));
            }

            foreach (var item in items)
            {
                AchievementRows.Add(AchievementRow.ItemRow(item));
            }
        }
    }

    private async Task LoadRulesAsync()
    {
        try
        {
            var list = await _ruleRepository.GetAllAsync();

            Rules.Clear();
            foreach (var r in list)
            {
                Rules.Add(r);
            }

            HasRules = Rules.Count > 0;
            HasNoRules = !HasRules;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("加载规矩", ex);
        }
    }
}
