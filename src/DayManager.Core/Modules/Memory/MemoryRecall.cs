using System.Text;
using System.Text.RegularExpressions;
using DayManager.Core.Entities;

namespace DayManager.Core.Modules.Memory;

/// <summary>
/// 自动想起：每轮用户说一句话，先拿这句话去记忆里找最相关的 2–5 条原文（不是摘要），
/// 作为一小块背景附在上下文里（2026-12-21 记忆系统设计稿 §4.2）。
///
/// 【为什么先朴素】
/// 70 条、三千来字，字面/关键词 + 新近就够跑；先不上向量、不引框架。
/// 命中就附、不命中就不附；宁可少带，也别把不相关的旧事塞到它嘴边让它硬提。
///
/// 纯函数、不读库、不看系统时钟：冒烟可以直接喂一组记忆验排序 / 上限 / 不命中。
/// </summary>
public static class MemoryRecall
{
    /// <summary>每次最多带几条原文。</summary>
    public const int MaxItems = 5;

    /// <summary>太常见的字 / 双字词，不拿来当匹配依据（否则「今天」「什么」会把啥都捞出来）。</summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "什么", "怎么", "这个", "那个", "一个", "我们", "你们", "他们", "可以", "没有", "不是", "就是",
        "还是", "现在", "今天", "明天", "昨天", "然后", "但是", "因为", "所以", "已经", "自己", "觉得",
        "知道", "一下", "有点", "真的", "意思", "时候", "我的", "你的", "他的", "帮我", "请问", "告诉",
        "是不是", "能不能", "可不可以", "我想", "我要", "你能", "的话", "这样", "那样", "一些", "如何",
        "为何", "为什么", "记得", "你记", "我记", "记的", "最近", "现在", "还要", "还有", "是不是",
        "怎样", "怎么样", "有没有", "是不", "不是", "是不", "你还", "还记", "得我", "我什", "在吗",
        "你好", "谢谢", "一下", "一点", "有点", "好像", "可能", "应该", "需要", "想要"
    };

    private static readonly HashSet<char> StopChars = new("的了呢吧啊呀哦嗯吗嘛哈和与在是我你他她它们这那有没不就都也还要会能会让把被给对从到时又很太着过之其及等个一上下中里说看想请帮问么吧嘛啊呀哦嗯喂嘿哈哟".ToCharArray());

    /// <summary>把一句话拆成匹配用的词元：英文 / 数字按词；中文按双字 + 非停用单字。</summary>
    public static IReadOnlyList<string> Tokens(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var t = text.Trim().ToLowerInvariant();
        var tokens = new List<string>();

        foreach (Match m in Regex.Matches(t, "[a-z0-9]{2,}"))
        {
            tokens.Add(m.Value);
        }

        foreach (Match m in Regex.Matches(t, "[\u4e00-\u9fff]+"))
        {
            var run = m.Value;

            // 双字词（停用双字词不要）。
            for (var i = 0; i + 1 < run.Length; i++)
            {
                var bigram = run.Substring(i, 2);
                if (!StopWords.Contains(bigram))
                {
                    tokens.Add(bigram);
                }
            }

            // 只有整句话很短（≤4 字，如「猫」「下雨」「我喜欢猫」）才补单个实义字：
            // 长句里每个字都算会把「天」「气」「好」这种常见字变成万能钥匙（「好累啊」的「好」会把「约好…」捞出来）。
            if (t.Length <= 4)
            {
                foreach (var ch in run)
                {
                    if (!StopChars.Contains(ch))
                    {
                        tokens.Add(ch.ToString());
                    }
                }
            }
        }

        return tokens.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>一条记忆跟这句话的字面相关分：双字词命中 2 分、单字命中 1 分（只算 Content，不算出处）。</summary>
    public static int Score(string? query, AiMemory memory)
    {
        if (memory is null || string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(memory.Content))
        {
            return 0;
        }

        var content = memory.Content.ToLowerInvariant();
        var tokens = Tokens(query);
        var score = 0;

        foreach (var token in tokens)
        {
            if (token.Length >= 2)
            {
                if (content.Contains(token, StringComparison.Ordinal))
                {
                    score += 2;
                }
            }
            else if (content.Contains(token, StringComparison.Ordinal))
            {
                score += 1;
            }
        }

        return score;
    }

    /// <summary>
    /// 挑出最相关的 1–5 条原文。只返回分数 &gt; 0 的；同分时新记的排前面；不相关返回空。
    /// </summary>
    public static IReadOnlyList<AiMemory> Pick(string? query, IReadOnlyList<AiMemory> memories, int max = MaxItems)
    {
        if (memories is null || memories.Count == 0 || max <= 0 || string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<AiMemory>();
        }

        return memories
            .Where(m => m.DeletedAt == null)
            .Select(m => (Memory: m, Score: Score(query, m)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Memory.CreatedAt)
            .Take(Math.Min(max, MaxItems))
            .Select(x => x.Memory)
            .ToList();
    }

    /// <summary>
    /// 拼成附在上下文里的那一小块。没命中返回 null（调用方就不加这条 system 消息）。
    /// 带 id（本轮内它是真实数据，模型可以拿它去 update_memory / delete_memory）。
    /// </summary>
    public static string? BuildBlock(string? query, IReadOnlyList<AiMemory> memories, int max = MaxItems)
    {
        var picked = Pick(query, memories, max);
        if (picked.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("【它记得的（可能相关；只当背景，不主动提；跟这句话无关就忽略）】");
        sb.AppendLine("下面是系统从记忆里挑出来的、可能和这句有关的原文（不是全部）。只当背景用：别主动提起，别说「我记得你说过」除非真的用得上；");
        sb.AppendLine("要更多 / 更早的再用 recall_memory 查。");
        foreach (var m in picked)
        {
            var content = (m.Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            sb.Append("- id=").Append(m.Id).Append(" | [").Append(m.Subject.ShortLabel()).Append("] ").AppendLine(content);
        }

        return sb.ToString().TrimEnd();
    }
}
