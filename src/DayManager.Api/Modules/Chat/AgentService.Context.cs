using DayManager.Api.Models;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// AgentService 的一部分（WP3：4 层上下文滚动摘要 + search_chat_history 按需翻旧账）。
/// </summary>
public sealed partial class AgentService
{
    private static bool IsSearchChatHistory(AiAction a) =>
        string.Equals(OpOf(a), "search_chat_history", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 组装 4 层上下文中的第 2 层（滚动摘要）与第 3 层（滑动窗口 8–12 轮）：
    /// 当未压缩对话超过阈值（20 轮 / 40 条）时，按安全边界切分并将较老片段压成 ≤200 字摘要存库。
    /// </summary>
    public async Task<(string? RollingSummary, List<ChatMessage> Window)> PrepareFourLayerWindowAsync(
        IReadOnlyList<ChatMessage> history,
        AiOverride? ai,
        CancellationToken ct)
    {
        var storedSummary = await _policy.GetRawAsync(PolicyKeys.ChatRollingSummary, ct);
        var turns = history.Select(m => new ContextTurnMessage(
            m.Role, m.Content, m.CreatedAt)).ToList();

        var split = ChatContextRules.SplitForRollingSummary(turns);
        if (!split.NeedsRollingSummary)
        {
            var recent = history.Count <= ChatContextRules.SlidingWindowMessages
                ? history.ToList()
                : history.Skip(history.Count - ChatContextRules.SlidingWindowMessages).ToList();
            return (string.IsNullOrWhiteSpace(storedSummary) ? null : storedSummary, recent);
        }

        // 优先用本地/快模型压缩较老片段为 ≤200 字摘要
        string newSummary;
        if (_proxy is not null && ai?.ApiKey is not null)
        {
            newSummary = await CompressWithModelAsync(storedSummary, split.ToCompress, ai, ct);
        }
        else
        {
            newSummary = ChatContextRules.BuildLocalFallbackSummary(storedSummary, split.ToCompress);
        }

        if (!string.IsNullOrWhiteSpace(newSummary))
        {
            await _policy.SetAsync(
                PolicyKeys.ChatRollingSummary,
                newSummary,
                PolicySource.System,
                "WP3 长对话滚动摘要自动更新",
                ct);
        }

        var keepCount = split.RecentWindow.Count;
        var window = history.Skip(history.Count - keepCount).ToList();
        return (newSummary, window);
    }

    private async Task<string> CompressWithModelAsync(
        string? prevSummary,
        IReadOnlyList<ContextTurnMessage> older,
        AiOverride? ai,
        CancellationToken ct)
    {
        var lines = older.Select(m => $"{(m.Role == "user" ? "他" : "AI")}：{m.Content}");
        var prompt = string.Join('\n', new[]
        {
            "请把下面较早的一段对话与已有滚动摘要合并压缩成一段不超过 200 字的中文摘要，只保留关键事实、决定和未结事项，不要分点：",
            string.IsNullOrWhiteSpace(prevSummary) ? "（无旧摘要）" : $"已有摘要：{prevSummary}",
            "较早对话：",
            string.Join('\n', lines)
        });

        try
        {
            var resp = await _proxy.ChatAsync(new ChatRequest
            {
                Messages = new List<ChatMessage> { new() { Role = "system", Content = prompt } },
                MaxTokens = 300,
                Ai = ai
            }, ct);

            if (resp.Success)
            {
                var content = AiProxy.ExtractContent(resp.Body);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    return ChatContextRules.SanitizeRollingSummary(content);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "滚动摘要模型压缩失败，降级使用本地压缩");
        }

        return ChatContextRules.BuildLocalFallbackSummary(prevSummary, older);
    }

    private async Task<string> RunSearchChatHistoryAsync(IReadOnlyList<AiAction> queries, CancellationToken ct)
    {
        if (_chatRepo is null)
        {
            return "当前未启用历史对话检索。";
        }

        var lines = new List<string>();
        foreach (var q in queries)
        {
            var kw = (q.Keyword ?? q.Query)?.Trim();
            DateOnly? fromDay = !string.IsNullOrWhiteSpace(q.Date) && DateOnly.TryParse(q.Date.Trim(), out var fd) ? fd : null;
            DateOnly? toDay = !string.IsNullOrWhiteSpace(q.DateTo) && DateOnly.TryParse(q.DateTo.Trim(), out var td) ? td : null;

            var hits = await _chatRepo.SearchAsync(kw, fromDay, toDay, limit: 20, ct: ct);
            if (hits.Count == 0)
            {
                lines.Add($"历史检索（{kw ?? "全部"}）：没有找到相关记录。");
                continue;
            }

            lines.Add($"历史检索（{kw ?? "全部"}），找到 {hits.Count} 条：");
            foreach (var h in hits)
            {
                var who = h.Role == DayManager.Core.Entities.ChatMessage.RoleUser ? "他" : "AI";
                var text = h.Text.Length > 120 ? h.Text[..120] + "…" : h.Text;
                lines.Add($"- [{h.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm}] {who}：{text}");
            }
        }

        return string.Join("\n", lines);
    }
}
