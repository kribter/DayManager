using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Schedule;

namespace DayManager.Core.Modules.Proactive;

/// <summary>
/// 早晨那句里「这几个最快能开始」的候选。
///
/// 【为什么要代码排，不让模型自己挑】
/// 模型挑「先动哪件」时会按紧急 / 时长 / 截止日去算——那正是他自己脑子里
/// 已经算了八百遍、并且因此更不想动的那份清单。会拖延的人不缺优先级判断，
/// 缺的是启动。所以这里只按**启动门槛**排，而且排完把名字直接给它，
/// 它只负责把这几件说出来，不负责挑。
///
/// 【排序规则（只看门槛，不看重要性）】
/// 1. 预计时长最短的优先（没填时长的排最后，不猜）；
/// 2. 有「第一步」的优先（有现成的最小动作，不用自己想怎么开始）；
/// 3. 今天已经动过一点的优先（继续比开始容易）；
/// 4. **不按优先级 / 截止日排**——那会退化成「最该做的」。
///
/// 【为什么放在 Core】
/// 纯函数、不碰库；冒烟测试要能直接验证排序，不然只能等早上七点看它说什么。
/// </summary>
public static class MorningCandidates
{
    /// <summary>最多给几个。设计定稿：2–3 个，不足就全列。</summary>
    public const int Max = 3;

    /// <summary>
    /// 从今天的清单里挑候选。只挑「能开始」的：
    /// 已完成 / 已跳过 / 已放弃的不算，不判成败的也不算（它没有开始这个动作）。
    /// </summary>
    public static IReadOnlyList<Item> Pick(IReadOnlyList<Item> items, int max = Max)
    {
        if (items.Count == 0 || max <= 0)
        {
            return Array.Empty<Item>();
        }

        return items
            .Where(CanStart)
            .OrderBy(EstimateRank)
            .ThenBy(HasStepRank)
            .ThenBy(NotStartedRank)
            .ThenBy(x => x.SortOrder)
            .Take(max)
            .ToList();
    }

    /// <summary>这条能不能被当成「可以开始」的候选。</summary>
    public static bool CanStart(Item item)
    {
        if (item.Status is ItemStatus.Done or ItemStatus.Skipped or ItemStatus.Abandoned)
        {
            return false;
        }

        // 不判成败 = 没有「完成」这个动作（0 点上床睡觉这类）。
        // 递一个「先做 10 分钟」给它，等于把一条约束变成了待办，别这么干。
        if (item.VerdictMode == VerdictMode.Never)
        {
            return false;
        }

        // 阶段性目标是壳，自己不能开始。
        return !ItemAxes.IsContainer(item);
    }

    /// <summary>今天已经动过一点：正在计时，或者已经计过时。</summary>
    public static bool HasStartedToday(Item item) =>
        item.Status == ItemStatus.InProgress || item.ActualMinutes is > 0;

    /// <summary>给人看的一句话说明（写进提示词，让模型有材料可说）。</summary>
    public static string Describe(Item item)
    {
        var parts = new List<string>();

        if (item.EstimateMinutes is > 0)
        {
            parts.Add($"预计 {item.EstimateMinutes} 分钟");
        }

        if (!string.IsNullOrWhiteSpace(item.MinimalStep))
        {
            parts.Add($"第一步：{item.MinimalStep}");
        }

        if (HasStartedToday(item))
        {
            parts.Add("今天已经动过");
        }

        return parts.Count == 0 ? "没填时长" : string.Join("，", parts);
    }

    private static int EstimateRank(Item item) =>
        item.EstimateMinutes is > 0 ? item.EstimateMinutes.Value : int.MaxValue;

    private static int HasStepRank(Item item) =>
        string.IsNullOrWhiteSpace(item.MinimalStep) ? 1 : 0;

    private static int NotStartedRank(Item item) => HasStartedToday(item) ? 0 : 1;
}
