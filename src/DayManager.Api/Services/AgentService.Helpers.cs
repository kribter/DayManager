using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Ai;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;

namespace DayManager.Api.Services;

/// <summary>
/// AgentService 的一部分：调模型的单次调用、解析、只读工具、记忆写入、撤销。
///
/// 【2026-12-19 第一刀】旧的 search / weather / usage 只读分支、promise / rule / 成就处理都已摘掉；
/// 只读工具只剩 query_items / recall_memory，写工具交给 ItemTools 和本文件的记忆 / 撤销方法。
/// </summary>
public partial class AgentService
{
    /// <summary>剔除 reply 里混进来的「模型对自己说的话」。</summary>
    private static string CleanReply(string reply) => ReplyCleaner.Clean(reply);

    // ==================== 工具判定 ====================

    private static string OpOf(AiAction a) => a.Op?.Trim().ToLowerInvariant() ?? string.Empty;

    private static bool IsReadTool(AiAction a) => IsQueryItems(a) || IsRecallMemory(a) || IsQueryGoals(a);

    private static bool IsQueryItems(AiAction a) => OpOf(a) == "query_items";

    private static bool IsRecallMemory(AiAction a) => OpOf(a) == "recall_memory";

    private static bool IsQueryGoals(AiAction a) => OpOf(a) == "query_goals";

    private static bool IsUndoLast(AiAction a) => OpOf(a) == "undo_last";

    private static bool IsSaveMemory(AiAction a) => OpOf(a) == "save_memory";

    private static bool IsDeleteItem(AiAction a) => OpOf(a) == "delete_item";

    private static bool IsDeleteMemory(AiAction a) => OpOf(a) == "delete_memory";

    private static bool IsDeleteGoal(AiAction a) => OpOf(a) == "delete_goal";

    /// <summary>
    /// 高影响删除类工具：默认关 + 两轮确认，统一走 <c>AgentService.GateHighImpactAsync</c>。
    /// 2026-12-20 第二刀：delete_goal 也走高影响门（删目标 = 批量抹掉路标 / 已走过，默认关 + 每次确认）。
    /// 删除成功后按 outcome 清 pending 的逻辑不用改（按 Id 匹配）。
    /// </summary>
    private static bool IsHighImpactDelete(AiAction a) => IsDeleteItem(a) || IsDeleteMemory(a) || IsDeleteGoal(a);

    /// <summary>目标写工具（走 GoalTools 执行；delete_goal 已过高影响门后也落在这里）。</summary>
    private static bool IsGoalWrite(AiAction a) => OpOf(a) is "create_goal" or "update_goal" or "set_goal_milestones"
        or "set_goal_next_step" or "schedule_next_step" or "complete_next_step" or "delete_goal";

    // ==================== 只读工具 ====================

    /// <summary>
    /// query_items：按天 / 范围 / 关键词 / 状态查清单，返回精简字段。
    /// 只读：不写库、不进撤销批次。界面翻页口径（GetDayListAsync）就是用户能看到的样子。
    /// </summary>
    private async Task<string> RunQueryItemsAsync(
        IReadOnlyList<AiAction> queries, DateOnly today, int dayStartHour, CancellationToken ct)
    {
        var lines = new List<string>();
        const int maxRows = 50;

        foreach (var q in queries)
        {
            var notes = new List<string>();
            var keyword = q.Keyword?.Trim() ?? string.Empty;
            var startDay = ParseDay(q.Date);
            var endDay = ParseDay(q.DateTo);
            var explicitDate = startDay is not null || endDay is not null;

            if (startDay is null && endDay is not null)
            {
                // 只给了 dateTo：从今天起到那天。
                startDay = today;
            }

            if (startDay is null)
            {
                startDay = today;
            }

            if (endDay is not null && endDay < startDay)
            {
                lines.Add($"- 有一条 query_items 没查：dateTo（{endDay:MM-dd}）早于 date（{startDay:MM-dd}）。");
                continue;
            }

            List<Item> items;

            if (endDay is not null)
            {
                var span = endDay.Value.DayNumber - startDay.Value.DayNumber + 1;
                if (span > DayQuery.MaxSpanDays)
                {
                    notes.Add($"查询范围 {span} 天超过 {DayQuery.MaxSpanDays} 天，只查了前 {DayQuery.MaxSpanDays} 天。");
                    endDay = startDay.Value.AddDays(DayQuery.MaxSpanDays - 1);
                }

                // 按天走界面同一套查询，再把同一 id（逾期会在多天重复出现）去重。
                items = new List<Item>();
                var seen = new HashSet<Guid>();
                for (var d = startDay.Value; d <= endDay.Value; d = d.AddDays(1))
                {
                    foreach (var it in await _items.GetDayListAsync(d, dayStartHour, ct))
                    {
                        if (seen.Add(it.Id))
                        {
                            items.Add(it);
                        }
                    }
                }
            }
            else if (!explicitDate && keyword.Length > 0)
            {
                // 只给关键词：跨全部日期搜（仓储 SearchAsync，最多 50 条）。
                items = await _items.SearchAsync(keyword, ct);
            }
            else
            {
                items = await _items.GetDayListAsync(startDay.Value, dayStartHour, ct);
            }

            if (keyword.Length > 0)
            {
                items = items.Where(x =>
                        x.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (x.Notes ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (!string.IsNullOrWhiteSpace(q.Status))
            {
                var wanted = ParseStatus(q.Status);
                if (wanted is null)
                {
                    notes.Add($"status「{q.Status}」不认识，没有按状态筛（可用：pending / in_progress / done / skipped / abandoned）。");
                }
                else
                {
                    items = items.Where(x => x.Status == wanted.Value).ToList();
                }
            }

            string head;
            if (endDay is not null)
            {
                head = $"{startDay:MM-dd} ~ {endDay:MM-dd}";
            }
            else if (!explicitDate && keyword.Length > 0)
            {
                head = $"关键词「{keyword}」";
            }
            else
            {
                head = $"{startDay:MM-dd}（{startDay:dddd}）";
            }

            if (notes.Count > 0)
            {
                lines.AddRange(notes.Select(n => "- " + n));
            }

            if (items.Count == 0)
            {
                lines.Add($"{head}：没有符合条件的记录。");
                continue;
            }

            lines.Add($"{head}，共 {items.Count} 条：");
            foreach (var i in items.Take(maxRows))
            {
                lines.Add(FormatItemLine(i, today));
            }

            if (items.Count > maxRows)
            {
                lines.Add($"（还有 {items.Count - maxRows} 条没列出；可以缩小范围或加关键词。）");
            }
        }

        return string.Join("\n", lines);
    }

    /// <summary>一条记录的「精简字段」：id、标题、状态、时段、截止、预计、备注摘要 + 关键属性。</summary>
    private static string FormatItemLine(Item item, DateOnly today)
    {
        var parts = new List<string>
        {
            $"id={item.Id}",
            item.Title,
            item.Status.ToDisplayName(),
            "时段 " + ItemPresence.TimeLine(item)
        };

        if (item.DueAt is { } due)
        {
            parts.Add("截止 " + ItemPresence.DeadlineLine(due, today));
        }

        if (item.EstimateMinutes is > 0)
        {
            parts.Add($"预计 {item.EstimateMinutes} 分钟");
        }

        if (!string.IsNullOrWhiteSpace(item.Notes))
        {
            var one = item.Notes.Replace("\r", " ").Replace("\n", " ").Trim();
            parts.Add("备注：" + (one.Length <= 100 ? one : one[..100] + "…"));
        }

        return "- " + string.Join(" | ", parts);
    }

    /// <summary>recall_memory：搜「它记的你」。只读；没有就明说没有。</summary>
    private async Task<string> RunRecallMemoriesAsync(IReadOnlyList<AiAction> recalls, CancellationToken ct)
    {
        var all = await _memories.GetAllAsync(ct);
        var lines = new List<string>();

        foreach (var r in recalls)
        {
            var keyword = r.Keyword?.Trim() ?? string.Empty;
            var matched = keyword.Length == 0
                ? all
                : all.Where(m =>
                        m.Content.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (m.Reason ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            var head = keyword.Length == 0 ? "全部记忆" : $"关键词「{keyword}」";
            if (matched.Count == 0)
            {
                lines.Add($"{head}：没有找到相关记忆。");
                continue;
            }

            lines.Add($"{head}，共 {matched.Count} 条：");
            foreach (var m in matched.Take(30))
            {
                var reason = (m.Reason ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                lines.Add($"- id={m.Id} | {m.Content}" + (reason.Length > 0 ? $"（出处：{reason}）" : string.Empty));
            }
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// query_goals：查目标（含路标 / 已走过 / 下一段 / 是否已排进日程）。只读，不进撤销批次。
    /// 文本拼装和读目标的取数都在 GoalTools.QueryForModelAsync（一个口径，界面 / 模型看到同一份）。
    /// </summary>
    private async Task<string> RunQueryGoalsAsync(IReadOnlyList<AiAction> queries, DateOnly today, CancellationToken ct)
    {
        var lines = new List<string>();

        foreach (var q in queries)
        {
            lines.Add(await _goalTools.QueryForModelAsync(q, today, ct));
        }

        return string.Join("\n", lines);
    }

    // ==================== 记忆写入 ====================

    /// <summary>save_memory：用户明确说「记住…」时才写；带出处；同一内容不重复记；尊重「这条别记」。</summary>
    private async Task<ActionOutcome> SaveMemoryAsync(AiAction a, string currentUserText, CancellationToken ct)
    {
        var content = a.Content?.Trim() ?? string.Empty;
        var source = a.Source?.Trim() ?? string.Empty;

        // 模型有时会把提示词里的「用户原话：」自己带进 source（E2E 实测出现过
        // 「用户原话：用户原话：…」甚至只写「用户原话」四个字）。先剥掉前缀；
        // 剥完仍没有真实原话时，用用户这一轮的原话兜底——那才是真出处。
        foreach (var prefix in new[] { "用户原话：", "用户原话:", "用户原话" })
        {
            if (source.StartsWith(prefix, StringComparison.Ordinal))
            {
                source = source[prefix.Length..].TrimStart('：', ':', ' ', '\t');
                break;
            }
        }

        if (content.Length == 0)
        {
            return Fail(a, "没说要记什么，这条没有记。",
                "save_memory 的 content 是空的，这条没有记。content 必填：把要记的内容放进 content 再发。");
        }

        if (source.Length == 0)
        {
            source = currentUserText.Trim();
            if (source.Length > 100)
            {
                source = source[..100];
            }
        }

        if (source.Length == 0)
        {
            // 旧文案「把 source 补上再发」是写给模型的内部指令，会原样显示在用户气泡里（评审 P1-4）。
            // 现在：Detail 给用户一句可读的；ModelDetail 保留原指令给模型 / 日志。
            return Fail(a, "这条没有记：没认出是你哪句话说的。",
                "记忆要带出处（用户原话 / 事件），这条没有记。把 source 补上再发。");
        }

        var exclusions = await _policy.GetMemoryExclusionsAsync(ct);
        if (exclusions.Any(x => !string.IsNullOrWhiteSpace(x)
                                && (content.Contains(x.Trim(), StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(content, x.Trim(), StringComparison.OrdinalIgnoreCase))))
        {
            return Fail(a, "用户说过这类事别记，这条没有记。");
        }

        var all = await _memories.GetAllAsync(ct);
        var duplicate = all.FirstOrDefault(x => string.Equals(x.Content.Trim(), content, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
        {
            return new ActionOutcome
            {
                Op = "save_memory",
                Ok = true,
                Id = duplicate.Id,
                Title = content,
                Detail = "这条之前已经记过，没有重复记。"
            };
        }

        var created = await _memories.AddAsync(content, "用户原话：" + source, ct: ct);
        return new ActionOutcome
        {
            Op = "save_memory",
            Ok = true,
            Id = created.Id,
            Title = content,
            Detail = "已记下（出处：" + source + "）"
        };
    }

    /// <summary>delete_memory：已过高影响门（权限 + 两轮确认）；与「我」页删除同效（软删）。</summary>
    private async Task<ActionOutcome> DeleteMemoryAsync(AiAction a, CancellationToken ct)
    {
        if (a.Id is null)
        {
            return Fail(a, "没给是哪一条记忆。");
        }

        var all = await _memories.GetAllAsync(ct);
        var target = all.FirstOrDefault(x => x.Id == a.Id.Value);
        if (target is null)
        {
            return Fail(a, $"找不到这条记忆（{a.Id}），可能已经删了。");
        }

        await _memories.DeleteAsync(a.Id.Value, ct);
        return new ActionOutcome
        {
            Op = "delete_memory",
            Ok = true,
            Id = target.Id,
            Title = target.Content,
            Detail = "已删除这条记忆"
        };
    }

    // ==================== 撤销 ====================

    /// <summary>
    /// undo_last：撤销上一批 AI 改动。走和界面撤销同一个 ActionLogRepository.UndoBatchAsync。
    /// 冲突时（那之后又被改过）不强制覆盖，把结果如实带回。
    /// </summary>
    private async Task<List<ActionOutcome>> RunUndoLastAsync(IReadOnlyList<AiAction> undos, CancellationToken ct)
    {
        var outcomes = new List<ActionOutcome>();

        foreach (var a in undos)
        {
            var batches = await _logs.GetUndoableBatchesAsync(1, ct);
            if (batches.Count == 0)
            {
                outcomes.Add(Fail(a, "没有可撤销的 AI 改动。"));
                continue;
            }

            var batch = batches[0];
            var result = await _logs.UndoBatchAsync(batch.BatchId, force: false, ct);

            outcomes.Add(new ActionOutcome
            {
                Op = "undo_last",
                Ok = result.Success,
                Id = batch.BatchId,
                Title = batch.Summary,
                // 【2026-12-22 P2-4】成功时给一句用户可读的事实句（AgentService 会用它覆盖模型
                // 可能说反话的回复，见 G12「我这边没删，所以也谈不上恢复」）。
                Detail = result.Success
                    ? $"已撤销上一批 AI 改动（{batch.Summary}）。"
                    : result.Message + (result.Conflicts.Count > 0 ? "（" + string.Join("；", result.Conflicts) + "）" : string.Empty)
            });
        }

        return outcomes;
    }

    // ==================== 小工具 ====================

    /// <summary>给撤销列表用的一句话摘要，例如「新建 1 条、修改 2 条」。</summary>
    private static string Summarize(IReadOnlyList<AiAction> actions)
    {
        var parts = new List<string>();
        var creates = actions.Count(x => OpOf(x) == "create_item");
        var updates = actions.Count(x => OpOf(x) == "update_item");
        var statuses = actions.Count(x => OpOf(x) == "set_status");
        var deletes = actions.Count(x => OpOf(x) == "delete_item");
        var goals = actions.Count(IsGoalWrite);

        if (creates > 0) parts.Add($"新建 {creates} 条");
        if (updates > 0) parts.Add($"修改 {updates} 条");
        if (statuses > 0) parts.Add($"改状态 {statuses} 条");
        if (deletes > 0) parts.Add($"删除 {deletes} 条");
        if (goals > 0) parts.Add($"目标改动 {goals} 处");

        return parts.Count > 0 ? string.Join("、", parts) : $"调整 {actions.Count} 条";
    }

    private static DateOnly? ParseDay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private static ItemStatus? ParseStatus(string? text)
    {
        return text?.Trim().ToLowerInvariant() switch
        {
            "pending" => ItemStatus.Pending,
            "in_progress" or "inprogress" => ItemStatus.InProgress,
            "done" => ItemStatus.Done,
            "skipped" => ItemStatus.Skipped,
            "abandoned" => ItemStatus.Abandoned,
            _ => null
        };
    }

    // ==================== 调模型 / 解析（沿用旧版） ====================

    /// <summary>调一次模型，把「网络重试 + 空内容重试」都收在这里。</summary>
    private async Task<(string? Content, string? Error)> CallOnceAsync(ChatRequest request, CancellationToken ct)
    {
        var upstream = await _proxy.ChatAsync(request, ct);

        // 网络闪断、上游 5xx/限流：隔半秒重发一次多半就好。
        if (!upstream.Success && IsTransientStatus(upstream.StatusCode))
        {
            await Task.Delay(500, ct);
            upstream = await _proxy.ChatAsync(request, ct);
        }

        if (!upstream.Success)
        {
            return (null, $"调用 AI 失败：{upstream.Body}");
        }

        var content = ExtractContent(upstream.Body);

        // 推理模型偶发 200 + 空字符串：重发通常就有内容了。
        for (var attempt = 2; attempt <= 3 && string.IsNullOrWhiteSpace(content); attempt++)
        {
            LogEmpty("空内容，重试", upstream, attempt);
            await Task.Delay(400, ct);

            if (attempt == 3)
            {
                request.JsonMode = false;
            }

            upstream = await _proxy.ChatAsync(request, ct);
            if (!upstream.Success)
            {
                break;
            }

            content = ExtractContent(upstream.Body);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            if (!upstream.Success)
            {
                return (null, $"调用 AI 失败：{upstream.Body}");
            }

            LogEmpty("三次都空，放弃", upstream, 4);
            return (null, "这一句 AI 没有接住。换个说法再说一次？");
        }

        return (content, null);
    }

    /// <summary>解析模型输出。JSON 里截一段、或干脆是纯文本，两条兜底都留着。</summary>
    private static AgentReply? ParseReply(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentReply>(content, JsonOpts);
        }
        catch (JsonException)
        {
            // 它可能前后带了别的话（"好的，结果是：{...}"），把中间那段 JSON 截出来再试。
            return TryExtractJson(content);
        }
    }

    /// <summary>从一段可能夹着别的文字的回复里截出 JSON 再试一次。</summary>
    private static AgentReply? TryExtractJson(string content)
    {
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');

        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AgentReply>(content[start..(end + 1)], JsonOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>从 OpenAI 格式的响应里取出模型说的话（不用强类型反序列化整个响应）。</summary>
    private static string? ExtractContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                return null;
            }

            var message = choices[0].GetProperty("message");
            if (!message.TryGetProperty("content", out var content))
            {
                return null;
            }

            // 不退回 reasoning_content：把模型的内心独白显示给用户正是旧 bug。
            return content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>429 和 5xx 值得重试；400/401/403/503 不值得（503 还代表「没配密钥」）。</summary>
    private static bool IsTransientStatus(int statusCode) => AiProxy.IsTransient(statusCode);

    /// <summary>记一条「空内容」。控制台和文件各一份。</summary>
    private void LogEmpty(string what, AiProxyResult upstream, int attempt)
    {
        var detail = $"finish_reason={ExtractFinishReason(upstream.Body)}"
                     + $"，usage={ExtractUsage(upstream.Body)}"
                     + $"，requestId={ExtractRequestId(upstream.Body)}";

        _logger.LogWarning("{What}（第 {Attempt} 次尝试）。{Detail}", what, attempt, detail);
        AiDiagnostics.Log($"[agent] {what}（第 {attempt} 次尝试）  {detail}");
    }

    private static string ExtractFinishReason(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("choices", out var choices)
                && choices.GetArrayLength() > 0
                && choices[0].TryGetProperty("finish_reason", out var reason))
            {
                return reason.ValueKind == JsonValueKind.String ? reason.GetString() ?? "?" : "?";
            }
        }
        catch (JsonException)
        {
            // 日志信息缺失不致命。
        }

        return "?";
    }

    private static string ExtractUsage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("usage", out var usage))
            {
                var completion = usage.TryGetProperty("completion_tokens", out var c) ? c.ToString() : "?";
                var prompt = usage.TryGetProperty("prompt_tokens", out var p) ? p.ToString() : "?";
                var reasoning = usage.TryGetProperty("reasoning_tokens", out var r) ? r.ToString() : "-";
                return $"completion={completion} prompt={prompt} reasoning={reasoning}";
            }
        }
        catch (JsonException)
        {
            // 同上。
        }

        return "?";
    }

    private static string ExtractRequestId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("id", out var id))
            {
                return id.ValueKind == JsonValueKind.String ? id.GetString() ?? "?" : "?";
            }
        }
        catch (JsonException)
        {
            // 同上。
        }

        return "?";
    }
}
