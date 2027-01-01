using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using ChatMessage = DayManager.Api.Models.ChatMessage;
using CoreChatMessage = DayManager.Core.Entities.ChatMessage;
using DayManager.Api.Modules.Chat;
using DayManager.Core.Common;
using DayManager.Core.Modules.Memory;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Memory;

/// <summary>一次记忆整理的结果：落了几条 + 成功没有（AI 失败 / 解析失败 → Ok=false，App 据此决定今天要不要重试）。</summary>
public sealed record MemoryDistillResult(int Added, bool Ok);

/// <summary>
/// 记忆整理（蒸馏）：从昨天的对话里提炼「以后用得上的记忆」并落库（2026-12-21 记忆系统设计稿 §3）。
///
/// 【2026-12-23 记忆轮】把第一刀后停掉的整理接回来：
/// - 三主体（you / ai / we）：你、你们必须来自真实的话；它自己的事只装角色小细节；
/// - 时间按用户的日界（day.start_hour）算「昨天」，不再按自然日；
/// - 「撤了 / 删了不长回来」：被删 / 被撤的条目原文进「不要再记」名单（墓碑 + 排除表），模型换说法也尽量挡；
/// - 失败了如实返回 Ok=false（App 今天不记已整理，下次打开再试）；「昨天没说话」算成功、0 条。
///
/// 旧「晚间总结」不回来：这里只整理记忆，不生成总结。
/// </summary>
public sealed class MemoryService
{
    private const int MaxNewMemories = 5;

    private readonly AiProxy _proxy;
    private readonly MemoryRepository _memories;
    private readonly ChatRepository _chat;
    private readonly PolicyRepository _policy;
    private readonly ILogger<MemoryService> _logger;

    public MemoryService(
        AiProxy proxy,
        MemoryRepository memories,
        ChatRepository chat,
        PolicyRepository policy,
        ILogger<MemoryService> logger)
    {
        _proxy = proxy;
        _memories = memories;
        _chat = chat;
        _policy = policy;
        _logger = logger;
    }

    /// <summary>整理某一天（按日界）的对话，提炼记忆。返回落了几条 + 是否成功。</summary>
    public async Task<MemoryDistillResult> DistillAsync(DateOnly day, AiOverride? ai = null, CancellationToken ct = default)
    {
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);

        // WP1：每日整理前先巡检一次生命周期（到期短期自动软删留墓碑、到期阶段转待确认）
        await _memories.RunLifecycleMaintenanceAsync(DateTimeOffset.Now, ct);

        // ① 取对话（按日界归属到 day 的那一天）+ 已有记忆 + 墓碑 / 排除表
        var recent = await _chat.GetRecentAsync(100, ct);
        var dayMsgs = recent
            .Where(m => DayBoundary.Resolve(m.CreatedAt, dayStartHour) == day)
            .ToList();

        _logger.LogInformation("记忆整理：{Day}，对话 {Count} 条，密钥={HasAi}",
            day, dayMsgs.Count, ai?.ApiKey is not null);

        if (dayMsgs.Count == 0)
        {
            return new MemoryDistillResult(0, Ok: true);
        }

        var existing = await _memories.GetAllAsync(ct);
        var allIncludingDeleted = await _memories.GetAllIncludingDeletedAsync(ct);

        // 用户点过「这条别记」的内容：写进提示词，同时代码里也过滤一遍。
        var exclusions = await _policy.GetMemoryExclusionsAsync(ct);

        // 被删 / 被撤过的原文：不再自动记回来（连换说法也尽量挡住：同内容 / 互相包含）。
        var tombstoned = allIncludingDeleted
            .Where(m => m.DeletedAt != null && !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => m.Content.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // ② 拼提示词，调模型
        var request = new ChatRequest
        {
            Messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = BuildPrompt(dayMsgs, existing, exclusions, tombstoned) }
            },
            JsonMode = true,
            Ai = ai,
            MaxTokens = 2500
        };

        var upstream = await _proxy.ChatAsync(request, ct);
        if (!upstream.Success)
        {
            _logger.LogWarning("记忆整理调用失败（{Code}）", upstream.StatusCode);
            return new MemoryDistillResult(0, Ok: false);
        }

        // ③ 解析 + 落账
        var extracted = TryParse(upstream.Body);
        if (extracted is null)
        {
            _logger.LogWarning("记忆整理返回无法解析的 JSON");
            return new MemoryDistillResult(0, Ok: false);
        }

        var added = 0;
        foreach (var entry in extracted.Memories ?? new List<MemoryEntry>())
        {
            if (string.IsNullOrWhiteSpace(entry.Content) || added >= MaxNewMemories)
            {
                continue;
            }

            var content = entry.Content.Trim();
            var reason = entry.Reason?.Trim() ?? string.Empty;
            if (content.Length > 500)
            {
                content = content[..500];
            }

            // 用户点过「这条别记」：模型换个说法记回来也不收（提示词是软约束，这里是硬过滤）。
            if (MemoryExclusion.Matches(content, exclusions))
            {
                _logger.LogInformation("记忆整理：跳过一条被标过「别记」的内容");
                continue;
            }

            // 「撤了 / 删了不长回来」：跟墓碑同内容 / 互相包含 → 不记回来（用户明确说「记住…」走 save_memory，不靠整理）。
            if (tombstoned.Any(t => string.Equals(t, content, StringComparison.OrdinalIgnoreCase)
                                    || content.Contains(t, StringComparison.OrdinalIgnoreCase)
                                    || t.Contains(content, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("记忆整理：跳过一条被删 / 被撤过的内容（不长回来）");
                continue;
            }

            var subject = MemorySubjectText.Parse(entry.Subject) ?? MemorySubject.You;
            var category = MemoryLifecycleRules.ParseCategory(entry.Category)
                ?? (subject == MemorySubject.We ? MemoryCategory.Rule : MemoryCategory.Preference);
            var lifecycle = MemoryLifecycleRules.ParseLifecycle(entry.Lifecycle)
                ?? MemoryLifecycleRules.DefaultLifecycleFor(category);

            DateTimeOffset? expiresAt = null;
            if (!string.IsNullOrWhiteSpace(entry.EventDate)
                && DateOnly.TryParse(entry.EventDate.Trim(), out var evDay))
            {
                expiresAt = MemoryLifecycleRules.ComputeShortTermExpiry(evDay, DateTimeOffset.Now);
            }
            else if (lifecycle == MemoryLifecycle.ShortTerm)
            {
                expiresAt = MemoryLifecycleRules.ComputeShortTermExpiry(null, DateTimeOffset.Now);
            }

            if (!string.IsNullOrWhiteSpace(entry.ReplacesId) && Guid.TryParse(entry.ReplacesId, out var oldId))
            {
                // 只顶掉还活着的旧条；已被删 / 被撤的不能借 replaces 复活。
                var old = existing.FirstOrDefault(m => m.Id == oldId);
                if (old is null)
                {
                    continue;
                }

                // WP1 红线：每日整理绝不改写用户手动编辑过的条目。
                if (!MemoryLifecycleRules.CanAutoDistillOverwrite(old))
                {
                    _logger.LogInformation("记忆整理：跳过用户手动编辑过的记忆 {Id}", oldId);
                    continue;
                }

                await _memories.UpdateAsync(oldId, content, reason, subject, ct,
                    category: category, lifecycle: lifecycle, expiresAt: expiresAt);
            }
            else
            {
                // 已有同内容的活着条目 → 不重复记。
                if (existing.Any(m => string.Equals(m.Content.Trim(), content, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                // WP1 晋升路径①：同类短期近况高频重复 → 转为待确认，不擅自改常驻规矩。
                if (lifecycle == MemoryLifecycle.ShortTerm
                    && MemoryLifecycleRules.ShouldProposePromotion(existing, content))
                {
                    lifecycle = MemoryLifecycle.NeedsConfirm;
                }

                var created = await _memories.AddAsync(
                    content, reason, subject: subject, ct: ct,
                    category: category, lifecycle: lifecycle, expiresAt: expiresAt);
                existing.Add(created);
            }

            added++;
        }

        return new MemoryDistillResult(added, Ok: true);
    }

    internal static string BuildPrompt(
        IReadOnlyList<CoreChatMessage> dayMsgs,
        IReadOnlyList<AiMemory> existing,
        IReadOnlyList<string> exclusions,
        IReadOnlyList<string> tombstones)
    {
        var existingText = existing.Count == 0
            ? "（还没有）"
            : string.Join('\n', existing.Select(m => $"- [{m.Id}] [{m.Subject.ShortLabel()}] {m.Content}（{m.Reason}）"));

        var exclusionText = exclusions.Count == 0
            ? "（没有）"
            : string.Join('\n', exclusions.Select(x => $"- {x}"));

        var tombstoneText = tombstones.Count == 0
            ? "（没有）"
            : string.Join('\n', tombstones.Take(60).Select(x => $"- {x}"));

        var dialogue = string.Join('\n', dayMsgs.Select(m =>
            $"{(m.Role == CoreChatMessage.RoleUser ? "他" : "AI")}：{m.Text}"));

        return string.Join('\n', new[]
        {
            "你在为一个人整理「记忆」。下面是昨天的对话，和他已有的记忆。",
            "记忆分三本（主题 subject）：you = 关于他的真实事实；we = 你们真实的约定 / 共同经历；ai = 你自己角色的小细节（喜好、小习惯、小背景）。",
            "",
            "【已有记忆】格式：- [id] [主体] 内容（理由）",
            existingText,
            "",
            "【他明确说过「这条别记」的】这些内容不要再记，也不要换个说法记回来：",
            exclusionText,
            "",
            "【已经删过 / 撤销过的】这些内容不要再记回来，也不要换个说法记回来：",
            tombstoneText,
            "",
            "【昨天的对话】",
            dialogue,
            "",
            "请从昨天的对话里提炼最多 5 条「以后会用得上的记忆」。规则：",
            "- you（关于他）：稳定的或重要的、以后对话会用到的——目标、偏好、习惯、重要的人和事、在忙什么。**必须来自他真实说过的话，不能编。**",
            "- we（你们之间）：真实的约定、共同经历。**必须真实发生过，不能编。**",
            "- ai（它自己的事）：只有对话里确实体现出、从人设出发的小喜好 / 小习惯 / 小背景才记；不写他的事实；不写角色日记、情绪、好感度。",
            "- 不记琐碎日常（吃了什么）、一次性任务、寒暄客套；不记调软件 / 测试 / 讨论 bug 的过程；不记他没让记的敏感事。",
            "- **不记统计规律**：不写「他常…」「他通常…」「他往往…」「每次…」这类从多次记录里算出来的结论——那是画像，不是听来的事实。",
            "- 用平实的话写内容，别带 AI 腔调；主语是「他」（或「我们」）；每条必须带 reason（为什么记）。",
            "- 每条必须带 subject（you / ai / we 三选一，必填）。",
            "- 已经记过的（重复）不要返回；关于同一件事的新说法，用 replacesId 指定要顶掉的旧记忆 id；全新的不填 replacesId。",
            "",
            "严格输出 JSON：",
            "{\"memories\":[{\"content\":\"...\",\"reason\":\"...\",\"subject\":\"you\",\"replacesId\":\"旧记忆的id或空\"}]}"
        });
    }

    private static MemoryExtraction? TryParse(string body)
    {
        var content = AiProxy.ExtractContent(body);
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MemoryExtraction>(
                content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>模型返回的记忆提炼结果。</summary>
public sealed class MemoryExtraction
{
    public List<MemoryEntry>? Memories { get; set; }
}

/// <summary>一条提炼出的记忆。</summary>
public sealed class MemoryEntry
{
    public string Content { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;

    /// <summary>主体：you / ai / we（不给按 you）。</summary>
    public string? Subject { get; set; }

    /// <summary>要顶掉的旧记忆 id。空 = 全新的。</summary>
    public string? ReplacesId { get; set; }

    /// <summary>三分类（WP1）：preference / rule / recent。</summary>
    public string? Category { get; set; }

    /// <summary>四档生命周期（WP1）：permanent / phase / short_term / needs_confirm。</summary>
    public string? Lifecycle { get; set; }

    /// <summary>事件日或阶段结束日（yyyy-MM-dd，可空）。</summary>
    public string? EventDate { get; set; }
}
