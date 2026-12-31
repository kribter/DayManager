using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Memory;

/// <summary>
/// 记忆三主体的「对外说法」：给模型看的 key、给用户看的分组标题、解析模型/用户写的词。
///
/// 所有地方（prompt、工具 schema、recall_memory、蒸馏、我页三块）都从这里取，
/// 免得一处写「你」、另一处写「you」、第三处写「用户」对不上。
/// </summary>
public static class MemorySubjectText
{
    /// <summary>给模型 / JSON 用的稳定 key。</summary>
    public static string ToKey(this MemorySubject subject) => subject switch
    {
        MemorySubject.Ai => "ai",
        MemorySubject.We => "we",
        _ => "you"
    };

    /// <summary>我页三块的小标题（2026-12-22 晚定：卡片叫「记忆」，三块小标题仍是这三句）。</summary>
    public static string GroupTitle(this MemorySubject subject) => subject switch
    {
        MemorySubject.Ai => "它自己的事",
        MemorySubject.We => "你们之间",
        _ => "它记的你"
    };

    /// <summary>给模型看的一句话标签（「你」/「它」/「你们」）。</summary>
    public static string ShortLabel(this MemorySubject subject) => subject switch
    {
        MemorySubject.Ai => "它",
        MemorySubject.We => "你们",
        _ => "你"
    };

    /// <summary>
    /// 解析模型或用户写的说法。认不出返回 null（调用方按「你」兜底）。
    /// 模型可能写 you / 你 / 用户 / user，或 ai / 它 / 自己，或 we / 你们 / us。
    /// </summary>
    public static MemorySubject? Parse(string? text)
    {
        var t = (text ?? string.Empty).Trim().ToLowerInvariant();
        if (t.Length == 0)
        {
            return null;
        }

        return t switch
        {
            "you" or "user" or "你" or "他" or "用户" or "它记的你" or "关于你" => MemorySubject.You,
            "ai" or "it" or "self" or "它" or "自己" or "它自己的事" or "它自己" => MemorySubject.Ai,
            "we" or "us" or "你们" or "你们之间" or "我们" => MemorySubject.We,
            _ => null
        };
    }

    /// <summary>三块的固定顺序：你 → 你们 → 它（用户自己的那本最重要，放最前）。</summary>
    public static readonly MemorySubject[] DisplayOrder =
    {
        MemorySubject.You,
        MemorySubject.We,
        MemorySubject.Ai
    };
}
