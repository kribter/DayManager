using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Options;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using DayManager.Data.Common;

namespace DayManager.Api;

/// <summary>
/// 撤销（AI 批次账）的端点（`MapUndoEndpoints`）。
///
/// 【为什么从 Program.cs 搬出来】2026-12-02 拆分：Program.cs 一度有 17 个端点、
/// 五百多行，改一个接口要在一堆别的接口中间找。分组之后「改哪一块就开哪个文件」，
/// Program.cs 只剩下组合：配服务 → 挂中间件 → 调这几个 Map*。
/// </summary>
internal static class ProgramEndpointsUndo
{
    public static void MapUndoEndpoints(this WebApplication app)
    {
        app.MapGet("/api/undo", async (DayManager.Data.Common.ActionLogRepository logs,
            CancellationToken ct) =>
        {
            return Results.Ok(await logs.GetUndoableBatchesAsync(20, ct));
        });

        app.MapPost("/api/undo/{batchId:guid}", async (
            Guid batchId,
            bool? force,
            bool? skipConflicts,
            DayManager.Data.Common.ActionLogRepository logs,
            CancellationToken ct) =>
        {
            if (skipConflicts == true)
            {
                var skippedResult = await logs.UndoBatchSkipConflictsAsync(batchId, ct);
                return Results.Ok(skippedResult);
            }

            var result = await logs.UndoBatchAsync(batchId, force ?? false, ct);
            return Results.Ok(result);
        });

        // ------------------------------------------------------------------
        // 日程数据接口
        //
        // 一期只给客户端够用的最小集。它们的存在不是为了"做个 REST API"，
        // 而是为了让手机端接入时不用重写一遍：接口在这里，谁都能调。
        // ------------------------------------------------------------------
    }
}
