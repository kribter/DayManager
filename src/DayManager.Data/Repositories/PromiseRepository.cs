using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Repositories;

/// <summary>
/// AI 承诺账的读写。AI 说"我记着"就落一条，到期兑现、过期交代。
/// </summary>
public class PromiseRepository
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    public PromiseRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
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
