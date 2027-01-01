namespace DayManager.Core.Modules.Chat;

/// <summary>单条对话消息的轻量化结构（供 Core 纯函数切分 4 层上下文）。</summary>
public sealed record ContextTurnMessage(
    string Role,
    string Content,
    DateTimeOffset? CreatedAt = null,
    bool HasToolCall = false,
    bool IsToolResult = false,
    string? AttachmentSummary = null);

/// <summary>4 层上下文切分结果。</summary>
public sealed record ContextSplitResult(
    bool NeedsRollingSummary,
    IReadOnlyList<ContextTurnMessage> ToCompress,
    IReadOnlyList<ContextTurnMessage> RecentWindow);

/// <summary>
/// 长对话 4 层上下文拼装与滚动摘要纯规则（Phase 1 · WP3）：
/// ① 稳定前缀（人设 + 记忆摘要 + 进行中约定 1 行标题）
/// ② 滚动摘要（超过 20 轮 / 40 条时压缩较老片段成 ≤200 字，严守 tool_call/tool_result 成对不断裂）
/// ③ 滑动窗口（原样保留最近 8–12 轮，默认 10 轮 = 20 条）
/// ④ 按需翻旧账（完整历史永久存库 + search_chat_history）。
/// </summary>
public static class ChatContextRules
{
    /// <summary>触发滚动摘要的未压缩消息条数阈值（20 轮 ≈ 40 条消息）。</summary>
    public const int CompressThresholdMessages = 40;

    /// <summary>滑动窗口默认保留消息条数（10 轮 = 20 条，落在 8–12 轮区间内）。</summary>
    public const int SlidingWindowMessages = 20;

    /// <summary>滚动摘要字数硬上限。</summary>
    public const int RollingSummaryMaxChars = 200;

    /// <summary>
    /// 切分历史消息为「待压缩旧片段」与「最近滑动窗口」：
    /// 严守切分点不割裂 tool_call 与 tool_result 成对关系，也不把刚发起的 user 问题切到压缩区而留孤立 assistant。
    /// </summary>
    public static ContextSplitResult SplitForRollingSummary(
        IReadOnlyList<ContextTurnMessage> history,
        int thresholdMessages = CompressThresholdMessages,
        int keepRecentMessages = SlidingWindowMessages)
    {
        if (history.Count <= thresholdMessages || history.Count <= keepRecentMessages)
        {
            return new ContextSplitResult(false, Array.Empty<ContextTurnMessage>(), history);
        }

        // 目标切分点：保留尾部 keepRecentMessages 条
        var splitIndex = Math.Max(1, history.Count - keepRecentMessages);

        // 安全边界调整：
        // 1) 若 splitIndex 落在 tool_result 上，向前退到它对应的 tool_call 之前，保证成对不被截断；
        // 2) 若 splitIndex - 1 是带 HasToolCall 的消息，向后/向前退到安全点；
        // 3) 若 splitIndex 落在 assistant 消息上且前一条是 user，退 1 位让问答成对留在同一侧。
        while (splitIndex > 0 && splitIndex < history.Count)
        {
            var curr = history[splitIndex];
            var prev = history[splitIndex - 1];

            if (curr.IsToolResult || prev.HasToolCall)
            {
                splitIndex--;
                continue;
            }

            if (string.Equals(curr.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                && string.Equals(prev.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                splitIndex--;
                continue;
            }

            break;
        }

        if (splitIndex <= 0)
        {
            return new ContextSplitResult(false, Array.Empty<ContextTurnMessage>(), history);
        }

        var toCompress = history.Take(splitIndex).ToList();
        var recent = history.Skip(splitIndex).ToList();
        return new ContextSplitResult(true, toCompress, recent);
    }

    /// <summary>清洗并截断滚动摘要至 ≤200 字。</summary>
    public static string SanitizeRollingSummary(string? raw)
    {
        var text = (raw ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (text.Length > RollingSummaryMaxChars)
        {
            text = text[..(RollingSummaryMaxChars - 1)].TrimEnd() + "…";
        }

        return text;
    }

    /// <summary>离线/降级时的本地压缩兜底：从旧片段提炼 ≤200 字摘要。</summary>
    public static string BuildLocalFallbackSummary(string? previousSummary, IReadOnlyList<ContextTurnMessage> toCompress)
    {
        var snippets = toCompress
            .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => m.Content.Trim())
            .TakeLast(4)
            .Select(s => s.Length > 32 ? s[..32] + "…" : s)
            .ToList();

        var prefix = string.IsNullOrWhiteSpace(previousSummary) ? string.Empty : previousSummary.Trim() + "；";
        var merged = prefix + "近期聊过：" + string.Join(" / ", snippets);
        return SanitizeRollingSummary(merged);
    }

    /// <summary>为历史轮次消息附加解析摘要（不带原图，仅在后续轮次附文字结论）。</summary>
    public static string FormatMessageWithAttachmentSummary(string text, string? attachmentSummary)
    {
        if (string.IsNullOrWhiteSpace(attachmentSummary))
        {
            return text;
        }

        return $"{text}\n[附件摘要：{attachmentSummary.Trim()}]";
    }
}
