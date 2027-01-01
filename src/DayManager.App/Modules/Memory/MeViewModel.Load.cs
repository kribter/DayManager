using CommunityToolkit.Mvvm.Input;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Time;
using DayManager.Core.Common;
using DayManager.Core.Modules.Profile;
using DayManager.Data.Modules.Profile;

namespace DayManager.App.Modules.Memory;

/// <summary>
/// MeViewModel 的一部分（装载：画像 / 变化 / 记忆 / 成就 / 规矩）。
///
/// 【为什么拆】和 TimeViewModel 当初一样：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class MeViewModel
{
    /// <summary>
    /// 折叠时每块默认显示几条（2026-12-23 起按块各自折叠，三块各自算）。
    /// 新添的按时间倒序排在该块最上，所以折叠时也看得见；「展开全部（N）」的 N 是这块总数。
    /// </summary>
    private const int CollapsedCount = 5;

    /// <summary>
    /// 刷新「我」页：2026-12-19「朋友核心第一刀」起只显示「记忆」。
    ///
    /// 做成的 / 我是什么样（画像 + 变化）/ 规矩三张卡先收起（XAML IsVisible=False），
    /// 对应的加载方法保留但不调用——既不显示，也不在打开「我」页时白算画像、白扫库。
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
        await LoadMemoriesAsync();
        await LoadAchievementsAsync();

        // 2026-12-23 记忆轮：摘要先用缓存（本机库，毫秒级）把「它现在眼里的你」显示出来，
        // 再在后台向 API 要最新的一份（条目变了才重算）。刷新不 await：打开这一页不该等一次模型调用；
        // 拿不到就保留缓存显示，失败静默。
        await LoadSummaryFromCacheAsync();
        _ = RefreshMemorySummaryAsync();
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

    /// <summary>
    /// 加载 AI 关于用户的记忆（三主体都在内）。和画像一样，跟当前跨度无关。
    ///
    /// 【为什么用 GetAllAsync 而不是原来的 GetRecentAsync(50)】三块要能「展开全部（N）」：
    /// 旧库有 72 条、全归「你」，取最近 50 条的话「展开全部」也只有 50 条、另外 22 条永远看不到。
    /// 我页是专门来看记忆的地方，几十上百条一次读出来是本机毫秒级；拼提示词那边才需要截断。
    /// </summary>
    private async Task LoadMemoriesAsync()
    {
        var list = await _memories.GetAllAsync();

        // 打开「我」页只读已经记下的内容，不在这里触发蒸馏：
        // 2026-12-23 记忆轮改成「每天第一次打开 App 时自动整理昨天」（DailyMemoryService，后台静默），
        // 不在每次进这一页时都花一次模型调用；手动「＋ 添一条」走 AddMemoryAsync。
        Memories.Clear();
        foreach (var m in list)
        {
            Memories.Add(m);
        }

        HasMemories = Memories.Count > 0;
        HasNoMemories = !HasMemories;

        // 按主体分三块，只收有内容的；展 / 收状态按 _expandedMemorySubjects 还原
        // （刚点开就被自动刷新收起会很难受；刚添 / 改 / 删完也不该把展开的块收回）。
        RebuildMemoryGroups();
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
