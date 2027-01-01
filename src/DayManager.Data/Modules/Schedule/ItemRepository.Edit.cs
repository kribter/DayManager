using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.Data.Modules.Schedule;

/// <summary>
/// ItemRepository 的一部分（ItemRepository.Edit.cs）。
///
/// 【为什么拆】2026-12-02 把大文件按职责切开：一个类上千行之后，
/// 改一处要先把整个文件读一遍。分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemRepository
{
    /// <summary>
    /// 改期后清掉这条记录的「到点提醒」状态（2026-12-23 P2-6 旧账）。
    ///
    /// 【为什么要清】到点提醒用两个键记进度（键格式与 BeforeReminderService 的 BeforeKey/DelayKey 一致）：
    ///   proactive.before.{id:N} = "1"            → 这一次已经提醒过，不会再响；
    ///   proactive.before.delay.{id:N} = 本地时间 → 「推后 10 分钟」的到点时刻。
    /// 旧实现改期只动 StartAt / DueAt，键还留着：已经提醒过的日程改到以后，BeforeReminderRules
    /// 看到 before="1" 直接返回 None，再也不会提醒；推后过的同理。
    /// 所以只要「提醒所依赖的时刻」变了（StartAt 或 DueAt），就把这两个键一起清掉，让新时间重新走提醒。
    ///
    /// 【为什么放在仓储的写入口，而不是 AI / UI 各清一遍】
    /// 改期有四个入口：界面保存与 AI update_item 落到 SaveScheduleAsync / SetDeadlineWithTimeAsync、
    /// 到点没动走 RescheduleAsync、改截止走 SetDeadlineAsync。它们全在 ItemRepository.Edit.cs 里，
    /// 键与日程字段又在同一个 DbContext、同一次 SaveChanges 里改，不会出现「日程改了、键没清」或相反。
    ///
    /// 【为什么只改结束时刻不清】提醒只看 StartAt（前 10 分钟 / 到点补偿 / 推后）：
    /// 已经提醒过的条目只把结束时刻往后挪，不该让它在补偿窗口里再响一次。
    /// 改 DueAt（截止日换天）也算改期：顺带清掉可能残留的旧键（例如以前是定时日程时留下的）。
    /// </summary>
    private static async Task ClearBeforeReminderStateAsync(AppDbContext db, Guid id, CancellationToken ct)
    {
        var suffix = id.ToString("N");
        var beforeKey = PolicyKeys.ProactiveBeforePrefix + suffix;
        var delayKey = PolicyKeys.ProactiveBeforePrefix + "delay." + suffix;

        var stale = await db.PolicySettings
            .Where(x => x.Key == beforeKey || x.Key == delayKey)
            .ToListAsync(ct);

        if (stale.Count > 0)
        {
            db.PolicySettings.RemoveRange(stale);
        }
    }

    /// <summary>这一次日程写入有没有改到「提醒依赖的时刻」（StartAt / DueAt）。</summary>
    private static bool ReminderTimingChanged(
        DateTimeOffset? oldStart, DateTimeOffset? oldDue, DateTimeOffset? newStart, DateTimeOffset? newDue) =>
        oldStart != newStart || oldDue != newDue;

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

        var oldStart = item.StartAt;
        var oldDue = item.DueAt;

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

        // 改了提醒依赖的时刻（StartAt / DueAt）→ 清掉 before / delay 键，改期后仍会提醒。
        if (ReminderTimingChanged(oldStart, oldDue, item.StartAt, item.DueAt))
        {
            await ClearBeforeReminderStateAsync(db, id, ct);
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

        var oldStart = item.StartAt;
        var oldDue = item.DueAt;

        item.StartAt = null;
        item.DueAt = DateHelper.EndOfDay(deadline);
        item.Shape = ItemShape.DeadlineOnly;

        if (ReminderTimingChanged(oldStart, oldDue, item.StartAt, item.DueAt))
        {
            await ClearBeforeReminderStateAsync(db, id, ct);
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// 把一条改成「只有截止日」，并且截止可以精确到某个时刻（2026-12-20 第二刀）。
    ///
    /// 【为什么单独开一个方法】
    /// 旧的 <see cref="SetDeadlineAsync"/> 只能写到当天 23:59:59.999；而「周五 18:00 截止」
    /// 要的是 DueAt = 周五 18:00。DueAt 本来就是 DateTimeOffset，能装下时刻——
    /// 缺的只是一个不把时间抹平的写入口。把时刻放进 DueAt（而不是 StartAt）：
    /// 这条记录仍然是「只有截止日」，不算今天该做完，也不进「开始前 10 分钟」提醒；
    /// 月历按 DueAt 的时刻显示 `⚑ 18:00`，今天清单副标题也能直接读出「18:00 截止」。
    ///
    /// 【为什么把 StartAt / EndAt 一并清空】
    /// 截止日没有「开始 / 结束」这回事。留着旧的 StartAt 会让它同时落进
    /// 「定时日程」和「截止」两套口径里（重复出现、提醒也乱）。
    /// </summary>
    public async Task<Item?> SetDeadlineWithTimeAsync(
        Guid id, DateOnly deadline, TimeSpan? time, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        var oldStart = item.StartAt;
        var oldDue = item.DueAt;

        item.StartAt = null;
        item.EndAt = null;
        item.DueAt = time is null
            ? DateHelper.EndOfDay(deadline)
            : DateHelper.StartOfDay(deadline).Add(time.Value);
        item.Shape = ItemShape.DeadlineOnly;
        item.CompletionMode = CompletionMode.Once;
        item.RRule = null;

        if (ReminderTimingChanged(oldStart, oldDue, item.StartAt, item.DueAt))
        {
            await ClearBeforeReminderStateAsync(db, id, ct);
        }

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

    /// <summary>
    /// 改「判不判成败」：Never = 一直不判（守住类，不进完成率分母），Judged = 正常判。
    ///
    /// 【为什么单独开一个方法】
    /// 和改优先级一样，这是一个"待遇"开关，只该动 VerdictMode 这一列；
    /// 走 UpdateDetailsAsync 会顺带重写标题 / 备注 / 预计，传错一次就把别的字段冲掉了。
    /// </summary>
    public async Task<Item?> SetVerdictModeAsync(Guid id, VerdictMode mode, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null)
        {
            return null;
        }

        item.VerdictMode = mode;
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

    /// <summary>WP4：修改重复事项实例时二选一（仅本次 vs 以后全部），改单次不污染母版与后续周期。</summary>
    public async Task<Item?> UpdateRecurrenceScopeAsync(
        Guid id,
        bool applyToFuture,
        string? newTitle = null,
        TimeSpan? newTime = null,
        TimePeriod? newPeriod = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var instance = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (instance is null)
        {
            return null;
        }

        ApplyInstanceEdit(instance, newTitle, newTime, newPeriod);

        if (applyToFuture && instance.RecurrenceParentId is { } parentId)
        {
            var parent = await db.Items.FirstOrDefaultAsync(x => x.Id == parentId, ct);
            if (parent is not null)
            {
                ApplyInstanceEdit(parent, newTitle, newTime, newPeriod);
            }
        }

        await db.SaveChangesAsync(ct);
        return instance;
    }

    private static void ApplyInstanceEdit(Item target, string? newTitle, TimeSpan? newTime, TimePeriod? newPeriod)
    {
        if (!string.IsNullOrWhiteSpace(newTitle))
        {
            target.Title = newTitle.Trim();
        }

        if (newPeriod is { } period)
        {
            target.TimePeriod = period;
        }

        if (newTime is { } time && target.StartAt is { } start)
        {
            var localDate = start.LocalDateTime.Date;
            var nextLocal = localDate + time;
            target.StartAt = new DateTimeOffset(nextLocal, TimeZoneInfo.Local.GetUtcOffset(nextLocal));
            target.Shape = ItemShape.Timed;
        }
    }

    /// <summary>WP4：0 分钟任务勾完成时，零摩擦 5 秒 Toast 补录专注时长。</summary>
    public async Task<Item?> AddRetroactiveMinutesAsync(Guid id, int minutes, CancellationToken ct = default)
    {
        if (minutes <= 0) return null;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var item = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null) return null;
        item.ActualMinutes = (item.ActualMinutes ?? 0) + minutes;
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

        var oldStart = item.StartAt;
        var oldDue = item.DueAt;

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
            item.RRule = string.IsNullOrWhiteSpace(rrule) ? DayManager.Core.Modules.Schedule.RepeatRule.Daily : rrule;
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

        // 改了提醒依赖的时刻（StartAt / DueAt）→ 清掉 before / delay 键，改期后仍会提醒。
        // 只改标题/备注不走这里；只改 EndAt、或原样重存（时刻没动）也不会误清。
        if (ReminderTimingChanged(oldStart, oldDue, item.StartAt, item.DueAt))
        {
            await ClearBeforeReminderStateAsync(db, id, ct);
        }

        await db.SaveChangesAsync(ct);
        return item;
    }
}
