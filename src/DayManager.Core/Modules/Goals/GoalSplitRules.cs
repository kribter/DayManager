namespace DayManager.Core.Modules.Goals;

/// <summary>普通日程拆解的动态判定结论。</summary>
public enum SplitStrategy
{
    /// <summary>小事：直接拆成 2–4 条普通日程。</summary>
    DirectSubTasks = 0,

    /// <summary>跨多天/多周大事：提议升级为一条「目标」（3–5 站路标 + 只排眼前第一步），用户点头才转。</summary>
    ProposeUpgradeToGoal = 1
}

/// <summary>动态拆解建议。</summary>
public sealed record GoalSplitAdvice(
    SplitStrategy Strategy,
    int SuggestedMinSteps,
    int SuggestedMaxSteps,
    string PromptHint);

/// <summary>
/// 目标动态拆解与衔接纯规则（Phase 1 · WP5）：
/// - 小事直接拆 2–4 条普通日程；
/// - 跨多天/多周大事提议升级为「目标」（3–5 站路标 + 只排眼前第一步），用户点头才转。
/// </summary>
public static class GoalSplitRules
{
    public const int SmallTaskMaxMinutes = 180;
    public const int NextStepToastSeconds = 5;

    private static readonly string[] BigProjectSignals =
    {
        "毕业设计", "毕设", "开题报告", "论文", "备考", "考研", "考公", "实习准备",
        "大作业", "课程设计", "项目", "两周", "一个月", "这学期", "复习"
    };

    public static GoalSplitAdvice EvaluateSplit(string title, int? estimatedTotalMinutes = null, int? spanDays = null)
    {
        var clean = (title ?? string.Empty).Trim();
        var isMultiDay = spanDays is >= 3;
        var isHeavy = estimatedTotalMinutes is > SmallTaskMaxMinutes;
        var hasBigSignal = BigProjectSignals.Any(s => clean.Contains(s, StringComparison.OrdinalIgnoreCase));

        if (isMultiDay || isHeavy || hasBigSignal)
        {
            return new GoalSplitAdvice(
                SplitStrategy.ProposeUpgradeToGoal,
                3, 5,
                $"「{clean}」体量偏大，建议升级为一条目标（3–5 站路标 + 只排眼前第一步），要转成目标吗？");
        }

        return new GoalSplitAdvice(
            SplitStrategy.DirectSubTasks,
            2, 4,
            $"「{clean}」直接拆成 2–4 条普通日程即可。");
    }

    public static string BuildNextStepCompletedToast(string goalName) =>
        $"「{goalName}」这一段完成了，要排下一段吗？";
}
