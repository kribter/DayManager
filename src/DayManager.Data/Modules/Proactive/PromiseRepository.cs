using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Proactive;

/// <summary>
/// 委托（旧名"承诺账"）的读写。
///
/// 【2026-12-03 换形态】这里原来记的是"AI 自己表的态"（我记着 / 我陪你），
/// 结果是模型每轮都在汇报自己欠了几件事，把闲聊变成年终述职。
/// 现在只装一种东西：**用户明确让它到点做/说的事**（委托）。
/// 旧的自由承诺一次性标 Cancelled，不删行——历史留着，界面再不读。
/// </summary>
public class PromiseRepository
{
    /// <summary>委托的来源标记。也是"旧数据 vs 新数据"的分界线，见 <see cref="CloseLegacyAsync"/>。</summary>
    public const string DelegationSource = "用户委托";

    private readonly IDbContextFactory<AppDbContext> _factory;

    public PromiseRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// 一次性关掉旧的自由承诺账：把所有还不是"委托"来源的挂起项标成 Cancelled。
    ///
    /// 【为什么在启动时做，而不是写迁移】
    /// 迁移是"表结构"的事，这是一次性数据清洗，且要能重复执行（第二次跑影响 0 行）。
    /// 它还必须能说清自己做了什么——返回值会写进日志。
    /// </summary>
    public async Task<int> CloseLegacyAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var legacy = await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending && x.Source != DelegationSource)
            .ToListAsync(ct);

        foreach (var row in legacy)
        {
            row.Status = PromiseStatus.Cancelled;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return legacy.Count;
    }

    /// <summary>
    /// 落一条委托。同一天、同一内容已经有一条挂着的就不再写（返回 null）。
    ///
    /// 【为什么要去重】模型很容易在同一轮对话里把同一句话记两遍，
    /// 到点时它就会把同一件事问两遍——那不像记性好，像复读。
    /// </summary>
    public async Task<Promise?> AddDelegationAsync(
        string content,
        DateTimeOffset dueAt,
        Guid? relatedItemId = null,
        PromiseTriggerKind triggerKind = PromiseTriggerKind.Time,
        Guid? triggerItemId = null,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var day = DateOnly.FromDateTime(dueAt.LocalDateTime);

        var sameDay = await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending && x.DueAt != null)
            .ToListAsync(ct);

        var duplicate = sameDay.Any(x =>
            x.Content == content && DateOnly.FromDateTime(x.DueAt!.Value.LocalDateTime) == day);

        if (duplicate)
        {
            return null;
        }

        var promise = new Promise
        {
            Content = content,
            DueAt = dueAt,
            Source = DelegationSource,
            RelatedItemId = relatedItemId,
            TriggerKind = triggerKind,
            TriggerItemId = triggerItemId,
            Status = PromiseStatus.Pending
        };
        db.Promises.Add(promise);
        await db.SaveChangesAsync(ct);

        return promise;
    }

    /// <summary>WP2：创建带 3 行规则（触发/动作/边界）和强弱时效的「约定」。</summary>
    public async Task<Promise> AddStructuredPromiseAsync(
        string content,
        string triggerRule,
        string actionRule,
        string boundaryRule,
        PromiseUrgency urgency = PromiseUrgency.Weak,
        DateTimeOffset? dueAt = null,
        bool isRecurring = false,
        string? scheduleExpr = null,
        Guid? memoryRefId = null,
        Guid? relatedItemId = null,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var promise = new Promise
        {
            Content = content,
            TriggerRule = triggerRule,
            ActionRule = actionRule,
            BoundaryRule = boundaryRule,
            Urgency = urgency,
            DueAt = dueAt,
            IsRecurring = isRecurring,
            ScheduleExpr = scheduleExpr,
            MemoryRefId = memoryRefId,
            RelatedItemId = relatedItemId,
            Source = DelegationSource,
            Status = PromiseStatus.Pending,
            IsSilenced = false
        };
        db.Promises.Add(promise);
        await db.SaveChangesAsync(ct);
        return promise;
    }

    /// <summary>WP2：仅取「进行中」（未静默且 Pending）约定列表。</summary>
    public async Task<List<Promise>> GetActiveAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending && !x.IsSilenced)
            .OrderBy(x => x.DueAt)
            .ThenByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>WP2：仅取「已静默」约定列表。</summary>
    public async Task<List<Promise>> GetSilencedAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending && x.IsSilenced)
            .OrderByDescending(x => x.UpdatedAt)
            .ToListAsync(ct);
    }

    /// <summary>WP2：按 id 取单条约定。</summary>
    public async Task<Promise?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
    }

    /// <summary>WP2：修改第 2 行「动作」规则（或顺手更新触发/边界/静默态）。</summary>
    public async Task<bool> UpdateRulesAsync(
        Guid id,
        string? actionRule = null,
        string? triggerRule = null,
        string? boundaryRule = null,
        bool? isSilenced = null,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        if (actionRule is not null) row.ActionRule = actionRule;
        if (triggerRule is not null) row.TriggerRule = triggerRule;
        if (boundaryRule is not null) row.BoundaryRule = boundaryRule;
        if (isSilenced is not null)
        {
            row.IsSilenced = isSilenced.Value;
            if (!isSilenced.Value)
            {
                row.ConsecutiveIgnored = 0;
                row.ConsecutiveErrors = 0;
            }
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>WP2：记录周期性约定一次未回应；达到 3 次自动切入已静默并返回 true。</summary>
    public async Task<bool> RecordIgnoredAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        var silenced = DayManager.Core.Modules.Proactive.WakeupRules.RecordIgnored(row);
        await db.SaveChangesAsync(ct);
        return silenced;
    }

    /// <summary>WP2：记录周期性约定一次报错；达到 3 次自动切入已静默并返回 true。</summary>
    public async Task<bool> RecordErrorAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        var silenced = DayManager.Core.Modules.Proactive.WakeupRules.RecordError(row);
        await db.SaveChangesAsync(ct);
        return silenced;
    }

    /// <summary>WP2：记录已触发并重置报错计数；一次性约定触发后自动结案，周期约定自动推进下次 DueAt。</summary>
    public async Task MarkTriggeredAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var row = await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return;
        row.LastTriggeredAt = now;
        row.ConsecutiveErrors = 0;

        if (!row.IsRecurring)
        {
            row.Status = PromiseStatus.Done;
        }
        else if (row.DueAt is { } due)
        {
            var isWeekly = (row.ScheduleExpr ?? string.Empty).Contains("weekly", StringComparison.OrdinalIgnoreCase);
            var step = isWeekly ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1);
            var next = due;
            while (next <= now)
            {
                next += step;
            }

            row.DueAt = next;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>落一条承诺。返回存好的实体。</summary>
    public async Task<Promise> AddAsync(string content, DateTimeOffset? dueAt, string source, Guid? relatedItemId = null, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var promise = new Promise
        {
            Content = content,
            DueAt = dueAt,
            Source = source,
            RelatedItemId = relatedItemId,
            Status = PromiseStatus.Pending
        };
        db.Promises.Add(promise);
        await db.SaveChangesAsync(ct);

        return promise;
    }

    /// <summary>取全部未删的挂起承诺，按兑现时间升序（最该兑现的排前）。翻账用。</summary>
    public async Task<List<Promise>> GetPendingAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending)
            .OrderBy(x => x.DueAt)
            .ToListAsync(ct);
    }

    /// <summary>取已到期（兑现时间已过）的挂起承诺。兑现用。</summary>
    public async Task<List<Promise>> GetDueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending && x.DueAt != null && x.DueAt <= now)
            .OrderBy(x => x.DueAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 把"过了那一天还没开口"的委托标成 Expired。返回条数。
    ///
    /// 【为什么不追债】委托是"到点问你一句"的东西，那天没问就没问了。
    /// 第二天再补一句"你昨天让我问的"比不问更糟——它已经失去意义了。
    /// 所以只落状态、不再展示、也不进完成率。
    /// </summary>
    /// <param name="before">这个时刻之前的就算过期（传"今天的 5 点"）。</param>
    public async Task<int> ExpireOverdueAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var overdue = await db.Promises
            .Where(x => x.Status == PromiseStatus.Pending && x.DueAt != null && x.DueAt < before)
            .ToListAsync(ct);

        foreach (var row in overdue)
        {
            row.Status = PromiseStatus.Expired;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return overdue.Count;
    }

    /// <summary>最近的 N 条未删的，倒序。界面"承诺账"列表用。</summary>
    public async Task<List<Promise>> GetRecentAsync(int count, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Promises
            .OrderByDescending(x => x.CreatedAt)
            .Take(count)
            .ToListAsync(ct);
    }

    /// <summary>标记为已兑现。</summary>
    public async Task<bool> MarkDoneAsync(Guid id, CancellationToken ct = default)
    {
        return await SetStatusAsync(id, PromiseStatus.Done, ct);
    }

    /// <summary>标记为已过期（到期没兑现，要交代）。</summary>
    public async Task<bool> MarkExpiredAsync(Guid id, CancellationToken ct = default)
    {
        return await SetStatusAsync(id, PromiseStatus.Expired, ct);
    }

    /// <summary>取消（用户说"不用了"）。</summary>
    public async Task<bool> CancelAsync(Guid id, CancellationToken ct = default)
    {
        return await SetStatusAsync(id, PromiseStatus.Cancelled, ct);
    }

    /// <summary>删一条（软删）。</summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> SetStatusAsync(Guid id, PromiseStatus status, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Promises.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.Status = status;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
