using System.Text.Json;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Achievements;
using DayManager.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Achievements;

/// <summary>
/// 成就的读写。
///
/// 【只增、可硬删、AI 不得改写】
/// 和 memories 最大的区别就在这里：记忆是模型的工作草稿（会被蒸馏合并），
/// 成就用户认定的事实（"我拿过省三"不能被模型重写成"他在算法上很努力"）。
/// 所以这个仓储没有 Update，只有 Add / Delete / 查询。
/// </summary>
public class AchievementRepository
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    public AchievementRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>记一条成就/足迹。标题为空时返回 null（调用方负责回一句"没记下来"）。</summary>
    public async Task<Achievement?> AddAsync(
        string title,
        string? rank = null,
        string? topic = null,
        string? note = null,
        DateTimeOffset? achievedAt = null,
        Guid? relatedItemId = null,
        AchievementKind kind = AchievementKind.SelfClaimed,
        CancellationToken ct = default,
        AchievementSource source = AchievementSource.User,
        AchievementCategory category = AchievementCategory.DoneThing,
        Guid? batchId = null)
    {
        var cleanTitle = title?.Trim() ?? string.Empty;

        if (cleanTitle.Length == 0)
        {
            return null;
        }

        await using var db = await _factory.CreateDbContextAsync(ct);

        var achievement = new Achievement
        {
            Title = cleanTitle,
            Kind = kind,
            Rank = Blank(rank),
            Topic = Blank(topic),
            Note = Blank(note),
            AchievedAt = achievedAt ?? DateTimeOffset.Now,
            RelatedItemId = relatedItemId,
            Source = source,
            Category = category,
            BatchId = batchId
        };

        db.Achievements.Add(achievement);
        await db.SaveChangesAsync(ct);

        return achievement;
    }

    /// <summary>
    /// WP5：周日回顾 AI 自动批量写入「足迹」（只增不改删，全部带 AI 角标 + 统一 BatchId 留痕，支持对话气泡一键整批撤回）。
    /// </summary>
    public async Task<(List<Achievement> Added, Guid? BatchId)> AddAiFootprintsBatchAsync(
        IReadOnlyList<FootprintCandidate> candidates,
        ActionLogRepository logs,
        CancellationToken ct = default)
    {
        if (candidates.Count == 0)
        {
            return (new List<Achievement>(), null);
        }

        var batchId = Guid.NewGuid();
        var added = new List<Achievement>();
        var entries = new List<ActionLogRepository.ActionEntry>();

        await using var db = await _factory.CreateDbContextAsync(ct);
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c.Title)) continue;

            var row = new Achievement
            {
                Title = c.Title.Trim(),
                Kind = AchievementKind.SelfClaimed,
                Topic = Blank(c.Topic),
                Note = Blank(c.Note),
                AchievedAt = c.AchievedAt,
                RelatedItemId = c.RelatedItemId,
                Source = AchievementSource.Ai,
                Category = c.Category,
                BatchId = batchId
            };
            db.Achievements.Add(row);
            added.Add(row);
            entries.Add(new ActionLogRepository.ActionEntry(
                ActionType.Create,
                row.Id,
                null,
                JsonSerializer.Serialize(new { row.Title, row.Source, row.Category }),
                "achievements"));
        }

        if (added.Count == 0)
        {
            return (added, null);
        }

        await db.SaveChangesAsync(ct);
        await logs.LogBatchAsync(
            ActionActor.Ai,
            entries,
            $"周日回顾自动写入 {added.Count} 条足迹",
            ct,
            batchId);

        return (added, batchId);
    }

    /// <summary>
    /// 用户改一条成就（时间 / 名次 / 主题 / 心情 / 事由）。
    ///
    /// 【为什么有 Update，而 AI 不许改】设计定稿：成就是用户认定的事实。
    /// 记录可以由它代劳，**修改只能由人做**——所以这个方法只从界面调，不挂给 AI 工具。
    /// </summary>
    public async Task<Achievement?> UpdateAsync(
        Guid id,
        string title,
        string? rank,
        string? topic,
        string? note,
        DateTimeOffset achievedAt,
        CancellationToken ct = default)
    {
        var cleanTitle = title?.Trim() ?? string.Empty;
        if (cleanTitle.Length == 0)
        {
            return null;
        }

        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Achievements.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return null;
        }

        row.Title = cleanTitle;
        row.Rank = Blank(rank);
        row.Topic = Blank(topic);
        row.Note = Blank(note);
        row.AchievedAt = achievedAt;

        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>挂/摘凭证（本地图片路径）。</summary>
    public async Task<bool> SetAttachmentAsync(Guid id, string? path, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Achievements.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        row.AttachmentPath = string.IsNullOrWhiteSpace(path) ? null : path;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>最近的 N 条，按"事情发生的时间"倒序。展柜就是这么排的。</summary>
    public async Task<List<Achievement>> GetRecentAsync(int count = 100, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Achievements
            .Where(x => x.DeletedAt == null)
            .OrderByDescending(x => x.AchievedAt)
            .Take(count)
            .ToListAsync(ct);
    }

    /// <summary>
    /// 按关联任务批量取（大任务详情的「收获」区）。
    ///
    /// 【为什么按 item 批量而不是按 project】
    /// 一个项目下的任务有几十条，先取任务再取成就只是两次查询；
    /// 而"成就能不能挂项目"是另一个决定（现在不挂）。
    /// 按 id 列表查的好处是：容器下的子任务也走同一条路，不用另写一个树查询。
    /// </summary>
    public async Task<List<Achievement>> GetByItemIdsAsync(
        IReadOnlyCollection<Guid> itemIds,
        CancellationToken ct = default)
    {
        if (itemIds.Count == 0)
        {
            return new List<Achievement>();
        }

        await using var db = await _factory.CreateDbContextAsync(ct);

        return await db.Achievements
            .Where(x => x.RelatedItemId != null && itemIds.Contains(x.RelatedItemId.Value))
            .OrderByDescending(x => x.AchievedAt)
            .ToListAsync(ct);
    }

    /// <summary>硬删（设计定稿：不做回收站，界面上要二次确认）。</summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var row = await db.Achievements.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return false;
        }

        db.Achievements.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>空白字符串一律存 null，免得界面上出现"名次：（空）"这种行。</summary>
    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
