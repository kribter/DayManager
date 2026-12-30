using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Services;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// 列表里的一张项目卡片。
///
/// 【为什么要有这一层，不直接把 ProjectSummary 绑到界面上】
/// 界面要的是"还剩 12 天"这种话，数据库给的是 TargetDate 这个瞬间。
/// 这个翻译放在 ViewModel 里，XAML 就只管显示，不用在绑定里做日期运算。
/// </summary>
public partial class ProjectCardViewModel : ObservableObject
{
    public ProjectCardViewModel(Data.Repositories.ProjectSummary summary, List<DayManager.Core.Entities.Item>? items = null)
    {
        Id = summary.Id;
        Name = summary.Name;

        if (items is { Count: > 0 })
        {
            Group = new ProjectGroupViewModel(summary.Name, items);
        }

        TargetDate = summary.TargetDate?.ToLocalTime().DateTime;

        var done = summary.DoneCount;
        var active = summary.ActiveCount;

        // 除零保护：一个刚建好还没拆任务的项目，active 是 0，
        // 不判的话进度条会显示 NaN，界面上表现为一条诡异的满格。
        ProgressRatio = active == 0 ? 0 : (double)done / active;
        ProgressText = active == 0
            ? "还没有任务"
            : $"{done} / {active} 件完成"
              + (summary.AbandonedCount > 0 ? $"（放弃 {summary.AbandonedCount} 件）" : string.Empty);

        HasProgress = active > 0;

        // 【什么时候允许"真删"】
        // 判据必须和仓储的 DeleteIfEmptyAsync 完全一致：一条 items 都没有，含容器和软删。
        // 【11-23 00:45 的教训】原来这里写的是 active == 0，而容器和软删都不计入 active，
        // 于是一个只挂着阶段性目标的项目看起来"空"，按钮出现了、点下去却被仓储拒绝——
        // 用户看到的就是"删除不了"，而两边都没报错。
        // 判据不一致比判据错更难查：它不在同一处，也没有任何提示。
        CanDelete = summary.TotalItemCount == 0;

        (TargetText, TargetColor) = BuildTargetText(summary.TargetDate);
        NextText = BuildNextText(summary.NextDueAt);
    }

    public Guid Id { get; }

    public string Name { get; }

    /// <summary>这个项目下的子任务树（容器 + 叶子）。没拆过任务时为 null。</summary>
    public ProjectGroupViewModel? Group { get; }

    public bool HasGroup => Group is not null;

    /// <summary>
    /// 原来的目标日期（本地时间）。
    ///
    /// 【为什么卡片要额外留一份原始日期】
    /// 改日期的时候日历要**从原来那天开始选**，而不是每次都从今天开始：
    /// 微调一个已经定好的日子，比重新挑一次省事得多。
    /// 展示用 TargetText（"还剩 12 天"）已经丢掉了这个信息，所以这里留一份原始值。
    /// </summary>
    public DateTime? TargetDate { get; }

    public double ProgressRatio { get; }

    public string ProgressText { get; }

    public bool HasProgress { get; }

    /// <summary>
    /// 能不能真删。只有一条子任务都没有的项目才为真。
    /// 判据的完整版在仓储里（连软删和容器都查），这里只决定按钮显不显示。
    /// </summary>
    public bool CanDelete { get; }

    /// <summary>归档时是不是"搁下的"（没做完就收起来了）。决定归档行边框颜色：绿/青。</summary>
    public bool IsShelved { get; set; }

    /// <summary>归档行边框色：做成过的绿、搁下的青。</summary>
    public Brush ArchiveBrush => new SolidColorBrush(IsShelved ? Color.FromArgb("#2E8B8B") : Color.FromArgb("#2E7D5B"));

    public string TargetText { get; }

    public string NextText { get; }

    /// <summary>
    /// 有没有"下一件"可报。
    ///
    /// 【为什么空串之外还要一个 HasNext】
    /// 空项目以前会同时显示"还没有任务"和一行"底下空着"的说明——同一件事说两遍，
    /// 大任务页上还连着出现三次"没有"。现在没有下一件时 NextText 为空，
    /// 整行不显示；XAML 绑 HasNext，不再留一行空 Label 占位。
    /// </summary>
    public bool HasNext => NextText.Length > 0;

    public Color TargetColor { get; }

    /// <summary>
    /// 目标日期那一句人话。
    ///
    /// 【为什么必须换算成"还剩几天"】
    /// "11月20日"这个信息要自己在心里跟今天比一下才知道紧迫程度，
    /// 而人系统性地会低估这件事——"还有半个月呢"是最典型的错觉。
    /// 直接把天数写出来，省掉这次心算，也省掉算错的机会。
    /// </summary>
    private static (string Text, Color Color) BuildTargetText(DateTimeOffset? targetDate)
    {
        if (targetDate is null)
        {
            return ("还没定什么时候做完", AppColors.Muted);
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = DateOnly.FromDateTime(targetDate.Value.ToLocalTime().DateTime);
        var days = target.DayNumber - today.DayNumber;

        return days switch
        {
            > 7 => ($"还剩 {days} 天", Color.FromArgb("#8A8A8A")),
            > 0 => ($"还剩 {days} 天", Color.FromArgb("#C07820")),
            0 => ("今天就是最后一天", Color.FromArgb("#C07820")),
            _ => ($"已过期 {-days} 天", Color.FromArgb("#CC7000"))
        };
    }

    /// <summary>
    /// 下一件还没做的事什么时候到期。
    ///
    /// 【为什么这一行比"完成 60%"更重要】
    /// 百分比是一个抽象的总结，它不指向任何动作；
    /// "下一件 11月2日到期"才是一个能立刻判断"今天该不该动它"的信息。
    /// 打开大任务页的人要的是后者。
    ///
    /// 【为什么没有下一件时返回空串，而不是补一句"底下空着"】
    /// 空项目已经有"还没有任务"说清没有子任务了，再补一句就是同一件事说第二遍。
    /// 没有就整行不显示（见 HasNext）。
    /// </summary>
    private static string BuildNextText(DateTimeOffset? nextDueAt)
    {
        if (nextDueAt is null)
        {
            return string.Empty;
        }

        var local = nextDueAt.Value.ToLocalTime();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var dueDay = DateOnly.FromDateTime(local.DateTime);

        if (dueDay < today)
        {
            return $"下一件已逾期 {today.DayNumber - dueDay.DayNumber} 天";
        }

        return dueDay == today ? "下一件就在今天" : $"下一件 {dueDay:M月d日}";
    }
}
