using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Modules.Achievements;
using DayManager.Data.Common;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Api.Modules.Proactive;

/// <summary>周日回顾自动写入足迹结果。</summary>
public sealed record SundayReviewResult(
    bool Triggered,
    int FootprintsAdded,
    Guid? BatchId,
    string SummaryText);

/// <summary>
/// 周日回顾与「足迹」自动写入服务（Phase 1 · WP5）：
/// - 汇总本周做成的事 + 非例行生活时刻（看电影/去海边等）；
/// - 排除高频琐事，若两者皆空则不硬凑数；
/// - 自动落库（带 AI 角标与统一 BatchId），并写入带 [撤回] 按钮的周日总结气泡。
/// </summary>
public sealed class SundayReviewService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly AchievementRepository _achievements;
    private readonly ChatRepository _chat;
    private readonly ActionLogRepository _logs;

    public SundayReviewService(
        AchievementRepository achievements,
        ChatRepository chat,
        ActionLogRepository logs)
    {
        _achievements = achievements;
        _chat = chat;
        _logs = logs;
    }

    public async Task<SundayReviewResult> RunWeeklyReviewAsync(
        IReadOnlyList<Item> weekCompletedItems,
        IReadOnlyList<DayManager.Core.Entities.ChatMessage> weekUserMessages,
        CancellationToken ct = default)
    {
        var candidates = FootprintRules.SelectWeeklyFootprints(weekCompletedItems, weekUserMessages);
        if (candidates.Count == 0)
        {
            return new SundayReviewResult(false, 0, null, string.Empty);
        }

        var (added, batchId) = await _achievements.AddAiFootprintsBatchAsync(candidates, _logs, ct);
        if (added.Count == 0 || batchId is null)
        {
            return new SundayReviewResult(false, 0, null, string.Empty);
        }

        var titles = added.Select(a => $"「{a.Title}」").ToList();
        var summary = $"这周回顾：帮你把这 {added.Count} 件事记进了足迹——{string.Join("、", titles)}。要是不想留，点下面随时整批撤回。";

        var outcomes = added.Select(a => new ActionOutcome
        {
            Op = "add_footprint",
            Ok = true,
            Id = a.Id,
            Title = a.Title,
            Detail = $"已自动记入足迹：{a.Title}"
        }).ToList();

        var whyJson = JsonSerializer.Serialize(new
        {
            source = "SundayReview",
            count = added.Count
        }, JsonOpts);

        await _chat.AddAsync(
            DayManager.Core.Entities.ChatMessage.RoleAssistant,
            summary,
            batchId: batchId,
            outcomesJson: JsonSerializer.Serialize(outcomes, JsonOpts),
            ct: ct,
            whyRefJson: whyJson);

        return new SundayReviewResult(true, added.Count, batchId, summary);
    }
}
