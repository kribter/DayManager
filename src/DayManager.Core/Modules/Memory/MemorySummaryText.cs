using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Memory;

/// <summary>
/// 「它现在眼里的你」：从记忆条目提炼的 200–300 字只读摘要（2026-12-21 记忆系统设计稿 §4.1）。
///
/// 【为什么每次从条目重算、不拿旧摘要滚雪球】
/// 旧摘要越滚越偏，读起来像在复读自己的幻觉；条目才是事实来源。
/// 这里用「条目签名」判断要不要重算：只加 / 改 / 删了「你 / 你们」那两本，签名才变；
/// 摘要和条目冲突时以条目为准。
///
/// 纯函数（签名 / 清洗 / 提示词 / 解析）放 Core，冒烟可直接验；调模型在 Api 的 MemorySummaryService。
/// </summary>
public static class MemorySummaryText
{
    /// <summary>摘要硬上限（设计：建议 200–300 字，上限约 400）。</summary>
    public const int MaxLength = 400;

    /// <summary>进摘要的只有有效（非待确认）的「你」和「你们」那两本；「它自己的事」和待确认条目不进摘要。</summary>
    public static bool IsSummarySource(AiMemory m) =>
        m.DeletedAt == null
        && m.Subject != MemorySubject.Ai
        && m.Lifecycle != MemoryLifecycle.NeedsConfirm;

    /// <summary>
    /// 条目集合签名：所有进摘要的条目的 id + 主体 + 分类 + 生命周期 + 内容，按 id 排序后取 SHA-256。
    /// 任一内容改了、增删了条目，签名就变 → 下次 EnsureFresh 重算。
    /// </summary>
    public static string ComputeSignature(IEnumerable<AiMemory> memories)
    {
        var lines = memories
            .Where(IsSummarySource)
            .OrderBy(m => m.Id.ToString("N"), StringComparer.Ordinal)
            .Select(m => $"{m.Id:N}|{(int)m.Subject}|{(int)m.Category}|{(int)m.Lifecycle}|{m.Content}");

        var text = string.Join("\n", lines);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash);
    }

    /// <summary>把模型写出来的摘要弄干净：去围栏 / 引号 / 多余空白，按上限截断。</summary>
    public static string Sanitize(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();

        // 有些模型会包一层 ``` 或首尾引号。
        text = Regex.Replace(text, "^```[a-zA-Z]*\\s*", string.Empty);
        text = Regex.Replace(text, "\\s*```$", string.Empty);
        text = text.Trim().Trim('"', '“', '”', '\'');

        // 段落压成一段：换行 / 连续空白都变一个空格（只读区就是一小段话）。
        text = Regex.Replace(text, "\\s+", " ").Trim();

        if (text.Length > MaxLength)
        {
            text = text[..(MaxLength - 1)].TrimEnd() + "…";
        }

        return text;
    }

    /// <summary>
    /// 从模型的回复里取摘要：优先 JSON `{"summary":"..."}`；不是 JSON 就当正文（有些模型不听话，照收）。
    /// </summary>
    public static string ParseSummary(string? content)
    {
        var raw = (content ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("summary", out var s)
                    && s.ValueKind == JsonValueKind.String)
                {
                    return Sanitize(s.GetString());
                }
            }
            catch (JsonException)
            {
                // 不是合法 JSON → 落到下面的正文兜底。
            }
        }

        return Sanitize(raw);
    }

    /// <summary>生成摘要的提示词（纯文本；可冒烟断言「只喂你/你们、不喂它自己」）。</summary>
    public static string BuildPrompt(IReadOnlyList<AiMemory> all)
    {
        var entries = all
            .Where(IsSummarySource)
            .OrderBy(m => m.Subject == MemorySubject.You ? 0 : 1)
            .ThenByDescending(m => m.CreatedAt)
            .Select(m => $"- [{m.Subject.ShortLabel()}] {OneLine(m.Content)}")
            .ToList();

        var body = entries.Count == 0 ? "（还没有条目）" : string.Join("\n", entries);

        return string.Join('\n', new[]
        {
            "你在为一个人整理「你眼里的他」——一小段会常驻在对话开头的背景摘要（200–300 字，最多 400 字）。",
            "",
            "【关于他的记忆条目（只有「你」和「你们」这两本；「它自己的事」是角色补充，不进来）】",
            body,
            "",
            "请只根据上面的条目，写一小段自然、平实的中文：他是个怎样的人、现在在忙什么、稳定的偏好 / 习惯、喜欢怎么被对待、重要的人和事；可以带一句你们之间的近况。",
            "规则：",
            "- 只写条目里有的；不编、不猜、不扩写；没有的就不写，宁可短一点。",
            "- 不要逐条罗列、不要分点、不要 markdown、不要标题；像一段简介，连贯的一两段话。",
            "- 不要写「根据记忆」「从条目看」这类话，也不要提「记忆库 / 条目」。",
            "- 不要写你自己的角色设定（人设里已有）；这里只写他。",
            "- 200–300 字，绝不超过 400 字。",
            "",
            "严格输出 JSON：",
            "{\"summary\":\"...\"}"
        });
    }

    private static string OneLine(string? text) =>
        Regex.Replace((text ?? string.Empty).Replace("\r", " ").Replace("\n", " "), "\\s+", " ").Trim();
}
