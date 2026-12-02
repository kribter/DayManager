using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.App.Services;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;

namespace DayManager.App.ViewModels;

/// <summary>
/// ItemViewModel 的一部分（大任务详情页：缩进、阶段进度、是否可以往里加）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemViewModel
{
    // ---------- 大任务详情页：这一行在树里的位置 ----------
    //
    // 日程页不用这几个（默认第 0 层、不是容器、没有阶段进度文案），
    // 所以同一行 ViewModel 能在两个页面复用，不必为详情页另造一套模板。
    // 树怎么组装是 Core/Planning/ProjectTree 的纯函数，这里只负责「摆出来」。

    /// <summary>第几层：0 = 顶层阶段，或直接挂在大任务下的叶子。</summary>
    [ObservableProperty]
    public partial int Depth { get; set; }

    /// <summary>整行左缩进。直接绑 Grid.Padding，不需要值转换器。</summary>
    /// 【为什么每层从 16 收到 10】
    /// 框套框之后，层级已经靠「框线 + 底色」表达，缩进只做轻微辅助；
    /// 16px 一档叠三四层就把横向空间吃光了，手机端尤其明显。
    public Thickness RowPadding => new(4 + Depth * 10, 8, 4, 8);

    /// <summary>容器框的底色，按层数逐级加深一档蓝。</summary>
    /// 【为什么封顶在 3 档】超过 3 层再加深会越来越黑，看着像色块糊成一团；
    /// 4 层及以上停在同一档，层级改由缩进和框线表达。
    /// 【深色模式待做】现在只做浅色，深色下这几个浅蓝会偏亮，后面统一配。
    public Color ContainerBackground => Depth switch
    {
        0 => Color.FromArgb("#F3F7FC"),
        1 => Color.FromArgb("#EAF1F9"),
        2 => Color.FromArgb("#E0EAF5"),
        _ => Color.FromArgb("#E0EAF5"),
    };

    partial void OnDepthChanged(int value)
    {
        OnPropertyChanged(nameof(RowPadding));
        OnPropertyChanged(nameof(ContainerBackground));
    }

    /// <summary>
    /// 容器（阶段性目标）：没有完成按钮、不进分母，只显示下级进度。
    /// 是不是容器由 Core 的 ItemAxes.IsContainer 判，这里不另写一遍。
    /// </summary>
    [ObservableProperty]
    public partial bool IsContainer { get; set; }

    public bool IsLeaf => !IsContainer;
    public bool ShowTimerButton => !IsContainer && CanStartPause;
    public bool HasStageProgress => IsContainer && !string.IsNullOrEmpty(StageProgressText);

    partial void OnIsContainerChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLeaf));
        OnPropertyChanged(nameof(ShowTimerButton));
        OnPropertyChanged(nameof(HasStageProgress));
    }

    /// <summary>容器行的下级进度，例如「1 / 3 件完成」。叶子行留空。</summary>
    [ObservableProperty]
    public partial string StageProgressText { get; set; } = string.Empty;

    partial void OnStageProgressTextChanged(string value) =>
        OnPropertyChanged(nameof(HasStageProgress));

    /// <summary>容器是否已展开（「以后」栏大任务树用）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StageToggleText))]
    public partial bool IsExpanded { get; set; }

    public string StageToggleText => IsExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;

    /// <summary>
    /// 每过一小会儿叫一次：重算那句"已进行几分钟"，值变了就让绑定自己刷新。
    ///
    /// 【为什么不等用户操作再刷】
    /// 计时数字存在的全部意义就是"它在走"。
    /// 一个不会自己动的秒表等于没有计时，人只会去别处看时间。
    /// </summary>
}
