using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Options;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Proactive;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api;

/// <summary>
/// AI（转发 / 会动手的 agent / 主动开口）的端点（`MapAiEndpoints`）。
///
/// 【为什么从 Program.cs 搬出来】2026-12-02 拆分：Program.cs 一度有 17 个端点、
/// 五百多行，改一个接口要在一堆别的接口中间找。分组之后「改哪一块就开哪个文件」，
/// Program.cs 只剩下组合：配服务 → 挂中间件 → 调这几个 Map*。
/// </summary>
internal static class ProgramEndpointsAi
{
    public static void MapAiEndpoints(this WebApplication app)
    {
        app.MapPost("/api/ai/chat", async Task<IResult> (
            ChatRequest request,
            AiProxy proxy,
            CancellationToken cancellationToken) =>
        {
            if (request.Messages is null || request.Messages.Count == 0)
            {
                return Results.BadRequest(new { error = "messages 不能为空" });
            }

            var result = await proxy.ChatAsync(request, cancellationToken);

            // 原样透传上游的状态码和内容类型。
            // 【为什么要透传状态码而不是统一转 500】
            // 上游的 400（请求格式错）、401（key 无效）、429（限额到了）
            // 含义完全不同，客户端需要根据它们给出不同的提示。
            // 统一成 500 之后，用户看到的就只有一句"服务器错误"，无从下手。
            return result.Success
                ? Results.Content(result.Body, "application/json")
                : Results.Content(result.Body, "application/json", statusCode: result.StatusCode);
        });

        // ------------------------------------------------------------------
        // 会动手的 AI：说完话，顺便把该改的改了
        // ------------------------------------------------------------------
        app.MapPost("/api/ai/agent", async Task<IResult> (
            AgentChatRequest request,
            AgentService agent,
            CancellationToken cancellationToken) =>
        {
            if (request.Messages is null || request.Messages.Count == 0)
            {
                return Results.BadRequest(new { error = "messages 不能为空" });
            }

            var result = await agent.ChatAsync(request.Messages, request.Today, request.Ai, request.Images, cancellationToken, request.ReasoningAi);

            // 【为什么失败也返回 200】
            // 这一轮的失败（模型输出不合法、某个动作没执行成）大部分是可以重试的，
            // 而且 reply 里往往已经说了有意义的话。
            // 用 HTTP 错误码的话，客户端会把它当网络故障处理，
            // 用户看到的是"连不上服务器"，而不是真正的原因。
            // 真正的网络/认证问题早在前置环节就返回 4xx/5xx 了。
            return Results.Ok(result);
        });

        // ------------------------------------------------------------------
        // 主动开口：没有人提问，AI 自己找话说
        //
        // 【为什么触发判断不在后端】
        // 后端不知道客户端还活着没有，也没有通知能力（它是个控制台进程，
        // 弹不出 toast）。所以"该不该说"由客户端判断，"说什么"才交给这里。
        // 后端要做的只是把话说好——它需要的数据全在库里，自己查得到。
        // ------------------------------------------------------------------
        app.MapPost("/api/ai/proactive", async Task<IResult> (
            ProactiveRequest request,
            ProactiveService proactive,
            DayManager.Data.Modules.Settings.PolicyRepository policy,
            CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<DayManager.Core.Modules.Proactive.ProactiveKind>(
                    request.Kind, ignoreCase: true, out var kind) || kind == DayManager.Core.Modules.Proactive.ProactiveKind.None)
            {
                return Results.BadRequest(new { error = $"kind 不认识：{request.Kind}" });
            }

            var today = request.Today
                ?? DayManager.Core.Common.DayBoundary.Resolve(
                    DateTimeOffset.Now, await policy.GetDayStartHourAsync(cancellationToken));

            // nudge（娱乐干预）才需要现场信息；其余四种场合传 null，
            // 让 SpeakAsync 里的分支自己空着，省得这里替它判断。
            var nudge = kind == DayManager.Core.Modules.Proactive.ProactiveKind.Nudge
                ? new DayManager.Core.Modules.Proactive.NudgeRequest(
                    request.AppName ?? string.Empty,
                    request.ContinuousMinutes ?? 0)
                : null;

            // focus（专注到点）同理：只有"他在做哪一件"是后端查不出来的。
            var focus = kind == DayManager.Core.Modules.Proactive.ProactiveKind.Focus
                ? new DayManager.Core.Modules.Proactive.FocusFinishRequest(
                    request.FocusTitle ?? string.Empty,
                    request.FocusMinutes ?? 0)
                : null;

            var result = await proactive.SpeakAsync(
                kind, request.ItemId, today, request.Ai, nudge, focus,
                request.DelegationContent, cancellationToken);

            // 【为什么失败也返回 200】
            // 和 /api/ai/agent 同一个道理：说不出话是"这次没说"，不是网络故障。
            // 客户端拿到 ok=false 安静跳过就行，没必要弹一个错误给用户——
            // 他根本没主动请求过这句话，凭什么给他看一个报错。
            return Results.Ok(new { ok = result.Ok, title = result.Title, text = result.Text,
                itemId = result.ItemId, error = result.Error });
        });

        // 标题存量清理：把超过 20 字的旧标题批量拆成「短标题 + 备注」。
        //
        // 【为什么只给建议、不写库】
        // 走查定的是"逐条确认（需用户点头）"。模型给的建议可能把意思改偏、可能把信息丢了，
        // 所以这里只产出 proposals，由客户端逐条显示 → 用户点头 → 客户端自己改库。
        // 也不进 action_log / 撤销批次——它不是 AI 自作主张的改动。
        app.MapPost("/api/ai/tidy-titles", async Task<IResult> (
            TidyTitlesRequest request,
            TitleTidyService tidy,
            CancellationToken cancellationToken) =>
        {
            var items = (request.Items ?? new List<TidyTitleItem>())
                .Where(x => x.Id != Guid.Empty && !string.IsNullOrWhiteSpace(x.Title))
                .Select(x => new DayManager.Core.Modules.Schedule.TitleTidyItem(x.Id, x.Title!, x.Notes))
                .ToList();

            var outcome = await tidy.SuggestAsync(items, request.Ai, cancellationToken);

            return Results.Ok(new
            {
                ok = outcome.Ok,
                error = outcome.Error,
                proposals = outcome.Proposals.Select(p => new { id = p.Id, title = p.Title, notes = p.Notes })
            });
        });

        // ------------------------------------------------------------------
        // 撤销：AI 改错了，一键撤回来（决策 D4）
        //
        // 【为什么入口在接口层而不在对话里】
        // 发现 AI 改错了的那一刻，最不想做的事就是再跟它聊一轮。
        // ------------------------------------------------------------------
    }
}
