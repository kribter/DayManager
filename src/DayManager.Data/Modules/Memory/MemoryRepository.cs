using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Memory;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Memory;

/// <summary>
/// AI 记忆（语义条目）的读写。画像存数字、记忆存话——"管家记得你"的落点。
///
/// 【2026-12-23 记忆轮】加了「三主体」（<see cref="MemorySubject"/>）：你 / 它 / 你们。
/// 【2027-01-01 Phase 1 · WP1】升级为三分类（偏好/规矩/近况）+ 四档生命周期（常驻/阶段/短期/待确认）+
/// 到期自动巡检、连否 2 次降级、用户手改保护、以及删除记忆时联动静默引用它的约定。
/// </summary>
public class MemoryRepository
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    public MemoryRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>落一条记忆。返回存好的实体（带自动填的时间）。relatedItemId 非空 = 挂在任务下的收获（成就）。</summary>
    public async Task<AiMemory> AddAsync(
        string content,
        string reason,
        Guid? relatedItemId = null,
        MemorySubject subject = MemorySubject.You,
        CancellationToken ct = default,
        MemoryCategory category = MemoryCategory.Preference,
        MemoryLifecycle lifecycle = MemoryLifecycle.Permanent,
        DateTimeOffset? expiresAt = null,
        bool userEdited = false)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var memory = new AiMemory
        {
            Content = content,
            Reason = reason,
            RelatedItemId = relatedItemId,
            Subject = subject,
            Category = category,
            Lifecycle = lifecycle,
            ExpiresAt = expiresAt,
            LastMentionedAt = now,
            UserEdited = userEdited
        };
        db.AiMemories.Add(memory);
        await db.SaveChangesAsync(ct);

        return memory;
    }

    /// <summary>取全部未删的记忆，按最近记的倒序。"筛"去重 / 顶掉 / 摘要 / 自动想起时用。</summary>
    public async Task<List<AiMemory>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.AiMemories
            .Where(x => x.DeletedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 取全部记忆，**含已软删的墓碑**（撤销「新建」/「删了不长回来」要看到它们）。
    /// 按 CreatedAt 倒序。
    /// </summary>
    public async Task<List<AiMemory>> GetAllIncludingDeletedAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.AiMemories
            .IgnoreQueryFilters()
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>按 id 取一条（默认只要没删的）。</summary>
    public async Task<AiMemory?> GetByIdAsync(Guid id, bool includeDeleted = false, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var query = includeDeleted ? db.AiMemories.IgnoreQueryFilters() : db.AiMemories;
        return await query.FirstOrDefaultAsync(x => x.Id == id, ct);
    }

    /// <summary>最近 N 条未删的，倒序。拼提示词用（取完再截断，占 token 可控）。</summary>
    public async Task<List<AiMemory>> GetRecentAsync(int count, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.AiMemories
            .Where(x => x.DeletedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Take(count)
            .ToListAsync(ct);
    }

    /// <summary>改一条（用户纠正 / AI update_memory）。可空参数传 null = 保持原值不动。</summary>
    public async Task<bool> UpdateAsync(
        Guid id,
        string content,
        string reason,
        MemorySubject? subject = null,
        CancellationToken ct = default,
        MemoryCategory? category = null,
        MemoryLifecycle? lifecycle = null,
        DateTimeOffset? expiresAt = null,
        bool clearExpiresAt = false,
        bool? userEdited = null)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.Content = content;
        row.Reason = reason;
        if (subject is not null)
        {
            row.Subject = subject.Value;
        }

        if (category is not null)
        {
            row.Category = category.Value;
        }

        if (lifecycle is not null)
        {
            row.Lifecycle = lifecycle.Value;
        }

        if (clearExpiresAt)
        {
            row.ExpiresAt = null;
        }
        else if (expiresAt is not null)
        {
            row.ExpiresAt = expiresAt;
        }

        if (userEdited is not null)
        {
            row.UserEdited = userEdited.Value;
        }

        row.LastMentionedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// 删一条（软删写墓碑）。
    /// WP1 联动红线：若存在引用该记忆的「约定」，同步将其切入已静默（IsSilenced = true）。
    /// </summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.DeletedAt = DateTimeOffset.UtcNow;

        var linkedPromises = await db.Promises
            .Where(p => p.DeletedAt == null && p.MemoryRefId == id && !p.IsSilenced)
            .ToListAsync(ct);
        foreach (var promise in linkedPromises)
        {
            promise.IsSilenced = true;
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// 生命周期定时巡检（WP1）：
    /// - 短期记忆到期 → 自动软删（留墓碑，不复生）；
    /// - 阶段记忆到期 → 自动转为待确认（不删）。
    /// </summary>
    public async Task<(int Deleted, int MovedToNeedsConfirm)> RunLifecycleMaintenanceAsync(
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var active = await db.AiMemories
            .Where(x => x.DeletedAt == null
                        && (x.Lifecycle == MemoryLifecycle.ShortTerm || x.Lifecycle == MemoryLifecycle.Phase))
            .ToListAsync(ct);

        var deleted = 0;
        var moved = 0;
        var deletedIds = new List<Guid>();

        foreach (var m in active)
        {
            var action = MemoryLifecycleRules.EvaluateLifecycle(m, now);
            if (action == MemoryTickAction.ExpireToDelete)
            {
                m.DeletedAt = now;
                deletedIds.Add(m.Id);
                deleted++;
            }
            else if (action == MemoryTickAction.ExpireToNeedsConfirm)
            {
                m.Lifecycle = MemoryLifecycle.NeedsConfirm;
                moved++;
            }
        }

        if (deletedIds.Count > 0)
        {
            var linkedPromises = await db.Promises
                .Where(p => p.DeletedAt == null && p.MemoryRefId != null && deletedIds.Contains(p.MemoryRefId.Value) && !p.IsSilenced)
                .ToListAsync(ct);
            foreach (var p in linkedPromises)
            {
                p.IsSilenced = true;
            }
        }

        if (deleted > 0 || moved > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return (deleted, moved);
    }

    /// <summary>
    /// 记录一次用户在日程建议或提醒中否掉该记忆。
    /// 连续 2 次自动转待确认并返回 true；未找到或尚未达到阈值返回 false。
    /// </summary>
    public async Task<bool> RecordRejectionAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        var downgraded = MemoryLifecycleRules.RecordRejection(row);
        await db.SaveChangesAsync(ct);
        return downgraded;
    }

    /// <summary>用户对「待确认」记忆点击「继续有效」：恢复为常驻（或指定生命周期）并清零否掉计数。</summary>
    public async Task<bool> ConfirmValidAsync(
        Guid id,
        MemoryLifecycle targetLifecycle = MemoryLifecycle.Permanent,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.Lifecycle = targetLifecycle;
        row.RejectCount = 0;
        if (targetLifecycle == MemoryLifecycle.Permanent)
        {
            row.ExpiresAt = null;
        }

        row.LastMentionedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>事件驱动提前结案：立刻软删短期记忆并留墓碑。</summary>
    public async Task<bool> EarlyCloseShortTermAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.DeletedAt = now;

        var linkedPromises = await db.Promises
            .Where(p => p.DeletedAt == null && p.MemoryRefId == id && !p.IsSilenced)
            .ToListAsync(ct);
        foreach (var p in linkedPromises)
        {
            p.IsSilenced = true;
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>刷新最近提及时间（避免仍在讨论中的短期近况被 7 天兜底误删）。</summary>
    public async Task<bool> TouchMentionedAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.LastMentionedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
