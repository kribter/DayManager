using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Options;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Memory;
using DayManager.Core.Common;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api;

/// <summary>
/// AI 记忆 + 文档解析的端点（`MapMemoryEndpoints`）。
///
/// 【为什么从 Program.cs 搬出来】2026-12-02 拆分：Program.cs 一度有 17 个端点、
/// 五百多行，改一个接口要在一堆别的接口中间找。分组之后「改哪一块就开哪个文件」，
/// Program.cs 只剩下组合：配服务 → 挂中间件 → 调这几个 Map*。
/// </summary>
internal static class ProgramEndpointsMemory
{
    public static void MapMemoryEndpoints(this WebApplication app)
    {
        app.MapGet("/api/memories", async (
            DayManager.Data.Modules.Memory.MemoryRepository memories,
            CancellationToken ct) =>
        {
            return Results.Ok(await memories.GetAllAsync(ct));
        });

        app.MapPut("/api/memories/{id:guid}", async (
            Guid id,
            UpdateMemoryRequest request,
            DayManager.Data.Modules.Memory.MemoryRepository memories,
            CancellationToken ct) =>
        {
            DayManager.Core.Enums.MemoryCategory? cat = Enum.TryParse<DayManager.Core.Enums.MemoryCategory>(request.Category, true, out var parsedCat) ? parsedCat : null;
            DayManager.Core.Enums.MemoryLifecycle? life = Enum.TryParse<DayManager.Core.Enums.MemoryLifecycle>(request.Lifecycle, true, out var parsedLife) ? parsedLife : null;
            var ok = await memories.UpdateAsync(
                id,
                request.Content ?? string.Empty,
                request.Reason ?? string.Empty,
                ct: ct,
                category: cat,
                lifecycle: life,
                expiresAt: request.ExpiresAt,
                clearExpiresAt: request.ClearExpiresAt == true,
                userEdited: true);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "找不到这条记忆" });
        });

        app.MapDelete("/api/memories/{id:guid}", async (
            Guid id,
            DayManager.Data.Modules.Memory.MemoryRepository memories,
            CancellationToken ct) =>
        {
            var ok = await memories.DeleteAsync(id, ct);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "找不到这条记忆" });
        });

        // WP1：待确认记忆点击「继续有效」
        app.MapPost("/api/memories/{id:guid}/confirm", async (
            Guid id,
            DayManager.Data.Modules.Memory.MemoryRepository memories,
            CancellationToken ct) =>
        {
            var ok = await memories.ConfirmValidAsync(id, ct: ct);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "找不到这条记忆" });
        });

        // WP1：日程建议或提醒中否掉某条记忆（连否 2 次自动转待确认）
        app.MapPost("/api/memories/{id:guid}/reject", async (
            Guid id,
            DayManager.Data.Modules.Memory.MemoryRepository memories,
            CancellationToken ct) =>
        {
            var downgraded = await memories.RecordRejectionAsync(id, ct);
            return Results.Ok(new { ok = true, downgraded });
        });

        // WP1：手动/定时触发一次生命周期到期巡检
        app.MapPost("/api/memories/maintenance", async (
            DayManager.Data.Modules.Memory.MemoryRepository memories,
            CancellationToken ct) =>
        {
            var (deleted, moved) = await memories.RunLifecycleMaintenanceAsync(DateTimeOffset.Now, ct);
            return Results.Ok(new { ok = true, deleted, movedToNeedsConfirm = moved });
        });

        // 手动触发一次提炼（筛最近 N 天的对话）。平时靠晚间总结自动触发，这里给"想立刻看到效果"用。
        // 它现在眼里的你：从记忆条目提炼的只读摘要（200–300 字，常驻提示词；2026-12-23 记忆轮）。
        // 签名没变 → 直接返回已存的；变了 / 还没有 → 调模型重算并落 policy。失败保留旧摘要。
        // 永远 200 + { summary }：summary 是「当前可用摘要」，没有 / 条目全空时是 ""。
        app.MapPost("/api/memories/summary", async (
            HttpContext http,
            MemorySummaryService summaryService,
            CancellationToken ct) =>
        {
            MemorySummaryRequest? request = null;
            try
            {
                if (http.Request.ContentLength is > 0)
                {
                    using var reader = new StreamReader(http.Request.Body);
                    var body = await reader.ReadToEndAsync(ct);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        request = JsonSerializer.Deserialize<MemorySummaryRequest>(
                            body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                }
            }
            catch (JsonException)
            {
                // 空 body / 坏 JSON：按默认参数处理（不带 ai、不强制）。
            }

            var text = await summaryService.EnsureFreshAsync(request?.Ai, force: request?.Force == true, ct);
            return Results.Ok(new { summary = text });
        });

        // 手动触发一次整理（筛最近 N 天；App 每天第一次打开只调 days=1 = 昨天）。
        // 【2026-12-23】返回 ok：AI 失败 / 没配 key → 非 2xx（ok=false），App 就不把今天记成「已整理」、下次打开再试；
        // 「昨天没对话」「提炼出 0 条」算成功（2xx, ok=true）。
        app.MapPost("/api/memories/distill", async (
            DistillRequest request,
            MemoryService memoryService,
            DayManager.Data.Modules.Settings.PolicyRepository policy,
            CancellationToken ct) =>
        {
            var count = Math.Clamp(request.Days ?? 1, 1, 7);
            var today = DayManager.Core.Common.DayBoundary.Resolve(
                DateTimeOffset.Now, await policy.GetDayStartHourAsync(ct));
            var total = 0;
            var anyFailed = false;
            for (var i = 1; i <= count; i++)
            {
                var result = await memoryService.DistillAsync(today.AddDays(-i), request.Ai, ct);
                total += result.Added;
                if (!result.Ok)
                {
                    anyFailed = true;
                }
            }

            if (anyFailed)
            {
                return Results.Json(
                    new { ok = false, added = total, error = "记忆整理这次没成功，下次打开再试。" },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            return Results.Ok(new { ok = true, added = total });
        });

        // 读文件：接收 pdf / docx / 纯文本，解析成纯文本返回，交给客户端喂给 AI 拆任务。
        app.MapPost("/api/documents/extract-text", async (IFormFile file, CancellationToken ct) =>
        {
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "没有收到文件" });
            }

            var extension = Path.GetExtension(file.FileName);
            await using var stream = file.OpenReadStream();
            var text = DocumentTextService.Extract(stream, extension);

            return Results.Ok(new { text });
        }).DisableAntiforgery();

    }
}
