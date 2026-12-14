using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Repositories;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Edit.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
    /// <summary>
    /// 改期：把一条记录挪到另一天（可以给具体几点，也可以只给日期）。
    ///
    /// 【为什么单独做一个方法，而不是让调用方自己改 StartAt / DueAt】
    /// "改期"看起来只是改两个字段，但它藏着一个规则：
    /// **给了具体几点就清掉截止时间，只给日期就清掉开始时间。**
    /// 两个都在的时候，这条记录到底算"到点要做"还是"当天要做完"是说不清的，
    /// 而 AI 在改期时最容易犯的错就是只改一个、留下另一个变成互相矛盾的脏数据。
    /// 规则收在这里，AI 那边只需要说"挪到哪天、几点"。
    /// </summary>
    public async Task<Item?> RescheduleAsync(Guid id, DateOnly day, TimeSpan? time = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        if (time is null)
        {
            // 只给日期：它是"那天要做完"，给一个截止时刻，不留具体开始时间。
            // Shape 也要跟着改成定日——否则一条「只有截止日」的事被改到某天后，形态还是旧的。
            item.StartAt = null;
            item.DueAt = DateHelper.EndOfDay(day);
            item.Shape = ItemShape.DayTask;
        }
        else
        {
            // 给了几点：它是"那天那个时刻开始"，不再需要截止时间，形态改成定点。
            item.StartAt = DateHelper.StartOfDay(day).Add(time.Value);
            item.DueAt = null;
            item.Shape = ItemShape.Timed;
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 「到点没动」处理时选了今晚补 / 明天 → 被推次数 +1（只在"到点没动"的处理列表里显示）。
    /// </summary>
    public async Task<Item?> BumpDeferCountAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.DeferCount++;
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 把一条改成「只有截止日」（待办 → 期限）。
    /// 改形态里的"日期三态自然流动"：待办/定点改成"只剩截止日"后，不再属于某一天。
    /// </summary>
    public async Task<Item?> SetDeadlineAsync(Guid id, DateOnly deadline, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.StartAt = null;
        item.DueAt = DateHelper.EndOfDay(deadline);
        item.Shape = ItemShape.DeadlineOnly;

        await db.SaveChangesAsync(ct);
        return item;
    }

    public async Task<Item?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("标题不能为空", nameof(title));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Title = title.Trim();
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>标 / 取消「重要」星标。只一个可选的重要档，不做三档（设计定稿 2.6）。</summary>
    public async Task<Item?> SetPriorityAsync(Guid id, Priority priority, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Priority = priority;
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>详情页一次更新标题 / note / 预计用时 / 重要星标。</summary>
    /// <summary>记一句"停在哪"。传空 = 清掉。</summary>
    public async Task<Item?> SetProgressNoteAsync(Guid id, string? note, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        var clean = note?.Trim();
        item.ProgressNote = string.IsNullOrEmpty(clean) ? null : (clean.Length > 200 ? clean[..200] : clean);
        await db.SaveChangesAsync(ct);

        return item;
    }

    public async Task<Item?> UpdateDetailsAsync(
        Guid id, string title, string? notes, int? estimateMinutes, Priority priority, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Title = title.Trim();
        item.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        item.EstimateMinutes = estimateMinutes;
        item.Priority = priority;
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 只改标题和备注（「标题存量清理」应用建议时用）。
    ///
    /// 【为什么不复用 UpdateDetailsAsync】那个还要传预计时长和优先级，
    /// 清理标题不该碰这两样——传错一次就把用户标的重要星标冲掉了。
    /// </summary>
    public async Task<Item?> UpdateTitleAndNotesAsync(Guid id, string title, string? notes, CancellationToken ct = default)
    {
        var cleanTitle = title.Trim();
        if (cleanTitle.Length == 0)
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.Title = cleanTitle;
        item.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>改日期 + 开始/结束时间（有开始时间=定点，无=定日）。</summary>
    /// <summary>
    /// 详情页保存「形态 + 日期 + 时间」。
    /// 形态（shape）和是否每天（daily）决定语义；时间（start/end）独立可填——
    /// 任何形态都能带时间：一次带时间=定点、截止日带时间=截止到几点、每天带时间=每天几点。
    /// </summary>
    public async Task<Item?> SaveScheduleAsync(
        Guid id, DateOnly day, TimeSpan? startTime, TimeSpan? endTime,
        ItemShape shape, bool daily, string? rrule = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        DateTimeOffset? startAt = startTime is null
            ? null
            : DateHelper.StartOfDay(day).Add(startTime.Value);
        DateTimeOffset? endAt = endTime is null
            ? null
            : DateHelper.StartOfDay(day).Add(endTime.Value);

        item.StartAt = startAt;
        item.EndAt = endAt;
        item.Shape = shape;

        if (daily)
        {
            item.CompletionMode = CompletionMode.PerOccurrence;
            // 没指定规则就按"每天"；指定了就照指定的来（工作日 / 周末）。
            item.RRule = string.IsNullOrWhiteSpace(rrule) ? DayManager.Core.Planning.RepeatRule.Daily : rrule;
        }
        else
        {
            item.CompletionMode = CompletionMode.Once;
            item.RRule = null;
        }

        if (shape == ItemShape.DeadlineOnly)
        {
            // 截止日：DueAt = 截止日 + 结束时间（没填时间就当天 23:59）。
            item.DueAt = endAt ?? DateHelper.EndOfDay(day);
        }
        else
        {
            // 一次/每天：无时间 DueAt=当天 23:59；有时间 DueAt=null（靠 StartAt 定点）。
            item.DueAt = startAt is null ? DateHelper.EndOfDay(day) : null;
        }

        await db.SaveChangesAsync(ct);
        return item;
    }
}
