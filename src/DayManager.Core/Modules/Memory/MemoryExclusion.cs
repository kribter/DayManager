using System.Text.RegularExpressions;

namespace DayManager.Core.Modules.Memory;

/// <summary>
/// 「这条别记」的匹配：蒸馏出来的新记忆，是不是就是用户点过"别记"的那条。
///
/// 【为什么要有代码过滤，不能只写在提示词里】
/// 提示词会告诉模型"这些别再记"，但模型有可能换个说法又记回来——
/// 而"别记"是用户亲手划掉的界线，不该靠模型自觉守住。
/// 代码这边做两道：
/// 1. 原文相同 / 一条包含另一条 → 直接丢；
/// 2. 措辞改了一点（换了个近义说法、删了两个字）→ 按"字符重合度"兜一层。
///
/// 【重合度判据为什么用「交集 ÷ 较短那条」】
/// 用户点别记的原文可能 20 字，模型蒸馏出来的可能只有 10 字（缩写版）。
/// 用并集会把"短的那条几乎就是长的那条"算成低重合；除以较短那条，
/// 短版会被认出来。阈值取 0.75、且两条都至少 6 个字才比——
/// 太短的句子（「他爱喝咖啡」）重合度天然高，拿它比容易误伤别的记忆。
/// </summary>
public static class MemoryExclusion
{
    private const double OverlapThreshold = 0.75;
    private const int MinOverlapLength = 6;

    public static bool Matches(string? content, IReadOnlyList<string> exclusions)
    {
        if (string.IsNullOrWhiteSpace(content) || exclusions.Count == 0)
        {
            return false;
        }

        var c = Normalize(content);
        if (c.Length == 0)
        {
            return false;
        }

        foreach (var raw in exclusions)
        {
            var x = Normalize(raw);
            if (x.Length == 0)
            {
                continue;
            }

            if (string.Equals(c, x, StringComparison.Ordinal)
                || c.Contains(x, StringComparison.Ordinal)
                || x.Contains(c, StringComparison.Ordinal))
            {
                return true;
            }

            if (c.Length >= MinOverlapLength && x.Length >= MinOverlapLength)
            {
                var shared = c.Intersect(x).Count();
                var shorter = Math.Min(c.Length, x.Length);

                if (shorter > 0 && (double)shared / shorter >= OverlapThreshold)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>去掉标点和空白再比：换个标点不该让「别记」失效。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return Regex.Replace(
            text,
            @"[\s，。、！？,.!?~～…·\-—_:：;；""'“”‘’()（）\[\]【】]",
            string.Empty);
    }
}
