using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DayManager.App.ViewModels;

/// <summary>
/// 「以后」栏里一个大任务的分组：大任务名 + 它下面还没排日期的叶子。
///
/// 【为什么折叠时只露前三条】
/// 「以后」栏是"扫一眼还有什么悬着"，不是翻大任务详情；
/// 三条足够让人认出"哦是这个目标"，全摊开会把「以后」栏塞成大任务页。
/// </summary>
public partial class ProjectGroupViewModel : ObservableObject
{
    public string Name { get; }

    /// <summary>全部还没排日期的叶子（展开时显示）。</summary>
    public ObservableCollection<ItemViewModel> Leaves { get; } = new();

    /// <summary>前三条，折叠时当预览。</summary>
    public ObservableCollection<ItemViewModel> Preview { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    public partial bool IsExpanded { get; set; }

    public string ToggleText => IsExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;

    public ProjectGroupViewModel(string name, IEnumerable<ItemViewModel> leaves)
    {
        Name = name;
        foreach (var leaf in leaves)
        {
            Leaves.Add(leaf);
        }

        foreach (var leaf in Leaves.Take(1))
        {
            Preview.Add(leaf);
        }
    }

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}
