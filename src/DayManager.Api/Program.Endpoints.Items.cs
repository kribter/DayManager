using DayManager.Core.Enums;
﻿using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Options;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using DayManager.Core.Common;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api;

/// <summary>
/// 日程与待办（给未来的手机端预留，App 目前直接读库）的端点（`MapItemEndpoints`）。
///
/// 【为什么从 Program.cs 搬出来】2026-12-02 拆分：Program.cs 一度有 17 个端点、
/// 五百多行，改一个接口要在一堆别的接口中间找。分组之后「改哪一块就开哪个文件」，
/// Program.cs 只剩下组合：配服务 → 挂中间件 → 调这几个 Map*。
/// </summary>
internal static class ProgramEndpointsItems
{
    public static void MapItemEndpoints(this WebApplication app)
    {
        app.MapGet("/api/items", async (
            string? date,
            DayManager.Data.Modules.Schedule.ItemRepository items,
            DayManager.Data.Modules.Settings.PolicyRepository policy,
            CancellationToken ct) =>
        {
            var hour = await policy.GetDayStartHourAsync(ct);
            var day = DateTime.TryParse(date, out var parsed)
                ? DateOnly.FromDateTime(parsed)
                : DayBoundary.Resolve(DateTimeOffset.Now, hour);

            var list = await items.GetDayListAsync(day, hour, ct);
            var stats = await items.GetDayStatsAsync(day, hour, ct);

            return Results.Ok(new { date = day, items = list, stats });
        });

        app.MapPost("/api/items", async (
            CreateItemRequest request,
            DayManager.Data.Modules.Schedule.ItemRepository items,
            DayManager.Data.Modules.Settings.PolicyRepository policy,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title))
            {
                return Results.BadRequest(new { error = "标题不能为空" });
            }

            var day = DateTime.TryParse(request.Date, out var parsed)
                ? DateOnly.FromDateTime(parsed)
                : DayBoundary.Resolve(DateTimeOffset.Now, await policy.GetDayStartHourAsync(ct));

            TimeSpan? time = TimeSpan.TryParse(request.Time, out var t) ? t : null;

            var item = await items.AddToDayAsync(request.Title.Trim(), day, time, ct: ct);
            return Results.Ok(item);
        });

        // 手动补「每天」的实例。
        //
        // 【为什么除了自动补，还要留一个接口】
        // 自动补只在"打开软件"和"后端启动"两个时机跑，想当场确认效果就得等一天。
        // 留一个入口：既能立刻验证，将来手机端只走 HTTP 时也是同一条路。
        // date 可以指定要补到哪一天，不给就是今天。
        app.MapPost("/api/items/ensure-daily", async (
            string? date,
            DayManager.Data.Modules.Schedule.ItemRepository items,
            DayManager.Data.Modules.Settings.PolicyRepository policy,
            CancellationToken ct) =>
        {
            var hour = await policy.GetDayStartHourAsync(ct);
            var day = DateTime.TryParse(date, out var parsed)
                ? DateOnly.FromDateTime(parsed)
                : DayBoundary.Resolve(DateTimeOffset.Now, hour);

            var created = await items.EnsureDailyInstancesAsync(day, ct);
            return Results.Ok(new { date = day, created });
        });

        // 改「每天 / 只做一次」。
        //
        // 【为什么界面能改，还要留这个接口】
        // 一是手机端接进来时走同一条路；
        // 二是它能被脚本直接调用——把一批按天摊出来的残渣收成一条每天的事，
        // 不用在界面上一条条点（真实库里有 5 组共 29 条就是这么来的）。
        // 改形态时会顺手清掉"同名、更早、没做完"的旧账，返回清掉的条数。
        app.MapPost("/api/items/{id:guid}/daily", async (
            Guid id,
            bool? daily,
            DayManager.Data.Modules.Schedule.ItemRepository items,
            CancellationToken ct) =>
        {
            var cleared = await items.SetDailyAsync(id, daily ?? true, ct: ct);
            return Results.Ok(new { id, daily = daily ?? true, cleared });
        });

        app.MapPost("/api/items/{id:guid}/status", async (
            Guid id,
            SetStatusRequest request,
            DayManager.Data.Modules.Schedule.ItemRepository items,
            CancellationToken ct) =>
        {
            var parsed = EndpointHelpers.ParseStatus(request.Status);
            if (parsed is null)
            {
                return Results.BadRequest(new { error = $"状态「{request.Status}」不认识" });
            }

            // 【2026-12-23 接回计时】改成「进行中」= 开始计时（12-22 Q1「只改状态」的回退）：
            // 与界面「开始计时」、10′、日程前提醒、AI set_status in_progress 同一口径，统一走 EnsureCounting。
            // 区分：查无 → 404；Done/Skipped/Abandoned → 409（不复活）；
            // Pending → InProgress + 开表 200；暂停中 → 继续（重设 RunningSince、开段）200；
            // 已在计时 → EnsureCounting 原样返回、不重复开段 → 幂等 200。
            if (parsed.Value == ItemStatus.InProgress)
            {
                var existing = await items.GetByIdAsync(id, ct);
                if (existing is null)
                {
                    return Results.NotFound(new { error = "找不到这条记录" });
                }

                if (existing.Status is not (ItemStatus.Pending or ItemStatus.InProgress))
                {
                    return Results.Conflict(new { error = "这条已经完成 / 跳过 / 放弃了，不能改回进行中" });
                }

                var counted = await items.EnsureCountingAsync(id, ct);
                if (counted is not null)
                {
                    return Results.Ok(counted);
                }

                // 两次查询之间被删 / 被改成别的状态：按最新状态给 404 或 409，不假装成功。
                var latest = await items.GetByIdAsync(id, ct);
                return latest is null
                    ? Results.NotFound(new { error = "找不到这条记录" })
                    : Results.Conflict(new { error = "这条已经完成 / 跳过 / 放弃了，不能改回进行中" });
            }

            var updated = await items.SetStatusAsync(id, parsed.Value, request.Reason, ct);
            return updated is null ? Results.NotFound(new { error = "找不到这条记录" }) : Results.Ok(updated);
        });

        app.MapDelete("/api/items/{id:guid}", async (
            Guid id,
            DayManager.Data.Modules.Schedule.ItemRepository items,
            CancellationToken ct) =>
        {
            await items.SoftDeleteAsync(id, ct);
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------------
        // AI 记忆接口：可看、可改、可删（"管家记得你"的那份账）
        // ------------------------------------------------------------------
    }
}
