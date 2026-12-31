using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Memory;

/// <summary>
/// AI 记忆（语义条目）的读写。画像存数字、记忆存话——"管家记得你"的落点。
///
/// 【2026-12-23 记忆轮】加了「三主体」（<see cref="MemorySubject"/>）：你 / 它 / 你们。
/// 旧数据默认 You；读接口照旧返回全部、按 CreatedAt 倒序，界面 / prompt 自己按主体分。
/// 另加 <see cref="GetAllIncludingDeletedAsync"/>：撤销 / 「撤了不长回来」要能看到墓碑。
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
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var memory = new AiMemory { Content = content, Reason = reason, RelatedItemId = relatedItemId, Subject = subject };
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

    /// <summary>改一条（用户纠正 / AI update_memory）。subject 传 null = 保持原来的主体不动。</summary>
    public async Task<bool> UpdateAsync(Guid id, string content, string reason, MemorySubject? subject = null, CancellationToken ct = default)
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

        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>删一条（软删）。</summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.AiMemories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
