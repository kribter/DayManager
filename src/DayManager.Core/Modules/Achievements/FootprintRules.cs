using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Achievements;

/// <summary>周日回顾自动挑出的单条足迹候选。</summary>
public sealed record FootprintCandidate(
    string Title,
    AchievementCategory Category,
    string Topic,
    string? Note,
    DateTimeOffset AchievedAt,
    Guid? RelatedItemId = null);

/// <summary>
/// 「足迹」双维度收录与周日自动写入纯规则（Phase 1 · WP5）：
/// - 同时收录「做成的事」与「值得记住的非例行生活时刻」（看电影、旅行、海边等）；
/// - 排除取快递/买菜等高频琐事；
/// - AI 对足迹只增不改删；
/// - 若本周既无进展也无非例行体验，返回空列表（绝不硬凑数）。
/// </summary>
public static class FootprintRules
{
    private static readonly string[] TrivialChoreKeywords =
    {
        "取快递", "拿快递", "买菜", "倒垃圾", "点外卖", "洗衣服", "刷牙", "洗澡",
        "打扫卫生", "买日用品", "充话费", "交水电费", "签到"
    };

    private static readonly string[] NonRoutineLifeKeywords =
    {
        "电影", "看电影", "旅行", "旅游", "海边", "看海", "爬山", "徒步", "露营",
        "演唱会", "音乐会", "看展", "展览", "博物馆", "聚餐", "过生日", "生日",
        "约会", "骑行", "野餐", "拍照", "温泉", "滑雪", "游乐园", "马拉松", "演出"
    };

    /// <summary>AI 对足迹只增不改删。</summary>
    public static bool CanAiModifyOrDelete(Achievement _) => false;

    /// <summary>判断一条文本是否属于高频琐事（应排除）。</summary>
    public static bool IsTrivialChore(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        return TrivialChoreKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>判断一条文本是否属于值得记住的非例行生活时刻。</summary>
    public static bool IsNonRoutineLifeMoment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsTrivialChore(text)) return false;
        return NonRoutineLifeKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 周日回顾自动筛选本周足迹候选（工作/做成 + 非例行生活时刻）：
    /// 即使一周只有生活非例行记录（如看电影/去海边），也会正常触发并记入足迹；
    /// 若两者都为空则返回空，绝不硬凑数。
    /// </summary>
    public static List<FootprintCandidate> SelectWeeklyFootprints(
        IReadOnlyList<Item> weekCompletedItems,
        IReadOnlyList<ChatMessage> weekUserMessages,
        int maxCount = 5)
    {
        var results = new List<FootprintCandidate>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 做成的事：非琐事、非每日例行打卡（或高价值/有估时/耗时≥30m）
        foreach (var item in weekCompletedItems)
        {
            if (results.Count >= maxCount) break;
            if (item.Status != ItemStatus.Done || item.DeletedAt != null) continue;
            if (item.CompletionMode == CompletionMode.PerOccurrence) continue;
            if (IsTrivialChore(item.Title)) continue;

            var isLife = IsNonRoutineLifeMoment(item.Title);
            var isSubstantialWork = item.Priority == Priority.High
                || (item.ActualMinutes ?? 0) >= 30
                || (item.EstimateMinutes ?? 0) >= 45
                || item.ProjectId is not null
                || AchievementSuggestion.Suggest(item) is not null;

            if (!isLife && !isSubstantialWork) continue;
            if (!seenTitles.Add(item.Title.Trim())) continue;

            results.Add(new FootprintCandidate(
                item.Title.Trim(),
                isLife ? AchievementCategory.LifeMoment : AchievementCategory.DoneThing,
                isLife ? "生活" : "做成",
                item.Notes,
                item.CompletedAt ?? item.UpdatedAt,
                item.Id));
        }

        // 2. 对话里提到的非例行生活时刻（看电影、去海边等）
        foreach (var msg in weekUserMessages)
        {
            if (results.Count >= maxCount) break;
            if (msg.DeletedAt != null || msg.Role != ChatMessage.RoleUser) continue;
            if (!IsNonRoutineLifeMoment(msg.Text)) continue;

            var clean = msg.Text.Trim();
            var title = clean.Length > 36 ? clean[..36] + "…" : clean;
            if (!seenTitles.Add(title)) continue;

            results.Add(new FootprintCandidate(
                title,
                AchievementCategory.LifeMoment,
                "生活",
                "来自周日回顾对话",
                msg.CreatedAt));
        }

        return results;
    }
}
