using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Proactive;

/// <summary>
/// 用户定的规矩（结构化约束）。
///
/// 【为什么这个仓储只有增 / 停用 / 删，没有"改"】
/// 规矩的语义是"他当时说的一句话"。改一半（比如把周五改成周四）不如重新说一条，
/// 因为 SourceText 要跟着变——而改一半最容易留下"字段和原话对不上"的脏数据。
/// 用户可以"停用"（这周先不管），也可以删掉。
/// </summary>
public class RuleRepository
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    public RuleRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>落一条规矩。同类的同一条不重复落（"周五别排事"说两遍还是一条）。</summary>
    public async Task<UserRule?> AddAsync(
        RuleKind kind,
        RuleScope scope,
        string scopeValue,
        string sourceText,
        DateTimeOffset? fromAt = null,
        DateTimeOffset? toAt = null,
        CancellationToken ct = default)
    {
        var clean = scopeValue?.Trim() ?? string.Empty;

        await using var db = await _factory.CreateDbContextAsync(ct);

        var duplicate = await db.UserRules
            .Where(x => x.Kind == kind && x.Scope == scope && x.ScopeValue == clean && x.Status == RuleStatus.Active)
            .FirstOrDefaultAsync(ct);

        if (duplicate is not null)
        {
            return duplicate;
        }

        var rule = new UserRule
        {
            Kind = kind,
            Scope = scope,
            ScopeValue = clean,
            SourceText = sourceText?.Trim() ?? string.Empty,
            FromAt = fromAt,
            ToAt = toAt,
            Status = RuleStatus.Active
        };

        db.UserRules.Add(rule);
        await db.SaveChangesAsync(ct);

        return rule;
    }

    /// <summary>全部规矩（含停用的），最近加的在前。「我设过的规矩」列表用。</summary>
    public async Task<List<UserRule>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.UserRules
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
    }

    /// <summary>生效中的规矩。执行点（排程 / 开口）用它。</summary>
    public async Task<List<UserRule>> GetActiveAsync(CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.UserRules
            .Where(x => x.Status == RuleStatus.Active)
            .ToListAsync(ct);
    }

    /// <summary>停用 / 恢复。</summary>
    public async Task<bool> SetStatusAsync(Guid id, RuleStatus status, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.UserRules.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.Status = status;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>硬删（和全局删除规则一致：二次确认在界面上）。</summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.UserRules.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        db.UserRules.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
