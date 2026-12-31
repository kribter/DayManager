using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 今天「排不排得下」的判断。
///
/// 【为什么这是拖延的根因】定稿：只有日期没有时段的日程不占今天的位置，所以永远可以推。
/// 所以这里不回答"你还剩多少时间"（那是假精确，会变成压力），只回答两件事：
///   ① 今天还有几件**没排时段**（没排 = 随时可以推到明天）；
///   ② 今天排下来的量是否**明显超出平时**（超了才说一句，平时一个字都不说）。
/// </summary>
public sealed record DayLoad(int PlannedMinutes, int CapacityMinutes, int UnplacedCount)
{
    /// <summary>平时的量还不知道（第一次用还没问过）→ 不做超载判断。</summary>
    public bool CapacityKnown => CapacityMinutes > 0;

    /// <summary>
    /// 明显超了：排下来的超过平时那档的 1.25 倍。
    ///
    /// 【为什么要留 25% 余量】刚好超过一点就提醒，等于天天提醒；
    /// 而这个提醒的价值在于"今天确实排冒了"，不是"你今天又超了一分钟"。
    /// </summary>
    public bool IsOverloaded =>
        CapacityKnown && PlannedMinutes > CapacityMinutes * 1.25;

    /// <summary>要不要提示"有几件没排时段"。</summary>
    public bool HasUnplaced => UnplacedCount > 0;

    /// <summary>
    /// 超载时那句话。
    ///
    /// 【为什么不说"你还有 X 小时"】定稿明确：不显示精确余额。
    /// 只给一个能对上经验的说法（小时取整），并指向"怎么处理"，不给数字压力。
    /// </summary>
    public string OverloadText =>
        IsOverloaded
            ? $"今天已经排了 {PlannedMinutes / 60.0:0.#} 小时，比平时多"
            : string.Empty;

    /// <summary>「还有 N 件没排时段」这句话。</summary>
    public string UnplacedText =>
        HasUnplaced ? $"还有 {UnplacedCount} 件没排时段——不排就会一直推" : string.Empty;
}

/// <summary>把清单折算成"今天的量"。</summary>
public static class DayLoadCalculator
{
    /// <summary>
    /// 算今天的负载。
    /// </summary>
    /// <param name="todayItems">今天清单里的条目（已按界面口径筛过）。</param>
    /// <param name="capacityMinutes">平时一天的可用时长（问过一次）；0 = 还不知道。</param>
    public static DayLoad Compute(IReadOnlyList<Item> todayItems, int capacityMinutes)
    {
        var planned = 0;
        var unplaced = 0;

        foreach (var item in todayItems)
        {
            // 容器不进（进度按子项），守住类不进（没有"做完"这回事）。
            if (!ItemAxes.EntersDayList(item))
            {
                continue;
            }

            if (item.Status is ItemStatus.Done or ItemStatus.Abandoned)
            {
                continue;
            }

            planned += item.EstimateMinutes ?? DefaultEstimateMinutes;

            if (IsUnplaced(item))
            {
                unplaced++;
            }
        }

        return new DayLoad(planned, capacityMinutes, unplaced);
    }

    /// <summary>
    /// 这条算不算「没排时段」：只有日期、没有钟点。
    ///
    /// 【为什么单独提出来】今天的提示带、卡片上的「未排时间」黄色小标、
    /// 晚间总结里的那一句，读的都必须是同一份判据——三处各写一遍，
    /// 迟早出现"提示带说有 2 件、卡片上却 1 个标都没有"。
    /// 定段（只有截止日）本来就不属于某一天，不算；容器/守住类不进清单，也不算。
    /// </summary>
    public static bool IsUnplaced(Item item) =>
        ItemAxes.EntersDayList(item)
        && item.Status is not (ItemStatus.Done or ItemStatus.Abandoned)
        && item.Shape != ItemShape.DeadlineOnly
        && item.StartAt is null;

    /// <summary>
    /// 没写预计用时的条目按多少分钟折算。
    ///
    /// 【为什么要有这个数】大半条目不会填预计时长；不计的话"今天的量"会被系统性低估，
    /// 超载就永远判不出来。20 分钟是"一次坐下来能干完"的中位估计。
    /// </summary>
    public const int DefaultEstimateMinutes = 20;
}
