using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Options;
using DayManager.Api.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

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
            DayManager.Data.Repositories.MemoryRepository memories,
            CancellationToken ct) =>
        {
            return Results.Ok(await memories.GetAllAsync(ct));
        });

        app.MapPut("/api/memories/{id:guid}", async (
            Guid id,
            UpdateMemoryRequest request,
            DayManager.Data.Repositories.MemoryRepository memories,
            CancellationToken ct) =>
        {
            var ok = await memories.UpdateAsync(id, request.Content ?? string.Empty, request.Reason ?? string.Empty, ct);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "找不到这条记忆" });
        });

        app.MapDelete("/api/memories/{id:guid}", async (
            Guid id,
            DayManager.Data.Repositories.MemoryRepository memories,
            CancellationToken ct) =>
        {
            var ok = await memories.DeleteAsync(id, ct);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "找不到这条记忆" });
        });

        // 手动触发一次提炼（筛最近 N 天的对话）。平时靠晚间总结自动触发，这里给"想立刻看到效果"用。
        app.MapPost("/api/memories/distill", async (
            DistillRequest request,
            MemoryService memoryService,
            DayManager.Data.Repositories.PolicyRepository policy,
            CancellationToken ct) =>
        {
            var count = Math.Clamp(request.Days ?? 1, 1, 7);
            var today = DayManager.Core.Planning.DayBoundary.Resolve(
                DateTimeOffset.Now, await policy.GetDayStartHourAsync(ct));
            var total = 0;
            for (var i = 1; i <= count; i++)
            {
                total += await memoryService.DistillAsync(today.AddDays(-i), request.Ai, ct);
            }

            return Results.Ok(new { added = total });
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
