using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Schedule;

namespace DayManager.Core.Modules.Achievements;

/// <summary>
/// 「这件事值不值得记成成就」的判定，以及候选文案怎么起。
///
/// 【为什么要有这一层，而不是勾完成就弹框】
/// 设计定稿（2026-12-04 F）：学习类任务勾完给一个**可改的候选**，普通勾完成不给。
/// 如果每条都问"要不要记成成就"，展柜会变成流水账，用户两天就学会闭眼点"不用"；
/// 如果一条都不问，只有报喜时才记，那"读完一本书"这种自己知道的事永远记不进去。
///
/// 【什么算学习类】
/// 判据是"这件事做完了会让人多会一点"，只能用文字线索近似：
///   ① 标题里有学习动词（学/读/看/练/复习/搞懂/背/刷题…）
///   ② 标题太抽象、但它挂在一个"像课程/书"的大任务下面（由调用方传入父级标题）
/// 判不准就不给——少记一条只是少一条，多问一次是在训练他关掉提示。
/// </summary>
public static class AchievementSuggestion
{
    /// <summary>学习动词。宁可少几个，也不要把「看比赛」「读书报告」这种也算进来。</summary>
    private static readonly string[] LearningVerbs =
    {
        "学会", "学", "读完", "读", "看完", "看", "练完", "练", "复习", "背", "搞懂", "弄懂",
        "刷题", "做完题", "过一遍", "整理笔记", "听课", "看完课", "入门", "掌握"
    };

    /// <summary>标题里带这些词时，说明它本身已经是"做成了什么"，直接可用。</summary>
    private static readonly string[] DonePhrases =
    {
        "学会", "读完", "看完", "练完", "复习完", "搞懂", "弄懂", "掌握", "做完", "写完"
    };

    /// <summary>
    /// 给这条任务一个成就候选。返回 null = 不给（普通任务）。
    /// </summary>
    /// <param name="item">刚勾完成的那条。</param>
    /// <param name="ancestorTitles">它的上级标题（大任务 / 阶段名），用于判断是不是"一段"。</param>
    public static string? Suggest(Item item, IReadOnlyList<string>? ancestorTitles = null)
    {
        var title = item.Title?.Trim() ?? string.Empty;

        if (title.Length == 0)
        {
            return null;
        }

        // 容器勾不出完成；守住类（0 点睡觉）没有"做成"这回事。
        if (ItemAxes.IsContainer(item) || item.VerdictMode == VerdictMode.Never)
        {
            return null;
        }

        var hasVerb = LearningVerbs.Any(v => title.Contains(v, StringComparison.Ordinal));

        var inLearningContext = ancestorTitles is not null
                                && ancestorTitles.Any(t => LearningVerbs.Any(v => t.Contains(v, StringComparison.Ordinal)));

        if (!hasVerb && !inLearningContext)
        {
            return null;
        }

        // 标题已经是"做了什么"（"读完了《活着》"/"复习并查集"）→ 直接当候选。
        // 【为什么有动词就不再补「学会了」】"学会了复习并查集"读起来是病句。
        if (hasVerb)
        {
            return title;
        }

        // 标题只是个名词（"并查集"，但挂在"学算法"下面）→ 补一句，候选才读得通。
        return $"学会了{title}";
    }
}
