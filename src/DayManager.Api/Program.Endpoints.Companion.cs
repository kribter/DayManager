using DayManager.Api.Modules.Proactive;
using DayManager.Core.Common;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api;

internal sealed record SetSilenceRequest(bool Silenced);
internal sealed record SetPauseAllRequest(bool Paused);
internal sealed record SetDndRequest(string? Preset = null, DateTimeOffset? Until = null);
internal sealed record WakeupApiRequest(
    List<WakeupCandidate>? Candidates = null,
    DayManager.Api.Models.AiOverride? Ai = null,
    bool FlushDndOnly = false);
internal sealed record CreateFootprintRequest(
    string Title,
    string? Category = null,
    string? Topic = null,
    string? Note = null,
    DateTimeOffset? AchievedAt = null);

/// <summary>
/// Phase 1 生活搭子补充端点（WP2 约定/勿扰/唤醒、WP3 对话搜索、WP5 足迹与周日回顾）。
/// </summary>
internal static class ProgramEndpointsCompanion
{
    public static void MapCompanionEndpoints(this WebApplication app)
    {
        // WP2：约定列表 + 全局总开关与勿扰状态
        app.MapGet("/api/promises", async (
            PromiseRepository promises,
            PolicyRepository policy,
            CancellationToken ct) =>
        {
            var active = await promises.GetActiveAsync(ct);
            var silenced = await promises.GetSilencedAsync(ct);
            var pausedAll = await policy.GetBoolAsync(PolicyKeys.PromisesPausedAll, false, ct);
            var dndRaw = await policy.GetRawAsync(PolicyKeys.DndUntil, ct);
            DateTimeOffset? dndUntil = DateTimeOffset.TryParse(dndRaw, out var parsed) && parsed > DateTimeOffset.Now
                ? parsed
                : null;
            var todayKey = PolicyKeys.WakeupDailyCountPrefix + DateTimeOffset.Now.LocalDateTime.ToString("yyyy-MM-dd");
            var dailyCount = await policy.GetIntAsync(todayKey, 0, ct);
            var dailyLimit = await policy.GetIntAsync(PolicyKeys.WakeupDailyLimit, WakeupRules.DefaultDailyAutoCallLimit, ct);

            return Results.Ok(new
            {
                pausedAll,
                dndUntil,
                dailyCount,
                dailyLimit,
                active,
                silenced
            });
        });

        app.MapPost("/api/promises/{id:guid}/silence", async (
            Guid id,
            SetSilenceRequest req,
            PromiseRepository promises,
            CancellationToken ct) =>
        {
            var ok = await promises.UpdateRulesAsync(id, isSilenced: req.Silenced, ct: ct);
            return ok ? Results.Ok(new { ok = true, id, silenced = req.Silenced }) : Results.NotFound(new { error = "找不到这条约定" });
        });

        app.MapPost("/api/promises/pause-all", async (
            SetPauseAllRequest req,
            PolicyRepository policy,
            CancellationToken ct) =>
        {
            await policy.SetAsync(PolicyKeys.PromisesPausedAll, req.Paused ? "true" : "false", PolicySource.User, "API 切换约定总开关", ct);
            return Results.Ok(new { ok = true, pausedAll = req.Paused });
        });

        app.MapPost("/api/proactive/dnd", async (
            SetDndRequest req,
            PolicyRepository policy,
            CancellationToken ct) =>
        {
            var now = DateTimeOffset.Now;
            DateTimeOffset? until = req.Until;
            if (until is null && !string.IsNullOrWhiteSpace(req.Preset))
            {
                until = req.Preset.Trim().ToLowerInvariant() switch
                {
                    "1h" => now.AddHours(1),
                    "today" => new DateTimeOffset(now.Year, now.Month, now.Day, 23, 59, 59, now.Offset),
                    "tomorrow" => new DateTimeOffset(now.Date.AddDays(1).AddHours(8), now.Offset),
                    "off" => null,
                    _ => null
                };
            }

            await policy.SetAsync(PolicyKeys.DndUntil, until?.ToString("O") ?? string.Empty, PolicySource.User, "API 设置勿扰", ct);
            return Results.Ok(new { ok = true, dndUntil = until });
        });

        // WP2/Phase 1.5：触发一次统一唤醒流水线（支持携带 AiOverride 与勿扰到期单独补发）
        app.MapPost("/api/proactive/wakeup", async (
            WakeupApiRequest req,
            WakeupPipeline pipeline,
            CancellationToken ct) =>
        {
            var now = DateTimeOffset.Now;
            if (req.FlushDndOnly && (req.Candidates is null || req.Candidates.Count == 0))
            {
                var flushed = await pipeline.FlushDndQueueIfAnyAsync(now, ct);
                return Results.Ok(flushed ?? new WakeupRunResult("silent", string.Empty, null, false, false, false));
            }

            var result = await pipeline.ProcessBatchAsync(
                req.Candidates ?? new List<WakeupCandidate>(),
                now,
                ai: req.Ai,
                ct: ct);
            return Results.Ok(result);
        });

        // Phase 2 · P2-2：运行全部已注册 L1 扩展 0-token 预检钩子（无变化 0 次模型调用）
        app.MapPost("/api/proactive/precheck", async (
            WakeupApiRequest? req,
            WakeupPipeline pipeline,
            CancellationToken ct) =>
        {
            var result = await pipeline.RunPrecheckHooksAsync(
                DateTimeOffset.Now,
                ai: req?.Ai,
                ct: ct);
            return Results.Ok(result);
        });

        // WP3：按关键词 / 日期搜索对话历史
        app.MapGet("/api/chat/search", async (
            string? q,
            string? from,
            string? to,
            int? limit,
            ChatRepository chat,
            CancellationToken ct) =>
        {
            DateOnly? fromDay = DateOnly.TryParse(from, out var f) ? f : null;
            DateOnly? toDay = DateOnly.TryParse(to, out var t) ? t : null;
            var rows = await chat.SearchAsync(q, fromDay, toDay, Math.Clamp(limit ?? 30, 1, 100), ct);
            return Results.Ok(new { count = rows.Count, items = rows });
        });

        // WP5：足迹列表与手动新增
        app.MapGet("/api/achievements", async (
            AchievementRepository achievements,
            CancellationToken ct) =>
        {
            var rows = await achievements.GetRecentAsync(100, ct);
            return Results.Ok(new { count = rows.Count, items = rows });
        });

        app.MapPost("/api/achievements", async (
            CreateFootprintRequest req,
            AchievementRepository achievements,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
            {
                return Results.BadRequest(new { error = "标题不能为空" });
            }

            var category = Enum.TryParse<AchievementCategory>(req.Category, true, out var parsed)
                ? parsed
                : AchievementCategory.DoneThing;
            var created = await achievements.AddAsync(
                req.Title.Trim(),
                topic: req.Topic,
                note: req.Note,
                achievedAt: req.AchievedAt,
                ct: ct,
                source: AchievementSource.User,
                category: category);
            return created is null ? Results.BadRequest(new { error = "未能保存" }) : Results.Ok(created);
        });

        // WP5：触发本周周日回顾并自动写入足迹（带 BatchId 可整批撤回）
        app.MapPost("/api/proactive/sunday-review", async (
            SundayReviewService sundayReview,
            ItemRepository items,
            ChatRepository chat,
            PolicyRepository policy,
            CancellationToken ct) =>
        {
            var hour = await policy.GetDayStartHourAsync(ct);
            var today = DayBoundary.Resolve(DateTimeOffset.Now, hour);
            var weekCompleted = new List<DayManager.Core.Entities.Item>();
            for (var i = 0; i < 7; i++)
            {
                var dayItems = await items.GetDayListAsync(today.AddDays(-i), hour, ct);
                weekCompleted.AddRange(dayItems.Where(x => x.Status == ItemStatus.Done));
            }

            var weekMessages = await chat.SearchAsync(null, today.AddDays(-6), today, 200, ct);
            var result = await sundayReview.RunWeeklyReviewAsync(weekCompleted, weekMessages, ct);
            return Results.Ok(result);
        });
    }
}
