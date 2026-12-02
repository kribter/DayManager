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
/// 健康检查的端点（`MapHealthEndpoints`）。
///
/// 【为什么从 Program.cs 搬出来】2026-12-02 拆分：Program.cs 一度有 17 个端点、
/// 五百多行，改一个接口要在一堆别的接口中间找。分组之后「改哪一块就开哪个文件」，
/// Program.cs 只剩下组合：配服务 → 挂中间件 → 调这几个 Map*。
/// </summary>
internal static class ProgramEndpointsHealth
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/api/health", (IOptionsMonitor<AiOptions> aiOptions) =>
        {
            var opt = aiOptions.CurrentValue;

            return Results.Ok(new
            {
                status = "ok",
                serverTime = DateTimeOffset.UtcNow,

                // 顺便告诉客户端 AI 是否已经配好。
                // 【为什么放在健康检查里】
                // 客户端启动时探测一次就能知道"AI 现在能不能用"，
                // 从而在界面上给出准确状态，而不是等用户真的去点 AI 才发现没配。
                aiReady = !string.IsNullOrWhiteSpace(opt.ApiKey),
                aiProvider = opt.Provider,
                aiModel = opt.Model
            });
        });

    }
}
