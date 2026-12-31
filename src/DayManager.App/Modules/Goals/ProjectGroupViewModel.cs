using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.App.Modules.Schedule;
using DayManager.Core.Modules.Goals;
using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 「以后」栏里一个大任务分组：大任务名 + 它的子任务树。
/// 容器（ByChildren）显示成容器行（标题 + 进度 + 展开箭头），默认折叠，点击展开子任务；
/// 叶子显示成普通卡片。层级靠 ProjectTree.Flatten 的 Depth 缩进。
/// </summary>
public partial class ProjectGroupViewModel : ObservableObject
{
    public string Name { get; }

    /// <summary>当前可见的行（容器 + 叶子，按展开状态过滤后）。</summary>
    public ObservableCollection<ItemViewModel> Rows { get; } = new();

    private readonly List<ProjectTreeRow> _rows;
    private readonly Dictionary<Guid, bool> _expanded = new();

    public ProjectGroupViewModel(string name, List<Item> items)
    {
        Name = name;
        _rows = ProjectTree.Flatten(items);
        Rebuild();
    }

    private void Rebuild()
    {
        Rows.Clear();
        var collapsed = new Stack<int>(); // 折叠容器的深度

        foreach (var row in _rows)
        {
            // 深度回到「折叠容器」的深度或更浅，说明已经走出它的后代，把它弹掉。
            while (collapsed.Count > 0 && row.Depth <= collapsed.Peek())
            {
                collapsed.Pop();
            }

            if (collapsed.Count > 0)
            {
                continue; // 这条在被折叠的容器里，不显示
            }

            var vm = new ItemViewModel(row.Item)
            {
                Depth = row.Depth,
                IsContainer = ItemAxes.IsContainer(row.Item),
            };

            if (vm.IsContainer)
            {
                vm.StageProgressText = $"{row.DoneLeaves}/{row.TotalLeaves} 件完成";
                vm.IsExpanded = _expanded.GetValueOrDefault(row.Item.Id);
            }

            Rows.Add(vm);

            if (vm.IsContainer && !_expanded.GetValueOrDefault(row.Item.Id))
            {
                collapsed.Push(row.Depth); // 容器默认折叠，藏起它的后代
            }
        }
    }

    [RelayCommand]
    private void ToggleContainer(ItemViewModel item)
    {
        var id = item.Item.Id;
        _expanded[id] = !_expanded.GetValueOrDefault(id);
        Rebuild();
    }
}
