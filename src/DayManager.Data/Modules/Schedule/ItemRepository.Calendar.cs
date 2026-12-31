using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;

namespace DayManager.Data.Modules.Schedule;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Calendar.cs）：月历的取数。
///
/// 【为什么月历不复用 GetDayListAsync】
/// 那个方法是「某一天的清单」口径：今天/过去会把所有逾期未完成的旧账一起滚进来，
/// 每天看到的都是同一串欠账。月历要的是「每条只出现在它自己的日子」——
/// 逾期的不滚到每天，跳过的直接不显示。两套口径硬套在一起，要么月历每天糊成一团，
/// 要么清单不再兜住欠账。所以单独一条查询，条件写清楚、互不干扰。
/// </summary>
public partial class ItemRepository
{
    /// <summary>
    /// 取月历要显示的事项：本地时间范围 <paramref name="firstDay"/> 的日界时刻（含）
    /// 到 <paramref name="lastDayExclusive"/> 的日界时刻（不含）。
    ///
    /// 【落哪天由什么决定】
    ///   - 有 StartAt（定时事项）→ 按 StartAt 落在哪天；
    ///   - StartAt 为空（定日/只有截止日）→ 按 DueAt 落在哪天。
    /// 只查一个方向：StartAt 落在范围，或 StartAt 为空且 DueAt 落在范围。
    /// 这样一条「StartAt 在下个月、DueAt 在这个月」的记录不会在月历里出现两次。
    ///
    /// 【范围跟日界（2026-12-22 第一单 §5.2 / 设计稿 §10.3）】
    /// 月历也按日界算「哪一天」：区间是 [firstDay 的日界时刻, lastDayExclusive 的日界时刻)，
    /// 由 <see cref="DayBoundary.RangeOf"/> 换算（日界 4 点就是 04:00 → 次日 04:00）。
    /// 以前按自然日 00:00 切，会有两类错：
    ///   - 「12-22 01:00」日界 4 点属于 12-21，按自然日却被归到 22 日那格；
    ///   - 月初/月末凌晨的条目跨月时漏掉或归错月（12-01 02:00 属 11-30；01-01 02:00 属 12-31）。
    /// 调用方归格也必须用同一个 <c>DayBoundary.Resolve(moment, dayStartHour)</c>；
    /// 只改这里或只改归格都会让「查到的」和「放进去的」对不上。
    ///
    /// 【为什么跳过 / 放弃在查询里就排掉】
    /// 设计口径：月历上跳过、放弃不显示（和今天清单同一口径）。
    /// 月历不做「跳过那一天才藏」的精细判断——跳过的意思就是「这次不做了」，
    /// 给它在月历上留个影子只会让人以为那天还有事。
    ///
    /// 【为什么容器 / 守住类（Never）还要在内存里过 ItemAxes】
    /// 它们是「进不进清单」的准入判据，唯一出处是 Core 的 ItemAxes.EntersDayList；
    /// 在这里再抄一遍条件，以后口径一变就两处打架。月历的量级是一屏几十条，
    /// 内存过滤的代价可以忽略。
    ///
    /// 【已完成为什么不在查询里排掉】
    /// 「已完成不占格」是月历格子的展示口径，和 +N、日常计数同属 CalendarAgenda.Plan 的压缩规则；
    /// 取数仍把 Done 带回来（第二刀旧断言「完成的仍显示」保持成立，今天清单也照旧显示已完成）。
    /// 由 VM 交给纯函数统一剔除，保证「不列 / 不 +N / 不计日常」三条用的是同一份判断。
    /// </summary>
    /// <param name="firstDay">月历第一天（含；按它的日界时刻起算）。</param>
    /// <param name="lastDayExclusive">月历最后一天的后一天（不含；按它的日界时刻止）。</param>
    /// <param name="dayStartHour">
    /// 日界小时（设置里 0–6；默认 0 = 自然日）。必须与月历归格、今天高亮用的 DayClock.StartHour 是同一个值。
    /// 旧的两参调用默认 0，行为与第二刀的自然日口径一致。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    public async Task<List<Item>> GetMonthItemsAsync(
        DateOnly firstDay,
        DateOnly lastDayExclusive,
        int dayStartHour = 0,
        CancellationToken ct = default)
    {
        if (lastDayExclusive <= firstDay)
        {
            return new List<Item>();
        }

        // 用日界时刻翻成绝对时刻：库里存的是 UTC 毫秒，比较必须在同一把尺子上。
        // 区间左闭右开：[firstDay 日界时刻, lastDayExclusive 日界时刻)。
        var start = DayBoundary.RangeOf(firstDay, dayStartHour).Start;
        var end = DayBoundary.RangeOf(lastDayExclusive, dayStartHour).Start;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 写成一个 Where 里的 OR 而不是两次查询再 Concat：
        // 两个分支互斥（一个要求 StartAt 非空、一个要求为空），不会产生重复行，也就不需要 GroupBy。
        // 条件只用 EF 能翻译的比较，不把自定义方法塞进表达式树（那会运行时才炸）。
        var items = await db.Items
            .Where(x =>
                ((x.StartAt != null && x.StartAt >= start && x.StartAt < end)
                 || (x.StartAt == null && x.DueAt != null && x.DueAt >= start && x.DueAt < end))
                && x.Status != ItemStatus.Abandoned
                && x.Status != ItemStatus.Skipped)
            .ToListAsync(ct);

        return items
            // 准入判据走 Core 唯一出处：容器（ByChildren）和守住类（Never）不进月历。
            .Where(ItemAxes.EntersDayList)
            // 排序先按「这一条自己的时刻」，同一时刻再按人工排序号。
            // 同一天内的展示顺序（截止 → 定时 → 无时间待办）不靠这里的顺序，
            // 由 CalendarAgenda.Plan / CompareForDisplay 统一排（同一份规则冒烟可直接断言）。
            .OrderBy(x => x.StartAt ?? x.DueAt)
            .ThenBy(x => x.SortOrder)
            .ToList();
    }
}
