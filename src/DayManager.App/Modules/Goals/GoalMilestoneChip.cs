using DayManager.App.UI;
using DayManager.App.UI.Messages;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 目标卡上的一枚路标（定题 ✓ / 写提纲 ● / 初稿 ○）。
///
/// 【为什么颜色在这里算，不在 XAML 里写触发器】
/// 三种状态要同时改字色、底色、边框和粗细（见设计稿 §3.2「点亮节点，不用 %、不标红」）：
/// 已完成用已有的「达成绿」，当前站用主色加粗，未来站用中性灰。
/// 写四个 DataTrigger 也能做，但「达成绿 / 主色 / 灰」这套语义色在 C# 里已经有一份
/// （AppColors，跟着浅色/深色主题走）；从那里取，和卡片其余状态色是同一个真值来源。
/// 代价是换主题后要重建卡片——GoalsViewModel 订阅了 ThemeChangedMessage 重载，已经接好。
///
/// 【为什么符号放在标题后面】
/// 设计稿写的是 `定题 ✓ → 写提纲 ● → 初稿 ○`：先读站名，再一眼扫到走到哪了。
/// 符号放前面的话，一列站名会左对齐得参差不齐。
/// 文本形如「定题 ✓」——✓ 已在日程页验证过能显示；● / ○ 若真机缺字形，
/// 只需改这里的三元表达式（见 scratch/shared-notes/goals-ui.md 的验证记录）。
/// </summary>
public sealed class GoalMilestoneChip
{
    public GoalMilestoneChip(string title, bool isDone, bool isCurrent)
    {
        Title = title;
        IsDone = isDone;
        IsCurrent = isCurrent && !isDone;

        var glyph = IsDone ? "✓" : IsCurrent ? "●" : "○";
        Text = $"{title} {glyph}";

        Color borderColor;
        if (IsDone)
        {
            // 沿用任务完成徽章那一套绿：浅色下是深绿字 + 淡绿底，深色下自动提亮。
            TextColor = AppColors.Done;
            BackgroundColor = AppColors.BadgeDoneBg;
            borderColor = AppColors.BadgeDoneBorder;
            FontAttributes = FontAttributes.Bold;
        }
        else if (IsCurrent)
        {
            // 当前站：主色字 + 淡主色底，是整排路标里唯一被加粗的那一枚。
            TextColor = AppColors.Primary;
            BackgroundColor = AppColors.IsDark ? Color.FromArgb("#263447") : Color.FromArgb("#EAF1FB");
            borderColor = AppColors.IsDark ? Color.FromArgb("#4C6E9C") : Color.FromArgb("#A9C4E8");
            FontAttributes = FontAttributes.Bold;
        }
        else
        {
            // 还没到：只给一个中性边框，不抢已完成 / 当前站的注意力。
            TextColor = AppColors.Muted;
            BackgroundColor = AppColors.IsDark ? Color.FromArgb("#2B2B2B") : Color.FromArgb("#FFFFFF");
            borderColor = AppColors.IsDark ? Color.FromArgb("#3A3A3A") : Color.FromArgb("#DDE3EA");
            FontAttributes = FontAttributes.None;
        }

        BorderBrush = new SolidColorBrush(borderColor);
    }

    public string Title { get; }

    /// <summary>显示文本：站名 + 状态符号（如「写提纲 ●」）。</summary>
    public string Text { get; }

    public bool IsDone { get; }

    /// <summary>当前站（第一个未完成的路标）。全部完成时没有任何一枚是当前站。</summary>
    public bool IsCurrent { get; }

    public Color TextColor { get; }

    public Color BackgroundColor { get; }

    /// <summary>边框画刷（Border.Stroke 要的是 Brush，不是 Color，这里直接给画刷省得绑定转换出岔子）。</summary>
    public Brush BorderBrush { get; }

    public FontAttributes FontAttributes { get; }
}
